// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IO.Pipelines;
using System.Net.Sockets;
using Roslyn.Test.Utilities;
using StreamJsonRpc;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

public sealed class JsonRpcTestDisposalHelperTests
{
    [Fact]
    public async Task DisposeIgnoresConnectionReset()
    {
        var exception = new IOException("Connection reset", new SocketException((int)SocketError.ConnectionReset));
        var rpc = await CreateFaultedRpcAsync(exception);

        await JsonRpcTestDisposalHelper.DisposeAndWaitForCompletionAsync(rpc);
    }

    [Fact]
    public async Task DisposePropagatesOtherIOErrors()
    {
        var exception = new IOException("Unexpected I/O error");
        var rpc = await CreateFaultedRpcAsync(exception);

        var actual = await Assert.ThrowsAsync<IOException>(() => JsonRpcTestDisposalHelper.DisposeAndWaitForCompletionAsync(rpc));
        Assert.Same(exception, actual);
    }

    [Fact]
    public async Task DisposePropagatesOtherSocketErrors()
    {
        var exception = new IOException("Unexpected socket error", new SocketException((int)SocketError.ConnectionRefused));
        var rpc = await CreateFaultedRpcAsync(exception);

        var actual = await Assert.ThrowsAsync<IOException>(() => JsonRpcTestDisposalHelper.DisposeAndWaitForCompletionAsync(rpc));
        Assert.Same(exception, actual);
    }

    private static async Task<JsonRpc> CreateFaultedRpcAsync(IOException exception)
    {
        var pipe = new Pipe();
        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(Stream.Null, pipe.Reader.AsStream()));
        rpc.StartListening();
        pipe.Writer.Complete(exception);

        var actual = await Assert.ThrowsAsync<IOException>(() => rpc.Completion);
        Assert.Same(exception, actual);
        return rpc;
    }
}
