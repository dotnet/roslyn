// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using StreamJsonRpc;

namespace Roslyn.Test.Utilities;

internal static class JsonRpcTestDisposalHelper
{
    internal static async Task DisposeAndWaitForCompletionAsync(JsonRpc jsonRpc)
    {
        jsonRpc.Dispose();

        try
        {
            await jsonRpc.Completion.ConfigureAwait(false);
        }
        catch (ConnectionLostException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        // On Linux, a named pipe is a Unix domain socket. If the server closes its end while the client has sent data
        // the server never read, such as a reply to a server request that arrived after 'exit', the kernel resets
        // the connection. The client's pending read then fails with ECONNRESET, which faults Completion.
        // See https://github.com/dotnet/roslyn/issues/86637.
        catch (IOException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
        }
    }
}
