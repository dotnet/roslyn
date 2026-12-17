// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Extensions;
using Microsoft.CodeAnalysis.Shared.Extensions;

namespace Microsoft.CodeAnalysis.Remote;

internal sealed partial class RemoteExtensionMessageHandlerService(
    in BrokeredServiceBase.ServiceConstructionArguments arguments)
    : BrokeredServiceBase(arguments), IRemoteExtensionMessageHandlerService
{
    internal sealed class Factory : FactoryBase<IRemoteExtensionMessageHandlerService>
    {
        protected override IRemoteExtensionMessageHandlerService CreateService(in ServiceConstructionArguments arguments)
            => new RemoteExtensionMessageHandlerService(arguments);
    }

    private async ValueTask<IExtensionMessageHandlerService> GetExtensionServiceAsync(CancellationToken cancellationToken)
    {
        var services = await GetWorkspaceServicesAsync(cancellationToken).ConfigureAwait(false);
        return services.GetRequiredService<IExtensionMessageHandlerService>();
    }

    public ValueTask RegisterExtensionAsync(string assemblyFilePath, CancellationToken cancellationToken)
        => RunServiceAsync(
            async cancellationToken =>
            {
                var service = await GetExtensionServiceAsync(cancellationToken).ConfigureAwait(false);
                await service.RegisterExtensionAsync(assemblyFilePath, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public ValueTask UnregisterExtensionAsync(string assemblyFilePath, CancellationToken cancellationToken)
        => RunServiceAsync(
            async cancellationToken =>
            {
                var service = await GetExtensionServiceAsync(cancellationToken).ConfigureAwait(false);
                await service.UnregisterExtensionAsync(assemblyFilePath, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public ValueTask ResetAsync(CancellationToken cancellationToken)
        => RunServiceAsync(
            async cancellationToken =>
            {
                var service = await GetExtensionServiceAsync(cancellationToken).ConfigureAwait(false);
                await service.ResetAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public ValueTask<ExtensionMessageNames> GetExtensionMessageNamesAsync(string assemblyFilePath, CancellationToken cancellationToken)
        => RunServiceAsync(
            async cancellationToken =>
            {
                var service = await GetExtensionServiceAsync(cancellationToken).ConfigureAwait(false);
                return await service.GetExtensionMessageNamesAsync(assemblyFilePath, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public ValueTask<ExtensionMessageResult> HandleExtensionDocumentMessageAsync(
        Checksum solutionChecksum, string messageName, string jsonMessage, DocumentId documentId, CancellationToken cancellationToken)
        => RunServiceAsync(
            solutionChecksum,
            async solution =>
            {
                var document = await solution.GetRequiredTextDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);
                var service = await GetExtensionServiceAsync(cancellationToken).ConfigureAwait(false);
                return await service.HandleExtensionDocumentMessageAsync(document, messageName, jsonMessage, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public ValueTask<ExtensionMessageResult> HandleExtensionWorkspaceMessageAsync(
        Checksum solutionChecksum, string messageName, string jsonMessage, CancellationToken cancellationToken)
        => RunServiceAsync(
            solutionChecksum,
            async solution =>
            {
                var service = await GetExtensionServiceAsync(cancellationToken).ConfigureAwait(false);
                return await service.HandleExtensionWorkspaceMessageAsync(solution, messageName, jsonMessage, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
}
