// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Remote;
using Microsoft.ServiceHub.Framework;

namespace Microsoft.CodeAnalysis.ExternalAccess.UnitTesting.Api;

internal static class UnitTestingBrokeredServiceImplementation
{
    public static ValueTask<T> RunServiceAsync<T>(Func<CancellationToken, ValueTask<T>> implementation, CancellationToken cancellationToken)
        => BrokeredServiceBase.RunServiceImplAsync(implementation, cancellationToken);

    public static ValueTask RunServiceAsync(Func<CancellationToken, ValueTask> implementation, CancellationToken cancellationToken)
        => BrokeredServiceBase.RunServiceImplAsync(implementation, cancellationToken);

    [Obsolete("Use TryRegisterNewAnalyzerProviderAsync instead.")]
    public static NewUnitTestingIncrementalAnalyzerProvider? TryRegisterNewAnalyzerProvider(string analyzerName, INewUnitTestingIncrementalAnalyzerProviderImplementation provider)
    {
#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits
        var workspaceManager = RemoteWorkspaceManager.GetDefaultAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        return RegisterAnalyzerProvider(workspaceManager, analyzerName, provider);
    }

    public static async ValueTask<NewUnitTestingIncrementalAnalyzerProvider?> TryRegisterNewAnalyzerProviderAsync(
        IServiceBroker serviceBroker, TraceSource traceLogger, string analyzerName, INewUnitTestingIncrementalAnalyzerProviderImplementation provider, CancellationToken cancellationToken)
    {
        var workspaceManager = await RemoteWorkspaceManager.GetDefaultAsync(serviceBroker, traceLogger, cancellationToken).ConfigureAwait(false);
        return RegisterAnalyzerProvider(workspaceManager, analyzerName, provider);
    }

    private static NewUnitTestingIncrementalAnalyzerProvider? RegisterAnalyzerProvider(
        RemoteWorkspaceManager workspaceManager, string analyzerName, INewUnitTestingIncrementalAnalyzerProviderImplementation provider)
    {
        var workspace = workspaceManager.GetWorkspace();
        return NewUnitTestingIncrementalAnalyzerProvider.TryRegister(workspace.Kind, workspace.Services.SolutionServices, analyzerName, provider);
    }

    [Obsolete("Use the overload that takes a TraceSource.")]
    public static ValueTask<T> RunServiceAsync<T>(this UnitTestingPinnedSolutionInfoWrapper solutionInfo, ServiceBrokerClient client, Func<Solution, ValueTask<T>> implementation, CancellationToken cancellationToken)
        => RunServiceAsync(solutionInfo, client, RemoteWorkspaceManager.NoOpTraceLogger, implementation, cancellationToken);

    public static async ValueTask<T> RunServiceAsync<T>(this UnitTestingPinnedSolutionInfoWrapper solutionInfo, ServiceBrokerClient client, TraceSource traceLogger, Func<Solution, ValueTask<T>> implementation, CancellationToken cancellationToken)
    {
        var workspaceManager = await RemoteWorkspaceManager.GetDefaultAsync(client, traceLogger, cancellationToken).ConfigureAwait(false);
        return await workspaceManager.RunServiceAsync(client, solutionInfo.UnderlyingObject, implementation, cancellationToken).ConfigureAwait(false);
    }
}
