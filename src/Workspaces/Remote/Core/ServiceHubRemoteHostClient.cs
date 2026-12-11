// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using Microsoft.CodeAnalysis.ErrorReporting;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Internal.Log;
using Microsoft.CodeAnalysis.Telemetry;
using Microsoft.ServiceHub.Client;
using Microsoft.ServiceHub.Framework;

namespace Microsoft.CodeAnalysis.Remote;

internal sealed partial class ServiceHubRemoteHostClient : RemoteHostClient
{
    private readonly IDisposable? _faultLoggerRegistration;
    private readonly SolutionAssetStorage _assetStorage;
    private readonly HubClient _hubClient;
    private readonly ServiceBrokerClient _serviceBrokerClient;
    private readonly IErrorReportingService? _errorReportingService;
    private readonly IRemoteHostClientShutdownCancellationService? _shutdownCancellationService;
    private readonly IRemoteServiceCallbackDispatcherProvider _callbackDispatcherProvider;

    private ServiceHubRemoteHostClient(
        SolutionServices services,
        ServiceBrokerClient serviceBrokerClient,
        HubClient hubClient,
        IRemoteServiceCallbackDispatcherProvider callbackDispatcherProvider)
    {
        // use the hub client logger for unexpected exceptions from devenv as well, so we have complete information in the log:
        if (services.GetService<IWorkspaceTelemetryService>() is not null)
        {
            _faultLoggerRegistration = RoslynTelemetry.Current.AddEventSink(
                new TraceSourceFaultEventSink(hubClient.Logger));
        }

        _serviceBrokerClient = serviceBrokerClient;
        _hubClient = hubClient;
        _callbackDispatcherProvider = callbackDispatcherProvider;

        _assetStorage = services.GetRequiredService<ISolutionAssetStorageProvider>().AssetStorage;
        _errorReportingService = services.GetService<IErrorReportingService>();
        _shutdownCancellationService = services.GetService<IRemoteHostClientShutdownCancellationService>();
    }

    public static RemoteHostClient Create(
        SolutionServices services,
        IServiceBroker serviceBroker,
        RemoteServiceCallbackDispatcherRegistry callbackDispatchers)
    {
        using (Logger.LogBlock(FunctionId.ServiceHubRemoteHostClient_CreateAsync, KeyValueLogMessage.NoProperty, CancellationToken.None))
        {
#pragma warning disable ISB001    // Dispose of proxies
#pragma warning disable VSTHRD012 // Provide JoinableTaskFactory where allowed
            var serviceBrokerClient = new ServiceBrokerClient(serviceBroker);
#pragma warning restore

            var hubClient = new HubClient("ManagedLanguage.IDE.RemoteHostClient");

            return new ServiceHubRemoteHostClient(services, serviceBrokerClient, hubClient, callbackDispatchers);
        }
    }

    /// <summary>
    /// Creates connection to built-in remote service.
    /// </summary>
    public override RemoteServiceConnection<T> CreateConnection<T>(object? callbackTarget)
        => CreateConnection<T>(ServiceDescriptors.Instance, _callbackDispatcherProvider, callbackTarget);

    /// <summary>
    /// This overload is meant to be used by partner teams from their External Access layer.
    /// </summary>
    internal RemoteServiceConnection<T> CreateConnection<T>(ServiceDescriptors descriptors, IRemoteServiceCallbackDispatcherProvider callbackDispatcherProvider, object? callbackTarget) where T : class
    {
        var descriptor = descriptors.GetServiceDescriptor(typeof(T));
        var callbackDispatcher = (descriptor.ClientInterface != null) ? callbackDispatcherProvider.GetDispatcher(typeof(T)) : null;

        return new BrokeredServiceConnection<T>(
            descriptor,
            callbackTarget,
            callbackDispatcher,
            _serviceBrokerClient,
            _assetStorage,
            _errorReportingService,
            _shutdownCancellationService);
    }

    public override void Dispose()
    {
        _faultLoggerRegistration?.Dispose();
        _hubClient.Dispose();

        _serviceBrokerClient.Dispose();
    }
}
