#if SPIRE_WORKSHOP
namespace CombatSolver.Api;

internal static class PreCombatForecastWorker
{
    internal static int WorkerStartCountForTesting => 0;
    internal static int WorkerReuseCountForTesting => 0;

    internal static PreCombatWorkerStatus GetStatus() => new()
    {
        IsRunning = false,
        IsBusy = false,
    };

    public static Task StopSessionAsync() => Task.CompletedTask;
    internal static void StopSessionAtProcessExit() { }

    public static Task ConfigureIdleTimeoutAsync(int? idleTimeoutMilliseconds) =>
        Task.FromException(new PlatformNotSupportedException(PreCombatForecastApi.UnavailableReason));

    public static Task<PreCombatWorkerStatus> RestartSessionAsync(
        PreCombatLiveStateSnapshot snapshot,
        int? idleTimeoutMilliseconds,
        CancellationToken cancellationToken) =>
        Task.FromException<PreCombatWorkerStatus>(
            new PlatformNotSupportedException(PreCombatForecastApi.UnavailableReason));

    public static Task<PreCombatForecastResult> RunAsync(
        PreCombatLiveStateSnapshot snapshot,
        string encounterId,
        int targetActFloor,
        int targetMapColumn,
        PreCombatRoomKind roomKind,
        PreCombatMapPointKind mapPointKind,
        bool isSecondBoss,
        PreCombatForecastOptions options,
        CancellationToken cancellationToken) =>
        Task.FromResult(PreCombatForecastApi.Failure(
            PreCombatForecastStatus.Unsupported,
            Guid.NewGuid().ToString("N"),
            PreCombatForecastApi.UnavailableReason));

    internal static Task ApplyCachedRequestLifetimeAsync(
        bool closeWorker, int? idleTimeoutMilliseconds, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    internal static string ResolvePinnedModSource(string id, string version, string sourcePath) =>
        throw new PlatformNotSupportedException(PreCombatForecastApi.UnavailableReason);

    internal static void MirrorDirectoryForTesting(string sourceRoot, string targetRoot) =>
        throw new PlatformNotSupportedException(PreCombatForecastApi.UnavailableReason);
}
#endif
