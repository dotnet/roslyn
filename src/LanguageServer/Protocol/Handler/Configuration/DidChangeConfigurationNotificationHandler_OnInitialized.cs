// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Roslyn.LanguageServer.Protocol;

namespace Microsoft.CodeAnalysis.LanguageServer.Handler.Configuration;

internal sealed partial class DidChangeConfigurationNotificationHandler
{
    public async Task OnInitializedAsync(ClientCapabilities clientCapabilities, RequestContext context, CancellationToken cancellationToken)
    {
        // Visual Studio supplies these options through existing settings services. Registering here can
        // add duplicate change notifications, and workspace/configuration support would add duplicate
        // pulls until those services migrate to the LSP configuration flow.
        if (clientCapabilities.HasVisualStudioLspCapability())
        {
            return;
        }

        if (clientCapabilities?.Workspace?.DidChangeConfiguration?.DynamicRegistration is true)
        {
            await _clientLanguageServerManager.SendRequestAsync<RegistrationParams, JsonElement>(
                methodName: Methods.ClientRegisterCapabilityName,
                @params: new RegistrationParams()
                {
                    Registrations =
                    [
                        new Registration { Id = _registrationId.ToString(), Method = Methods.WorkspaceDidChangeConfigurationName, RegisterOptions = null }
                    ]
                },
                cancellationToken).ConfigureAwait(false);
        }

        _supportWorkspaceConfiguration = clientCapabilities?.Workspace?.Configuration ?? false;
        await RefreshOptionsAsync(cancellationToken).ConfigureAwait(false);
    }
}
