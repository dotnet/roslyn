// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Xml.Linq;

namespace Microsoft.NET.ProjectData;

internal static class FrameworkListExpander
{
	// Pack manifests don't change for an installed pack, and every slice of every project expands them.
	private static readonly ConcurrentDictionary<string, (ExpansionResult Result, string? Warning)> Cache = new(StringComparers.Paths);
	private static readonly ConcurrentDictionary<string, byte> ReportedWarnings = new(StringComparers.Paths);

	internal sealed record ExpansionResult(
		ImmutableArray<string> ManagedAssemblyPaths,
		ImmutableArray<string> AnalyzerCsPaths)
	{
		public static readonly ExpansionResult Empty = new([], []);
	}

	public static ExpansionResult Expand(string packDir, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		(ExpansionResult result, string? warning) = Cache.GetOrAdd(packDir, Parse);
		cancellationToken.ThrowIfCancellationRequested();
		if (warning is not null && ReportedWarnings.TryAdd(packDir, 0))
			System.Diagnostics.Trace.TraceWarning(
				"[lscache] Failed to parse framework-list manifest at {0}: {1}",
				Path.Join(packDir, "data", "FrameworkList.xml"),
				warning);
		return result;
	}

	private static (ExpansionResult Result, string? Warning) Parse(string packDir)
	{
		string path = Path.Join(packDir, "data", "FrameworkList.xml");
		if (!File.Exists(path))
			return (ExpansionResult.Empty, null);
		try
		{
			ImmutableArray<string>.Builder managed = ImmutableArray.CreateBuilder<string>();
			ImmutableArray<string>.Builder analyzers = ImmutableArray.CreateBuilder<string>();
			foreach (XElement file in XDocument.Load(path).Root?.Elements("File") ?? [])
			{
				string? relativePath = (string?)file.Attribute("Path");
				if (string.IsNullOrEmpty(relativePath))
					continue;
				string absolutePath = Path.Join(packDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
				if (string.Equals((string?)file.Attribute("Type"), "Managed", StringComparison.OrdinalIgnoreCase))
					managed.Add(absolutePath);
				else if (string.Equals((string?)file.Attribute("Type"), "Analyzer", StringComparison.OrdinalIgnoreCase)
					&& string.Equals((string?)file.Attribute("Language"), "cs", StringComparison.OrdinalIgnoreCase))
					analyzers.Add(absolutePath);
			}

			return (new(managed.ToImmutable(), analyzers.ToImmutable()), null);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
		{
			return (ExpansionResult.Empty, ex.Message);
		}
	}
}
