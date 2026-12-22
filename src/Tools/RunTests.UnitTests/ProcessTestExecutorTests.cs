// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;

namespace TestRunner.RunTests.UnitTests;

public sealed class ProcessTestExecutorTests
{
    [Fact]
    public void AddDotNetRootEnvironmentVariablesPreservesInheritedX86Root()
    {
        var dotnetPath = Path.Combine("dotnet", "dotnet.exe");
        var inheritedX86Root = Path.Combine("dotnet", "x86");
        var environmentVariables = new Dictionary<string, string>();

        ProcessTestExecutor.AddDotNetRootEnvironmentVariables(
            environmentVariables,
            dotnetPath,
            "x86",
            name => name == "DOTNET_ROOT_X86" ? inheritedX86Root : null);

        Assert.Equal(Path.GetDirectoryName(dotnetPath), environmentVariables["DOTNET_ROOT"]);
        Assert.DoesNotContain("DOTNET_ROOT_X86", environmentVariables);
    }

    [Fact]
    public void AddDotNetRootEnvironmentVariablesPreservesConfiguredX86Root()
    {
        var configuredX86Root = Path.Combine("custom", "x86");
        var environmentVariables = new Dictionary<string, string>
        {
            ["DOTNET_ROOT_X86"] = configuredX86Root,
        };

        ProcessTestExecutor.AddDotNetRootEnvironmentVariables(
            environmentVariables,
            Path.Combine("dotnet", "dotnet.exe"),
            "x86",
            _ => null);

        Assert.Equal(configuredX86Root, environmentVariables["DOTNET_ROOT_X86"]);
    }

    [Fact]
    public void AddDotNetRootEnvironmentVariablesUsesDotNetDirectoryWhenX86RootIsNotSet()
    {
        var dotnetPath = Path.Combine("dotnet", "dotnet.exe");
        var environmentVariables = new Dictionary<string, string>();

        ProcessTestExecutor.AddDotNetRootEnvironmentVariables(
            environmentVariables,
            dotnetPath,
            "x86",
            _ => null);

        Assert.Equal(Path.GetDirectoryName(dotnetPath), environmentVariables["DOTNET_ROOT_X86"]);
    }

    [Fact]
    public void GetRunningTestsFromSequenceLogReturnsTestsWithoutEndEvent()
    {
        string[] lines =
        [
            "# MTP CrashDump test sequence v1 (format: <event>\\t<isoTimestamp>\\t<uid>\\t<displayName-or-state>)",
            "STARTED\t2026-12-19T00:00:00Z\tuid1\tPasses",
            "STARTED\t2026-12-19T00:00:01Z\tuid2\tCrashes(value: \"a\tb\")",
            "ENDED\t2026-12-19T00:00:02Z\tuid1\tPassed",
            "STARTED\t2026-12-19T00:00:03Z\tuid3\tAlsoRunning",
        ];

        Assert.Equal("Crashes(value: \"a\tb\"), AlsoRunning", ProcessTestExecutor.GetRunningTestsFromSequenceLog(lines));
        Assert.Null(ProcessTestExecutor.GetRunningTestsFromSequenceLog(lines[..2].Append("ENDED\tt\tuid1\tPassed")));
    }

    [Fact]
    public void CreateX86ExecutableRequires32BitOnlyInTheCopy()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var executablePath = Path.Combine(directory.FullName, "Sample.exe");
            File.Copy(typeof(ProcessTestExecutorTests).Assembly.Location, executablePath);
            File.WriteAllText(executablePath + ".config", "<configuration />");
            File.WriteAllText(Path.Combine(directory.FullName, "Dependency.dll"), "dependency");
            Directory.CreateDirectory(Path.Combine(directory.FullName, "de"));
            File.WriteAllText(Path.Combine(directory.FullName, "de", "Sample.resources.dll"), "resources");

            var x86Path = ProcessTestExecutor.CreateX86Executable(executablePath);

            // xUnit query filters use the executable's file name, so the copy keeps it.
            Assert.Equal(Path.Combine(directory.FullName, "x86", "Sample.exe"), x86Path);
            Assert.True(File.Exists(x86Path + ".config"));
            Assert.Equal("dependency", File.ReadAllText(Path.Combine(directory.FullName, "x86", "Dependency.dll")));
            Assert.Equal("resources", File.ReadAllText(Path.Combine(directory.FullName, "x86", "de", "Sample.resources.dll")));
            Assert.False(Directory.Exists(Path.Combine(directory.FullName, "x86", "x86")));
            Assert.False(getCorFlags(executablePath).HasFlag(CorFlags.Requires32Bit));
            Assert.True(getCorFlags(x86Path).HasFlag(CorFlags.Requires32Bit));
            Assert.True(getCorFlags(x86Path).HasFlag(CorFlags.ILOnly));

            // A later run reuses the patched copy rather than overwriting it, but still refreshes a changed config.
            var patchedTime = File.GetLastWriteTimeUtc(x86Path);
            File.WriteAllText(executablePath + ".config", "<configuration><runtime /></configuration>");
            File.SetLastWriteTimeUtc(executablePath + ".config", patchedTime.AddMinutes(1));
            Assert.Equal(x86Path, ProcessTestExecutor.CreateX86Executable(executablePath));
            Assert.Equal(patchedTime, File.GetLastWriteTimeUtc(x86Path));
            Assert.Equal("<configuration><runtime /></configuration>", File.ReadAllText(x86Path + ".config"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static CorFlags getCorFlags(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            return reader.PEHeaders.CorHeader!.Flags;
        }
    }
}
