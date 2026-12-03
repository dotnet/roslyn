// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Roslyn.Test.Utilities;
using Roslyn.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.MSBuild.UnitTests;

[CollectionDefinition(nameof(BuildHostProcessManagerTests), DisableParallelization = true)]
public sealed class BuildHostProcessManagerTestCollection;

[Collection(nameof(BuildHostProcessManagerTests))]
public sealed class BuildHostProcessManagerTests
{
    [Fact]
    public void MSBuildLocation_DeserializesResponseWithoutProcessPath()
    {
        var location = JsonSerializer.Deserialize<MSBuildLocation>(
            """{"path":"sdk","version":"1.0"}""", JsonSettings.SingleLineSerializerOptions);

        Assert.NotNull(location);
        Assert.Equal("sdk", location.Path);
        Assert.Equal("1.0", location.Version);
        Assert.Null(location.BuildHostProcessPath);
    }

    [Theory]
    [InlineData("DOTNET_ROOT")]
    [InlineData("DOTNET_ROOT(x86)")]
    [InlineData("DOTNET_ROOT_X64")]
    [InlineData("DOTNET_ROOT_X86")]
    [InlineData("DOTNET_ROOT_ARM64")]
    [InlineData("DOTNET_HOST_PATH")]
    public void ConflictingDotNetEnvironmentPreventsBuildHostReuse(string variableName)
    {
        var dotnetDirectory = Path.GetFullPath("selected-dotnet");
        var dotnetPath = Path.Combine(dotnetDirectory, "dotnet");
        var environment = new Dictionary<string, string?>
        {
            [variableName] = Path.GetFullPath("other-dotnet"),
        };

        Assert.False(BuildHostProcessManager.HasCompatibleDotNetEnvironment(environment, dotnetPath));
    }

    [Fact]
    public void CompatibleDotNetEnvironmentAllowsBuildHostReuse()
    {
        var dotnetDirectory = Path.GetFullPath("selected-dotnet");
        var dotnetPath = Path.Combine(dotnetDirectory, "dotnet");
        var environment = new Dictionary<string, string?>
        {
            ["DOTNET_ROOT"] = dotnetDirectory,
            ["DOTNET_ROOT_X64"] = dotnetDirectory,
            ["DOTNET_HOST_PATH"] = dotnetPath,
        };

        Assert.True(BuildHostProcessManager.HasCompatibleDotNetEnvironment(environment, dotnetPath));
        environment.Clear();
        Assert.True(BuildHostProcessManager.HasCompatibleDotNetEnvironment(environment, dotnetPath));
    }

    [ConditionalFact(typeof(DotNetSdkMSBuildInstalled), typeof(Bitness64))]
    public async Task BuildHostUsesDotNetFromSelectedSdk()
        => await AssertBuildHostUsesDotNetFromSelectedSdkAsync();

    [ConditionalFact(typeof(DotNetSdkMSBuildInstalled), typeof(Bitness64))]
    public async Task BuildHostRestartsWithConflictingDotNetHostPath()
    {
        var originalHostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.GetFullPath("other-dotnet"));
            await AssertBuildHostUsesDotNetFromSelectedSdkAsync(requireRestart: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", originalHostPath);
        }
    }

    private static async Task AssertBuildHostUsesDotNetFromSelectedSdkAsync(bool requireRestart = false)
    {
        using var tempRoot = new TempRoot();
        var projectPath = tempRoot.CreateDirectory().CreateFile("test.csproj").Path;
        var initialEnvironment = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath: null).Environment;
        var loggerProvider = new BuildHostLoggerProvider();
        using var loggerFactory = new LoggerFactory();
        loggerFactory.AddProvider(loggerProvider);
        await using var manager = new BuildHostProcessManager([], loggerFactory: loggerFactory);

        var host = await manager.GetBuildHostAsync(BuildHostProcessKind.NetCore, projectPath, dotnetPath: null, CancellationToken.None);
        var msbuildLocation = await host.FindBestMSBuildAsync(projectPath, CancellationToken.None);
        Assert.NotNull(msbuildLocation);

        var dotnetName = Path.DirectorySeparatorChar == '\\' ? "dotnet.exe" : "dotnet";
        var selectedDotnetPath = Path.GetFullPath(Path.Combine(msbuildLocation.Path, "..", "..", dotnetName));
        Assert.True(File.Exists(selectedDotnetPath), $"Could not find '{selectedDotnetPath}'.");

        Assert.True(loggerProvider.ProcessPathErrors.Count == 0, string.Join(Environment.NewLine, loggerProvider.ProcessPathErrors));
        Assert.NotEmpty(loggerProvider.ProcessPaths);
        Assert.True(
            PathUtilities.Comparer.Equals(loggerProvider.ProcessPaths[^1], msbuildLocation.BuildHostProcessPath),
            $"Build host reported '{msbuildLocation.BuildHostProcessPath}', expected '{loggerProvider.ProcessPaths[^1]}'.");
        if (requireRestart)
        {
            Assert.Equal(2, loggerProvider.ProcessPaths.Count);
        }

        if (PathUtilities.Comparer.Equals(loggerProvider.ProcessPaths[0], selectedDotnetPath)
            && BuildHostProcessManager.HasCompatibleDotNetEnvironment(initialEnvironment, selectedDotnetPath))
        {
            Assert.Single(loggerProvider.ProcessPaths);
        }
        else
        {
            Assert.Equal(2, loggerProvider.ProcessPaths.Count);
            Assert.True(PathUtilities.Comparer.Equals(selectedDotnetPath, loggerProvider.ProcessPaths[1]));
        }
    }

    private sealed class BuildHostLoggerProvider : ILoggerProvider
    {
        public List<string> ProcessPaths { get; } = [];
        public List<string> ProcessPathErrors { get; } = [];

        public ILogger CreateLogger(string categoryName)
        {
            const string prefix = "BuildHost PID ";
            if (categoryName.StartsWith(prefix, StringComparison.Ordinal))
            {
                var processId = int.Parse(categoryName.Substring(prefix.Length), CultureInfo.InvariantCulture);
                try
                {
                    using var process = Process.GetProcessById(processId);
                    ProcessModule? mainModule = null;
                    var dotnetName = Path.DirectorySeparatorChar == '\\' ? "dotnet.exe" : "dotnet";
                    if (SpinWait.SpinUntil(() =>
                    {
                        process.Refresh();
                        try
                        {
                            mainModule = process.MainModule;
                            return mainModule is not null && PathUtilities.Comparer.Equals(Path.GetFileName(mainModule.FileName), dotnetName);
                        }
                        catch (NullReferenceException)
                        {
                            // .NET Framework can observe a partially initialized process module.
                            return false;
                        }
                    }, TimeSpan.FromSeconds(10)))
                    {
                        ProcessPaths.Add(mainModule!.FileName);
                    }
                    else
                    {
                        ProcessPathErrors.Add($"Could not read the executable path for build host {processId}.");
                    }
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
                {
                    ProcessPathErrors.Add($"Could not read the executable path for build host {processId}: {e}");
                }
            }

            return NullLogger.Instance;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void ProcessStartInfo_ForNetCore_RollsForwardToLatestPreview()
    {
        var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath: null);

#if NET
        var rollForwardIndex = processStartInfo.ArgumentList.IndexOf("--roll-forward");
        var latestMajorIndex = processStartInfo.ArgumentList.IndexOf("LatestMajor");
        Assert.True(rollForwardIndex >= 0);
        Assert.True(latestMajorIndex >= 0);
        Assert.Equal(latestMajorIndex, rollForwardIndex + 1);
#else
        Assert.Contains("--roll-forward LatestMajor", processStartInfo.Arguments);
#endif
    }

    [Fact]
    public void ProcessStartInfo_ForNetCore_LaunchesDotNetCLI()
    {
        var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath: null);

        Assert.StartsWith("dotnet", processStartInfo.FileName);
    }

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/85194")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("DOTNET_ROOT(x86)")]
    [InlineData("DOTNET_ROOT_X64")]
    [InlineData("DOTNET_ROOT_X86")]
    [InlineData("DOTNET_ROOT_ARM64")]
    public void ProcessStartInfo_ForNetCore_ExplicitDotNetPathOverridesInheritedRoots(string variableName)
    {
        var originalValue = Environment.GetEnvironmentVariable(variableName);
        try
        {
            Environment.SetEnvironmentVariable(variableName, Path.GetFullPath("inherited-dotnet"));

            var dotnetDirectory = Path.GetFullPath("custom-dotnet");
            var dotnetPath = Path.Combine(dotnetDirectory, "dotnet");
            var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath);

            Assert.Equal(dotnetPath, processStartInfo.FileName);
            Assert.Equal(dotnetDirectory, processStartInfo.Environment["DOTNET_ROOT"]);
            if (variableName != "DOTNET_ROOT")
                Assert.DoesNotContain(variableName, processStartInfo.Environment.Keys);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/85194")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("DOTNET_ROOT(x86)")]
    [InlineData("DOTNET_ROOT_X64")]
    [InlineData("DOTNET_ROOT_X86")]
    [InlineData("DOTNET_ROOT_ARM64")]
    public void ProcessStartInfo_ForNetCore_DefaultDotNetPathPreservesRoot(string variableName)
    {
        var originalValue = Environment.GetEnvironmentVariable(variableName);
        try
        {
            var inheritedRoot = Path.GetFullPath("inherited-dotnet");
            Environment.SetEnvironmentVariable(variableName, inheritedRoot);

            var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath: null);

            Assert.Equal(inheritedRoot, processStartInfo.Environment[variableName]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/71019")]
    public void ProcessStartInfo_ForNetCore_ExplicitDotNetPathSetsHostPath(bool hasInheritedHostPath)
    {
        var originalValue = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        try
        {
            var inheritedHostPath = hasInheritedHostPath ? Path.Combine(Path.GetFullPath("inherited-dotnet"), "dotnet") : null;
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", inheritedHostPath);

            var dotnetPath = Path.Combine(Path.GetFullPath("custom-dotnet"), "dotnet");
            var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath);

            Assert.Equal(dotnetPath, processStartInfo.FileName);
            Assert.Equal(dotnetPath, processStartInfo.Environment["DOTNET_HOST_PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", originalValue);
        }
    }

    [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/71019")]
    public void ProcessStartInfo_ForNetCore_DefaultDotNetPathPreservesHostPath(bool hasInheritedHostPath)
    {
        var originalValue = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        try
        {
            var inheritedHostPath = hasInheritedHostPath ? Path.Combine(Path.GetFullPath("inherited-dotnet"), "dotnet") : null;
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", inheritedHostPath);

            var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetCore, pipeName: "", dotnetPath: null);

            Assert.Equal(hasInheritedHostPath, processStartInfo.Environment.TryGetValue("DOTNET_HOST_PATH", out var hostPath));
            Assert.Equal(inheritedHostPath, hostPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", originalValue);
        }
    }

    [Fact]
    public void ProcessStartInfo_ForMono_LaunchesMono()
    {
        var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.Mono, pipeName: "", dotnetPath: null);

        Assert.Equal("mono", processStartInfo.FileName);
    }

    [Fact]
    public void ProcessStartInfo_ForNetFramework_LaunchesBuildHost()
    {
        var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(BuildHostProcessKind.NetFramework, pipeName: "", dotnetPath: null);

        Assert.EndsWith("Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.exe", processStartInfo.FileName);
    }

    [Theory]
    [InlineData(BuildHostProcessKind.NetFramework)]
    [InlineData(BuildHostProcessKind.NetCore)]
    [InlineData(BuildHostProcessKind.Mono)]
    internal void ProcessStartInfo_PassesPipeName(BuildHostProcessKind buildHostKind)
    {
        const string PipeName = "TestPipe";

        var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(buildHostKind, PipeName, dotnetPath: null);
#if NET
        var args = processStartInfo.ArgumentList;
#else
        var args = processStartInfo.Arguments.Split(' ');
#endif
        Assert.True(args.Count() >= 2, $"Expected at least 2 args: '{string.Join(",", args)}'");

        Assert.Equal(PipeName, args[^2]);
        Assert.Equal(System.Globalization.CultureInfo.CurrentUICulture.Name, args[^1]);
    }

    [Theory]
    [InlineData(BuildHostProcessKind.NetFramework)]
    [InlineData(BuildHostProcessKind.NetCore)]
    [InlineData(BuildHostProcessKind.Mono)]
    [UseCulture("de-DE", "de-DE")]
    internal void ProcessStartInfo_PassesLocale(BuildHostProcessKind buildHostKind)
    {
        const string PipeName = "TestPipe";

        var processStartInfo = BuildHostProcessManager.CreateBuildHostStartInfo(buildHostKind, PipeName, dotnetPath: null);
#if NET
        var args = processStartInfo.ArgumentList;
#else
        var args = processStartInfo.Arguments.Split(' ');
#endif
        Assert.True(args.Count() >= 2, $"Expected at least 2 args: '{string.Join(",", args)}'");

        Assert.Equal(PipeName, args[^2]);
        Assert.Equal("de-DE", args[^1]);
    }
}
