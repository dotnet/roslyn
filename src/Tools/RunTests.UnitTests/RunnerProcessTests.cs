// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace TestRunner.RunTests.UnitTests;

/// <summary>
/// Launches the built runners as separate processes, including from a payload produced by
/// PrepareTests' <see cref="MinimizeUtil"/> and then rehydrated, the way CI consumes them.
/// </summary>
public sealed class RunnerProcessTests : IDisposable
{
    private static readonly string s_binDirectory = AppContext.BaseDirectory;
    private static readonly string s_dotnet = GetDotNetPath();

    private readonly TestRoot _root = new();

    public void Dispose() => _root.Dispose();

    private static string GetDotNetPath()
    {
        var programName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var directory = RuntimeEnvironment.GetRuntimeDirectory();
        while (directory is not null && !File.Exists(Path.Combine(directory, programName)))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return directory is null ? throw new InvalidOperationException("Could not locate dotnet") : Path.Combine(directory, programName);
    }

    private static (int ExitCode, string Output) Run(string fileName, string workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(" ", arguments)}");
        }

        return (process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }

    private static (int ExitCode, string Output) RunRunner(string runnerPath, string workingDirectory, params string[] arguments)
        => Run(s_dotnet, workingDirectory, ["exec", runnerPath, .. arguments]);

    [Theory]
    [InlineData("RunTests", "--unknown-option")]
    [InlineData("RunTests", "--helix")]
    [InlineData("RunHelix", "--unknown-option")]
    [InlineData("RunHelix", "--helix")]
    public void UnrecognizedArgumentsExitUnsuccessfully(string runner, string argument)
    {
        var (exitCode, output) = RunRunner(Path.Combine(s_binDirectory, runner + ".dll"), _root.Root, argument);
        Assert.True(exitCode != 0, output);
        Assert.Contains("Unrecognized arguments", output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreparedPayloadRehydratesAndLaunchesRunners(bool includeHelix)
    {
        var source = Path.Combine(_root.Root, "source");
        var destination = Path.Combine(_root.Root, "destination");
        Directory.CreateDirectory(Path.Combine(source, "eng"));
        File.WriteAllText(Path.Combine(source, "global.json"), "{}");
        File.WriteAllText(Path.Combine(source, "NuGet.config"), "<configuration />");

        string[] runners = includeHelix ? ["RunTests", "RunHelix"] : ["RunTests"];
        foreach (var runner in runners)
        {
            // The test output contains each runner along with its runtimeconfig, deps file and dependencies.
            CopyRunnerOutput(Path.Combine(source, "artifacts", "bin", runner, "Debug", "net10.0"));
        }

        MinimizeUtil.Run(source, destination, isUnix: !OperatingSystem.IsWindows());

        var rehydrate = Path.Combine(destination, OperatingSystem.IsWindows() ? "rehydrate-all.cmd" : "rehydrate-all.sh");
        var (rehydrateExitCode, rehydrateOutput) = OperatingSystem.IsWindows()
            ? Run(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", destination, "/d", "/c", rehydrate)
            : Run("bash", destination, rehydrate);
        Assert.True(rehydrateExitCode == 0, rehydrateOutput);

        foreach (var runner in runners)
        {
            var binary = Directory.GetFiles(Path.Combine(destination, "artifacts", "bin", runner), runner + ".dll", SearchOption.AllDirectories).Single();
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(binary)!, OperatingSystem.IsWindows() ? "rehydrate.cmd" : "rehydrate.sh")));

            var (helpExitCode, helpOutput) = RunRunner(binary, destination, "--help");
            Assert.True(helpExitCode == 0, helpOutput);
            Assert.Contains("Usage: " + runner, helpOutput);

            // With no arguments the runners locate dotnet and the artifacts directory from their own location,
            // then fail with a runner-specific diagnostic because the payload contains no tests or queue.
            var (exitCode, output) = RunRunner(binary, destination);
            Assert.True(exitCode != 0, output);
            Assert.Contains(runner == "RunTests" ? "Did not find any test assemblies" : "--helixQueueName is required", output);
        }

        Assert.Equal(includeHelix, Directory.Exists(Path.Combine(destination, "artifacts", "bin", "RunHelix")));
    }

    private static void CopyRunnerOutput(string destinationDirectory)
    {
        foreach (var file in Directory.EnumerateFiles(s_binDirectory, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            // On Helix this directory is itself a rehydrated payload, so skip the generated rehydrate scripts that
            // MinimizeUtil expects to create.
            if (name.StartsWith("RunTests.UnitTests.", StringComparison.Ordinal) ||
                name.StartsWith("rehydrate", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var output = Path.Combine(destinationDirectory, Path.GetRelativePath(s_binDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.Copy(file, output);
        }
    }
}
