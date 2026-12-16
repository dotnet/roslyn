// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Composition;
using Microsoft.CodeAnalysis.Host.Mef;

namespace Microsoft.CodeAnalysis.Host;

[ExportWorkspaceService(typeof(IWorkspaceConfigurationService), ServiceLayer.Host), Shared]
internal sealed class RemoteWorkspaceConfigurationService : IWorkspaceConfigurationService
{
    private WorkspaceConfigurationOptions? _options;

    [ImportingConstructor]
    [Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
    public RemoteWorkspaceConfigurationService()
    {
    }

    /// <summary>
    /// Returns default values until the options are initialized.
    /// </summary>
    public WorkspaceConfigurationOptions Options
        => _options ?? WorkspaceConfigurationOptions.RemoteDefault;

    public void InitializeOptions(WorkspaceConfigurationOptions options)
    {
        // Can only be set once, but tests may share this service between remote workspaces and initialize it again
        // with the same options.
        Contract.ThrowIfFalse(_options == null || _options == options);

        _options = options;
    }
}
