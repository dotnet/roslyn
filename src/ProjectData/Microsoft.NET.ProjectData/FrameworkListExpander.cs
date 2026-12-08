// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Xml.Linq;

namespace Microsoft.NET.ProjectData;

internal static class FrameworkListExpander
{
	private static readonly ConcurrentDictionary<string, CachedExpansion> Cache = new(StringComparers.Paths);

	internal sealed record ExpansionResult
	{
		public required ImmutableArray<string> ManagedAssemblyPaths { get; init; }

		public required ImmutableArray<string> AnalyzerCsPaths { get; init; }

		public static readonly ExpansionResult Empty = new() { ManagedAssemblyPaths = [], AnalyzerCsPaths = [] };
	}

	public static ExpansionResult Expand(string packDir, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		CachedExpansion expansion = Cache.GetOrAdd(packDir, Parse);
		cancellationToken.ThrowIfCancellationRequested();
		expansion.ReportWarning(cancellationToken);
		return expansion.Result;
	}

	private static CachedExpansion Parse(string packDir)
	{
		string path = Path.Join(packDir, "data", "FrameworkList.xml");
		if (!File.Exists(path))
			return new(ExpansionResult.Empty);
		try
		{
			XElement? root = XDocument.Load(path).Root;
			if (root is null)
				return new(ExpansionResult.Empty);
			(string Type, string? Language, string Path)[] files =
			[
				.. root.Elements("File")
					.Select(static file => ((string?)file.Attribute("Type") ?? "", (string?)file.Attribute("Language"), (string?)file.Attribute("Path")))
					.Where(static file => !string.IsNullOrEmpty(file.Item3))
					.Select(file => (file.Item1, file.Item2, Path.Join(packDir, file.Item3!.Replace('/', Path.DirectorySeparatorChar)))),
			];
			return new(new()
			{
				ManagedAssemblyPaths = [.. files.Where(static file => string.Equals(file.Type, "Managed", StringComparison.OrdinalIgnoreCase)).Select(static file => file.Path)],
				AnalyzerCsPaths =
				[
					.. files.Where(static file => string.Equals(file.Type, "Analyzer", StringComparison.OrdinalIgnoreCase)
						&& string.Equals(file.Language, "cs", StringComparison.OrdinalIgnoreCase)).Select(static file => file.Path),
				],
			});
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
		{
			return new(ExpansionResult.Empty, path, ex.Message);
		}
	}

	private sealed class CachedExpansion(ExpansionResult result, string? warningPath = null, string? warning = null)
	{
		private int warningReported;

		public ExpansionResult Result { get; } = result;

		public void ReportWarning(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (warningPath is not null && Interlocked.Exchange(ref this.warningReported, 1) == 0)
				System.Diagnostics.Trace.TraceWarning("[lscache] Failed to parse framework-list manifest at {0}: {1}", warningPath, warning);
		}
	}
}
