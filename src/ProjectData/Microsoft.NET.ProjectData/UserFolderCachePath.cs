// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Security.Cryptography;
using System.Text;

namespace Microsoft.NET.ProjectData;

public static class UserFolderCachePath
{
	private const string CacheRootVariable = "DOTNET_PROJECTDATA_CACHE_DIR";
	private const string CacheDirectoryName = "dotnet-projectdata";

	public static string Compute(string projectFilePath)
	{
		if (string.IsNullOrEmpty(projectFilePath))
			throw new ArgumentException("Project file path must be non-empty.", nameof(projectFilePath));
		string input = OperatingSystem.IsLinux() ? projectFilePath : projectFilePath.ToLowerInvariant();
		string hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(input)));
		return Path.Combine(GetCacheBaseDirectory(), hash[..2], hash[2..]);
	}

	internal static bool TryCompute(string projectFilePath, out string cacheFilePath)
	{
		try
		{
			cacheFilePath = Compute(projectFilePath);
			return true;
		}
		catch (InvalidOperationException)
		{
			cacheFilePath = string.Empty;
			return false;
		}
	}

	public static string GetCacheBaseDirectory()
	{
		string? path = Environment.GetEnvironmentVariable(CacheRootVariable);
		if (!string.IsNullOrWhiteSpace(path))
			return path;
		if (OperatingSystem.IsWindows())
			return Path.Combine(GetSpecialFolder(Environment.SpecialFolder.LocalApplicationData), "Microsoft", CacheDirectoryName);
		if (OperatingSystem.IsMacOS())
			return Path.Combine(GetSpecialFolder(Environment.SpecialFolder.UserProfile), "Library", "Caches", CacheDirectoryName);
		path = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
		string root = !string.IsNullOrWhiteSpace(path)
			? path
			: Path.Combine(GetSpecialFolder(Environment.SpecialFolder.UserProfile), ".cache");
		return Path.Combine(root, CacheDirectoryName);
	}

	public static string FileExtension => ".lscache";

	private static string GetSpecialFolder(Environment.SpecialFolder folder)
	{
		string path = Environment.GetFolderPath(folder);
		return !string.IsNullOrWhiteSpace(path)
			? path
			: throw new InvalidOperationException($"Unable to determine the ProjectData cache root. Set {CacheRootVariable}.");
	}
}
