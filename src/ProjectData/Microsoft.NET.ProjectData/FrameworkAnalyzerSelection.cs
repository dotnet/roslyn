// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;

namespace Microsoft.NET.ProjectData;

internal static class FrameworkAnalyzerSelection
{
	public const string InterceptorsNamespacesKey = "interceptorsNamespaces=";
	public const string FrameworkPacksKey = "frameworkPacks=";
	private const string InterceptorsNamespacesFeature = "InterceptorsNamespaces";

	// Remove at cache format 3.0; see src/ProjectData/cache-format.md.
	// These generators run only when the compiler permits their interceptor namespace.
	private static readonly Dictionary<string, string> InterceptorGenerators = new(StringComparer.OrdinalIgnoreCase)
	{
		["Microsoft.AspNetCore.Http.RequestDelegateGenerator.dll"] = "Microsoft.AspNetCore.Http.Generated",
		["Microsoft.Extensions.Configuration.Binder.SourceGeneration.dll"] = "Microsoft.Extensions.Configuration.Binder.SourceGeneration",
	};

	public static bool IsFingerprintLine(string line)
		=> line.StartsWith(InterceptorsNamespacesKey, StringComparison.Ordinal)
			|| line.StartsWith(FrameworkPacksKey, StringComparison.Ordinal);

	// Remove at cache format 3.0; see src/ProjectData/cache-format.md.
	// The fingerprint prevents an older writer's preserved allow-list from becoming authoritative.
	public static IEnumerable<string> GetFingerprintLines(string? interceptorsNamespaces, IEnumerable<string> frameworkPacks)
	{
		yield return InterceptorsNamespacesKey + NormalizeInterceptorsNamespaces(interceptorsNamespaces);
		yield return FrameworkPacksKey + string.Join(";", new SortedSet<string>(frameworkPacks, StringComparer.OrdinalIgnoreCase));
	}

	public static string? GetInterceptorsNamespaces(IEnumerable<string> commandLineArguments)
	{
		string? result = null;
		foreach (string argument in commandLineArguments)
		{
			if (argument.Length < 2 || argument[0] is not ('/' or '-'))
				continue;
			string option = argument[1..];
			if (string.Equals(option, "features", StringComparison.OrdinalIgnoreCase))
			{
				result = null;
				continue;
			}

			const string prefix = "features:";
			if (!option.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				continue;
			foreach (string feature in Unquote(option[prefix.Length..]).Split(',', StringSplitOptions.RemoveEmptyEntries))
			{
				int equals = feature.IndexOf('=');
				if (equals > 0 && feature[..equals] == InterceptorsNamespacesFeature)
					result = feature[(equals + 1)..].Trim('"');
				else if (equals < 0 && feature == InterceptorsNamespacesFeature)
					result = "true";
			}
		}

		return result;
	}

	public static string NormalizeInterceptorsNamespaces(string? value)
		=> string.IsNullOrEmpty(value)
			? ""
			: string.Join(";", new SortedSet<string>(value.Split(';', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal));

	// Remove at cache format 3.0; see src/ProjectData/cache-format.md.
	public static bool IsPermittedByInterceptorsNamespaces(string analyzerFileName, string? interceptorsNamespaces)
	{
		if (!InterceptorGenerators.TryGetValue(analyzerFileName, out string? generatorNamespace))
			return true;
		return Array.Exists(
			(interceptorsNamespaces ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries),
			value => value == "global"
				|| generatorNamespace == value
				|| (generatorNamespace.StartsWith(value, StringComparison.Ordinal)
					&& generatorNamespace.Length > value.Length
					&& generatorNamespace[value.Length] == '.'));
	}

	private static string Unquote(string value)
		=> value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
}
