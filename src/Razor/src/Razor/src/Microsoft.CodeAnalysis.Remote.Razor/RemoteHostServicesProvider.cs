// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Composition;
using System.Threading;
using Microsoft.AspNetCore.Razor;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Razor.Workspaces;

namespace Microsoft.CodeAnalysis.Remote.Razor;

[Shared]
[Export(typeof(IHostServicesProvider))]
[Export(typeof(RemoteHostServicesProvider))]
internal sealed class RemoteHostServicesProvider : IHostServicesProvider
{
    private IWorkspaceProvider? _workspaceProvider;

    public void SetWorkspaceProvider(IWorkspaceProvider workspaceProvider)
    {
        _workspaceProvider = workspaceProvider;
    }

    public HostServices GetServices()
    {
        // IHostServicesProvider is synchronous. Formatting only asks for these while handling a request, after the
        // service has already initialized the remote workspace, so this completes without waiting.
#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits
        var workspace = _workspaceProvider.AssumeNotNull().GetWorkspaceAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        return workspace.Services.HostServices;
    }
}
