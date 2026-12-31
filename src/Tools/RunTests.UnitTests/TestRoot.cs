// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;

namespace TestRunner.RunTests.UnitTests;

/// <summary>
/// Tests in this collection redirect Console.Out to inspect runner diagnostics, so they must not run in parallel.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCollection
{
    public const string Name = nameof(ConsoleCollection);
}

/// <summary>
/// A temporary directory containing an empty artifacts directory and a placeholder dotnet
/// executable, so runner options can be parsed without depending on the machine layout.
/// </summary>
internal sealed class TestRoot : IDisposable
{
    public string Root { get; }
    public string ArtifactsDirectory { get; }
    public string DotnetFilePath { get; }

    public TestRoot()
    {
        Root = Path.Combine(Path.GetTempPath(), "RunTests.UnitTests", Guid.NewGuid().ToString("N"));
        ArtifactsDirectory = Path.Combine(Root, "artifacts");
        Directory.CreateDirectory(ArtifactsDirectory);
        DotnetFilePath = Path.Combine(Root, "dotnet");
        File.WriteAllText(DotnetFilePath, "");
    }

    public string[] Arguments(params string[] extra)
        => [$"--artifactspath={ArtifactsDirectory}", $"--dotnet={DotnetFilePath}", "--testPlatform=x64", .. extra];

    /// <summary>
    /// Creates a test assembly under artifacts/bin/{project}/Debug/{tfm}. The file is a copy of this
    /// test assembly so it is a valid managed assembly.
    /// </summary>
    public string AddTestAssembly(string project, string tfm, string? fileName = null)
    {
        var directory = Path.Combine(ArtifactsDirectory, "bin", project, "Debug", tfm);
        Directory.CreateDirectory(directory);
        var filePath = Path.Combine(directory, fileName ?? project + ".dll");
        File.Copy(typeof(TestRoot).Assembly.Location, filePath);
        return filePath;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Captures Console.Out for the lifetime of the instance.
/// </summary>
internal sealed class ConsoleCapture : IDisposable
{
    private readonly TextWriter _saved = Console.Out;
    private readonly StringWriter _writer = new();

    public ConsoleCapture()
    {
        Console.SetOut(_writer);
    }

    public string Output => _writer.ToString();

    public void Dispose()
    {
        Console.SetOut(_saved);
        _writer.Dispose();
    }
}
