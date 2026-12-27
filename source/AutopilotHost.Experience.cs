using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Models;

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
                character = CoopRun.Local(state)?.Character.Id.Entry, partySize = state.Players.Count, state.TotalFloor };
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
        if (state != null && CoopRun.Local(state) != null && clock >= experienceStorageRetryAt &&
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
                            : run.WinTime > 0 || state.Players.Any(p => p.Creature.IsAlive) && !state.IsGameOver ? "通关" : "战败";
                        bool assisted = MischiefUsed(runId);
                        SaveRunResult(runId, result, assisted, state);
                        if (assisted)
                        {
                            string summary = MischiefSummary(runId);
                            AddEntry("领航", "辅助结算", result, summary, "已记录", true);
                            panel.SetModelChoice("辅助结算 · " + result, summary);
                            Record(summary);
                        }
                        var history = CaptureRunHistory(state);
                        runExperience.FinishRun(new { result, assisted, history, finalState = CaptureExperienceState(state) });
                        reflectionSchedule.Queue();
                        Record($"经验已入队 · {result} · {history.Length} 幕 · 辅助={assisted}");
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

        if (reflectionJob != null || (busy && !finished) || !config.ReflectAfterRun || !config.AllowsNavigationApi || !config.HasModelAccess || !reflectionSchedule.TryStart(clock))
            return;
        var settings = config;
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        reflectionJob = new(cancellation, Task.Run(() => WriteRunReflectionAsync(settings, token)));
    }

    // Native history includes manual choices, skipped offers and all locally executed route steps.
    private static object[] CaptureRunHistory(IRunState state)
    {
        if (CoopRun.Local(state) is not { } player) return [];
        var acts = new List<object>();
        foreach (var act in state.MapPointHistory)
        {
            var route = new List<string>();
            var rewards = new List<string>();
            foreach (var point in act)
            {
                var stats = point.PlayerStats.FirstOrDefault(row => row.PlayerId == player.NetId);
                route.Add(point.MapPointType + (stats == null || stats.MaxHp <= 0 ? "" : $"({stats.CurrentHp}/{stats.MaxHp})"));
                if (stats == null || stats.CardChoices.Count == 0) continue;
                var offers = stats.CardChoices.Select(choice =>
                {
                    var card = choice.Card;
                    if (card?.Id == null) return choice.wasPicked ? "选取替代奖励" : "跳过";
                    string name = card.Id.Entry;
                    try { name = ModelDb.GetByIdOrNull<CardModel>(card.Id)?.Title ?? name; }
                    catch (Exception) { /* Modded cards can outlive their registered model. */ }
                    return (choice.wasPicked ? "★" : "") + name + (card.CurrentUpgradeLevel > 0 ? "+" + card.CurrentUpgradeLevel : "");
                });
                rewards.Add(route.Count + "层 " + string.Join("/", offers));
            }
            acts.Add(new { act = acts.Count + 1, route = string.Join("→", route), rewards });
        }
        return acts.ToArray();
    }

    private static object CaptureExperienceState(IRunState run)
    {
        if (CoopRun.Local(run) is not { } player) return new { };
        return new
        {
            run.CurrentActIndex, run.ActFloor, run.TotalFloor, partySize = run.Players.Count, localSeat = CoopRun.Seat(run, player) + 1,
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
                : new(Usage: decision.Usage, Problem: "经验记录已保留，等待下次更新。", Retryable: true);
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
            return new(Retryable: error is ModelProtocolException or IOException or UnauthorizedAccessException, Problem: error switch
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
        bool providerChanged = previous.Navigation != current.Navigation || previous.LocalBattleOnly != current.LocalBattleOnly || previous.BaseUrl != current.BaseUrl || previous.Model != current.Model ||
            previous.ApiMode != current.ApiMode || previous.ApiKey != current.ApiKey ||
            previous.UseClaudeCode != current.UseClaudeCode || previous.UseJsonMode != current.UseJsonMode ||
            previous.ThinkingEnabled != current.ThinkingEnabled || previous.DeepSeekEconomy != current.DeepSeekEconomy ||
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
