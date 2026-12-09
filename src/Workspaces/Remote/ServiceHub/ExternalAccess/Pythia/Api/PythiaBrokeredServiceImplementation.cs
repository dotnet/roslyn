// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Remote;
using Microsoft.ServiceHub.Framework;

namespace Microsoft.CodeAnalysis.ExternalAccess.Pythia.Api;

internal static class PythiaBrokeredServiceImplementation
{
    public static ValueTask<T> RunServiceAsync<T>(Func<CancellationToken, ValueTask<T>> implementation, CancellationToken cancellationToken)
        => BrokeredServiceBase.RunServiceImplAsync<T>(implementation, cancellationToken);

    public static ValueTask RunServiceAsync(Func<CancellationToken, ValueTask> implementation, CancellationToken cancellationToken)
        => BrokeredServiceBase.RunServiceImplAsync(implementation, cancellationToken);

    [Obsolete("Use the RunServiceAsync overload that takes a TraceSource and passes a Solution to the implementation.")]
    public static async ValueTask<Solution> GetSolutionAsync(this PythiaPinnedSolutionInfoWrapper solutionInfo, ServiceBrokerClient client, CancellationToken cancellationToken)
    {
        var workspaceManager = await RemoteWorkspaceManager.GetDefaultAsync(client, RemoteWorkspaceManager.NoOpTraceLogger, cancellationToken).ConfigureAwait(false);
        return await workspaceManager.GetSolutionAsync(client, solutionInfo.UnderlyingObject, cancellationToken).ConfigureAwait(false);
    }

    [Obsolete("Use the overload that takes a TraceSource.")]
    public static ValueTask<T> RunServiceAsync<T>(this PythiaPinnedSolutionInfoWrapper solutionInfo, ServiceBrokerClient client, Func<Solution, ValueTask<T>> implementation, CancellationToken cancellationToken)
        => RunServiceAsync(solutionInfo, client, RemoteWorkspaceManager.NoOpTraceLogger, implementation, cancellationToken);

    public static async ValueTask<T> RunServiceAsync<T>(this PythiaPinnedSolutionInfoWrapper solutionInfo, ServiceBrokerClient client, TraceSource traceLogger, Func<Solution, ValueTask<T>> implementation, CancellationToken cancellationToken)
    {
        var workspaceManager = await RemoteWorkspaceManager.GetDefaultAsync(client, traceLogger, cancellationToken).ConfigureAwait(false);
        return await workspaceManager.RunServiceAsync(client, solutionInfo.UnderlyingObject, implementation, cancellationToken).ConfigureAwait(false);
    }
}
