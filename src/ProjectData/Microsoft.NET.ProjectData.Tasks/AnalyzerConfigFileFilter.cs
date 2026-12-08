// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

internal static class AnalyzerConfigFileFilter
{
	public static List<string> Prepare(
		string[]? items,
		CachePathResolver resolver,
		ITaskItem[]? sourceFiles,
		bool filterSdkAnalyzerConfigFiles)
	{
		if (items is null or { Length: 0 })
			return [];
		List<ConfigPath> configs = items
			.Where(static path => !string.IsNullOrEmpty(path))
			.Select(path => new ConfigPath(resolver.ToAbsolutePath(path), resolver.ToPortable(path)))
			.Where(path => !filterSdkAnalyzerConfigFiles || !IsSdkAnalyzerConfigFilePath(path.Portable))
			.ToList();
		List<string> sources = GetSourceDirectories(sourceFiles, resolver);
		List<string> roots = configs
			.Where(static path => IsEditorConfig(path.Absolute))
			.Where(path => sources.Any(source => IsAncestorOrSame(Path.GetDirectoryName(path.Absolute) ?? "", source)))
			.Where(path => HasRootTrue(path.Absolute))
			.Select(static path => Normalize(path.Absolute))
			.ToList();
		return configs
			.Where(path => !IsEditorConfig(path.Absolute) || Applies(path.Absolute, sources, roots))
			.Select(static path => path.Portable)
			.Order(StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	internal static bool IsSdkAnalyzerConfigFilePath(string? path)
	{
		const string Prefix = PathSentinels.NetSdk + "/Sdks/Microsoft.NET.Sdk/";
		if (path is null || !path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
			return false;
		string relative = path[Prefix.Length..];
		const string AnalyzerPrefix = "analyzers/build/config/";
		if (relative.StartsWith(AnalyzerPrefix, StringComparison.OrdinalIgnoreCase))
			return IsConfigFile(relative[AnalyzerPrefix.Length..], "analysislevel_");
		const string CodeStylePrefix = "codestyle/";
		if (!relative.StartsWith(CodeStylePrefix, StringComparison.OrdinalIgnoreCase))
			return false;
		string rest = relative[CodeStylePrefix.Length..];
		const string Marker = "/build/config/";
		int marker = rest.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
		return marker > 0
			&& IsSafeSegment(rest[..marker])
			&& IsConfigFile(rest[(marker + Marker.Length)..], "analysislevelstyle_");
	}

	private static bool IsConfigFile(string fileName, string prefix)
		=> !fileName.Contains('/')
			&& fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
			&& fileName.EndsWith(".globalconfig", StringComparison.OrdinalIgnoreCase);

	private static List<string> GetSourceDirectories(ITaskItem[]? items, CachePathResolver resolver)
	{
		HashSet<string> result = new(StringComparers.Paths);
		foreach (ITaskItem? item in items ?? [])
		{
			if (string.IsNullOrEmpty(item?.ItemSpec))
				continue;
			string? directory = Path.GetDirectoryName(resolver.ToAbsolutePath(item.ItemSpec));
			if (!string.IsNullOrEmpty(directory))
				result.Add(Normalize(directory));
		}

		if (result.Count == 0)
			result.Add(Normalize(resolver.ProjectDirectory));
		return [.. result];
	}

	private static bool Applies(string config, List<string> sources, List<string> roots)
	{
		string directory = Path.GetDirectoryName(config) ?? "";
		return sources.Any(source => IsAncestorOrSame(directory, source)
			&& !roots.Any(root => !PathsEqual(config, root)
				&& IsAncestorOrSame(Path.GetDirectoryName(root) ?? "", source)
				&& IsAncestor(directory, Path.GetDirectoryName(root) ?? "")));
	}

	private static bool HasRootTrue(string path)
	{
		if (!File.Exists(path))
			return false;
		foreach (string raw in File.ReadLines(path))
		{
			string line = raw.Trim();
			if (line.Length == 0 || line[0] is '#' or ';')
				continue;
			if (line[0] == '[')
				return false;
			int equals = line.IndexOf('=');
			if (equals >= 0
				&& line[..equals].Trim().Equals("root", StringComparison.OrdinalIgnoreCase)
				&& line[(equals + 1)..].Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
				return true;
		}

		return false;
	}

	private static bool IsEditorConfig(string path)
		=> Path.GetFileName(path).Equals(".editorconfig", StringComparison.OrdinalIgnoreCase);

	private static bool IsAncestorOrSame(string parent, string child)
		=> PathsEqual(parent, child) || IsAncestor(parent, child);

	private static bool IsAncestor(string parent, string child)
	{
		if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(child))
			return false;
		string prefix = Normalize(parent) + Path.DirectorySeparatorChar;
		return Normalize(child).StartsWith(prefix, StringComparisons.Paths);
	}

	private static bool PathsEqual(string left, string right)
		=> Normalize(left).Equals(Normalize(right), StringComparisons.Paths);

	private static string Normalize(string path)
		=> Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

	private static bool IsSafeSegment(string value)
		=> !string.IsNullOrWhiteSpace(value)
			&& !value.Contains("..", StringComparison.Ordinal)
			&& value.IndexOfAny('/', '\\') < 0;

	private readonly record struct ConfigPath(string Absolute, string Portable);
}
