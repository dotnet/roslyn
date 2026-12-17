// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Shared.TestHooks;

namespace Microsoft.CodeAnalysis.Remote;

/// <summary>
/// Brokered service hosted in the client process (usually devenv) that a ServiceHub process calls to get the settings
/// it needs to initialize itself.
/// </summary>
internal interface IRemoteHostSettingsProvider
{
    ValueTask<RemoteHostSettings> GetSettingsAsync(CancellationToken cancellationToken);
}

[DataContract]
internal sealed record class RemoteHostSettings(
    [property: DataMember(Order = 0)] string MefCacheDirectory,
    [property: DataMember(Order = 1)] WorkspaceConfigurationOptions WorkspaceConfigurationOptions,
    [property: DataMember(Order = 2)] bool AsynchronousOperationListenerEnabled,
    [property: DataMember(Order = 3)] bool? AsynchronousOperationListenerDiagnosticsEnabled);
