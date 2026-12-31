// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Linq;
using TestRunner.RunTests;

namespace TestRunner.RunTests.UnitTests;

/// <summary>
/// Tests for the <see cref="AssemblyDiscovery"/> logic shared by RunTests and RunHelix.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class AssemblyDiscoveryTests : IDisposable
{
    private readonly TestRoot _root = new();

    public void Dispose() => _root.Dispose();

    private string[] Discover(params string[] args)
    {
        using var capture = new ConsoleCapture();
        var options = RunTestOptions.Parse(_root.Arguments(args), out _);
        Assert.True(options is not null, capture.Output);
        return AssemblyDiscovery.GetAssemblyFilePaths(options).Select(x => x.AssemblyPath).ToArray();
    }

    [Fact]
    public void FiltersAndPlatforms()
    {
        var core = _root.AddTestAssembly("Extra.UnitTests", "net10.0");
        var desktop = _root.AddTestAssembly("Extra.UnitTests", "net472");
        var windows = _root.AddTestAssembly("Extra.UnitTests", "net10.0-windows");
        var mac = _root.AddTestAssembly("Extra.UnitTests", "net10.0-macos");
        _root.AddTestAssembly("Extra.UnitTests", "netstandard2.0");
        var alternate = _root.AddTestAssembly("AlternateProject", "net10.0", "Alternate.UnitTests.dll");
        var compiler = _root.AddTestAssembly("Microsoft.CodeAnalysis.CSharp.Syntax.UnitTests", "net10.0");
        _root.AddTestAssembly("Microsoft.CodeAnalysis.VisualBasic.Syntax.UnitTests", "net10.0");

        // --testSet:compiler unions with --include; quotes are trimmed from patterns; --exclude still applies.
        var actual = Discover("--testSet=COMPILER", "--include='^Extra'", "--include=^AlternateProject$", "--exclude=VisualBasic");
        string[] expected =
        [
            core,
            desktop,
            alternate,
            compiler,
            .. OperatingSystem.IsWindows() ? [windows] : OperatingSystem.IsMacOS() ? new[] { mac } : [],
        ];
        Assert.Equal(expected.Order(), actual.Order());
    }

    [Fact]
    public void TestFrameworkSelectsTargetFrameworks()
    {
        var core = _root.AddTestAssembly("Extra.UnitTests", "net10.0");
        var desktop = _root.AddTestAssembly("Extra.UnitTests", "net472");

        Assert.Equal([desktop], Discover("--testFramework=desktop"));
        Assert.Equal([core], Discover("--testFramework=core"));
    }

    [Fact]
    public void DesktopPrefersExecutable()
    {
        var exe = _root.AddTestAssembly("Extra.UnitTests", "net472", "Extra.UnitTests.exe");
        _root.AddTestAssembly("Extra.UnitTests", "net472");
        var alternate = _root.AddTestAssembly("AlternateProject", "net472", "Alternate.UnitTests.exe");

        Assert.Equal(new[] { alternate, exe }.Order(), Discover("--testFramework=desktop", "--include=^Extra", "--include=^AlternateProject$").Order());
    }

    [Fact]
    public void NoAssembliesThrows()
    {
        _root.AddTestAssembly("Extra.UnitTests", "net10.0");
        var ex = Assert.Throws<InvalidOperationException>(() => Discover("--include=^Missing$"));
        Assert.Contains("Did not find any test assemblies", ex.Message);
    }

    [Fact]
    public void AmbiguousAlternateNamesThrow()
    {
        _root.AddTestAssembly("AmbiguousProject", "net10.0", "First.UnitTests.dll");
        _root.AddTestAssembly("AmbiguousProject", "net10.0", "Second.UnitTests.dll");
        var ex = Assert.Throws<Exception>(() => Discover("--include=^AmbiguousProject$"));
        Assert.Contains("Multiple unit test assemblies", ex.Message);
    }
}
