// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

internal sealed class CachePathResolver
{
	private readonly string[] _nugetFolders;
	private readonly string[] _dotnetRoots;
	private readonly string? _netFxRefRoot;
	private readonly string _projectDir;
	private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

	public CachePathResolver(string projectFilePath)
		: this(
			Path.GetDirectoryName(projectFilePath) ?? "",
			ResolveNuGetFolders(),
			ResolveDotNetRoots(),
			ResolveNetFxRefRoot())
	{
	}

	internal CachePathResolver(string projectDir, string[] nugetFolders, string[] dotnetRoots, string? netFxRefRoot)
	{
		this._projectDir = projectDir;
		this._nugetFolders = nugetFolders;
		this._dotnetRoots = dotnetRoots;
		this._netFxRefRoot = netFxRefRoot;
	}

	internal string ProjectDirectory => this._projectDir;

	public string ToPortable(string path)
	{
		if (string.IsNullOrEmpty(path))
			return path;
		string absolute = this.ToAbsolutePath(path);
		string? portable = this.ReplaceRoot(absolute, this._nugetFolders, PathSentinels.Nuget, embedded: false, out _)
			?? this.ReplaceRoot(absolute, this._dotnetRoots, PathSentinels.Dotnet, embedded: false, out _);
		if (portable is not null)
			return RewriteSdkPath(portable);
		if (this._netFxRefRoot is not null && absolute.StartsWith(this._netFxRefRoot, PathComparison))
			return PathSentinels.NetFxRef + "/" + absolute[this._netFxRefRoot.Length..].Replace('\\', '/');
		string relative = MakeRelative(this._projectDir, absolute);
		return relative.StartsWith('/') || HasDriveLetter(relative) ? relative : TryRewriteAsNuGetPp(relative) ?? relative;
	}

	internal string ToAbsolutePath(string path)
		=> string.IsNullOrEmpty(path) ? path : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(this._projectDir, path));

	internal static string? TryRewriteAsNuGetPp(string path)
	{
		const string Marker = "/NuGet/";
		int hashStart = path.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
		if (hashStart < 0)
			return null;
		hashStart += Marker.Length;
		if (hashStart + 17 > path.Length || path[hashStart + 16] != '/')
			return null;
		for (int i = hashStart; i < hashStart + 16; i++)
		{
			if (!char.IsAsciiHexDigit(path[i]))
				return null;
		}

		return PathSentinels.NugetPp + "/" + path[(hashStart + 17)..];
	}

	internal static string RewriteSdkPath(string path)
		=> RewriteSdkPath(path, 0);

	private static string RewriteSdkPath(string path, int start)
	{
		const string Prefix = PathSentinels.Dotnet + "/sdk/";
		if (!path.AsSpan(start).StartsWith(Prefix, StringComparison.Ordinal))
			return path;
		int versionEnd = path.IndexOf('/', start + Prefix.Length);
		return versionEnd < 0 ? path : path[..start] + PathSentinels.NetSdk + path[versionEnd..];
	}

	public string MakePortable(string text)
	{
		if (string.IsNullOrEmpty(text))
			return text;
		string? result = this.ReplaceRoot(text, this._nugetFolders, PathSentinels.Nuget, embedded: true, out int sentinelStart);
		if (result is null)
			result = this.ReplaceRoot(text, this._dotnetRoots, PathSentinels.Dotnet, embedded: true, out sentinelStart);
		if (result is not null)
			return RewriteSdkPath(result, sentinelStart);
		if (this._netFxRefRoot is not null)
		{
			result = this.ReplaceRoot(text, [this._netFxRefRoot], PathSentinels.NetFxRef, embedded: true, out _);
			if (result is not null)
				return result;
		}

		int pathStart = FindAbsolutePathStart(text);
		if (pathStart < 0)
			return text.Replace('\\', '/');

		string relative = MakeRelative(this._projectDir, text[pathStart..]);
		return text[..pathStart] + (relative.StartsWith('/') || HasDriveLetter(relative) ? relative : PathSentinels.Path + relative);
	}

	private string? ReplaceRoot(
		string text,
		string[] roots,
		string sentinel,
		bool embedded,
		out int index)
	{
		foreach (string root in roots)
		{
			index = embedded
				? text.IndexOf(root, PathComparison)
				: text.StartsWith(root, PathComparison) ? 0 : -1;
			if (index >= 0)
				return text[..index] + sentinel + "/" + text[(index + root.Length)..].Replace('\\', '/');
		}

		index = -1;
		return null;
	}

	internal static int FindAbsolutePathStart(string text)
	{
		for (int i = 0; i <= text.Length - 3; i++)
		{
			if (char.IsAsciiLetter(text[i])
				&& text[i + 1] == ':'
				&& text[i + 2] is '\\' or '/'
				&& (i == 0 || !char.IsLetterOrDigit(text[i - 1])))
			{
				return i;
			}
		}

		if (OperatingSystem.IsWindows())
			return -1;
		for (int i = 0; i < text.Length - 1; i++)
		{
			if (text[i] != '/' || !char.IsLetter(text[i + 1]) || (i > 0 && text[i - 1] is not (':' or '"' or ' ')))
				continue;
			int slash = text.IndexOf('/', i + 1);
			int colon = text.IndexOf(':', i + 1);
			if (slash > i + 1 && (colon < 0 || colon > slash))
				return i;
		}

		return -1;
	}

	internal static string MakeRelative(string basePath, string fullPath)
	{
		if (string.IsNullOrEmpty(basePath))
			return fullPath;
		string basePortable = StripDevicePrefix(basePath.Replace('\\', '/')).TrimEnd('/') + "/";
		string fullPortable = StripDevicePrefix(fullPath.Replace('\\', '/'));
		ReadOnlySpan<char> baseRoot = GetRoot(basePortable);
		ReadOnlySpan<char> fullRoot = GetRoot(fullPortable);
		if (!baseRoot.IsEmpty && !fullRoot.IsEmpty && !baseRoot.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
			return fullPortable;
		string[] baseParts = basePortable.TrimEnd('/').Split('/');
		string[] fullParts = fullPortable.Split('/');
		StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		int common = 0;
		while (common < Math.Min(baseParts.Length, fullParts.Length)
			&& string.Equals(baseParts[common], fullParts[common], comparison))
		{
			common++;
		}

		List<string> parts = [];
		parts.AddRange(Enumerable.Repeat("..", baseParts.Length - common));
		parts.AddRange(fullParts[common..]);
		int first = parts.FindIndex(static part => part.Length > 0);
		return first < 0 ? "." : string.Join('/', parts[first..]);
	}

	private static ReadOnlySpan<char> GetRoot(ReadOnlySpan<char> path)
	{
		if (HasDriveLetter(path))
			return path[..2];
		if (!path.StartsWith("//"))
			return path.StartsWith('/') ? path[..1] : [];
		int serverEnd = path[2..].IndexOf('/');
		if (serverEnd < 0)
			return path;
		serverEnd += 2;
		int shareEnd = path[(serverEnd + 1)..].IndexOf('/');
		return shareEnd < 0 ? path : path[..(serverEnd + 1 + shareEnd)];
	}

	private static string StripDevicePrefix(string path)
	{
		if (!path.StartsWith("//?/", StringComparison.Ordinal) && !path.StartsWith("//./", StringComparison.Ordinal))
			return path;
		ReadOnlySpan<char> rest = path.AsSpan(4);
		if (rest.StartsWith("UNC/", StringComparison.OrdinalIgnoreCase))
			return "//" + rest[4..].ToString();
		return HasDriveLetter(rest) ? path[4..] : path;
	}

	private static bool HasDriveLetter(ReadOnlySpan<char> path)
		=> path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]);

	private static string[] ResolveNuGetFolders()
	{
		string? path = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
		if (string.IsNullOrWhiteSpace(path))
		{
			string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			path = string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".nuget", "packages");
		}

		return string.IsNullOrWhiteSpace(path) ? [] : [NormalizeFolderPath(path)];
	}

	private static string[] ResolveDotNetRoots()
	{
		return
		[
			.. Candidates()
			.Where(static path => !string.IsNullOrEmpty(path) && Directory.Exists(path))
			.Select(static path => NormalizeFolderPath(path!))
			.Distinct(StringComparer.OrdinalIgnoreCase),
		];

		static IEnumerable<string?> Candidates()
		{
			yield return Environment.GetEnvironmentVariable("DOTNET_ROOT");
			yield return TryGetDotNetRootFromHostPath(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"));
			yield return TryGetDotNetRootFromSdkPath(AppContext.BaseDirectory);
			string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
			yield return OperatingSystem.IsWindows()
				? string.IsNullOrEmpty(programFiles) ? null : Path.Combine(programFiles, "dotnet")
				: "/usr/share/dotnet";
			if (!OperatingSystem.IsWindows())
				yield return "/usr/local/share/dotnet";
			string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			if (string.IsNullOrEmpty(home))
				home = Environment.GetEnvironmentVariable("HOME") ?? "";
			yield return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".dotnet");
		}
	}

	internal static string? TryGetDotNetRootFromHostPath(string? path)
		=> string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)
			? null
			: Path.GetDirectoryName(Path.GetFullPath(path));

	internal static string? TryGetDotNetRootFromSdkPath(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return null;
		DirectoryInfo? sdk = new DirectoryInfo(Path.GetFullPath(path)).Parent;
		return sdk is not null && sdk.Name.Equals("sdk", StringComparison.OrdinalIgnoreCase)
			? sdk.Parent?.FullName
			: null;
	}

	private static string? ResolveNetFxRefRoot()
	{
		if (!OperatingSystem.IsWindows())
			return null;
		string path = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
			"Reference Assemblies", "Microsoft", "Framework", ".NETFramework");
		return Directory.Exists(path) ? NormalizeFolderPath(path) : null;
	}

	internal static string NormalizeFolderPath(string path)
		=> Path.EndsInDirectorySeparator(path = Path.GetFullPath(path)) ? path : path + Path.DirectorySeparatorChar;
}
