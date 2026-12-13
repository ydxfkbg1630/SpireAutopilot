using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private RunExperienceStore runExperience = null!;
    private string? observedRun;
    private string? finishedExperienceRun;
    private IRunState? observedExperienceState;
    private double experienceStorageRetryAt;
    private readonly RunReflectionSchedule reflectionSchedule = new();
    private ReflectionJob? reflectionJob;

    private sealed record ReflectionJob(CancellationTokenSource Cancellation, Task<ReflectionResult> Task);
    private sealed record ReflectionResult(bool Saved = false, ProviderUsage? Usage = null,
        string? Problem = null, bool Retryable = false, double? RetryAfterSeconds = null);

    private void SaveRunResult(string id, string result, bool assisted, IRunState state)
    {
        string folder = Path.Combine(Godot.OS.GetUserDataDir(), "spire_autopilot_results");
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
        try
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, key + ".json");
            var row = new { result, assisted, mode = state.GameMode.ToString(), state.AscensionLevel,
                character = LocalContext.GetMe(state)?.Character.Id.Entry, state.TotalFloor };
            File.WriteAllText(path + ".tmp", System.Text.Json.JsonSerializer.Serialize(row));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Record("战绩存储异常 " + e.GetType().Name); }
    }

    private void UpdateRunExperience()
    {
        if (exiting) return;
        if (reflectionJob is { Task.IsCompleted: true } completed)
        {
            reflectionJob = null;
            completed.Cancellation.Dispose();
            var result = completed.Task.GetAwaiter().GetResult();
            reflectionSchedule.Complete(clock, result.Saved, result.Retryable, result.RetryAfterSeconds);
            if (result.Usage != null) RecordUsage(result.Usage, showCurrent: false);
            if (result.Saved) Record("经验总结已更新。");
            else if (result.Problem != null) Record("经验待更新：" + result.Problem);
        }

        var run = RunManager.Instance;
        var state = run.DebugOnlyGetState();
        if (state == null) observedExperienceState = null;
        bool finished = state != null && game.RunFinished;
        if (state != null && clock >= experienceStorageRetryAt &&
            (!ReferenceEquals(state, observedExperienceState) || (finished && finishedExperienceRun != observedRun)))
        {
            try
            {
                if (game.RunIdentity is { } runId)
                {
                    if (observedRun != runId && (game.RunActive || finished))
                    {
                        runExperience.BeginRun(runId, CaptureExperienceState(state));
                        observedRun = runId;
                    }
                    if (finished && finishedExperienceRun != runId)
                    {
                        string result = run.IsAbandoned ? "放弃"
                            : LocalContext.GetMe(state)?.Creature.CurrentHp > 0 ? "通关" : "战败";
                        bool assisted = MischiefUsed(runId);
                        SaveRunResult(runId, result, assisted, state);
                        if (assisted)
                        {
                            runExperience.DiscardAssistedRun(runId);
                            string summary = MischiefSummary(runId);
                            AddEntry("领航", "辅助结算", result, summary, "已记录", true);
                            panel.SetModelChoice("辅助结算 · " + result, summary);
                            Record(summary);
                        }
                        else
                        {
                            runExperience.FinishRun(new { result, finalState = CaptureExperienceState(state) });
                            reflectionSchedule.Queue();
                        }
                        finishedExperienceRun = runId;
                    }
                    if (observedRun == runId) observedExperienceState = state;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                experienceStorageRetryAt = clock + 5;
                Record("经验记录等待存储可用：" + error.GetType().Name);
            }
        }

        if (reflectionJob != null || !config.ReflectAfterRun || !ProviderConfigured || !reflectionSchedule.TryStart(clock))
            return;
        var settings = config;
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        reflectionJob = new(cancellation, Task.Run(() => WriteRunReflectionAsync(settings, token)));
    }

    private static object CaptureExperienceState(IRunState run)
    {
        if (LocalContext.GetMe(run) is not { } player) return new { };
        return new
        {
            run.CurrentActIndex, run.ActFloor, run.TotalFloor,
            room = run.CurrentRoom?.GetType().Name,
            player = new
            {
                character = player.Character.Id.Entry, hp = player.Creature.CurrentHp,
                maxHp = player.Creature.MaxHp, player.Gold,
                deck = player.Deck.Cards.Select(c => c.CurrentUpgradeLevel > 0 ? c.Title + "+" + c.CurrentUpgradeLevel : c.Title).ToArray(),
                relics = player.Relics.Select(relic => relic.Id.Entry).ToArray(),
                potions = player.PotionSlots.Where(potion => potion != null).Select(potion => potion!.Id.Entry).ToArray()
            }
        };
    }

    private async Task<ReflectionResult> WriteRunReflectionAsync(AutopilotConfig settings, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var frame = runExperience.CreateReflectionFrame(null, newestFirst: true);
            if (frame == null) return new();
            using var client = new ProviderClient();
            var decision = await client.DecideAsync(settings, frame, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return runExperience.CommitReflection(frame.Token, decision, settings.ApiKey)
                ? new(true, decision.Usage)
                : new(Usage: decision.Usage, Problem: "经验记录已保留，等待下次更新。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new();
        }
        catch (TimeoutException)
        {
            return new(Problem: "模型响应超时。", Retryable: true);
        }
        catch (ProviderTransientException error)
        {
            return new(Problem: "模型服务暂时繁忙。", Retryable: true, RetryAfterSeconds: error.RetryAfterSeconds);
        }
        catch (Exception error)
        {
            return new(Problem: error switch
            {
                ProviderConfigurationException => "请检查模型配置。",
                ModelProtocolException => "等待有效的经验正文。",
                IOException or UnauthorizedAccessException => "等待经验目录可写。",
                _ => "已保留本局记录（" + error.GetType().Name + "）。"
            });
        }
    }

    private void OnReflectionSettingsChanged(AutopilotConfig previous, AutopilotConfig current)
    {
        if (previous.ReflectAfterRun && !current.ReflectAfterRun)
            reflectionJob?.Cancellation.Cancel();
        bool providerChanged = previous.BaseUrl != current.BaseUrl || previous.Model != current.Model ||
            previous.ApiMode != current.ApiMode || previous.ApiKey != current.ApiKey ||
            previous.UseClaudeCode != current.UseClaudeCode || previous.UseJsonMode != current.UseJsonMode ||
            previous.ThinkingEnabled != current.ThinkingEnabled ||
            previous.RequestTimeoutSeconds != current.RequestTimeoutSeconds;
        if (providerChanged || (!previous.ReflectAfterRun && current.ReflectAfterRun))
        {
            reflectionJob?.Cancellation.Cancel();
            reflectionSchedule.Reset();
        }
    }

    private void StopRunReflection()
    {
        if (reflectionJob is not { } job) return;
        reflectionJob = null;
        job.Cancellation.Cancel();
        _ = job.Task.ContinueWith(_ => job.Cancellation.Dispose(), TaskScheduler.Default);
    }
}
