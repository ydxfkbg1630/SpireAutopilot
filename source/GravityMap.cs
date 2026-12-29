using System.Reflection;
using System.Text.Json.Serialization;
using HarmonyLib;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

// Gravity owns the saved run settings, boss ordering and multiplayer rules. Read the same
// progress it uses to validate a vote, independently of the animation and original edges.
internal sealed record GravityMapState(HashSet<MapCoord> Available, int Required, int Completed, bool LockAfterUnlock, bool Started)
{
    // Gravity clamps both "all" and oversized custom requirements to the actual
    // encounter count. A zero requirement ignores even a saved lock=true.
    internal GravityOffer Offer(bool bossAvailable, object[]? bosses = null) => new(
        Required, Completed, bossAvailable ? 0 : Math.Max(0, Required - Completed),
        LockAfterUnlock && Required > 0, bossAvailable, Started, bosses);
}
internal sealed record GravityOffer(int required, int completed, int remaining, bool lockedAfterUnlock,
    bool bossAvailable, bool started, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? bosses);
internal sealed record GravityDestination(int row, int column, string type, object[] quests);

internal static class GravityMap
{
    private sealed record Binding(Func<IRunState, bool> Applies, Func<RunState, object> Progress,
        Func<RunState, bool> Locked, PropertyInfo Available, PropertyInfo Required, PropertyInfo Completed);

    private static readonly Lazy<Binding?> Api = new(Bind);
    private static bool warned;

    // The host may attach before Gravity loads. Resolve once at the first run launch
    // (including Continue), before the map calculates travelability.
    // Gravity uses Progress independently for UI state, selection, voting and room entry.
    internal static void InstallBossContinuation(RunState _)
    {
        RunManager.Instance.RunStarted -= InstallBossContinuation;
        try
        {
            if (Api.Value is not { } api) return;
            var harmony = new Harmony("local.spire-autopilot.gravity");
            var method = api.Progress.Method;
            if (Harmony.GetPatchInfo(method)?.Owners.Contains(harmony.Id) == true) return;
            harmony.Patch(method, postfix: new HarmonyMethod(typeof(GravityMap), nameof(ContinueBossChain)));
        }
        catch (Exception ex) { Warn(ex); }
    }

    private static void ContinueBossChain(RunState __0, object __result)
    {
        // A save from a shorter map can already be at boss one with fewer visits
        // than Gravity requires. It closes ordinary rooms at the first boss and
        // also locks the next boss, leaving an empty map. Only repair that gap.
        try
        {
            if (__0.Map == null || __0.CurrentMapPoint is not { PointType: MapPointType.Boss, Children.Count: 1 } here ||
                __0.Players.Count != 1 || RunManager.Instance.NetService?.Type != NetGameType.Singleplayer ||
                Api.Value is not { } api || !api.Applies(__0) ||
                api.Available.GetValue(__result) is not HashSet<MapCoord> { Count: 0 } available ||
                (int)api.Completed.GetValue(__result)! >= (int)api.Required.GetValue(__result)!) return;

            var next = here.Children.First();
            if (next.PointType == MapPointType.Boss && __0.VisitedMapCoords.Contains(here.coord) &&
                !__0.VisitedMapCoords.Contains(next.coord))
                available.Add(next.coord);
        }
        catch (Exception ex) { Warn(ex); }
    }

    private static Binding? Bind()
    {
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Gravity");
            if (assembly == null) return null;
            var rules = assembly.GetType("Gravity.GravityRules", true)!;
            var settings = assembly.GetType("Gravity.GravityRunSettings", true)!;
            var progress = rules.GetMethod("Progress", [typeof(RunState)])!;
            PropertyInfo Field(string name) => progress.ReturnType.GetProperty(name)
                ?? throw new MissingMemberException(progress.ReturnType.FullName, name);
            return new(rules.GetMethod("Applies", [typeof(IRunState)])!.CreateDelegate<Func<IRunState, bool>>(),
                progress.CreateDelegate<Func<RunState, object>>(),
                settings.GetMethod("GetLockEncounters", [typeof(RunState)])!.CreateDelegate<Func<RunState, bool>>(),
                Field("Available"), Field("RequiredEncounters"), Field("EncountersVisited"));
        }
        catch (Exception ex) { Warn(ex); return null; }
    }

    internal static bool Active(IRunState run)
    {
        try { return run is RunState && run.Map != null && Api.Value?.Applies(run) == true; }
        catch (InvalidOperationException) { return false; } // Gravity is still initializing this run.
        catch (Exception ex) { Warn(ex); return false; }
    }

    internal static GravityMapState? Read(IRunState run)
    {
        if (run is not RunState current || !Active(run) || Api.Value is not { } api) return null;
        try
        {
            var progress = api.Progress(current);
            return new((HashSet<MapCoord>)api.Available.GetValue(progress)!,
                (int)api.Required.GetValue(progress)!, (int)api.Completed.GetValue(progress)!, api.Locked(current),
                current.VisitedMapCoords.Contains(current.Map.StartingMapPoint.coord));
        }
        catch (Exception ex) { Warn(ex); return null; }
    }

    private static void Warn(Exception ex)
    {
        if (warned) return;
        warned = true;
        Godot.GD.PrintErr("[SpireAutopilot] Gravity map binding: " + ex.GetType().Name);
    }
}
