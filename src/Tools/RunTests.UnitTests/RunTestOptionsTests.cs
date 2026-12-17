// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using TestRunner.RunTests;

namespace TestRunner.RunTests.UnitTests;

public sealed class RunTestOptionsTests : IDisposable
{
    private readonly string _root;
    private readonly string[] _requiredArgs;

    public RunTestOptionsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "RunTestOptionsTests", Guid.NewGuid().ToString("N"));
        var artifacts = Path.Combine(_root, "artifacts");
        Directory.CreateDirectory(artifacts);
        var dotnet = Path.Combine(_root, "dotnet");
        File.WriteAllText(dotnet, "");
        _requiredArgs = [$"--artifactspath={artifacts}", $"--dotnet={dotnet}"];
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private RunTestOptions Parse(params string[] args)
    {
        var options = RunTestOptions.Parse([.. _requiredArgs, .. args], out var helpShown);
        Assert.False(helpShown);
        Assert.NotNull(options);
        return options;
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
