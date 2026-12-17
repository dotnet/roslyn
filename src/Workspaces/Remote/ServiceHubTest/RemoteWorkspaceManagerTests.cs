// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Shared.TestHooks;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.Remote.UnitTests;

public sealed class RemoteWorkspaceManagerTests : IDisposable
{
    private readonly TraceSource _traceLogger;

    public RemoteWorkspaceManagerTests(ITestOutputHelper testOutput)
    {
        _traceLogger = new TraceSource(nameof(RemoteWorkspaceManagerTests), SourceLevels.All);
        _traceLogger.Listeners.Add(new XunitTraceListener(testOutput));
    }

    public void Dispose()
        => _traceLogger.Close();

    [Fact]
    public async Task DefaultIsCreatedOnFirstUseAndRetriedAfterFailure()
    {
        using var tempRoot = new TempRoot();
        var settings = new RemoteHostSettings(
            tempRoot.CreateDirectory().Path,
            WorkspaceConfigurationOptions.RemoteDefault with { SourceGeneratorExecution = SourceGeneratorExecutionPreference.Balanced },
            AsynchronousOperationListenerProvider.IsEnabled,
            AsynchronousOperationListenerDiagnosticsEnabled: null);

        // A failure to get the settings from the client fails the caller, but isn't remembered.
        await Assert.ThrowsAsync<UnexpectedInitializationException>(async () =>
            await RemoteWorkspaceManager.GetDefaultAsync(_ => throw new UnexpectedInitializationException(), _traceLogger, CancellationToken.None));

        var manager = await RemoteWorkspaceManager.GetDefaultAsync(_ => new(settings), _traceLogger, CancellationToken.None);

        var options = manager.GetWorkspace().Services.GetRequiredService<IWorkspaceConfigurationService>().Options;
        Assert.Equal(SourceGeneratorExecutionPreference.Balanced, options.SourceGeneratorExecution);

        // Once created, the settings aren't requested again.
        Assert.Same(manager, await RemoteWorkspaceManager.GetDefaultAsync(_ => throw new UnexpectedInitializationException(), _traceLogger, CancellationToken.None));
    }

    /// <summary>
    /// A placeholder exception so we can assert it flows properly
    /// </summary>
    private class UnexpectedInitializationException : Exception
    {
    }
}
