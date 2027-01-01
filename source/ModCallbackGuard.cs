using System.Diagnostics;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;

namespace SpireAutopilot;

/// <summary>
/// Protect the return to the native caller, e.g. the room must still subscribe to
/// InventoryClosed after Open. A retry at the UI level could send a second purchase.
/// </summary>
internal static class ModCallbackGuard
{
    private static readonly Harmony Guard = new("local.spire-autopilot.callbacks");
    private static readonly HashSet<string> Reported = new(StringComparer.Ordinal);

    internal static void Install()
    {
        CharacterVisualGuard.Install(Guard);
        Watch<NMerchantInventory>(nameof(NMerchantInventory.Open));
        Watch<NMerchantInventory>(nameof(NMerchantInventory.Close));
        Watch<MerchantSynchronizer>(nameof(MerchantSynchronizer.PurchaseLocalEntry));
        Watch<MerchantEntry>(nameof(MerchantEntry.OnTryPurchaseUnsynchronized));
        Watch<MerchantEntry>(nameof(MerchantEntry.InvokePurchaseCompleted));
        Watch<RewardSynchronizer>(nameof(RewardSynchronizer.DoLocalCardRemoval));
        Watch<RewardsSetSynchronizer>(nameof(RewardsSetSynchronizer.SelectLocalReward));
        Watch<RewardsSetSynchronizer>(nameof(RewardsSetSynchronizer.SkipLocalRewardsSet));
        Watch<Reward>(nameof(Reward.SelectUnsynchronized));
        Watch<RestSiteSynchronizer>(nameof(RestSiteSynchronizer.ChooseLocalOption));
        Watch<EventSynchronizer>(nameof(EventSynchronizer.ChooseLocalOption));
        Watch<NMapScreen>(nameof(NMapScreen.OnMapPointSelectedLocally));
        Watch<MapSelectionSynchronizer>(nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor));
        Watch<TreasureRoomRelicSynchronizer>(nameof(TreasureRoomRelicSynchronizer.PickRelicLocally));
        Watch<TreasureRoomRelicSynchronizer>(nameof(TreasureRoomRelicSynchronizer.SkipRelicLocally));
    }

    private static void Watch<T>(string name)
    {
        try
        {
            var target = AccessTools.DeclaredMethod(typeof(T), name);
            if (target == null || Harmony.GetPatchInfo(target)?.Owners.Contains(Guard.Id) == true) return;
            bool inventory = typeof(T) == typeof(NMerchantInventory);
            bool task = target.ReturnType == typeof(Task<bool>);
            if (!task && target.ReturnType != typeof(void)) return;
            Guard.Patch(target,
                prefix: inventory ? First(nameof(BeforeInventory)) : null,
                postfix: First(inventory ? nameof(InventoryReturned) : task ? nameof(TaskReturned) : nameof(Returned)),
                finalizer: new HarmonyMethod(typeof(ModCallbackGuard), task ? nameof(FinishTask) : nameof(Finish)));
        }
        catch (Exception error)
        {
            GD.Print($"[SpireAutopilot] Callback guard unavailable: {typeof(T).Name}.{name} ({error.GetType().Name})");
        }
    }

    private static HarmonyMethod First(string name) =>
        new(typeof(ModCallbackGuard), name) { priority = int.MaxValue };

    // Harmony allocates this state per invocation, including nested calls. A prefix
    // skipping the original or a failure inside it must never look like a return.
    private struct Call
    {
        public bool WasOpen;
        public bool Completed;
        public Task<bool>? Receipt;
    }

    private static void BeforeInventory(NMerchantInventory __instance, out Call __state) =>
        __state = new Call { WasOpen = __instance.IsOpen };

    private static void InventoryReturned(NMerchantInventory __instance, MethodBase __originalMethod,
        bool __runOriginal, ref Call __state)
    {
        bool opening = __originalMethod.Name == nameof(NMerchantInventory.Open);
        __state.Completed = __runOriginal && __state.WasOpen != opening && __instance.IsOpen == opening;
    }

    private static void Returned(bool __runOriginal, ref Call __state) => __state.Completed = __runOriginal;

    private static void TaskReturned(bool __runOriginal, Task<bool>? __result, ref Call __state)
    {
        if (__runOriginal) __state.Receipt = __result;
    }

    private static Exception? Finish(Exception? __exception, MethodBase __originalMethod, Call __state) =>
        __exception != null && __state.Completed && IsForeignPostfix(__originalMethod, __exception)
            ? null : __exception;

    private static Exception? FinishTask(Exception? __exception, MethodBase __originalMethod, Call __state,
        ref Task<bool> __result)
    {
        if (__exception == null || __state.Receipt == null || !IsForeignPostfix(__originalMethod, __exception))
            return __exception;
        // Preserve in-flight selection, rejection, cancellation and eventual faults.
        __result = __state.Receipt;
        return null;
    }

    private static bool IsForeignPostfix(MethodBase target, Exception error)
    {
        if (error is OperationCanceledException or OutOfMemoryException or StackOverflowException
            or AccessViolationException or AggregateException) return false;
        try
        {
            var hooks = Harmony.GetPatchInfo(target);
            if (hooks == null) return false;
            foreach (var frame in new StackTrace(error, false).GetFrames())
            {
                if (frame.GetMethod() is not MethodInfo method ||
                    !hooks.Postfixes.Any(p => p.PatchMethod == method)) continue;
                var owner = method.Module.Assembly;
                if (owner == typeof(ModCallbackGuard).Assembly || owner == typeof(Reward).Assembly) return false;
                var mod = ModManager.GetLoadedMods().FirstOrDefault(m => m.assemblies.Contains(owner));
                if (mod?.manifest?.id is not { Length: > 0 } id || id == "SpireAutopilot") return false;
                string key = $"{target.DeclaringType?.Name}.{target.Name} mod={id} error={error.GetType().Name}";
                lock (Reported)
                    if (Reported.Add(key)) GD.Print($"[SpireAutopilot] Isolated postfix: {key}");
                return true;
            }
        }
        catch (Exception) { /* An attribution failure must preserve the original exception. */ }
        return false;
    }
}
