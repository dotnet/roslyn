// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.LanguageServer.BrokeredServices.Services;
using Microsoft.ServiceHub.Framework;
using Microsoft.VisualStudio.HotReload;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests.BrokeredServices;

public sealed class DescriptorsTests
{
    [Fact]
    public void RemoteServicesToRegister_IncludesHotReloadServices()
    {
        Assert.Contains(IHotReloadEventSubscriber.ServiceDescriptor.Moniker, Descriptors.RemoteServicesToRegister.Keys);
        Assert.Contains(IManagedHotReloadUpdatesProviderRegistration.ServiceDescriptor.Moniker, Descriptors.RemoteServicesToRegister.Keys);
        Assert.Contains(IProcessTrackingService.ServiceDescriptor.Moniker, Descriptors.RemoteServicesToRegister.Keys);
        Assert.Contains(IManagedHotReloadState.ServiceDescriptor.Moniker, Descriptors.RemoteServicesToRegister.Keys);

        // TODO: Use IHotReloadProjectEventSubscriber.ServiceDescriptor once the referenced Microsoft.VisualStudio.HotReload.RemoteContracts package includes it.
        Assert.Contains(new ServiceMoniker("Microsoft.VisualStudio.HotReload.HotReloadProjectEventSubscriber", new Version(3, 0)), Descriptors.RemoteServicesToRegister.Keys);

        // TODO: Use IDeviceHotReloadSession.ServiceDescriptor once the referenced Microsoft.VisualStudio.HotReload.RemoteContracts package includes it.
        Assert.Contains(new ServiceMoniker("Microsoft.VisualStudio.HotReload.DeviceHotReloadSession", new Version(3, 0)), Descriptors.RemoteServicesToRegister.Keys);
    }
}
