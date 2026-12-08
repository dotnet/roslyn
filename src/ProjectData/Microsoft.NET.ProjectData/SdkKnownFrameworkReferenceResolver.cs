// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Xml.Linq;

namespace Microsoft.NET.ProjectData;

internal static class SdkKnownPackResolver
{
	private static readonly ConcurrentDictionary<string, KnownPacks> Cache = new(StringComparers.Paths);

	public static bool TryGetTargetingPackVersionForSdk(
		string? sdkPath,
		string packName,
		string? targetFramework,
		out string? targetingPackVersion)
		=> TryGet(sdkPath, packName, targetFramework, analyzer: false, out targetingPackVersion);

	public static bool TryGetSdkAnalyzerPackVersionForSdk(
		string? sdkPath,
		string packageId,
		string? targetFramework,
		out string? packageVersion)
		=> TryGet(sdkPath, packageId, targetFramework, analyzer: true, out packageVersion);

	private static bool TryGet(string? sdkPath, string name, string? targetFramework, bool analyzer, out string? version)
	{
		version = null;
		if (string.IsNullOrWhiteSpace(sdkPath) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(targetFramework))
			return false;
		string fullPath = Path.GetFullPath(sdkPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (string.Equals(Path.GetFileName(fullPath), "Sdks", StringComparison.OrdinalIgnoreCase))
			fullPath = Path.GetDirectoryName(fullPath) ?? fullPath;
		KnownPacks knownPacks = Cache.GetOrAdd(fullPath, Parse);
		KnownPack[] packs = analyzer ? knownPacks.Analyzers : knownPacks.Frameworks;
		KnownPack match = Array.Find(
			packs,
			pack => string.Equals(pack.Name, name, StringComparison.OrdinalIgnoreCase)
				&& TargetFrameworkMatches(pack.TargetFramework, targetFramework));
		version = match.Version;
		return version is not null;
	}

	private static KnownPacks Parse(string sdkPath)
	{
		string path = Path.Join(sdkPath, "Microsoft.NETCoreSdk.BundledVersions.props");
		if (!File.Exists(path))
			return KnownPacks.Empty;
		try
		{
			XDocument document = XDocument.Load(path);
			List<KnownPack> frameworks = [];
			List<KnownPack> analyzers = [];
			foreach (XElement element in document.Descendants())
			{
				bool framework = element.Name.LocalName == "KnownFrameworkReference";
				bool analyzer = string.Equals(element.Name.LocalName, "KnownILLinkPack", StringComparison.OrdinalIgnoreCase);
				if (!framework && !analyzer)
					continue;
				string? targetFramework = (string?)element.Attribute("TargetFramework");
				string? name = (string?)element.Attribute(framework ? "TargetingPackName" : "Include");
				string? version = (string?)element.Attribute(framework ? "TargetingPackVersion" : "ILLinkPackVersion");
				if (!string.IsNullOrWhiteSpace(targetFramework) && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(version))
					(framework ? frameworks : analyzers).Add(new(targetFramework, name, version));
			}

			return new([.. frameworks], [.. analyzers]);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
		{
			System.Diagnostics.Trace.TraceWarning($"[lscache] Failed to parse known-pack metadata from {path}: {ex.Message}");
			return KnownPacks.Empty;
		}
	}

	private static bool TargetFrameworkMatches(string known, string requested)
		=> string.Equals(known, requested, StringComparison.OrdinalIgnoreCase)
			|| (TryParseTfm(known, allowPlatformSuffix: false, out string knownId, out Version knownVersion)
				&& TryParseTfm(requested, allowPlatformSuffix: false, out string requestedId, out Version requestedVersion)
				&& string.Equals(knownId, requestedId, StringComparison.OrdinalIgnoreCase)
				&& knownVersion.Major == requestedVersion.Major
				&& knownVersion.Minor == requestedVersion.Minor);

	internal static bool TryParseTfm(string? tfm, bool allowPlatformSuffix, out string identifier, out Version version)
	{
		identifier = "";
		version = new(0, 0);
		if (string.IsNullOrEmpty(tfm))
			return false;
		int start = tfm.AsSpan().IndexOfAny("0123456789");
		if (start <= 0)
			return false;
		identifier = tfm[..start];
		int end = tfm.Length;
		if (allowPlatformSuffix)
		{
			end = start;
			while (end < tfm.Length && (char.IsDigit(tfm[end]) || tfm[end] == '.'))
				end++;
		}

		string value = tfm[start..end];
		return Version.TryParse(value.Contains('.') ? value : value + ".0", out version!);
	}

	private sealed record KnownPacks(KnownPack[] Frameworks, KnownPack[] Analyzers)
	{
		public static readonly KnownPacks Empty = new([], []);
	}

	private readonly record struct KnownPack(string TargetFramework, string Name, string Version);
}
