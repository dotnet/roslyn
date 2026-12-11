// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Razor;
using Microsoft.CodeAnalysis.Razor.Logging;
using Microsoft.CodeAnalysis.Razor.Remote;
using Microsoft.CodeAnalysis.Remote.Razor.ProjectSystem;
using Microsoft.ServiceHub.Framework;

namespace Microsoft.CodeAnalysis.Remote.Razor;

internal abstract partial class RazorBrokeredServiceBase : IDisposable
{
    private readonly ServiceBrokerClient? _serviceBrokerClient;
    private readonly ServiceRpcDescriptor.RpcConnection? _serverConnection;
    private readonly IRazorBrokeredServiceInterceptor? _interceptor;
    private readonly TraceSource _traceLogger;

    protected readonly RemoteSnapshotManager SnapshotManager;
    protected readonly ILogger Logger;

    protected RazorBrokeredServiceBase(in ServiceArgs args)
    {
        if (args.ServiceBroker is not null)
        {
            _serviceBrokerClient = new ServiceBrokerClient(args.ServiceBroker, joinableTaskFactory: null);
        }

        _serverConnection = args.ServerConnection;
        _interceptor = args.Interceptor;
        _traceLogger = args.TraceSource;
        SnapshotManager = args.ExportProvider.GetExportedValue<RemoteSnapshotManager>();

        Logger = args.ServiceLoggerFactory.GetOrCreateLogger(GetType());
    }

    protected ValueTask RunServiceAsync(Func<CancellationToken, ValueTask> implementation, CancellationToken cancellationToken)
        => _interceptor is not null
            ? _interceptor.RunServiceAsync(implementation, cancellationToken)
            : RunBrokeredServiceAsync(implementation, cancellationToken);

    private static ValueTask RunBrokeredServiceAsync(Func<CancellationToken, ValueTask> implementation, CancellationToken cancellationToken)
    {
        return BrokeredServiceBase.RunServiceImplAsync(implementation, cancellationToken);
    }

    protected ValueTask<T> RunServiceAsync<T>(RazorSolutionWrapper solutionInfo, Func<Solution, ValueTask<T>> implementation, CancellationToken cancellationToken)
        => _interceptor is not null
            ? _interceptor.RunServiceAsync(solutionInfo, implementation, cancellationToken)
            : RunBrokeredServiceAsync(solutionInfo, implementation, cancellationToken);

    private async ValueTask<T> RunBrokeredServiceAsync<T>(RazorSolutionWrapper solutionInfo, Func<Solution, ValueTask<T>> implementation, CancellationToken cancellationToken)
    {
        var serviceBrokerClient = _serviceBrokerClient.AssumeNotNull();
        var workspaceManager = await RemoteWorkspaceManager.GetDefaultAsync(serviceBrokerClient, _traceLogger, cancellationToken).ConfigureAwait(false);
        return await workspaceManager.RunServiceAsync(serviceBrokerClient, solutionInfo.Checksum, implementation, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _serviceBrokerClient?.Dispose();
        _serverConnection?.Dispose();
    }
}
