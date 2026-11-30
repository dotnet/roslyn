// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Contracts.EditAndContinue;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.ErrorReporting;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.EditAndContinue;

/// <summary>
/// Implementation of a brokered service available in Visual Studio in-proc container and in DevKit.
/// Created via <see cref="ManagedHotReloadLanguageServiceFactory"/>.
/// </summary>
internal sealed class ManagedHotReloadLanguageServiceImpl(
    EditAndContinueSessionState sessionState,
    IHostWorkspaceProvider workspaceProvider,
    IManagedHotReloadService debuggerService,
    ISolutionSnapshotProvider solutionSnapshotProvider,
    PdbMatchingSourceTextProvider sourceTextProvider,
    IActiveStatementTrackingController activeStatementTrackingController,
    IEditAndContinueLogReporter logReporter,
    IDiagnosticsRefresher diagnosticRefresher) : IManagedHotReloadLanguageService3, IEditAndContinueSolutionProvider
{
    private sealed class NoSessionException : InvalidOperationException
    {
        public NoSessionException()
            : base("Internal error: no session.")
        {
            // unique enough HResult to distinguish from other exceptions
            HResult = unchecked((int)0x801315087);
        }
    }

    private bool _disabled;
    private DebuggingSessionProxy? _debuggingSession;

    private Solution? _pendingUpdatedSolution;

    private Solution? CommittedSolution
    {
        get;
        set
        {
            field = value;

            if (value != null)
            {
                SolutionCommitted?.Invoke(value);
            }
        }
    }

    public event Action<Solution>? SolutionCommitted;

    private DebuggingSessionProxy GetDebuggingSession()
        => _debuggingSession ?? throw new NoSessionException();

    private void Disable(Exception e)
        => Disable(e.ToString());

    private void Disable(string message)
    {
        _disabled = true;
        logReporter.Report(message, LogMessageSeverity.Error);
        logReporter.Report(FeaturesResources.Hot_Reload_has_been_disabled, LogMessageSeverity.Info);
    }

    private void UpdateApplyChangesDiagnostics(ImmutableArray<DiagnosticData> diagnostics)
    {
        sessionState.ApplyChangesDiagnostics = diagnostics;
        diagnosticRefresher.RequestWorkspaceRefresh();
    }

    /// <summary>
    /// Called by the debugger when a debugging session starts and managed debugging is being used.
    /// </summary>
    public async ValueTask StartSessionAsync(CancellationToken cancellationToken)
    {
        sessionState.IsSessionActive = true;

        // Reset the disabled flag so that a previous session's failure does not permanently
        // disable Hot Reload for subsequent sessions. Any exception that caused _disabled to be
        // set is a product bug, but resetting here gives the user a chance to try again after
        // restarting the debug session, instead of having to restart the Roslyn process.
        _disabled = false;

        try
        {
            // Activate listener before capturing the current solution snapshot,
            // so that we don't miss any pertinent workspace update events.
            sourceTextProvider.Activate();

            var currentSolution = await solutionSnapshotProvider.GetCurrentSolutionAsync(cancellationToken).ConfigureAwait(false);
            CommittedSolution = currentSolution;

            sourceTextProvider.SetBaseline(currentSolution);

            var proxy = new RemoteEditAndContinueServiceProxy(currentSolution.Services);

            var debuggingSession = await proxy.StartDebuggingSessionAsync(
                currentSolution,
                debuggerService,
                sourceTextProvider,
                reportDiagnostics: true,
                cancellationToken).ConfigureAwait(false);

            if (debuggingSession == null)
            {
                Disable(FeaturesResources.Internal_error_Failed_to_start_a_debugging_session);
                return;
            }

            _debuggingSession = debuggingSession;
        }
        catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e, cancellationToken))
        {
            // the service failed, error has been reported - disable further operations
            Disable(e);
        }
    }

    public ValueTask EnterBreakStateAsync(CancellationToken cancellationToken)
        => BreakStateOrCapabilitiesChangedAsync(inBreakState: true, cancellationToken);

    public ValueTask ExitBreakStateAsync(CancellationToken cancellationToken)
        => BreakStateOrCapabilitiesChangedAsync(inBreakState: false, cancellationToken);

    public ValueTask OnCapabilitiesChangedAsync(CancellationToken cancellationToken)
        => BreakStateOrCapabilitiesChangedAsync(inBreakState: null, cancellationToken);

    private async ValueTask BreakStateOrCapabilitiesChangedAsync(bool? inBreakState, CancellationToken cancellationToken)
    {
        if (_disabled)
        {
            return;
        }

        try
        {
            var session = GetDebuggingSession();
            var solution = (inBreakState == true) ? await solutionSnapshotProvider.GetCurrentSolutionAsync(cancellationToken).ConfigureAwait(false) : null;

            await session.BreakStateOrCapabilitiesChangedAsync(inBreakState, cancellationToken).ConfigureAwait(false);

            if (inBreakState == false)
            {
                activeStatementTrackingController.EndTracking();
            }
            else if (inBreakState == true)
            {
                // Start tracking after we entered break state so that break-state session is active.
                // This is potentially costly operation as source generators might get invoked in OOP
                // to determine the spans of all active statements.
                // We start the operation but do not wait for it to complete.
                // The tracking session is cancelled when we exit the break state.

                Contract.ThrowIfNull(solution);
                activeStatementTrackingController.StartTracking(solution, session);
            }
        }
        catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e, cancellationToken))
        {
            Disable(e);
        }

        // clear diagnostics reported previously:
        UpdateApplyChangesDiagnostics([]);
    }

    public async ValueTask CommitUpdatesAsync(CancellationToken cancellationToken)
    {
        if (_disabled)
        {
            return;
        }

        var committedSolution = Interlocked.Exchange(ref _pendingUpdatedSolution, null);
        Contract.ThrowIfNull(committedSolution);

        CommittedSolution = committedSolution;

        try
        {
            await GetDebuggingSession().CommitSolutionUpdateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e, cancellationToken))
        {
        }

        workspaceProvider.Workspace.EnqueueUpdateSourceGeneratorVersion(projectId: null, forceRegeneration: false);
    }

    public async ValueTask DiscardUpdatesAsync(CancellationToken cancellationToken)
    {
        if (_disabled)
        {
            return;
        }

        Contract.ThrowIfNull(Interlocked.Exchange(ref _pendingUpdatedSolution, null));

        try
        {
            await GetDebuggingSession().DiscardSolutionUpdateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e, cancellationToken))
        {
        }
    }

    [Obsolete]
    public ValueTask UpdateBaselinesAsync(ImmutableArray<string> projectPaths, CancellationToken cancellationToken)
        => throw new NotImplementedException();

    public async ValueTask EndSessionAsync(CancellationToken cancellationToken)
    {
        sessionState.IsSessionActive = false;

        if (!_disabled)
        {
            try
            {
                await GetDebuggingSession().EndDebuggingSessionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e, cancellationToken))
            {
                Disable(e);
            }
        }

        // clear diagnostics reported previously:
        UpdateApplyChangesDiagnostics([]);

        sourceTextProvider.Deactivate();
        _debuggingSession = null;
        CommittedSolution = null;
        _pendingUpdatedSolution = null;
    }

    /// <summary>
    /// Returns true if any changes have been made to the source since the last changes had been applied.
    /// For performance reasons it only implements a heuristic and may return both false positives and false negatives.
    /// If the result is a false negative the debugger will not apply the changes unless the user explicitly triggers apply change command.
    /// The background diagnostic analysis will still report rude edits for these ignored changes. It may also happen that these rude edits 
    /// will disappear once the debuggee is resumed - if they are caused by presence of active statements around the change.
    /// If the result is a false positive the debugger attempts to apply the changes, which will result in a delay but will correctly end up
    /// with no actual deltas to be applied.
    /// 
    /// If <paramref name="sourceFilePath"/> is specified checks for changes only in a document of the given path.
    /// This is not supported (returns false) for source-generated documents.
    /// </summary>
    public async ValueTask<bool> HasChangesAsync(string? sourceFilePath, CancellationToken cancellationToken)
    {
        try
        {
            var debuggingSession = _debuggingSession;
            if (debuggingSession == null)
            {
                return false;
            }

            Contract.ThrowIfNull(CommittedSolution);
            var oldSolution = CommittedSolution;
            var newSolution = await solutionSnapshotProvider.GetCurrentSolutionAsync(cancellationToken).ConfigureAwait(false);

            return (sourceFilePath != null)
                ? await EditSession.HasChangesAsync(oldSolution, newSolution, sourceFilePath, cancellationToken).ConfigureAwait(false)
                : await EditSession.HasChangesAsync(oldSolution, newSolution, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e, cancellationToken))
        {
            return true;
        }
    }

    [Obsolete]
    public ValueTask<ManagedHotReloadUpdates> GetUpdatesAsync(CancellationToken cancellationToken)
        => throw new NotImplementedException();

    [Obsolete]
    public ValueTask<ManagedHotReloadUpdates> GetUpdatesAsync(ImmutableArray<string> runningProjects, CancellationToken cancellationToken)
    {
        // StreamJsonRpc may use this overload when the method is invoked with empty parameters. Call the new implementation instead.

        if (!runningProjects.IsEmpty)
            throw new NotImplementedException();

        return GetUpdatesAsync(ImmutableArray<RunningProjectInfo>.Empty, cancellationToken);
    }

    public async ValueTask<ManagedHotReloadUpdates> GetUpdatesAsync(ImmutableArray<RunningProjectInfo> runningProjects, CancellationToken cancellationToken)
    {
        if (_disabled)
        {
            return new ManagedHotReloadUpdates()
            {
                Updates = [],
                Diagnostics = [],
                ProjectsToRebuild = [],
                ProjectsToRestart = [],
                HasPendingUpdates = false
            };
        }

        var solution = await solutionSnapshotProvider.GetCurrentSolutionAsync(cancellationToken).ConfigureAwait(false);
        var activeStatementSpanProvider = activeStatementTrackingController.GetSpanProvider(solution);
        var runningProjectOptions = runningProjects.ToRunningProjectOptions(solution, static info => (info.ProjectInstanceId.ProjectFilePath, info.ProjectInstanceId.TargetFramework, info.RestartAutomatically));

        var result = await GetDebuggingSession().EmitSolutionUpdateAsync(solution, runningProjectOptions, activeStatementSpanProvider, cancellationToken).ConfigureAwait(false);

        switch (result.SolutionAction)
        {
            case SolutionAction.PendingUpdate:
                // The debugger will call Commit/Discard on the solution
                // based on whether the updates will be applied successfully or not.
                _pendingUpdatedSolution = solution;
                break;

            case SolutionAction.Committed:
                // No significant changes have been made.
                // Commit the solution to apply any changes in comments that do not generate updates.
                CommittedSolution = solution;
                break;
        }

        ArrayBuilder<DiagnosticData>? applyChangesDiagnostics = null;
        foreach (var diagnostic in result.Diagnostics)
        {
            // Report warnings and errors that are not reported when analyzing documents or are reported for deleted documents.

            if (diagnostic.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            {
                continue;
            }

            if ((!EditAndContinueDiagnosticDescriptors.IsRudeEdit(diagnostic.Id)) ||
                await solution.GetDocumentAsync(diagnostic.DocumentId, includeSourceGenerated: true, cancellationToken).ConfigureAwait(false) == null)
            {
                applyChangesDiagnostics ??= ArrayBuilder<DiagnosticData>.GetInstance();
                applyChangesDiagnostics.Add(diagnostic);
            }
        }

        UpdateApplyChangesDiagnostics(applyChangesDiagnostics.ToImmutableOrEmptyAndFree());

        return new ManagedHotReloadUpdates()
        {
            Updates = result.ModuleUpdates.Updates,
            Diagnostics = result.GetAllDiagnostics(),
            ProjectsToRebuild = ToProjectIntanceIds(result.ProjectsToRebuild),
            ProjectsToRestart = ToProjectIntanceIds(result.ProjectsToRestart.Keys),
            HasPendingUpdates = result.SolutionAction == SolutionAction.PendingUpdate
        };

        ImmutableArray<ProjectInstanceId> ToProjectIntanceIds(IEnumerable<ProjectId> ids)
            => ids.SelectAsArray(id =>
            {
                var project = solution.GetRequiredProject(id);
                return new ProjectInstanceId(project.FilePath!, project.State.NameAndFlavor.flavor ?? "");
            });
    }

    internal TestAccessor GetTestAccessor()
        => new(this);

    internal readonly struct TestAccessor(ManagedHotReloadLanguageServiceImpl instance)
    {
        public Solution? PendingUpdatedSolution => instance._pendingUpdatedSolution;
        public Solution? CommittedSolution => instance.CommittedSolution;
    }
}
