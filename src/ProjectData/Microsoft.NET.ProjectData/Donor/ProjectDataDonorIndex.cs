// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.NET.ProjectData;

public static partial class ProjectDataDonorIndex
{
	private const int CurrentVersion = 2;
	private const string IndexFileName = "lscache-donor-index.json";

	internal static StringComparer PathComparer { get; } =
		OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

	public static bool TryRecordWrite(string projectFilePath, string cacheFilePath, ProjectDataDonorWriteOptions? options, out string? message)
	{
		message = null;
		options ??= new();
		if (!options.Enabled || string.IsNullOrEmpty(projectFilePath) || string.IsNullOrEmpty(cacheFilePath) || !File.Exists(cacheFilePath))
			return false;
		try
		{
			if (!TryResolveIndexContext(
				projectFilePath,
				options.WorkspaceRoot,
				options.IndexPath,
				out string workspaceRoot,
				out string indexPath))
				return false;

			using FileStream indexLock = AcquireIndexLock(indexPath);
			ProjectDataDonorIndexFile index = ReadIndexForWrite(indexPath, out message);
			ProjectDataDonorIndexEntry entry = new(
				workspaceRoot,
				new DateTimeOffset(File.GetLastWriteTimeUtc(cacheFilePath)).ToUnixTimeMilliseconds(),
				DateTime.UtcNow);
			ProjectDataDonorIndexEntry? existing = index.Entries.FirstOrDefault(item => PathsEqual(item.Path, workspaceRoot));
			if (existing?.NewestMtimeMs > entry.NewestMtimeMs)
				entry = entry with { NewestMtimeMs = existing.NewestMtimeMs };
			index.Entries.RemoveAll(item => PathsEqual(item.Path, workspaceRoot));
			index.Entries.Insert(0, entry);
			for (int i = 0; i < index.Entries.Count; i++)
				index.Entries[i] = index.Entries[i] with { UpdatedUtc = (index.Entries[i].UpdatedUtc ?? DateTime.UtcNow).ToUniversalTime() };
			string json = JsonSerializer.Serialize(index, ProjectDataDonorJsonSerializerContext.Default.ProjectDataDonorIndexFile);
			ProjectDataEvidenceFile.WriteText(indexPath, json, compareExisting: false);
			OnIndexUpdated();
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
		{
			message = ex.Message;
			return false;
		}
	}

	internal static string? TryResolveDefaultIndexPath(string projectFilePath)
		=> TryFindRepositoryInfo(projectFilePath, out _, out string commonDirectory)
			? Path.Combine(commonDirectory, "dotnet-projectdata", IndexFileName)
			: null;

	private static bool TryResolveIndexContext(
		string projectFilePath, string? workspaceRootOverride, string? indexPathOverride,
		out string workspaceRoot, out string indexPath)
	{
		workspaceRoot = workspaceRootOverride is { Length: > 0 } ? NormalizePath(workspaceRootOverride) : string.Empty;
		indexPath = indexPathOverride is { Length: > 0 } ? Path.GetFullPath(indexPathOverride) : string.Empty;
		if (workspaceRoot.Length > 0 && indexPath.Length > 0)
			return true;
		if (!TryFindRepositoryInfo(projectFilePath, out string foundRoot, out string commonDirectory))
			return false;
		workspaceRoot = workspaceRoot.Length > 0 ? workspaceRoot : foundRoot;
		indexPath = indexPath.Length > 0 ? indexPath : Path.Combine(commonDirectory, "dotnet-projectdata", IndexFileName);
		return true;
	}

	private static FileStream AcquireIndexLock(string indexPath)
	{
		string lockPath = indexPath + ".lock";
		Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
		DateTime deadline = DateTime.UtcNow.AddSeconds(10);
		while (true)
		{
			try
			{
				return new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
			}
			catch (IOException) when (DateTime.UtcNow < deadline)
			{
				Thread.Sleep(25);
			}
			catch (IOException ex)
			{
				throw new IOException($"Timed out waiting for exclusive access to donor index '{indexPath}'.", ex);
			}
		}
	}

	private static ProjectDataDonorIndexFile ReadIndex(string indexPath)
	{
		if (!File.Exists(indexPath))
			return new() { Version = CurrentVersion };
		using FileStream stream = new(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using JsonDocument document = JsonDocument.Parse(stream);
		JsonElement root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object)
			throw new JsonException($"Donor index '{indexPath}' must contain a JSON object.");
		int version = 0;
		if (root.TryGetProperty("version", out JsonElement property) &&
			(property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out version)))
			throw new JsonException("Donor index property 'version' must be a 32-bit integer.");

		if (version != CurrentVersion)
			return new() { Version = version };
		ProjectDataDonorIndexFile index = root.Deserialize(ProjectDataDonorJsonSerializerContext.Default.ProjectDataDonorIndexFile)
			?? throw new JsonException($"Donor index '{indexPath}' must contain a JSON object.");
		if (index.Entries is null)
			throw new JsonException("Donor index property 'entries' must be an array.");
		if (root.TryGetProperty("entries", out JsonElement entries))
		{
			int indexPosition = 0;
			foreach (JsonElement element in entries.EnumerateArray())
			{
				if (element.ValueKind != JsonValueKind.Object ||
					index.Entries[indexPosition] is not { Path.Length: > 0 } entry ||
					element.TryGetProperty("newestMtimeMs", out JsonElement newestMtimeMs) &&
					newestMtimeMs.ValueKind == JsonValueKind.Null ||
					element.TryGetProperty("updatedUtc", out JsonElement updatedUtc) &&
					updatedUtc.ValueKind == JsonValueKind.Null)
				{
					throw new JsonException("Donor index entries contain invalid values.");
				}

				index.Entries[indexPosition++] = entry with { Path = Path.GetFullPath(entry.Path) };
			}
		}

		return index;
	}

	private static ProjectDataDonorIndexFile ReadIndexForWrite(string indexPath, out string? message)
	{
		message = null;
		try
		{
			ProjectDataDonorIndexFile index = ReadIndex(indexPath);
			if (index.Version == CurrentVersion)
				return index;
			if (index.Version > CurrentVersion)
				throw new InvalidOperationException($"Cannot update unsupported donor index version {index.Version}; expected {CurrentVersion}.");
		}
		catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or PathTooLongException)
		{
		}

		string quarantine = $"{indexPath}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
		File.Move(indexPath, quarantine);
		message = $"Recovered corrupt donor index '{indexPath}'; the original was preserved at '{quarantine}'.";
		return new() { Version = CurrentVersion };
	}

	private static bool TryFindRepositoryInfo(string projectFilePath, out string workspaceRoot, out string commonDirectory)
	{
		for (string? directory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
			directory is not null;
			directory = Directory.GetParent(directory)?.FullName)
		{
			if (TryGetGitDirectories(directory, out _, out commonDirectory))
			{
				workspaceRoot = directory;
				return true;
			}
		}

		workspaceRoot = commonDirectory = string.Empty;
		return false;
	}

	private static bool TryGetGitDirectories(string workspaceRoot, out string gitDirectory, out string commonDirectory)
	{
		string gitPath = Path.Combine(workspaceRoot, ".git");
		gitDirectory = string.Empty;
		if (Directory.Exists(gitPath))
			gitDirectory = gitPath;
		else if (!File.Exists(gitPath) || !TryReadPathFile(gitPath, "gitdir:", out gitDirectory))
		{
			commonDirectory = string.Empty;
			return false;
		}

		commonDirectory = TryReadPathFile(Path.Combine(gitDirectory, "commondir"), prefix: null, out string value)
			? value
			: gitDirectory;
		return true;
	}

	private static bool TryReadPathFile(string path, string? prefix, out string value)
	{
		try
		{
			value = File.ReadAllText(path).Trim();
			if (prefix is not null)
			{
				if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
					return false;
				value = value[prefix.Length..].Trim();
			}

			value = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(Path.GetDirectoryName(path)!, value));
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			value = string.Empty;
			return false;
		}
	}

	private static bool TryGetRelativePath(string root, string path, out string relativePath)
	{
		string prefix = Path.EndsInDirectorySeparator(root) ? Path.GetFullPath(root) : Path.GetFullPath(root) + Path.DirectorySeparatorChar;
		string fullPath = Path.GetFullPath(path);
		StringComparison comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		relativePath = fullPath.StartsWith(prefix, comparison) ? fullPath[prefix.Length..] : string.Empty;
		return relativePath.Length > 0;
	}

	private static string NormalizePath(string path)
	{
		string fullPath = Path.GetFullPath(path);
		return fullPath.Length == Path.GetPathRoot(fullPath)?.Length ? fullPath : Path.TrimEndingDirectorySeparator(fullPath);
	}

	internal static bool PathsEqual(string left, string right)
		=> PathComparer.Equals(NormalizePath(left), NormalizePath(right));

	internal static bool IsEnabledByEnvironmentValue(string? value)
		=> value != "0" && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

	static partial void OnIndexUpdated();
}

internal sealed class ProjectDataDonorIndexFile
{
	public int Version { get; set; }

	public List<ProjectDataDonorIndexEntry> Entries { get; set; } = [];
}

internal sealed record class ProjectDataDonorIndexEntry(
	string Path = "",
	long? NewestMtimeMs = null,
	DateTime? UpdatedUtc = null)
{
	[JsonIgnore]
	public string? Head { get; init; }
}

public sealed class ProjectDataDonorWriteOptions
{
	public bool Enabled { get; set; } = ProjectDataDonorIndex.IsEnabledByEnvironmentValue(
		Environment.GetEnvironmentVariable("DOTNET_PROJECTDATA_DONOR_ENABLED"));

	public string? IndexPath { get; set; }

	public string? WorkspaceRoot { get; set; }
}

[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	WriteIndented = true,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProjectDataDonorIndexFile))]
internal sealed partial class ProjectDataDonorJsonSerializerContext : JsonSerializerContext;
