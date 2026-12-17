// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Runtime.InteropServices;
using TestRunner.RunTests;

namespace TestRunner.RunTests.UnitTests;

/// <summary>
/// Tests for <see cref="RunTestOptions"/>, including the option parsing shared with RunHelix through
/// the <see cref="Options"/> base class.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class RunTestOptionsTests : IDisposable
{
    private static readonly string[] s_localOptions = ["--out", "--logs", "--timeout", "--testfilter", "--testResultsFormat", "--html", "--sequential", "--collectdumps"];
    private static readonly string[] s_helixOptions = ["--helixQueueName", "--helixApiAccessToken", "--accessToken", "--projectUri", "--pipelineDefinitionId", "--targetBranchName"];

    private readonly TestRoot _root = new();

    public void Dispose() => _root.Dispose();

    private static (RunTestOptions? Options, bool HelpShown, string Output) ParseRaw(params string[] args)
    {
        using var capture = new ConsoleCapture();
        var options = RunTestOptions.Parse(args, out var helpShown);
        return (options, helpShown, capture.Output);
    }

    private RunTestOptions Parse(params string[] args)
    {
        var (options, helpShown, output) = ParseRaw(_root.Arguments(args));
        Assert.False(helpShown);
        Assert.True(options is not null, output);
        return options;
    }

    [Fact]
    public void HelpListsOnlyLocalOptions()
    {
        var (options, helpShown, output) = ParseRaw("--help");
        Assert.Null(options);
        Assert.True(helpShown);
        Assert.Contains("Usage: RunTests", output);
        foreach (var option in s_localOptions)
        {
            Assert.Contains(option, output);
        }

        foreach (var option in s_helixOptions)
        {
            Assert.DoesNotContain(option, output);
        }
    }

    [Fact]
    public void HelpWithInvalidArgumentsFails()
    {
        var (options, helpShown, _) = ParseRaw("--help", "--unknown-option");
        Assert.Null(options);
        Assert.False(helpShown);
    }

    [Theory]
    [InlineData("--helixQueueName=queue")]
    [InlineData("--helixApiAccessToken=token")]
    [InlineData("--accessToken=token")]
    [InlineData("--projectUri=uri")]
    [InlineData("--pipelineDefinitionId=1")]
    [InlineData("--targetBranchName=main")]
    [InlineData("--helix")]
    [InlineData("--unknown-option")]
    [InlineData("unexpected.dll")]
    public void RejectsUnrecognizedArguments(string argument)
    {
        var (options, helpShown, output) = ParseRaw(_root.Arguments(argument));
        Assert.Null(options);
        Assert.False(helpShown);
        Assert.Contains("Unrecognized arguments", output);
    }

    [Theory]
    [InlineData("--testSet=wrong")]
    [InlineData("--testKind=wrong")]
    [InlineData("--testFramework=wrong")]
    [InlineData("--testKind=runtimeasync")]
    [InlineData("--env=DOTNET_RuntimeAsync=1")]
    [InlineData("--timeout=0")]
    [InlineData("--testResultsFormat=html")]
    public void RejectsInvalidValues(string argument)
    {
        Assert.Null(ParseRaw(_root.Arguments(argument)).Options);
    }

    [Fact]
    public void Defaults()
    {
        var options = Parse();
        Assert.Equal(TestRuntime.Core | TestRuntime.Framework, options.TestRuntime);
        Assert.Equal([".*UnitTests.*"], options.IncludeFilter);
        Assert.Contains(@"\.InteractiveHost", options.ExcludeFilter);
        Assert.Equal(TimeSpan.FromMinutes(90), options.Timeout);
        Assert.Equal("xunit", options.TestResultsFormat);
        Assert.Equal(Path.Combine(_root.ArtifactsDirectory, "TestResults", "Debug"), options.TestResultsDirectory);
        Assert.Equal(options.TestResultsDirectory, options.LogFilesDirectory);
        Assert.False(options.Sequential);
        Assert.False(options.CollectDumps);
    }

    [Fact]
    public void DefaultArchitectureIsProcessArchitecture()
    {
        var (options, _, output) = ParseRaw($"--artifactspath={_root.ArtifactsDirectory}", $"--dotnet={_root.DotnetFilePath}");
        Assert.True(options is not null, output);
        Assert.Equal(RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), options.Architecture);
    }

    [Fact]
    public void DesktopX86KeepsInteractiveHost()
    {
        Assert.DoesNotContain(@"\.InteractiveHost", Parse("--testPlatform=x86").ExcludeFilter);
    }

    [Fact]
    public void RepeatedTestFrameworksUnion()
    {
        Assert.Equal(TestRuntime.Core | TestRuntime.Framework, Parse("--testFramework=desktop", "--testFramework=core").TestRuntime);
    }

    [Theory]
    [InlineData("IOperation", "ROSLYN_TEST_IOPERATION", "true")]
    [InlineData("runtimeasync", "DOTNET_RuntimeAsync", "1")]
    [InlineData("usedassemblies", "ROSLYN_TEST_USEDASSEMBLIES", "true")]
    public void TestKindSetsEnvironment(string kind, string key, string value)
    {
        var options = Parse("--testFramework=CORE", "--testKind=" + kind);
        Assert.Equal(value, options.EnvironmentVariables[key]);
        Assert.DoesNotContain(@"\.InteractiveHost", options.ExcludeFilter);
    }

    [Fact]
    public void EnvironmentSyntax()
    {
        var options = Parse("--env=FLAG", "--env=VALUE=a=b", "--env=EMPTY=", "--env=FLAG=override");
        Assert.Equal("override", options.EnvironmentVariables["FLAG"]);
        Assert.Equal("a=b", options.EnvironmentVariables["VALUE"]);
        Assert.Equal("", options.EnvironmentVariables["EMPTY"]);
    }

    [Fact]
    public void EnvironmentKeysUsePlatformComparer()
    {
        var options = Parse("--env=CASE_KEY=first", "--env=case_key=second");
        Assert.Equal(OperatingSystem.IsWindows() ? "second" : "first", options.EnvironmentVariables["CASE_KEY"]);
    }

    [Fact]
    public void LocalExecutionOptions()
    {
        var resultsDirectory = Path.Combine(_root.Root, "results");
        var logsDirectory = Path.Combine(_root.Root, "logs");
        var options = Parse("--sequential", "--collectdumps", "--timeout=2", "--testfilter=FullyQualifiedName~Example", "--testResultsFormat=TRX", "--out=" + resultsDirectory, "--logs=" + logsDirectory);
        Assert.True(options.Sequential);
        Assert.True(options.CollectDumps);
        Assert.Equal(TimeSpan.FromMinutes(2), options.Timeout);
        Assert.Equal("FullyQualifiedName~Example", options.TestFilter);
        Assert.Equal("trx", options.TestResultsFormat);
        Assert.Equal(resultsDirectory, options.TestResultsDirectory);
        Assert.Equal(logsDirectory, options.LogFilesDirectory);
    }

    [Theory]
    [InlineData(new string[] { }, false, true)]
    [InlineData(new[] { "--ci" }, true, false)]
    [InlineData(new[] { "--env:ROSLYN_TEST_CI=false" }, false, true)]
    [InlineData(new[] { "--env:ROSLYN_TEST_CI" }, false, true)]
    [InlineData(new[] { "--ci", "--html" }, true, true)]
    [InlineData(new[] { "--html-" }, false, false)]
    public void HtmlDefaultsFromCIOptionOnly(string[] args, bool expectedIsCI, bool expectedIncludeHtml)
    {
        var options = Parse(args);
        Assert.Equal(expectedIsCI, options.IsCI);
        Assert.Equal(expectedIncludeHtml, options.IncludeHtml);
    }

    [Fact]
    public void CIOptionSetsTestEnvironmentVariable()
    {
        Assert.Equal("true", Parse("--ci").EnvironmentVariables["ROSLYN_TEST_CI"]);
    }
}
