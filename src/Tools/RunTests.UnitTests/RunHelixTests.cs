// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

extern alias RunHelix;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RunHelix::TestRunner.Helix;
using HelixAssemblyDiscovery = RunHelix::TestRunner.AssemblyDiscovery;

namespace TestRunner.RunTests.UnitTests;

/// <summary>
/// Tests for RunHelix. RunHelix is referenced through an extern alias because it compiles its own
/// copy of the internal types in TestRunnerCommon.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class RunHelixTests : IDisposable
{
    private readonly TestRoot _root = new();

    public void Dispose() => _root.Dispose();

    private static (RunHelixOptions? Options, bool HelpShown, string Output) ParseRaw(params string[] args)
    {
        using var capture = new ConsoleCapture();
        var options = RunHelixOptions.Parse(args, out var helpShown);
        return (options, helpShown, capture.Output);
    }

    private RunHelixOptions Parse(params string[] args)
    {
        var (options, helpShown, output) = ParseRaw(_root.Arguments(["--helixQueueName=offline", .. args]));
        Assert.False(helpShown);
        Assert.True(options is not null, output);
        return options;
    }

    [Fact]
    public void HelpListsOnlyHelixOptions()
    {
        var (options, helpShown, output) = ParseRaw("--help");
        Assert.Null(options);
        Assert.True(helpShown);
        Assert.Contains("Usage: RunHelix", output);
        foreach (var option in new[] { "--helixQueueName", "--helixApiAccessToken", "--accessToken", "--projectUri", "--pipelineDefinitionId", "--targetBranchName" })
        {
            Assert.Contains(option, output);
        }

        foreach (var option in new[] { "--out", "--logs", "--timeout", "--testfilter", "--testResultsFormat", "--html", "--sequential", "--collectdumps" })
        {
            Assert.DoesNotContain(option, output);
        }
    }

    [Theory]
    [InlineData("--out=results")]
    [InlineData("--logs=logs")]
    [InlineData("--timeout=2")]
    [InlineData("--testfilter=Example")]
    [InlineData("--testResultsFormat=trx")]
    [InlineData("--html")]
    [InlineData("--sequential")]
    [InlineData("--collectdumps")]
    [InlineData("--helix")]
    public void RejectsLocalOptions(string argument)
    {
        var (options, helpShown, output) = ParseRaw(_root.Arguments("--helixQueueName=offline", argument));
        Assert.Null(options);
        Assert.False(helpShown);
        Assert.Contains("Unrecognized arguments", output);
    }

    [Fact]
    public void QueueNameIsRequired()
    {
        var (options, helpShown, output) = ParseRaw(_root.Arguments());
        Assert.Null(options);
        Assert.False(helpShown);
        Assert.Contains("--helixQueueName is required", output);
    }

    [Fact]
    public void HelixOptions()
    {
        var options = Parse("--helixApiAccessToken=helix", "--accessToken=azdo", "--projectUri=uri", "--pipelineDefinitionId=15", "--targetBranchName=main", "--ci");
        Assert.Equal("offline", options.HelixQueueName);
        Assert.Equal("helix", options.HelixApiAccessToken);
        Assert.Equal("azdo", options.AccessToken);
        Assert.Equal("uri", options.ProjectUri);
        Assert.Equal("15", options.PipelineDefinitionId);
        Assert.Equal("main", options.TargetBranchName);
        Assert.True(options.IsCI);
        Assert.Equal("true", options.EnvironmentVariables["ROSLYN_TEST_CI"]);
    }

    private string[] AddScheduledAssemblies()
    {
        return Enumerable.Range(0, 3).Select(i =>
        {
            var file = _root.AddTestAssembly($"Schedule{i}.UnitTests", "net10.0");
            File.WriteAllText(
                Path.Combine(Path.GetDirectoryName(file)!, "testlist.json"),
                JsonSerializer.Serialize(new[] { $"Tests.Type{i}.First", $"Tests.Type{i}.Second" }));
            return file;
        }).ToArray();
    }

    private static HelixWorkItem[] Schedule(string[] files, string platform, Dictionary<string, TimeSpan>? history)
    {
        using var capture = new ConsoleCapture();
        return AssemblyScheduler.Schedule(files, platform, history).ToArray();
    }

    [Fact]
    public void ScheduleWithoutHistoryPartitionsByTestCount()
    {
        var workItems = Schedule(AddScheduledAssemblies(), "x64", history: null);
        Assert.Equal(6, workItems.Length);
        Assert.All(workItems, workItem => Assert.Single(workItem.TestMethodNames));
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"workitem_{i}"), workItems.Select(x => x.DisplayName));
    }

    [Fact]
    public void ScheduleWithHistoryCombinesSmallAssemblies()
    {
        var history = new Dictionary<string, TimeSpan> { ["Tests.Type0.First"] = TimeSpan.FromSeconds(1) };
        var workItem = Assert.Single(Schedule(AddScheduledAssemblies(), "x64", history));
        Assert.Equal(3, workItem.AssemblyFilePaths.Length);

        // Tests without history use the average duration of the tests with history.
        Assert.Equal(TimeSpan.FromSeconds(6), workItem.EstimatedExecutionTime);
    }

    [Fact]
    public void ScheduleX86LimitsAssembliesPerWorkItem()
    {
        var history = new Dictionary<string, TimeSpan> { ["Tests.Type0.First"] = TimeSpan.FromSeconds(1) };
        var workItems = Schedule(AddScheduledAssemblies(), "X86", history);
        Assert.Equal(2, workItems.Length);
        Assert.All(workItems, workItem => Assert.True(workItem.AssemblyFilePaths.Length <= 2));
    }

    [Fact]
    public void ResponseFileContents()
    {
        var rsp = HelixTestRunner.GetRspFileContent(["relative.dll"], ["Tests.Type0.First"], "x86");
        Assert.Contains("\"relative.dll\"", rsp);
        Assert.Contains("/Platform:x86", rsp);
        Assert.Contains("TestTimeout=15minutes", rsp);
        Assert.Contains("/ResultsDirectory:.", rsp);
        Assert.Contains("/Logger:xunit;LogFilePath=test-results.xml", rsp);
        Assert.Contains("FullyQualifiedName=Tests.Type0.First", rsp);
    }

    [Fact]
    public async Task CreateHelixArtifacts()
    {
        if (!CanCreateSymbolicLinks())
        {
            Assert.Skip("Creating Helix artifacts requires permission to create symbolic links.");
        }

        AddScheduledAssemblies();
        Directory.CreateDirectory(Path.Combine(_root.Root, "eng"));
        File.WriteAllText(Path.Combine(_root.Root, "global.json"), """{ "sdk": { "version": "11.0.100" } }""");
        File.WriteAllText(Path.Combine(_root.Root, "NuGet.config"), "<configuration />");

        // Explicitly empty the access token so ambient CI credentials never enable test history requests.
        var options = Parse("--testFramework=core", "--accessToken=", "--env=OFFLINE_FLAG=enabled");
        string project;
        using (new ConsoleCapture())
        {
            project = await HelixTestRunner.CreateHelixArtifactsAsync(options, HelixAssemblyDiscovery.GetAssemblyFilePaths(options), CancellationToken.None);
        }

        var xml = File.ReadAllText(project);
        Assert.Contains("<EnableHelixJobMonitor>true</EnableHelixJobMonitor>", xml);
        Assert.Contains("<HelixTargetQueues>offline</HelixTargetQueues>", xml);

        // Without test history the work item timeout is doubled.
        Assert.Contains("<Timeout>01:00:00</Timeout>", xml);

        var payloads = Directory.GetDirectories(Path.Combine(_root.ArtifactsDirectory, "payloads"));
        Assert.Equal(6, payloads.Length);
        foreach (var payload in payloads)
        {
            Assert.Contains("TestTimeout=15minutes", File.ReadAllText(Path.Combine(payload, "vstest.rsp")));
            var commands = Directory.GetFiles(payload, OperatingSystem.IsWindows() ? "*.cmd" : "*.sh");
            Assert.Contains(commands, path => File.ReadAllText(path).Contains("OFFLINE_FLAG"));
        }

        Assert.True(File.Exists(Path.Combine(_root.ArtifactsDirectory, "log", "Debug", "helix.proj")));
    }

    private bool CanCreateSymbolicLinks()
    {
        var probe = Path.Combine(_root.Root, "link-probe");
        try
        {
            Directory.CreateSymbolicLink(probe, _root.ArtifactsDirectory);
            Directory.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException e) when ((e.HResult & 0xffff) == 1314)
        {
            // ERROR_PRIVILEGE_NOT_HELD
            return false;
        }
    }
}
