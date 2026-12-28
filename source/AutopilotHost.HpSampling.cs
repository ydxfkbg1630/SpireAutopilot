using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Rooms;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private CancellationTokenSource? hpSampling;

    private void PrepareLocalModels()
    {
#if !SPIRE_AUTOPILOT_WORKSHOP
        CancelHpSampling();
        bool dynamicHp = config.DynamicHpTarget && config.AutoCombat && config.BattleMethod == CombatMethod.CombatSolver;
        if (config.BattleMethod == CombatMethod.SpireAdvisor || config.LocalNavigation || dynamicHp) spireAdvisor.Prepare();
        BindHpSampling(dynamicHp);
#endif
    }

    private void BindHpSampling(bool active)
    {
#if !SPIRE_AUTOPILOT_WORKSHOP
        var hook = OfficialSolver.EmbeddedController?.GetProperty("PilotHpFloor", BindingFlags.NonPublic | BindingFlags.Static);
        if (hook?.PropertyType != typeof(Func<CombatState, CancellationToken, Task<int>>)) return;
        Func<CombatState, CancellationToken, Task<int>?>? estimate = active ? EstimateHpFloor : null;
        hook.SetValue(null, estimate);
#endif
    }

    private void CancelHpSampling()
    {
        hpSampling?.Cancel();
        hpSampling = null;
    }

#if !SPIRE_AUTOPILOT_WORKSHOP
    private Task<int>? EstimateHpFloor(CombatState state, CancellationToken search)
    {
        if (!enabled || exiting || InParty || !config.AutoCombat || !config.DynamicHpTarget ||
            config.BattleMethod != CombatMethod.CombatSolver || search.IsCancellationRequested ||
            !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state)) return null;

        var room = state.RunState.CurrentRoom?.RoomType;
        if (room is not (RoomType.Monster or RoomType.Elite)) return null;
        bool elite = room == RoomType.Elite;
        double dropPercent = elite ? config.EliteWinRateDropPercent : config.NormalWinRateDropPercent;
        int lossLimit = elite ? config.EliteHpLossLimit : config.NormalHpLossLimit;
        if (dropPercent <= 0) return null;
        var player = state.Players[0];
        int limit = AdvisorHpBudget.Limit(player.Creature.CurrentHp, player.Creature.MaxHp, lossLimit, config.ProtectHalfHp);
        if (limit == 0) return null;
        CancelHpSampling();
        var source = CancellationTokenSource.CreateLinkedTokenSource(search);
        hpSampling = source;
        source.CancelAfter(2500);
        return Sample();

        async Task<int> Sample()
        {
            try
            {
                long startedAt = System.Environment.TickCount64;
                var probe = SpireAdvisorBridge.StartHpProbe(player, limit, dropPercent, source.Token);
                if (probe == null || await probe is not { } estimate || source.IsCancellationRequested)
                    return 0;
                GD.Print(FormattableString.Invariant($"[SpireAutopilot] HP_PROBE hp={estimate.Levels[0]} pwin={estimate.Predictions[0]:F5} floor={estimate.Floor} samples={estimate.Levels.Length} ms={System.Environment.TickCount64 - startedAt} room={room} drop_pp={dropPercent} limit={limit}"));
                return estimate.Floor;
            }
            catch (OperationCanceledException) { return 0; }
            catch (Exception ex)
            {
                GD.Print("[SpireAutopilot] HP probe skipped: " + ex.GetType().Name);
                return 0;
            }
            finally
            {
                if (ReferenceEquals(hpSampling, source)) hpSampling = null;
                source.Dispose();
            }
        }
    }
#endif
}
