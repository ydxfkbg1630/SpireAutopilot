using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private sealed record PotionReplacement(ulong Screen, ulong Button, Task Discard);
    private PotionReplacement? replacement;

    public void ClearPendingReward() => replacement = null;

    private object CaptureRewards(NRewardsScreen screen, Player player)
    {
        var buttons = Walk(screen).OfType<NRewardButton>().Where(LiveVisible).ToArray();
        // A skipped card reward stays clickable on the native screen so players can reconsider.
        var skipped = Items(Member(screen, "_skippedRewardButtons")).OfType<Node>().ToHashSet();
        bool canLeave = Member(screen, "_skipDisallowed") is false;
        var offers = new List<object>(buttons.Length);
        if (replacement is { } pending)
        {
            var target = buttons.FirstOrDefault(b => b.GetInstanceId() == pending.Button);
            if (pending.Screen != screen.GetInstanceId() || target == null)
                replacement = null;
            else if (!pending.Discard.IsCompleted)
            {
                selectionWaiting = true;
                Status = "正在腾出药水栏。";
                return new { pendingReplacement = true };
            }
            else if (pending.Discard.IsCompletedSuccessfully && player.HasOpenPotionSlots && Enabled(target))
            {
                Add(target, "领取已选药水：" + Text(target.Reward?.Description), "claim_replacement", null, () =>
                {
                    Click(target);
                    replacement = null;
                });
                return new { pendingReplacement = target.GetInstanceId() };
            }
            else replacement = null;
        }
        foreach (var button in buttons)
        {
            var reward = button.Reward;
            if (reward == null) continue;
            ulong? group = ExclusiveGroup(button, screen);
            bool declined = canLeave && reward is CardReward && skipped.Contains(button);
            bool full = !player.HasOpenPotionSlots && reward is PotionReward;
            bool enabled = Enabled(button);
            string? quick = group != null || declined ? null : reward switch
            {
                GoldReward when reward.GetType() == typeof(GoldReward) => "gold",
                PotionReward when reward.GetType() == typeof(PotionReward) && !full => "potion",
                CardReward { CanSkip: true } when reward.GetType() == typeof(CardReward) => "cards",
                _ => null
            };
            var details = SnapshotReward(reward, group, quick);
            offers.Add(new { node = button.GetInstanceId(), enabled, claimable = enabled && !full && !declined,
                blockedReason = declined ? "already_skipped" : full ? "potion_inventory_full" : null, reward = details });
            if (!enabled || declined) continue;
            if (full && reward is PotionReward { Potion: { } incoming })
            {
                if (!player.CanUseOrRemovePotions || !Hook.ShouldProcurePotion(player.RunState, player.Creature.CombatState, incoming, player)) continue;
                for (int slot = 0; slot < player.PotionSlots.Count; slot++)
                {
                    var held = player.PotionSlots[slot];
                    if (held == null || held.IsQueued) continue;
                    Add(button, $"用{ModelTitle(incoming)}替换第 {slot + 1} 格的{ModelTitle(held)}", "replace_potion_" + slot,
                        new { slot, held = SnapshotModel(held), reward = details }, () =>
                        {
                            var discard = PotionCmd.Discard(held);
                            nativeTasks.Add(discard);
                            replacement = new(screen.GetInstanceId(), button.GetInstanceId(), discard);
                        });
                }
            }
            else if (!full)
            {
                string label = reward is CardReward ? "打开选牌：" : "领取奖励：";
                Add(button, label + Text(reward.Description), "reward", details, () => Click(button));
            }
        }
        AddProgressButtons(screen);
        return new { rewards = offers };
    }

    private static ulong? ExclusiveGroup(NRewardButton button, NRewardsScreen screen)
    {
        for (Node? parent = button.GetParent(); parent != null && parent != screen; parent = parent.GetParent())
            if (parent is NLinkedRewardSet) return parent.GetInstanceId();
        return null;
    }
}
