// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Razor.Workspaces;
using Microsoft.CodeAnalysis.Shared.TestHooks;

namespace Microsoft.CodeAnalysis.Remote.Razor;

internal sealed class RemoteWorkspaceProvider : IWorkspaceProvider
{
    public static RemoteWorkspaceProvider Instance = new();

    /// <summary>
    /// Gets the remote workspace used in the Roslyn OOP process
    /// </summary>
    /// <remarks>
    /// Normally getting a workspace is possible from a document, project or solution snapshot but in the Roslyn OOP
    /// process that is explicitly denied via an exception. This method serves as a workaround when a workspace is
    /// needed (eg, the Go To Definition API requires one).
    ///
    /// This should be used sparingly and carefully, and no updates should be made to the workspace.
    /// </remarks>
    public async ValueTask<Workspace> GetWorkspaceAsync(CancellationToken cancellationToken)
    {
        var workspaceManager = await RemoteWorkspaceManager.GetDefaultAsync(cancellationToken).ConfigureAwait(false);
        return workspaceManager.GetWorkspace();
    }

    /// <summary>
    /// Exposes remote workspace initialization for Razor tests.
    /// </summary>
    public static class TestAccessor
    {
        public static async Task InitializeWorkspaceManagerAsync(string localSettingsDirectory, TraceSource traceLogger, CancellationToken cancellationToken)
        {
            var settings = new RemoteHostSettings(
                Path.Combine(localSettingsDirectory, "Roslyn", "RemoteHost", "Cache"),
                WorkspaceConfigurationOptions.RemoteDefault,
                AsynchronousOperationListenerProvider.IsEnabled,
                AsynchronousOperationListenerDiagnosticsEnabled: null);

            // Initialize the default workspace manager; the return value is not needed here.
            await RemoteWorkspaceManager.GetDefaultAsync(_ => new(settings), traceLogger, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Returns the remote workspace for tests that can't await, after <see cref="InitializeWorkspaceManagerAsync"/> has run.
        /// </summary>
        public static Workspace GetInitializedWorkspace()
            => Instance.GetWorkspaceAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }
}
