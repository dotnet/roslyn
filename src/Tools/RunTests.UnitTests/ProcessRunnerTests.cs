// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Roslyn.Test.Utilities;

namespace RunTests.UnitTests;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task CapturesAllOutputWhenProcessExits()
    {
        var (executable, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", "/c for /l %i in (1,1,200) do @echo line%i")
            : ("/bin/sh", "-c \"for i in $(seq 1 200); do echo line$i; done\"");

        var result = await ProcessRunner.CreateProcess(executable, arguments, captureOutput: true, displayWindow: false).Result;

        Assert.False(result.OutputDrainTimedOut);
        Assert.Equal(200, result.OutputLines.Count);
        Assert.Equal("line200", result.OutputLines[^1]);
    }

    [ConditionalFact(typeof(WindowsOnly))]
    [SupportedOSPlatform("windows")]
    public async Task OrphanedDescendantHoldingOutputDoesNotBlockCompletion()
    {
        ProcessJob? job = null;
        try
        {
            // The first ping delays starting the orphan until after the job is assigned. The
            // second inherits cmd's output pipe and outlives cmd.
            var info = ProcessRunner.CreateProcess(
                ProcessRunner.CreateProcessStartInfo(
                    "cmd.exe",
                    "/c ping -n 2 127.0.0.1 >nul & start \"\" /b ping -n 120 127.0.0.1",
                    captureOutput: true,
                    displayWindow: false),
                onProcessStartHandler: process => job = ProcessJob.TryCreate(process),
                outputDrainTimeout: TimeSpan.FromSeconds(2));

            var result = await info.Result.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.True(result.OutputDrainTimedOut);
            Assert.NotNull(job);
            var processes = job.GetProcesses();
            try
            {
                var orphan = Assert.Single(processes);
                Assert.Equal("PING", orphan.ProcessName, ignoreCase: true);
                Assert.Contains("-n 120", ProcessJob.TryGetCommandLine(orphan));

                job.Terminate();
                Assert.True(orphan.WaitForExit(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }
        finally
        {
            job?.Terminate();
            job?.Dispose();
        }
    }
}
