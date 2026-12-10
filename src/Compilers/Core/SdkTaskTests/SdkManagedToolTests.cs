// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IO;
using Microsoft.CodeAnalysis.CommandLine;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.BuildTasks.Sdk.UnitTests;

public sealed class SdkManagedToolTests
{
    public ITestOutputHelper TestOutputHelper { get; }

    public SdkManagedToolTests(ITestOutputHelper testOutputHelper)
    {
        TestOutputHelper = testOutputHelper;
    }

    [Fact]
    public void PathToBuiltinTool()
    {
        var taskPath = Path.GetDirectoryName(typeof(ManagedCompiler).Assembly.Location)!;
        var task = new Csc();
        Assert.Contains(task.PathToBuiltInTool,
        new[]
        {
            Path.Combine(Path.GetDirectoryName(taskPath)!, "bincore", "csc.dll"),
            Path.Combine(Path.GetDirectoryName(taskPath)!, "bincore", "csc.exe"),
        });
    }

    [Fact]
    public void ToolDirectorySharesCompilerServerWithCoreTask()
    {
        // The .NET Core build task resolves the compiler at <sdk>\Roslyn\bincore while this bridge task lives at
        // <sdk>\Roslyn\binfx. Both must derive the same pipe name to share a single compiler server.
        var taskPath = Path.GetDirectoryName(typeof(ManagedCompiler).Assembly.Location)!;
        var coreTaskToolDirectory = Path.Combine(Path.GetDirectoryName(taskPath)!, "bincore");
        Assert.Equal(
            BuildServerConnection.GetPipeName(coreTaskToolDirectory),
            BuildServerConnection.GetPipeName(ManagedToolTask.GetToolDirectory()));
    }

    [Fact]
    public void IsSdkFrameworkToCoreBridgeTask()
    {
        Assert.True(ManagedToolTask.IsSdkFrameworkToCoreBridgeTask);
    }

    [Fact]
    public void IsBuiltinToolRunningOnCoreClr()
    {
        Assert.True(ManagedToolTask.IsBuiltinToolRunningOnCoreClr);
    }
}
