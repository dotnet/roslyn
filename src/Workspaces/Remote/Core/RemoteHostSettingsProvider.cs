// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Shared.TestHooks;

namespace Microsoft.CodeAnalysis.Remote;

internal sealed class RemoteHostSettingsProvider(
    SolutionServices services,
    string mefCacheDirectory,
    AsynchronousOperationListenerProvider listenerProvider) : IRemoteHostSettingsProvider
{
    public const string ServiceName = "RemoteHostSettingsProvider";

    internal static ServiceDescriptor ServiceDescriptor { get; } = ServiceDescriptor.CreateInProcServiceDescriptor(ServiceDescriptors.ComponentName, ServiceName, suffix: "", ServiceDescriptors.GetFeatureDisplayName);

    public ValueTask<RemoteHostSettings> GetSettingsAsync(CancellationToken cancellationToken)
        => new(new RemoteHostSettings(
            mefCacheDirectory,
            services.GetRequiredService<IWorkspaceConfigurationService>().Options,
            AsynchronousOperationListenerProvider.IsEnabled,
            listenerProvider.DiagnosticTokensEnabled));
}
