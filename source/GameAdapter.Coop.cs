using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.TreasureRooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal bool WaitingForTeammates { get; private set; }
    private CancellationTokenSource? partyWaits;

    internal void ResetPartySession()
    {
        // A rejoin can restore the same run, seat and room with different native objects.
        // Detach our listeners now, even if the old game queue never completes.
        var previous = partyWaits;
        partyWaits = null;
        previous?.Cancel();
        previous?.Dispose();
        StopObservingPlayerChoice();
        ClearCombatHighlight();
        ClearMapRoute();
        dispatch.Clear();
        actions.Clear();
        apiCombatDispatch.Clear();
        apiCombatCardIds.Clear();
        apiCombatPotionIds.Clear();
        shopIds.Clear();

        // Native purchases belong to the game and may finish after the connection closes.
        // Observe late faults without handing those results to the next session.
        foreach (var task in nativeTasks)
            _ = task.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        nativeTasks.Clear();
        nativeFailure = null;
        LastShopPurchase = null;
        CurrentShop = null;
        inspectedShopVisit = SelectedShopCard = null;
        CurrentUpgrade = null;
        submittedSelection = null;
        selectionWaiting = false;
        ClearPendingReward();
        keptPotions.Clear();
        pendingPotions.Clear();
        rewardScreenId = ToyScreen = 0;
        openedRewardCards = false;
        crystalObservationKey = crystalToolSwitchKey = null;
        crystalAnalysis = null;
        WaitingForTeammates = false;
        Status = "等待本机角色与对局同步。";
    }

    // Mirror the native potion popup, including temporary locks during synchronized actions.
    private static bool CanManagePotions(Player player) =>
        player.CanUseOrRemovePotions && !RunManager.Instance.IsPotionUseLocked;

    private async Task DiscardLocalPotion(Player player, PotionModel potion)
    {
        if (!CanManagePotions(player)) throw new InvalidOperationException("等待药水栏解锁。");
        if (!CoopRun.IsMultiplayer(player.RunState))
        {
            await PotionCmd.Discard(potion);
            return;
        }
        var manager = RunManager.Instance;
        int slot = player.PotionSlots.IndexOf(potion);
        if (slot < 0 || potion.IsQueued || potion.Owner != player || CoopRun.Local(player.RunState) != player ||
            !CoopRun.CanAct(player.RunState)) throw new InvalidOperationException("药水栏已更新，请重新选择。");
        var queue = manager.ActionQueueSet;
        var holder = NRun.Instance?.GlobalUi.TopBar.PotionContainer.Holders.FirstOrDefault(h => h.Potion?.Model == potion);
        // On clients RequestEnqueue only sends a request. The object that will complete
        // is reconstructed from the host's reply, so match it by local player and slot.
        var accepted = new TaskCompletionSource<GameAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Enqueued(GameAction action)
        {
            if (action is DiscardPotionGameAction && action.OwnerId == player.NetId &&
                action.ToNetAction() is NetDiscardPotionGameAction { wasEnqueuedInCombat: false } discard &&
                discard.potionSlotIndex == slot) accepted.TrySetResult(action);
        }
        bool detached = false;
        void Detach()
        {
            if (detached) return;
            detached = true;
            queue.ActionEnqueued -= Enqueued;
            if (holder != null && GodotObject.IsInstanceValid(holder) && !holder.IsQueuedForDeletion() &&
                holder.Potion?.Model == potion)
                holder.CancelPotionUseOrDiscard();
        }
        var token = (partyWaits ??= new CancellationTokenSource()).Token;
        using var registration = token.Register(Detach);
        queue.ActionEnqueued += Enqueued;
        try
        {
            holder?.DisableUntilPotionRemoved();
            manager.ActionQueueSynchronizer.RequestEnqueue(new DiscardPotionGameAction(player, (uint)slot, false));
            var actual = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            await actual.CompletionTask.WaitAsync(token);
            if (actual.Exception != null) throw actual.Exception;
        }
        finally
        {
            Detach();
        }
    }

    // The original buttons stay enabled while voting. A second click can change a vote or
    // ping the party. Read the native predicted vote as well as the host-confirmed vote.
    private bool AwaitParty(Node scene, Player me)
    {
        var manager = RunManager.Instance;
        string? status = null;
        if (manager.MapSelectionSynchronizer.GetVote(me) is { } vote)
            status = $"已投票前往第 {vote.coord.row} 层，等待队友。";
        else if (scene is NRewardsScreen && Member(scene, "_disableProceedForever") is true ||
            Member(manager.ActChangeSynchronizer, "_readyPlayers") is IReadOnlyList<bool> ready &&
            CoopRun.Seat(me.RunState, me) is var seat && (uint)seat < ready.Count && ready[seat])
            status = "已准备进入下一幕，等待队友。";
        else if (scene is NEventRoom && manager.EventSynchronizer.Events.Any(e => e.Owner == me && e.IsShared) &&
            manager.EventSynchronizer.GetPlayerVote(me).HasValue)
            status = "已提交事件投票，等待队友。";
        else if (scene is NTreasureRoom && manager.TreasureRoomRelicSynchronizer.CurrentRelics != null &&
            manager.TreasureRoomRelicSynchronizer.GetPlayerVote(me).voteReceived)
            status = "已选择共享遗物，等待队友。";
        if (status == null) return false;
        WaitingForTeammates = true;
        Status = status;
        return true;
    }

    private static object? PartyVotes(Node scene, Player me)
    {
        var manager = RunManager.Instance;
        var run = me.RunState;
        var others = run.Players.Where(p => p != me);
        if (scene is NMapScreen)
            return others.Select(p => new { seat = CoopRun.Seat(run, p) + 1,
                coord = manager.MapSelectionSynchronizer.GetVote(p)?.coord is { } point
                    ? new { row = point.row, column = point.col } : null }).ToArray();
        if (scene is NEventRoom && manager.EventSynchronizer.Events.Any(e => e.Owner == me && e.IsShared))
            return others.Select(p => new { seat = CoopRun.Seat(run, p) + 1,
                option = manager.EventSynchronizer.GetPlayerVote(p) + 1 }).ToArray();
        if (scene is NTreasureRoom && manager.TreasureRoomRelicSynchronizer.CurrentRelics is { Count: > 0 } relics)
            return others.Select(p => new { seat = CoopRun.Seat(run, p) + 1,
                relic = manager.TreasureRoomRelicSynchronizer.GetPlayerVote(p) is { voteReceived: true, index: int index }
                    && (uint)index < relics.Count ? relics[index].Id.Entry : null }).ToArray();
        return null;
    }

    private object CaptureSharedChest(NTreasureRoom room)
    {
        // In multiplayer the skip arrow never unlocks. The active holders are reindexed
        // between rounds in Blitz, and old holders remain in the tree during animations.
        if (Member(room, "_isRelicCollectionOpen") is true)
        {
            if (RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics is { Count: > 0 } relics &&
                Member(room, "_relicCollection") is NTreasureRoomRelicCollection collection &&
                collection.HoldersInUse.Count == relics.Count &&
                collection.HoldersInUse.All(h => Enabled(h) && h.MouseFilter != Control.MouseFilterEnum.Ignore &&
                    (uint)h.Index < relics.Count && h.Relic.Model.Id == relics[h.Index].Id))
            {
                foreach (var holder in collection.HoldersInUse)
                {
                    var relic = relics[holder.Index];
                    Add(holder, "投票选择遗物：" + ModelTitle(relic), "relic", SnapshotModel(relic), () => Click(holder));
                }
            }
            return new { shared = true, rule = "每人投票选择一件遗物。多人选择同一件时由游戏决定归属。" };
        }
        if (Walk(room).OfType<NTreasureButton>().FirstOrDefault(Enabled) is { } chest)
            Add(chest, "打开宝箱", "open_chest", null, () => Click(chest));
        else if (Enabled(room.ProceedButton) && !room.ProceedButton.IsSkip)
            AddProgressButtons(room);
        return new { shared = true };
    }
}
