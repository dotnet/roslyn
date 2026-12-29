// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;

namespace Microsoft.CodeAnalysis.MSBuild;

internal static class BuildHostConnection
{
    // The parent process connects immediately after starting the build host, and gives up
    // after 60 seconds (see BuildHostProcessManager). If the parent dies before connecting,
    // waiting indefinitely would leave an orphaned build host process behind, so bound the
    // wait by the same timeout.
    internal static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(60);

    internal static async Task<bool> WaitForConnectionAsync(Task connectionTask, TimeSpan timeout)
    {
        var completedTask = await Task.WhenAny(connectionTask, Task.Delay(timeout)).ConfigureAwait(false);
        if (completedTask != connectionTask)
        {
            return false;
        }

        await connectionTask.ConfigureAwait(false);
        return true;
    }
}
