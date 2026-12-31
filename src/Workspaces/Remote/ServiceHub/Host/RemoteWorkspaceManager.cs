// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Remote.Host;
using Microsoft.CodeAnalysis.Shared.TestHooks;
using Microsoft.ServiceHub.Framework;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.Remote;

/// <summary>
/// Manages remote workspaces. Currently supports only a single, primary workspace of kind <see
/// cref="WorkspaceKind.RemoteWorkspace"/>. In future it should support workspaces of all kinds.
/// </summary>
internal class RemoteWorkspaceManager
{
    [Obsolete($"Use {nameof(GetDefaultAsync)} overloads that take a {nameof(TraceSource)} instead.")]
    internal static readonly TraceSource NoOpTraceLogger = new(nameof(NoOpTraceLogger), SourceLevels.Off);

    /// <summary>
    /// Default workspace manager used by the product. Tests may specify a custom <see
    /// cref="RemoteWorkspaceManager"/> in order to override workspace services.
    /// </summary>
    private static RemoteWorkspaceManager? s_default;
    private static readonly SemaphoreSlim s_defaultGate = new(initialCount: 1);

    /// <summary>
    /// Gets the default workspace manager for callers that aren't given a service broker, using the one registered by
    /// the first service created in this process.
    /// </summary>
    internal static ValueTask<RemoteWorkspaceManager> GetDefaultAsync(CancellationToken cancellationToken)
    {
        if (s_default is { } manager)
            return new(manager);

#pragma warning disable CS0618 // Type or member is obsolete: this is the path it exists for.
        return GetDefaultAsync(RemoteServiceBrokerProvider.ServiceBroker, NoOpTraceLogger, cancellationToken);
#pragma warning restore CS0618
    }

    /// <summary>
    /// Gets the default workspace manager, initializing the remote host the first time it is needed with settings
    /// requested from the client through <paramref name="serviceBroker"/>. If initialization fails, the next call
    /// tries again.
    /// </summary>
    internal static ValueTask<RemoteWorkspaceManager> GetDefaultAsync(IServiceBroker serviceBroker, TraceSource traceLogger, CancellationToken cancellationToken)
        => GetDefaultAsync(cancellationToken => GetRemoteHostSettingsAsync(serviceBroker, cancellationToken), traceLogger, cancellationToken);

    /// <inheritdoc cref="GetDefaultAsync(IServiceBroker, TraceSource, CancellationToken)"/>
    internal static ValueTask<RemoteWorkspaceManager> GetDefaultAsync(ServiceBrokerClient serviceBrokerClient, TraceSource traceLogger, CancellationToken cancellationToken)
        => GetDefaultAsync(cancellationToken => GetRemoteHostSettingsAsync(serviceBrokerClient, cancellationToken), traceLogger, cancellationToken);

    internal static async ValueTask<RemoteWorkspaceManager> GetDefaultAsync(
        Func<CancellationToken, ValueTask<RemoteHostSettings>> getSettingsAsync,
        TraceSource traceLogger,
        CancellationToken cancellationToken)
    {
        if (s_default is { } existingManager)
            return existingManager;

        using (await s_defaultGate.DisposableWaitAsync(cancellationToken).ConfigureAwait(false))
        {
            if (s_default is { } manager)
                return manager;

            var settings = await getSettingsAsync(cancellationToken).ConfigureAwait(false);
            s_default = await CreateAsync(settings, traceLogger).ConfigureAwait(false);
            return s_default;
        }
    }

    private static async Task<RemoteWorkspaceManager> CreateAsync(
        RemoteHostSettings settings,
        TraceSource traceLogger)
    {
        // Don't pass cancellation to the MEF creation -- at this point there's no reason in cancelling since the next request will
        // just start all over again
        var (exportProvider, mefCompositionErrors) = await RemoteExportProviderBuilder.CreateAsync(settings.MefCacheDirectory, traceLogger, CancellationToken.None).ConfigureAwait(false);
        var workspace = new RemoteWorkspace(VisualStudioMefHostServices.Create(exportProvider));
        var workspaceManager = new RemoteWorkspaceManager(CreateAssetCache, workspace, mefCompositionErrors);

        var configurationService = (RemoteWorkspaceConfigurationService)workspace.Services.GetRequiredService<IWorkspaceConfigurationService>();
        configurationService.InitializeOptions(settings.WorkspaceConfigurationOptions);
        AsynchronousOperationListenerProvider.Enable(settings.AsynchronousOperationListenerEnabled, settings.AsynchronousOperationListenerDiagnosticsEnabled);

        return workspaceManager;
    }

    /// <summary>
    /// Creates the solution asset cache used by the remote workspace.
    /// </summary>
    /// <remarks>
    /// The general thinking behind these timings is that we don't want to be too aggressive constantly waking up
    /// and cleaning purging items from the cache.  But we also don't want to wait an excessive amount of time,
    /// allowing it to get too full.
    /// <para>
    /// Also note that the asset cache will not remove items associated with the <see
    /// cref="Workspace.CurrentSolution"/> of the workspace it is created against (as well as any recent in-flight
    /// solutions).  This ensures that the assets associated with the solution that most closely corresponds to what
    /// the user is working with will stay pinned on the remote side and not get purged just because the user
    /// stopped interactive for a while.  This ensures the next sync (which likely overlaps heavily with the current
    /// solution) will not force the same assets to be resent.
    /// </para>
    /// <list type="bullet">
    /// <item>CleanupInterval=30s gives what feels to be a reasonable non-aggressive amount of time to let the cache
    /// do its job, while also making sure several times a minute it is scanned for things that can be
    /// dropped.</item>
    /// <item>PurgeAfter=1m effectively states that an item will be dumped from the cache if not used in the last
    /// minute.  This seems reasonable for keeping around all the parts of the current solutions in use, while
    /// allowing values from the past, or values removed from the solution to not persist too long.</item>
    /// <item>GcAfter=1m means that we'll force some GCs to happen after that amount of time of *non-activity*.  In
    /// other words, as long as OOP is being touched for operations, we will avoid doing the GCs.
    /// </item>
    /// </list>
    /// </remarks>
    private static SolutionAssetCache CreateAssetCache(RemoteWorkspace workspace)
        => new(workspace, cleanupInterval: TimeSpan.FromSeconds(30), purgeAfter: TimeSpan.FromMinutes(1));

    private static async ValueTask<RemoteHostSettings> GetRemoteHostSettingsAsync(IServiceBroker serviceBroker, CancellationToken cancellationToken)
    {
#pragma warning disable ISB001 // Dispose of proxies - disposed below
        var provider = await serviceBroker.GetProxyAsync<IRemoteHostSettingsProvider>(RemoteHostSettingsProvider.ServiceDescriptor, cancellationToken).ConfigureAwait(false);
#pragma warning restore ISB001

        using ((IDisposable?)provider)
        {
            Contract.ThrowIfNull(provider, $"Unable to get {RemoteHostSettingsProvider.ServiceDescriptor.Moniker} from the client.");
            return await provider.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<RemoteHostSettings> GetRemoteHostSettingsAsync(ServiceBrokerClient serviceBrokerClient, CancellationToken cancellationToken)
    {
        using var rental = await serviceBrokerClient.GetProxyAsync<IRemoteHostSettingsProvider>(RemoteHostSettingsProvider.ServiceDescriptor, cancellationToken).ConfigureAwait(false);
        Contract.ThrowIfNull(rental.Proxy, $"Unable to get {RemoteHostSettingsProvider.ServiceDescriptor.Moniker} from the client.");
        return await rental.Proxy.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
    }

    private readonly RemoteWorkspace _workspace;
    internal readonly SolutionAssetCache SolutionAssetCache;

    public RemoteWorkspaceManager(
        Func<RemoteWorkspace, SolutionAssetCache> createAssetCache,
        RemoteWorkspace workspace,
        string? mefCompositionErrors)
    {
        _workspace = workspace;
        SolutionAssetCache = createAssetCache(workspace);
        MefCompositionErrors = mefCompositionErrors;
    }

    // Retain these errors on the workspace manager for memory-dump analysis.
    internal string? MefCompositionErrors { get; }

    public RemoteWorkspace GetWorkspace() => _workspace;

    /// <summary>
    /// Not ideal that we exposing the workspace solution, while not ensuring it stays alive for other calls using
    /// the same <paramref name="solutionChecksum"/>). However, this is used by Pythia/Razor/UnitTesting which all
    /// assume they can get that solution instance and use as desired by them.
    /// </summary>
    [Obsolete("Use RunServiceAsync (that is passed a Solution) instead", error: false)]
    public async ValueTask<Solution> GetSolutionAsync(ServiceBrokerClient client, Checksum solutionChecksum, CancellationToken cancellationToken)
    {
        var assetSource = new SolutionAssetSource(client);
        var workspace = GetWorkspace();
        var assetProvider = workspace.CreateAssetProvider(solutionChecksum, SolutionAssetCache, assetSource);

        var (solution, _) = await workspace.RunWithSolutionAsync(
            assetProvider,
            solutionChecksum,
            static async _ => false,
            cancellationToken).ConfigureAwait(false);

        return solution;
    }

    public async ValueTask<T> RunServiceAsync<T>(
        ServiceBrokerClient client,
        Checksum solutionChecksum,
        Func<Solution, ValueTask<T>> implementation,
        CancellationToken cancellationToken)
    {
        var assetSource = new SolutionAssetSource(client);
        var workspace = GetWorkspace();
        var assetProvider = workspace.CreateAssetProvider(solutionChecksum, SolutionAssetCache, assetSource);

        var (_, result) = await workspace.RunWithSolutionAsync(
            assetProvider,
            solutionChecksum,
            implementation,
            cancellationToken).ConfigureAwait(false);

        return result;
    }
}
