// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

extern alias ProjectDataAssembly;

using System.Collections;
using Microsoft.Build.Framework;
using Moq;
using Roslyn.Utilities;
using Xunit;
using Reader = ProjectDataAssembly::Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks.Tests;

/// <summary>
/// Verifies that a cache written by the merge task to the user-folder cache is found by the
/// runtime reader, even though the task resolves paths against the project directory and the
/// reader runs with an unrelated working directory.
/// </summary>
[Collection(DotnetRootEnvCollection.Name)]
public sealed class UserFolderCacheRoundTripTests
{
	private const string CacheDirectoryVariable = "DOTNET_PROJECTDATA_CACHE_DIR";

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task MergeTaskOutput_IsReadFromUserFolderByReaderInDifferentWorkingDirectory(bool relativeOverride)
	{
		string root = Path.Combine(TempPathUtilities.GetTempPath(), "projectdata-userfolder-roundtrip-" + Guid.NewGuid().ToString("N"));
		string projectDirectory = Path.Combine(root, "project");
		string readerDirectory = Path.Combine(root, "reader");
		string absoluteCacheRoot = Path.Combine(root, "cache");
		string cacheOverride = relativeOverride ? "cache" : absoluteCacheRoot;
		string projectFile = Path.Combine(projectDirectory, "App.csproj");
		Directory.CreateDirectory(projectDirectory);
		Directory.CreateDirectory(readerDirectory);
		File.WriteAllText(projectFile, "<Project />");
		string slicePath = Path.Combine(projectDirectory, "obj", "Debug", "net10.0", "App.csproj.slice");
		WriteSlice(slicePath);

		string? previousOverride = Environment.GetEnvironmentVariable(CacheDirectoryVariable);
		string previousDirectory = Environment.CurrentDirectory;
		string? writtenCachePath = null;
		try
		{
			Dictionary<string, string> taskEnvironment = GetProcessEnvironment();
			taskEnvironment[CacheDirectoryVariable] = cacheOverride;
			taskEnvironment[ProjectDataDonorConfiguration.EnabledEnvironmentVariableName] = "false";
			List<BuildWarningEventArgs> warnings = [];
			Mock<IBuildEngine> engine = new();
			engine.Setup(e => e.LogWarningEvent(It.IsAny<BuildWarningEventArgs>())).Callback<BuildWarningEventArgs>(warnings.Add);
			MergeProjectDataSlicesTask task = new()
			{
				BuildEngine = engine.Object,
				TaskEnvironment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory, taskEnvironment),
				ProjectFilePath = "App.csproj",
				SliceFiles = [new Microsoft.Build.Utilities.TaskItem(Path.Combine("obj", "Debug", "net10.0", "App.csproj.slice"))],
				TargetFrameworks = "net10.0",
			};

			Assert.True(task.Execute());
			writtenCachePath = task.ResolvedOutputPath;
			Assert.True(task.Succeeded, string.Join(Environment.NewLine, warnings.Select(w => w.Message)));
			Assert.True(File.Exists(writtenCachePath), writtenCachePath);
			Assert.False(Directory.Exists(Path.Combine(projectDirectory, "cache")), "A relative override must not create a per-project cache root.");
			if (relativeOverride)
			{
				Assert.Contains(CacheDirectoryVariable, Assert.Single(warnings).Message);
			}
			else
			{
				Assert.Empty(warnings);
				Assert.StartsWith(absoluteCacheRoot + Path.DirectorySeparatorChar, writtenCachePath, StringComparison.OrdinalIgnoreCase);
			}

			// The reader process sees the same variable but has a different working directory.
			Environment.SetEnvironmentVariable(CacheDirectoryVariable, cacheOverride);
			Environment.CurrentDirectory = readerDirectory;
			Reader.CachePathResolver resolver = new(sdkVersion: null, sdkPath: null, dotnetRoots: [], nugetFolders: [], netFxRefRoot: null);
			Reader.ProjectDataCacheReadResult result = await Reader.CacheFileReader.ReadProjectCacheWithSourceAsync(
				projectFile,
				cacheInProject: false,
				resolver,
				stringPool: null,
				TestContext.Current.CancellationToken,
				donorOptions: null);

			Assert.Equal(writtenCachePath, Reader.CacheFileReader.GetUserFolderCacheFilePath(projectFile), StringComparer.OrdinalIgnoreCase);
			Assert.Equal(Reader.ProjectDataCacheSource.UserFolder, result.Source);
			Assert.Equal("RoundTripAssembly", Assert.Single(result.Slices).Properties["AssemblyName"]);
			Assert.False(Directory.Exists(Path.Combine(readerDirectory, "cache")), "A relative override must not resolve against the reader's working directory.");
		}
		finally
		{
			Environment.CurrentDirectory = previousDirectory;
			Environment.SetEnvironmentVariable(CacheDirectoryVariable, previousOverride);
			if (relativeOverride && writtenCachePath is not null)
			{
				// The relative override falls back to the real per-user cache; remove only this test's entry.
				try
				{
					File.Delete(writtenCachePath);
				}
				catch (IOException)
				{
				}
			}

			try
			{
				Directory.Delete(root, recursive: true);
			}
			catch (IOException)
			{
			}
		}
	}

	private static Dictionary<string, string> GetProcessEnvironment()
	{
		Dictionary<string, string> environment = new(StringComparer.OrdinalIgnoreCase);
		foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
		{
			environment[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
		}

		return environment;
	}

	private static void WriteSlice(string slicePath)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(slicePath)!);
		File.WriteAllText(
			slicePath,
			"""
			[project]
			project=App.csproj
			language=C#
			primary
			lastDtbSucceeded

			[sliceDimensions]
			TargetFramework=net10.0

			[properties]
			AssemblyName=RoundTripAssembly

			[commandLineArguments]
			/noconfig
			""");
	}
}
