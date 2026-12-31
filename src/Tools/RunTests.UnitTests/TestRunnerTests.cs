// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using TestRunner.RunTests;

namespace TestRunner.RunTests.UnitTests;

[Collection(ConsoleCollection.Name)]
public sealed class TestRunnerTests : IDisposable
{
    private readonly TestRoot _root = new();

    public void Dispose() => _root.Dispose();

    private (RunTestOptions Options, ImmutableArray<WorkItemInfo> WorkItems) Setup(params string[] args)
    {
        using var capture = new ConsoleCapture();
        var options = RunTestOptions.Parse(_root.Arguments(["--testFramework=core", .. args]), out _);
        Assert.True(options is not null, capture.Output);
        var workItems = TestRunner.CreateWorkItemsForFullAssemblies(AssemblyDiscovery.GetAssemblyFilePaths(options));
        return (options, workItems);
    }

    [Fact]
    public void WorkItemPerAssemblyWithoutTestList()
    {
        var first = _root.AddTestAssembly("First.UnitTests", "net10.0");
        _root.AddTestAssembly("Second.UnitTests", "net10.0");

        var (_, workItems) = Setup();

        Assert.Equal(2, workItems.Length);
        Assert.All(workItems, workItem => Assert.All(workItem.Filters.Values, filter => Assert.Empty(filter)));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(first)!, "testlist.json")));
    }

    [Theory]
    [InlineData("xunit", "/Logger:xunit;LogFilePath=results.xml")]
    [InlineData("trx", "/Logger:trx;LogFileName=")]
    public void ResponseFileContents(string format, string logger)
    {
        var file = _root.AddTestAssembly("Local.UnitTests", "net10.0");
        var (options, workItems) = Setup("--testfilter=FullyQualifiedName~Example", "--testResultsFormat=" + format);
        var diagnosticsDirectory = Path.Combine(_root.Root, "diagnostics");

        var rsp = ProcessTestExecutor.BuildRspFileContents(workItems.Single(), options, "results.xml", "results.html", diagnosticsDirectory);

        Assert.Contains($"\"{file}\"", rsp);
        Assert.Contains("/Platform:x64", rsp);
        Assert.Contains(logger, rsp);
        Assert.Contains("/Logger:html;LogFileName=results.html", rsp);
        Assert.Contains("/Blame:CollectDump;CollectHangDump;TestTimeout=25minutes;DumpType=full", rsp);
        Assert.Contains($"/ResultsDirectory:\"{diagnosticsDirectory}\"", rsp);
        Assert.Contains("/TestCaseFilter:\"FullyQualifiedName~Example\"", rsp);
    }

    [Fact]
    public void FailureLogCreatesLogDirectory()
    {
        _root.AddTestAssembly("Failure.UnitTests", "net10.0");
        var logs = Path.Combine(_root.Root, "missing", "logs");
        var (options, workItems) = Setup("--logs=" + logs, "--html-");
        var resultInfo = new TestResultInfo(exitCode: 1, resultsFilePath: null, htmlResultsFilePath: null, TimeSpan.Zero, "failure output", "failure error");
        var result = new TestResult(workItems.Single(), resultInfo, "test command");
        var runner = new TestRunner(options, new ProcessTestExecutor(CancellationToken.None));

        using (new ConsoleCapture())
        {
            runner.PrintFailedTestResult(result);
        }

        Assert.Equal("failure output", File.ReadAllText(Path.Combine(logs, $"xUnitFailure-{result.DisplayName}.log")));
    }
}
