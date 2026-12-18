// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.ErrorReporting;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Remote.Testing;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.ServiceHub.Framework;
using Roslyn.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.Remote.UnitTests;

[UseExportProvider]
[Trait(Traits.Feature, Traits.Features.RemoteHost)]
public sealed class RemoteKeepAliveSessionTests
{
    private static readonly TestComposition s_composition = FeaturesTestCompositions.Features.WithTestHostParts(TestHost.OutOfProcess);

    private static AdhocWorkspace CreateWorkspace()
    {
        var workspace = new AdhocWorkspace(s_composition.GetHostServices());
        workspace.AddProject("proj", LanguageNames.CSharp);
        return workspace;
    }

    [Fact]
    public async Task SessionIsEstablishedWithSolutionPinned()
    {
        using var workspace = CreateWorkspace();

        using var inProcClient = await InProcRemoteHostClient.GetTestClientAsync(workspace);
        using var session = await RemoteKeepAliveSession.CreateAsync(workspace.CurrentSolution, CancellationToken.None);

        var solutionChecksum = await workspace.CurrentSolution.CompilationState.GetChecksumAsync(CancellationToken.None);
        Assert.Equal(
            1,
            await inProcClient.GetRemoteWorkspace().GetTestAccessor().GetInFlightCountAsync(solutionChecksum, CancellationToken.None));
    }

    [Fact]
    public async Task KeepAliveCallFailsReturnsSessionWithoutPinning()
    {
        using var workspace = CreateWorkspace();
        using var inProcClient = await InProcRemoteHostClient.GetTestClientAsync(workspace);
        inProcClient.ReplaceRemoteBrokeredService(new FailingKeepAliveService.Factory());

        var errorReportingService = (TestErrorReportingService)workspace.Services.GetRequiredService<IErrorReportingService>();
        var errors = new List<string>();
        errorReportingService.OnError = errors.Add;

        using var session = await RemoteKeepAliveSession.CreateAsync(workspace.CurrentSolution, CancellationToken.None);

        var solutionChecksum = await workspace.CurrentSolution.CompilationState.GetChecksumAsync(CancellationToken.None);
        Assert.Equal(
            0,
            await inProcClient.GetRemoteWorkspace().GetTestAccessor().GetInFlightCountAsync(solutionChecksum, CancellationToken.None));
        Assert.NotEmpty(errors);
    }

    /// <summary>
    /// Simulates a service where the call to <see cref="KeepAliveAsync" /> fails.
    /// </summary>
    private sealed class FailingKeepAliveService : IRemoteKeepAliveService
    {
        public sealed class Factory : BrokeredServiceBase.FactoryBase<IRemoteKeepAliveService>
        {
            protected override IRemoteKeepAliveService CreateService(in BrokeredServiceBase.ServiceConstructionArguments arguments)
                => new FailingKeepAliveService();
        }

        public ValueTask KeepAliveAsync(Checksum solutionChecksum, long sessionId, CancellationToken cancellationToken)
            => throw new InvalidOperationException($"Injected test failure in {nameof(KeepAliveAsync)}");

        public async ValueTask WaitForSessionIdAsync(long sessionId, CancellationToken cancellationToken)
            => await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }

    [Fact]
    public async Task WaitForSessionIdCallFailsReturnsSessionWithoutPinning()
    {
        using var workspace = CreateWorkspace();
        using var inProcClient = await InProcRemoteHostClient.GetTestClientAsync(workspace);
        inProcClient.ReplaceRemoteBrokeredService(new FailingWaitForSessionIdService.Factory());

        var errorReportingService = (TestErrorReportingService)workspace.Services.GetRequiredService<IErrorReportingService>();
        var errors = new List<string>();
        errorReportingService.OnError = errors.Add;

        using var session = await RemoteKeepAliveSession.CreateAsync(workspace.CurrentSolution, CancellationToken.None);

        var solutionChecksum = await workspace.CurrentSolution.CompilationState.GetChecksumAsync(CancellationToken.None);
        Assert.Equal(
            0,
            await inProcClient.GetRemoteWorkspace().GetTestAccessor().GetInFlightCountAsync(solutionChecksum, CancellationToken.None));
        Assert.NotEmpty(errors);
    }

    /// <summary>
    /// Simulates a service where the call to <see cref="WaitForSessionIdAsync" /> fails.
    /// </summary>
    private sealed class FailingWaitForSessionIdService : IRemoteKeepAliveService
    {
        public sealed class Factory : BrokeredServiceBase.FactoryBase<IRemoteKeepAliveService>
        {
            protected override IRemoteKeepAliveService CreateService(in BrokeredServiceBase.ServiceConstructionArguments arguments)
                => new FailingWaitForSessionIdService();
        }

        public async ValueTask KeepAliveAsync(Checksum solutionChecksum, long sessionId, CancellationToken cancellationToken)
            => await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);

        public ValueTask WaitForSessionIdAsync(long sessionId, CancellationToken cancellationToken)
            => throw new InvalidOperationException($"Injected test failure in {nameof(WaitForSessionIdAsync)}");
    }
}
