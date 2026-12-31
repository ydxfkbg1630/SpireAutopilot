using System.Diagnostics;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal static partial class SolverController
{
    // A single retry per unchanged root covers a transient native phase or queued input.
    // Weak ownership releases the retry mark with its combat, also after a load or abort.
    private sealed class HexRetry { internal LiveCombatStamp? Last; }
    private static readonly ConditionalWeakTable<CombatState, HexRetry> HexRetries = new();

    private static bool IsSoloHexTurn(CombatState state, int turn) =>
        !IsMultiplayerSession && state.Players.Count == 1 && !_solverDisabled &&
        !_combat.AutomaticSearchPaused && ReferenceEquals(_combat.State, state) &&
        CombatManager.Instance.IsInProgress && !CombatManager.Instance.IsOverOrEnding &&
        IsSamePlayableTurn(state, turn) && LocalContext.GetMe(state) is { Creature.IsAlive: true };

    private static void RefreshHexRoute(NGame host, CombatState state, int turn, bool deployWhenReady)
    {
        CancelDeferredSearch();
        var cancellation = _deferredSearchCts = new CancellationTokenSource();
        int requestId = ++_deferredSearchId;
        int generation = Volatile.Read(ref _combatLifecycleGeneration);
        PendingDeferredSearchReleases.RemoveAll(static t => t.IsCompleted);
        var operation = WaitForHexTurn();
        PendingDeferredSearchReleases.Add(operation);
        TaskHelper.RunSafely(operation);

        async Task WaitForHexTurn()
        {
            // ProcessFrame resumes on the game thread. Keep ownership across the
            // animation, including a paused run, and drop old turns before re-entry.
            try
            {
                while (true)
                {
                    await host.ToSignal(host.GetTree(), Godot.SceneTree.SignalName.ProcessFrame);
                    if (cancellation.IsCancellationRequested || requestId != _deferredSearchId ||
                        !ReferenceEquals(_deferredSearchCts, cancellation) ||
                        generation != Volatile.Read(ref _combatLifecycleGeneration) ||
                        !IsSoloHexTurn(state, turn) || IsDeploying || _search != null)
                        return;
                    if (RunManager.Instance.IsPaused || CombatManager.Instance.PlayerActionsDisabled ||
                        !RunManager.Instance.ActionQueueSet.IsEmpty ||
                        RunManager.Instance.ActionExecutor.CurrentlyRunningAction != null ||
                        !RunManager.Instance.ActionExecutor.FinishedExecutingActions().IsCompleted)
                        continue;
                    _deferredSearchCts = null;
                    RequestSearch(host, state, SearchReason.DeploymentDrift, deployWhenReady);
                    return;
                }
            }
            finally
            {
                if (ReferenceEquals(_deferredSearchCts, cancellation)) _deferredSearchCts = null;
                cancellation.Dispose();
            }
        }
    }

    private static void RequestHexRoute(NGame host, CombatState state, int turn, ReplanCause cause,
        bool deployWhenReady, long inputSequence)
    {
        if (IsMultiplayerSession || state.Players.Count != 1) return;
        CancelSearch();
        _combat.LatestResult = _combat.ContinuationSource = null;
        _combat.LatestStamp = null;
        _combat.PendingCompleteProjectionBaseline = null;
        _combat.State = state;
        LastCompletedResultForTesting = null;
        LastSearchFailureForTesting = null;
        if (!IsSoloHexTurn(state, turn)) return;
        if (RunManager.Instance.IsPaused || !RunManager.Instance.ActionQueueSet.IsEmpty)
        {
            RefreshHexRoute(host, state, turn, deployWhenReady);
            return;
        }
        var started = Stopwatch.GetTimestamp();
        var stamp = LiveCombatStamp.Capture(state);
        var search = new SolverSearchSession(++_nextSearchGeneration, state, stamp, deployWhenReady)
        {
            StartTurnNumber = turn, ReplanCause = cause, RootCaptureInputSequence = inputSequence
        };
        Func<CancellationToken, HexMove> run;
        HexMove? cached;
        try { run = HexSimulation.Prepare(state, out cached, search.Cancellation.Token); }
        catch (Exception failure)
        {
            search.Cancellation.Cancel();
            DisposeSearchCancellationOnce(search);
            HandleHexFailure(host, state, turn, stamp, deployWhenReady, failure, "capture");
            return;
        }
        _search = search;
        if (cached == null)
        {
            _combat.SearchesStarted++;
            _combat.ReplanCounts[cause] = _combat.ReplanCounts.GetValueOrDefault(cause) + 1;
            RunStatistics.Activity(state);
            SolverOverlay.ShowSearching(host, turn, deployWhenReady, ReviewedWorldlinesTotal,
                PotionRewardOutlook.None, BattleDamageTracker.Observe(state));
        }
        var token = search.Cancellation.Token;
        var task = cached != null ? Task.FromResult(cached) : Task.Run(() => run(token), token);
        search.WorkerCompletion = task;
        var tracking = UnattendedAsyncActivityTracker.IsRequestActive ? UnattendedAsyncActivityTracker.BeginActivity() : null;
        task.ContinueWith(done =>
        {
            SolverDispatcher.Post(() =>
            {
                try { CompleteHexRoute(host, search, done, started); }
                finally
                {
                    search.CallbackCompletion.TrySetResult();
                    DisposeSearchCancellationOnce(search);
                    tracking?.Dispose();
                }
            });
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        search.CallbackScheduled = true;
    }

    private static void CompleteHexRoute(NGame host, SolverSearchSession search, Task<HexMove> task, long started)
    {
        AssertMainThread();
        if (task.IsFaulted) _ = task.Exception;
        if (!ReferenceEquals(_search, search)) return;
        _search = null;
        var state = search.State;
        if (task.IsCanceled || search.Cancellation.IsCancellationRequested || !IsSoloHexTurn(state, search.StartTurnNumber)) return;
        try
        {
            var executor = RunManager.Instance.ActionExecutor;
            if (RunManager.Instance.IsPaused || !RunManager.Instance.ActionQueueSet.IsEmpty ||
                search.PlayerInputObserved || executor.CurrentlyRunningAction != null ||
                !executor.FinishedExecutingActions().IsCompleted || !CanSolve(state, out _) ||
                LiveCombatStamp.Capture(state) != search.Stamp)
            {
                Entry.Logger.Info($"[CombatSolver/Hex] STALE turn={search.StartTurnNumber}");
                RecordSearchResultStale(search);
                RefreshHexRoute(host, state, search.StartTurnNumber, search.DeployWhenReady && !search.PlayerInputObserved);
                return;
            }

            var move = task.GetAwaiter().GetResult();
            var step = HexRouteStep.Create(search, move, Stopwatch.GetElapsedTime(started));
            var result = step.Result;
            HexRetries.Remove(state);
            _liveLastStopReason = null;
            _combat.HexStep = step;
            if (move.Reused) _combat.ContinuationsReused++;
            _combat.LatestStamp = search.Stamp;
            _combat.LatestResult = result;
            _combat.Divergence.RecordValidatedRoute(search.RootCaptureInputSequence);
            _combat.ReviewedWorldlinesTotal += result.TotalExpandedNodes;
            ApplySearchFrameMetrics(result, search);
            if (UnattendedTestRunner.IsActive) LastCompletedResultForTesting = result;
            Entry.Logger.Info($"[CombatSolver/Hex] {(move.Reused ? "REUSE" : "PLAN")} turn={search.StartTurnNumber} hand={move.HandIndex} " +
                $"slot={move.PotionSlot} target={move.TargetIndex} choices={move.Choices.Length} evaluated={move.Evaluated} " +
                $"hp={move.PredictedHp} enemies={string.Join(',', move.PredictedEnemyHp)} remaining={move.Remaining} " +
                $"horizon={move.Horizon} win={move.Winning} end_hp={move.EndHp} elapsed_ms={result.Elapsed.TotalMilliseconds:F1}");
            if (search.DeployWhenReady)
                StartDeployment(host, state, result);
            else if (_combat.FullAutoEnabled)
                StartFullAutoDeployment(host, state, result);
            else
                SolverOverlay.RefreshControls();
        }
        catch (Exception e)
        {
            HandleHexFailure(host, state, search.StartTurnNumber, search.Stamp, search.DeployWhenReady, e,
                task.IsFaulted ? "search" : "deploy");
        }
    }

    private static void HandleHexFailure(NGame host, CombatState state, int turn, LiveCombatStamp stamp,
        bool deployWhenReady, Exception failure, string stage)
    {
        if (!IsSoloHexTurn(state, turn)) return;
        _combat.LatestResult = null;
        _combat.LatestStamp = null;
        HexSimulation.Invalidate(state);
        _combat.HexStep = null;
        var retry = HexRetries.GetValue(state, static _ => new HexRetry());
        if (retry.Last != stamp && !IsDeploying &&
            failure.GetBaseException() is not (TypeLoadException or MissingMemberException or
                DllNotFoundException or BadImageFormatException or FileNotFoundException or NotSupportedException))
        {
            retry.Last = stamp;
            Entry.Logger.Warn($"[CombatSolver/Hex] RETRY turn={turn} reason={failure.GetBaseException().Message}");
            RefreshHexRoute(host, state, turn, deployWhenReady);
            return;
        }
        LastSearchFailureForTesting = failure;
        var cause = failure.GetBaseException();
        Godot.GD.Print($"[HexArena] {stage} failed turn={turn} enemies={string.Join(',', state.Enemies.Select(e => e.Monster?.Id.Entry))} " +
            $"type={cause.GetType().Name} at={cause.TargetSite?.DeclaringType}.{cause.TargetSite?.Name} reason={cause.Message}");
        _combat.BugReportIssues.RecordFailure(CombatBugReportIssueKind.SearchFailure, failure);
        _liveLastStopReason = "hextech_search_failure:" + failure.GetType().Name;
        _combat.FullAutoEnabled = false;
        SolverOverlay.Show(host, FormatSearchFailure(failure, false));
        Entry.Logger.Error($"[CombatSolver/Hex] SEARCH_FAILURE turn={turn} exception={failure}");
    }
}
