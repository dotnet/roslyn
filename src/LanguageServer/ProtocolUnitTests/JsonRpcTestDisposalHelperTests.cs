// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;
using Nerdbank.Streams;
using Roslyn.Test.Utilities;
using StreamJsonRpc;
using Xunit;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

public sealed class JsonRpcTestDisposalHelperTests
{
    [Fact]
    public async Task DisposeAndWaitForCompletionAsync_WaitsForRunningDispatch()
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        var target = new BlockingTarget();
        using var clientRpc = JsonRpc.Attach(clientStream);
        var serverRpc = JsonRpc.Attach(serverStream, target);

        await clientRpc.NotifyAsync(nameof(BlockingTarget.BlockAsync));
        await target.Started.Task;

        var disposeTask = JsonRpcTestDisposalHelper.DisposeAndWaitForCompletionAsync(serverRpc);
        try
        {
            var completedTask = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.NotSame(disposeTask, completedTask);
        }
        finally
        {
            target.Release.SetResult(true);
            await serverRpc.DispatchCompletion;
        }

        await disposeTask;
        Assert.True(target.Finished);
    }

    private sealed class BlockingTarget
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Finished { get; private set; }

        public async Task BlockAsync()
        {
            Started.SetResult(true);
            await Release.Task;
            Finished = true;
        }
    }
}
