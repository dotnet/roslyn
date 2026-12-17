// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis.ErrorReporting;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Internal.Log;
using Microsoft.CodeAnalysis.LanguageServer.Daemon;
using Microsoft.CodeAnalysis.LanguageServer.HostWorkspace;
using Microsoft.CodeAnalysis.LanguageServer.HostWorkspace.Razor;
using Microsoft.CodeAnalysis.LanguageServer.Telemetry;
using Microsoft.CodeAnalysis.Telemetry;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Telemetry;
using Roslyn.LanguageServer.Protocol;
using Roslyn.Test.Utilities;
using Roslyn.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

public sealed class LanguageServerDaemonTests(ITestOutputHelper testOutputHelper) : AbstractLanguageServerHostTests(testOutputHelper)
{
    [Fact]
    public async Task Daemon_SecondInstanceOnSamePipe_TryCreateReturnsFalse()
    {
        await using var daemon = await CreateDaemonServerAsync();

        // The daemon holds the server mutex for its pipe...
        Assert.True(daemon.IsRunning);

        // ...so a second daemon on the same pipe must observe it and fail to become the daemon.
        Assert.False(NamedPipeDaemonConnectionSource.TryCreate(
            daemon.PipeName, Timeout.InfiniteTimeSpan, LoggerFactory.CreateLogger("Daemon2"), out var secondSource));
        Assert.Null(secondSource);
    }

    [Fact]
    public async Task Daemon_AcceptsClientAndInitializes()
    {
        await using var daemon = await CreateDaemonServerAsync();
        await using var client = await daemon.CreateClientAsync();
        Assert.NotNull(client.ServerCapabilities);
    }

    [Fact]
    public async Task Daemon_ClientDisconnect_WithInfiniteKeepAlive_StaysAlive()
    {
        await using var daemon = await CreateDaemonServerAsync();

        await using (var client = await daemon.CreateClientAsync())
        {
            Assert.NotNull(client.ServerCapabilities);
        }

        // After the only client disconnects, its per-client server tears down...
        await WaitForConditionAsync(() => daemon.GetStartedServers().IsEmpty);

        // ...but with an infinite keepalive the daemon itself keeps running.
        await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(daemon.DaemonExitTask.IsCompleted);
    }

    // Two clients connect to the same daemon concurrently. Each gets its own independent server, so both initialize
    // successfully and neither connection affects the other or the daemon.
    [Fact]
    public async Task Daemon_SecondConcurrentConnection_IsIsolatedFromDaemonAndFirstClient()
    {
        await using var daemon = await CreateDaemonServerAsync();

        await using var first = await daemon.CreateClientAsync();
        Assert.NotNull(first.ServerCapabilities);

        await using var second = await daemon.CreateClientAsync();
        Assert.NotNull(second.ServerCapabilities);

        // Both clients have their own independent server, and the daemon stays up.
        Assert.False(daemon.DaemonExitTask.IsCompleted);
        Assert.Equal(2, daemon.GetStartedServers().Length);
    }

    [Fact]
    public async Task Daemon_EachServerHasAnIsolatedTelemetrySession()
    {
        var configuration = DefaultServerConfiguration with { IsDaemon = true, TelemetryLevel = "error" };
        await using var daemon = await CreateDaemonServerAsync(serverConfiguration: configuration);
        var daemonClientDisconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var daemonEvents = new RecordingEventSink(onLog: functionId =>
        {
            if (functionId == FunctionId.VSCode_LanguageServer_Daemon_Client_Disconnected)
                daemonClientDisconnected.TrySetResult(true);
        });
        using var daemonEventRegistration = daemon.DaemonTelemetry.AddEventSink(daemonEvents);

        var first = await daemon.CreateClientAsync(clientInfo: new ClientInfo { Name = "GitHub Copilot CLI", Version = "1.2.3" });
        await using var second = await daemon.CreateClientAsync(clientInfo: new ClientInfo { Name = "Visual Studio Code" });

        var firstTelemetry = first.GetRequiredLspService<RoslynTelemetry>();
        var secondTelemetry = second.GetRequiredLspService<RoslynTelemetry>();
        var firstSession = Assert.IsType<TelemetrySession>(TelemetryReporterWrapper.GetSession(firstTelemetry));
        var secondSession = Assert.IsType<TelemetrySession>(TelemetryReporterWrapper.GetSession(secondTelemetry));
        var rootSession = Assert.IsType<TelemetrySession>(TelemetryReporterWrapper.GetSession(daemon.DaemonTelemetry));

        // Each server has a distinct child session correlated to the shared daemon session.
        Assert.NotNull(daemon.DaemonSessionId);
        Assert.NotEqual(firstSession.SessionId, secondSession.SessionId);
        Assert.False(rootSession.TryGetCommonPropertyValue(LanguageServerTelemetry.ClientNamePropertyName, out _));
        Assert.False(rootSession.TryGetCommonPropertyValue(LanguageServerTelemetry.ClientVersionPropertyName, out _));
        Assert.Equal("GitHub Copilot CLI", GetClientName(firstSession));
        Assert.Equal("Visual Studio Code", GetClientName(secondSession));
        Assert.Equal("1.2.3", GetClientVersion(firstSession));
        Assert.False(secondSession.TryGetCommonPropertyValue(LanguageServerTelemetry.ClientVersionPropertyName, out _));
        Assert.Equal(
            daemon.DaemonSessionId,
            GetDaemonSessionId(firstSession));
        Assert.Equal(
            daemon.DaemonSessionId,
            GetDaemonSessionId(secondSession));

        var firstEvents = new RecordingEventSink();
        var secondEvents = new RecordingEventSink();
        var firstHoverTelemetryRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTelemetryFlushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFault = new InvalidOperationException("first request");
        var firstMetrics = new RecordingMetricSink(
            onMeasurement: measurement =>
            {
                if (!IsHoverMeasurement(measurement) ||
                    measurement.EventName != TelemetryNaming.GetEventName(FunctionId.LSP_RequestCounter))
                    return;

                // The request counter is emitted last, after the other request measurements.
                FaultReporter.ReportFault(firstFault, ErrorSeverity.General, forceDump: false);
                firstHoverTelemetryRecorded.TrySetResult();
            },
            onFlush: () => firstTelemetryFlushed.TrySetResult(true));
        var secondMetrics = new RecordingMetricSink();
        using var firstEventRegistration = firstTelemetry.AddEventSink(firstEvents);
        using var secondEventRegistration = secondTelemetry.AddEventSink(secondEvents);
        using var firstMetricRegistration = firstTelemetry.AddMetricSink(firstMetrics);
        using var secondMetricRegistration = secondTelemetry.AddMetricSink(secondMetrics);

        var firstDocumentUri = LoadProjectWithDocument(
            first.GetRequiredLspService<LanguageServerWorkspaceFactory>(),
            "FirstTelemetryServer");
        var hover = await first.ExecuteRequestAsync<HoverParams, Hover>(
            Methods.TextDocumentHoverName,
            new HoverParams
            {
                TextDocument = new TextDocumentIdentifier { DocumentUri = firstDocumentUri },
                Position = new Position(0, 6),
            },
            CancellationToken.None);

        // The RPC response can arrive before the request's telemetry scope is disposed.
        Assert.NotNull(hover);
        await firstHoverTelemetryRecorded.Task;
        Assert.Contains(firstMetrics.Measurements, IsHoverMeasurement);
        Assert.Contains((firstFault, ErrorSeverity.General, false), firstEvents.Faults);
        Assert.DoesNotContain(daemonEvents.Faults, fault => fault.Exception == firstFault);
        Assert.DoesNotContain(secondEvents.Faults, fault => fault.Exception == firstFault);

        var daemonEventsBeforeDisconnect = daemonEvents.Events.Length;
        await first.DisposeAsync();
        await Task.WhenAll(firstTelemetryFlushed.Task, daemonClientDisconnected.Task);

        // The second server may record late initialization metrics, but must not receive the first server's hover metrics.
        Assert.DoesNotContain(secondMetrics.Measurements, IsHoverMeasurement);

        // Disconnecting the first server flushes it, preserves the second, and attributes lifecycle telemetry to the daemon.
        Assert.Null(TelemetryReporterWrapper.GetSession(firstTelemetry));
        Assert.Equal(0, secondMetrics.FlushCount);
        Assert.Equal(daemonEventsBeforeDisconnect + 1, daemonEvents.Events.Length);
        Assert.Equal(FunctionId.VSCode_LanguageServer_Daemon_Client_Disconnected, daemonEvents.Events[^1]);
        Assert.DoesNotContain(FunctionId.VSCode_LanguageServer_Daemon_Client_Disconnected, firstEvents.Events);
        Assert.DoesNotContain(FunctionId.VSCode_LanguageServer_Daemon_Client_Disconnected, secondEvents.Events);

        static bool IsHoverMeasurement(RecordingMetricSink.Measurement measurement)
            => measurement.Tags.Any(tag => tag.Key == "method" && Equals(tag.Value, Methods.TextDocumentHoverName));

        static string GetDaemonSessionId(TelemetrySession telemetrySession)
        {
            Assert.True(telemetrySession.TryGetCommonPropertyValue(LanguageServerTelemetry.DaemonSessionIdPropertyName, out var daemonSessionId));
            return Assert.IsType<string>(daemonSessionId);
        }

        static string GetClientName(TelemetrySession telemetrySession)
        {
            Assert.True(telemetrySession.TryGetCommonPropertyValue(LanguageServerTelemetry.ClientNamePropertyName, out var clientName));
            return Assert.IsType<string>(clientName);
        }

        static string GetClientVersion(TelemetrySession telemetrySession)
        {
            Assert.True(telemetrySession.TryGetCommonPropertyValue(LanguageServerTelemetry.ClientVersionPropertyName, out var clientVersion));
            return Assert.IsType<string>(clientVersion);
        }
    }

    [Fact]
    public async Task Daemon_EachServerHasItsOwnCopilotSessionId()
    {
        var configuration = DefaultServerConfiguration with { IsDaemon = true, TelemetryLevel = "error" };
        await using var daemon = await CreateDaemonServerAsync(serverConfiguration: configuration);
        var firstId = Guid.NewGuid().ToString();
        var secondId = Guid.NewGuid().ToString();

        await using var first = await daemon.CreateClientAsync(copilotSessionId: firstId);
        await using var second = await daemon.CreateClientAsync(copilotSessionId: secondId);

        AssertCopilotSessionId(first, firstId);
        AssertCopilotSessionId(second, secondId);
        var daemonSession = Assert.IsType<TelemetrySession>(TelemetryReporterWrapper.GetSession(daemon.DaemonTelemetry));
        Assert.False(daemonSession.TryGetCommonPropertyValue(LanguageServerTelemetry.CopilotSessionIdPropertyName, out _));

        static void AssertCopilotSessionId(TestLspServer client, string expectedId)
        {
            var session = Assert.IsType<TelemetrySession>(TelemetryReporterWrapper.GetSession(client.GetRequiredLspService<RoslynTelemetry>()));
            Assert.True(session.TryGetCommonPropertyValue(LanguageServerTelemetry.CopilotSessionIdPropertyName, out var actualId));
            Assert.Equal(expectedId, Assert.IsType<string>(actualId));
        }
    }

    // Each connected client gets its own server with its own Host workspace. A project loaded into one server's
    // workspace must not be visible to the other server, and each server's registration service must track only
    // its own workspaces.
    [Fact]
    public async Task Daemon_EachServerLoadsProjectsInItsOwnWorkspace()
    {
        await using var daemon = await CreateDaemonServerAsync();
        await using var first = await daemon.CreateClientAsync();
        await using var second = await daemon.CreateClientAsync();

        var factory1 = first.GetRequiredLspService<LanguageServerWorkspaceFactory>();
        var factory2 = second.GetRequiredLspService<LanguageServerWorkspaceFactory>();

        // Each server has its own, distinct Host workspace instance.
        Assert.NotSame(factory1.HostWorkspace, factory2.HostWorkspace);

        // Load a distinct project into each server's Host workspace.
        LoadProject(factory1, "ProjectOne");
        LoadProject(factory2, "ProjectTwo");

        // Each server only sees its own project; loading into one server does not leak into the other.
        Assert.Contains(factory1.HostWorkspace.CurrentSolution.Projects, p => p.Name == "ProjectOne");
        Assert.DoesNotContain(factory1.HostWorkspace.CurrentSolution.Projects, p => p.Name == "ProjectTwo");
        Assert.Contains(factory2.HostWorkspace.CurrentSolution.Projects, p => p.Name == "ProjectTwo");
        Assert.DoesNotContain(factory2.HostWorkspace.CurrentSolution.Projects, p => p.Name == "ProjectOne");

        // Each server's registration service tracks its own Host workspace and not the other server's.
        var registrations1 = first.GetRequiredLspService<LspWorkspaceRegistrationService>().GetAllRegistrations();
        var registrations2 = second.GetRequiredLspService<LspWorkspaceRegistrationService>().GetAllRegistrations();
        Assert.Contains(factory1.HostWorkspace, registrations1);
        Assert.DoesNotContain(factory2.HostWorkspace, registrations1);
        Assert.Contains(factory2.HostWorkspace, registrations2);
        Assert.DoesNotContain(factory1.HostWorkspace, registrations2);
    }

    [Fact]
    public async Task Daemon_ClosingSolutionReleasesReferencesOnlyUsedByThatSolution()
    {
        var directory = TempRoot.CreateDirectory();
        var sharedPath = Path.Combine(directory.Path, "Shared.dll");
        var uniquePath = Path.Combine(directory.Path, "Unique.dll");
        File.Copy(typeof(object).Assembly.Location, sharedPath);
        File.Copy(typeof(Enumerable).Assembly.Location, uniquePath);

        await using var daemon = await CreateDaemonServerAsync();
        await using var closing = await daemon.CreateClientAsync();
        await using var survivor = await daemon.CreateClientAsync();
        var closingWorkspace = closing.GetRequiredLspService<LanguageServerWorkspaceFactory>().HostWorkspace;
        var survivorWorkspace = survivor.GetRequiredLspService<LanguageServerWorkspaceFactory>().HostWorkspace;
        CreateMetadataLifetimeReferences(closingWorkspace, survivorWorkspace, sharedPath, uniquePath,
            out var sharedReference,
            out var uniqueReference);

        ClearProjects(closingWorkspace);
        uniqueReference.AssertReleased();
        sharedReference.AssertHeld();

        // Keep reference creation in a separate stack frame so the GC can collect references after this returns.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void CreateMetadataLifetimeReferences(
            Workspace closingWorkspace,
            Workspace survivorWorkspace,
            string sharedPath,
            string uniquePath,
            out ObjectReference<PortableExecutableReference> sharedReference,
            out ObjectReference<PortableExecutableReference> uniqueReference)
        {
            var survivorSharedReference = survivorWorkspace.Services.GetRequiredService<IMetadataService>()
                .GetReference(sharedPath, MetadataReferenceProperties.Assembly);
            var closingMetadataService = closingWorkspace.Services.GetRequiredService<IMetadataService>();
            var closingSharedReference = closingMetadataService.GetReference(sharedPath, MetadataReferenceProperties.Assembly);
            var closingUniqueReference = closingMetadataService.GetReference(uniquePath, MetadataReferenceProperties.Assembly);

            Assert.Same(survivorSharedReference, closingSharedReference);

            AddProjectWithReferences(survivorWorkspace, "Survivor", [survivorSharedReference]);
            AddProjectWithReferences(closingWorkspace, "Closing", [closingSharedReference, closingUniqueReference]);

            sharedReference = ObjectReference.Create(survivorSharedReference);
            uniqueReference = ObjectReference.Create(closingUniqueReference);
        }
    }

    [Fact]
    public async Task Daemon_SharesGreenSyntaxTreesAcrossServers()
    {
        const string source = "class SharedSyntaxTree { }";

        await using var daemon = await CreateDaemonServerAsync();
        await using var second = await daemon.CreateClientAsync();

        var secondFactory = second.GetRequiredLspService<LanguageServerWorkspaceFactory>();
        var secondDocument = LoadProjectWithDocument(
            secondFactory,
            projectName: "Second",
            source,
            filePath: Path.Combine(TempPathUtilities.GetTempPath(), "second", $"{Guid.NewGuid():N}.cs"));

        SyntaxNode secondRoot;
        await using (var first = await daemon.CreateClientAsync())
        {
            var firstFactory = first.GetRequiredLspService<LanguageServerWorkspaceFactory>();
            var firstDocument = LoadProjectWithDocument(
                firstFactory,
                projectName: "First",
                source,
                filePath: Path.Combine(TempPathUtilities.GetTempPath(), "first", $"{Guid.NewGuid():N}.cs"));

            var firstTree = await firstDocument.GetSyntaxTreeAsync(CancellationToken.None);
            var secondTree = await secondDocument.GetSyntaxTreeAsync(CancellationToken.None);
            Assert.NotNull(firstTree);
            Assert.NotNull(secondTree);

            var firstRoot = await firstTree.GetRootAsync(CancellationToken.None);
            secondRoot = await secondTree.GetRootAsync(CancellationToken.None);

            Assert.NotSame(firstFactory.HostWorkspace, secondFactory.HostWorkspace);
            Assert.NotSame(firstTree, secondTree);
            Assert.NotSame(firstRoot, secondRoot);
            Assert.True(firstRoot.IsIncrementallyIdenticalTo(secondRoot));
            Assert.NotEqual(firstTree.FilePath, secondTree.FilePath);
            Assert.NotEqual(firstDocument.Id, secondDocument.Id);
        }

        await WaitForConditionAsync(() => daemon.GetStartedServers().Length == 1);

        await using var third = await daemon.CreateClientAsync();
        var thirdDocument = LoadProjectWithDocument(
            third.GetRequiredLspService<LanguageServerWorkspaceFactory>(),
            projectName: "Third",
            source,
            filePath: Path.Combine(TempPathUtilities.GetTempPath(), "third", $"{Guid.NewGuid():N}.cs"));
        var thirdTree = await thirdDocument.GetSyntaxTreeAsync(CancellationToken.None);
        Assert.NotNull(thirdTree);
        var thirdRoot = await thirdTree.GetRootAsync(CancellationToken.None);

        Assert.NotSame(secondRoot, thirdRoot);
        Assert.True(secondRoot.IsIncrementallyIdenticalTo(thirdRoot));
    }

    // If one client's server faults (e.g. the client process crashes and abruptly drops its connection), the daemon
    // tears down only that server. The daemon stays alive, the other client's server is untouched and still
    // functional, and the daemon keeps accepting new clients.
    [Fact]
    public async Task Daemon_OneClientCrashing_DoesNotAffectDaemonOrOtherClients()
    {
        await using var daemon = await CreateDaemonServerAsync();
        await using var survivor = await daemon.CreateClientAsync();
        await using var crashing = await daemon.CreateClientAsync();

        Assert.Equal(2, daemon.GetStartedServers().Length);

        // Simulate the second client process crashing: abruptly drop its transport with no clean LSP shutdown.
        await crashing.CrashAsync();

        // The daemon tears down only the crashed client's server and keeps running.
        await WaitForConditionAsync(() => daemon.GetStartedServers().Length == 1);
        Assert.False(daemon.DaemonExitTask.IsCompleted);

        // Load a document into the surviving server, then issue a real LSP request through the surviving client's
        // JSON-RPC connection. This verifies that the crash did not just leave the server object alive, but that its
        // request loop and response path are still functional.
        var survivorFactory = survivor.GetRequiredLspService<LanguageServerWorkspaceFactory>();
        var survivorDocumentUri = LoadProjectWithDocument(survivorFactory, "Survivor");
        var hover = await survivor.ExecuteRequestAsync<HoverParams, Hover>(
            Methods.TextDocumentHoverName,
            new HoverParams
            {
                TextDocument = new TextDocumentIdentifier { DocumentUri = survivorDocumentUri },
                Position = new Position(0, 6),
            },
            CancellationToken.None);

        Assert.NotNull(hover);
        Assert.Contains("Survivor", hover.Contents.Fourth.Value);

        // And the daemon still accepts brand-new clients.
        await using var late = await daemon.CreateClientAsync();
        Assert.NotNull(late.ServerCapabilities);
    }

    [Fact]
    public async Task Daemon_ShortKeepalive_DoesNotFireBeforeFirstConnectionOrWhileClientIsActive()
    {
        await using var daemon = await CreateDaemonServerAsync(keepAlive: TimeSpan.FromSeconds(1));

        // The configured keepalive is shorter than this delay, but the daemon uses its separate initial-connection
        // timeout after signaling readiness.
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(daemon.DaemonExitTask.IsCompleted);

        await using (var client = await daemon.CreateClientAsync())
        {
            Assert.NotNull(client.ServerCapabilities);
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(daemon.DaemonExitTask.IsCompleted);
        }

        await daemon.DaemonExitTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(daemon.IsRunning);
    }

    [Fact]
    public async Task Daemon_AcceptedConnection_WinsRaceWithInitialTimeout()
    {
        await using var daemon = await CreateDaemonServerAsync(
            keepAlive: TimeSpan.Zero,
            initialConnectionTimeout: Timeout.InfiniteTimeSpan);
        using var connectionAccepted = new ManualResetEventSlim();
        using var releaseConnection = new ManualResetEventSlim();
        var sourceAccessor = daemon.GetConnectionSourceTestAccessor();
        sourceAccessor.OnConnectionAccepted = () =>
        {
            connectionAccepted.Set();
            releaseConnection.Wait();
        };

        try
        {
            var clientTask = daemon.CreateClientAsync();
            connectionAccepted.Wait(TestContext.Current.CancellationToken);
            sourceAccessor.TriggerTimeout();
            Assert.True(sourceAccessor.HasTimedOut);

            releaseConnection.Set();
            await using (var client = await clientTask)
            {
                Assert.NotNull(client.ServerCapabilities);
                Assert.False(sourceAccessor.HasTimedOut);
                Assert.False(daemon.DaemonExitTask.IsCompleted);
            }

            await daemon.DaemonExitTask;
            Assert.False(daemon.IsRunning);
        }
        finally
        {
            sourceAccessor.OnConnectionAccepted = null;
            releaseConnection.Set();
        }
    }

    [Fact]
    public async Task Daemon_ZeroKeepalive_ExitsImmediatelyAfterFirstClientDisconnects()
    {
        await using var daemon = await CreateDaemonServerAsync(keepAlive: TimeSpan.Zero);

        await using (var client = await daemon.CreateClientAsync())
        {
            Assert.NotNull(client.ServerCapabilities);
        }

        await daemon.DaemonExitTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(daemon.IsRunning);
    }

    [Fact]
    public async Task Daemon_StartupFailure_DaemonSurvivesAndContinuesAccepting()
    {
        await using var daemon = await CreateDaemonServerAsync();

        var startAttempts = 0;
        daemon.GetConnectionManagerTestAccessor().OnBeforeStartServer = () =>
        {
            if (Interlocked.Increment(ref startAttempts) == 1)
                throw new InvalidOperationException("Simulated startup failure for test.");
        };

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var failedClient = await daemon.CreateClientAsync();
        });

        await WaitForConditionAsync(() => startAttempts >= 1);
        Assert.False(daemon.DaemonExitTask.IsCompleted);

        daemon.GetConnectionManagerTestAccessor().OnBeforeStartServer = null;
        await using var client = await daemon.CreateClientAsync();
        Assert.NotNull(client.ServerCapabilities);
    }

    [Fact]
    public async Task Daemon_StalledHandshake_DoesNotBlockOtherClients()
    {
        await using var daemon = await CreateDaemonServerAsync();
        var daemonEvents = new RecordingEventSink();
        using var eventRegistration = daemon.DaemonTelemetry.AddEventSink(daemonEvents);
        var connectionAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceAccessor = daemon.GetConnectionSourceTestAccessor();
        sourceAccessor.OnConnectionAccepted = () => connectionAccepted.TrySetResult();

        using var stalledClient = NamedPipeUtil.CreateClient(
            serverName: ".",
            daemon.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        await stalledClient.ConnectAsync(TestContext.Current.CancellationToken);
        await connectionAccepted.Task;
        sourceAccessor.OnConnectionAccepted = null;

        // Declare a one-byte session ID but leave its payload unwritten.
        await stalledClient.WriteAsync(new byte[] { 1, 0, 0, 0 }, CancellationToken.None);
        await using var client = await daemon.CreateClientAsync();
        Assert.NotNull(client.ServerCapabilities);
        Assert.Single(daemon.GetStartedServers());
        Assert.DoesNotContain(FunctionId.VSCode_LanguageServer_Daemon_Client_Disconnected, daemonEvents.Events);
    }

    [Fact]
    public async Task Daemon_SlowServerStartup_DoesNotBlockAcceptingNextConnection()
    {
        await using var daemon = await CreateDaemonServerAsync();
        using var firstStartEntered = new ManualResetEventSlim();
        using var releaseFirstStart = new ManualResetEventSlim();

        var startAttempts = 0;
        daemon.GetConnectionManagerTestAccessor().OnBeforeStartServer = () =>
        {
            if (Interlocked.Increment(ref startAttempts) == 1)
            {
                firstStartEntered.Set();
                releaseFirstStart.Wait();
            }
        };

        using var firstClient = NamedPipeUtil.CreateClient(
            serverName: ".",
            daemon.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        try
        {
            await firstClient.ConnectAsync(timeout: 30_000, cancellationToken: TestContext.Current.CancellationToken);
            DaemonHandshake.Write(firstClient, copilotSessionId: null);
            Assert.True(firstStartEntered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            await using var secondClient = await daemon.CreateClientAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.NotNull(secondClient.ServerCapabilities);
        }
        finally
        {
            daemon.GetConnectionManagerTestAccessor().OnBeforeStartServer = null;
            releaseFirstStart.Set();
        }
    }

    private static void LoadProject(LanguageServerWorkspaceFactory workspaceFactory, string projectName)
        => workspaceFactory.HostWorkspace.SetCurrentSolution(
            solution => solution.AddProject(projectName, projectName, LanguageNames.CSharp).Solution,
            WorkspaceChangeKind.ProjectAdded);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClearProjects(Workspace workspace)
        => workspace.SetCurrentSolution(
            solution => solution.RemoveProject(solution.Projects.Single().Id),
            WorkspaceChangeKind.SolutionCleared);

    private static void AddProjectWithReferences(
        Workspace workspace,
        string projectName,
        IReadOnlyList<MetadataReference> references)
        => workspace.SetCurrentSolution(
            solution => solution
                .AddProject(projectName, projectName, LanguageNames.CSharp)
                .AddMetadataReferences(references)
                .Solution,
            WorkspaceChangeKind.ProjectAdded);

    private static DocumentUri LoadProjectWithDocument(LanguageServerWorkspaceFactory workspaceFactory, string typeName)
    {
        var filePath = Path.Combine(TempPathUtilities.GetTempPath(), $"{Guid.NewGuid():N}.cs");
        workspaceFactory.HostWorkspace.SetCurrentSolution(
            solution => solution
                .AddProject(typeName, typeName, LanguageNames.CSharp)
                .AddDocument(Path.GetFileName(filePath), SourceText.From($"class {typeName} {{ }}"), filePath: filePath)
                .Project.Solution,
            WorkspaceChangeKind.ProjectAdded);

        return ProtocolConversions.CreateAbsoluteDocumentUri(filePath);
    }

    private static Document LoadProjectWithDocument(
        LanguageServerWorkspaceFactory workspaceFactory,
        string projectName,
        string source,
        string filePath)
    {
        workspaceFactory.HostWorkspace.SetCurrentSolution(
            solution => solution
                .AddProject(projectName, projectName, LanguageNames.CSharp)
                .AddDocument(Path.GetFileName(filePath), SourceText.From(source), filePath: filePath)
                .Project.Solution,
            WorkspaceChangeKind.ProjectAdded);

        return workspaceFactory.HostWorkspace.CurrentSolution.Projects.Single().Documents.Single();
    }
}
