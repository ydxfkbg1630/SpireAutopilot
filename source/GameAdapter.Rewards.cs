using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private sealed record PotionReplacement(ulong Screen, ulong Button, Task Discard);
    internal sealed record PotionSwap(int slot, object? held, object? reward,
        [property: System.Text.Json.Serialization.JsonIgnore] string IncomingName);
    private PotionReplacement? replacement;
    private ulong rewardScreenId;
    internal ulong ToyScreen { get; private set; }
    private readonly HashSet<string> keptPotions = new();
    private readonly List<(string Key, object? Item)> pendingPotions = new();
    private bool openedRewardCards;

    private object? PendingPotionInfo() => pendingPotions.Count == 0 ? null : pendingPotions.Select(p => p.Item).ToArray();

    private void KeepPendingPotions()
    {
        foreach (var potion in pendingPotions) keptPotions.Add(potion.Key);
    }

    public void ClearPendingReward() => replacement = null;

    private object CaptureRewards(NRewardsScreen screen, Player player)
    {
        if (rewardScreenId != screen.GetInstanceId())
        {
            rewardScreenId = screen.GetInstanceId();
            keptPotions.Clear();
        }
        pendingPotions.Clear();
        openedRewardCards = false;
        int settled = 0;
        var buttons = Walk(screen).OfType<NRewardButton>().Where(LiveVisible).ToArray();
        if (CoopRun.IsMultiplayer(player.RunState) && buttons.Any(b => b.Reward?.Player != player))
        {
            selectionWaiting = true;
            Status = "等待本机奖励同步。";
            return new { resolving = true };
        }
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
            if (full && canLeave && group == null && reward is PotionReward { Potion: { } potion })
            {
                string key = button.GetInstanceId() + "/" + ShopObjectKey(potion);
                if (keptPotions.Contains(key)) declined = true;
                else if (Enabled(button)) pendingPotions.Add((key, SnapshotModel(potion)));
            }
            if (declined) settled++;
            bool enabled = Enabled(button);
            string? quick = group != null || declined ? null : reward switch
            {
                RelicReward { Relic: not null } when reward.GetType() == typeof(RelicReward) && player.RunState.CurrentRoom?.RoomType == RoomType.Elite => "elite_relic",
                _ when reward.GetType().FullName == "HextechRunes.HextechForgeChoiceReward" && reward.IsPopulated => "hextech_forge",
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
                if (!CanManagePotions(player) || !Hook.ShouldProcurePotion(player.RunState, player.Creature.CombatState, incoming, player)) continue;
                for (int slot = 0; slot < player.PotionSlots.Count; slot++)
                {
                    var held = player.PotionSlots[slot];
                    if (held == null || held.IsQueued) continue;
                    Add(button, $"用{ModelTitle(incoming)}替换第 {slot + 1} 格的{ModelTitle(held)}", "replace_potion_" + slot,
                        new PotionSwap(slot, SnapshotModel(held), details, ModelTitle(incoming)), () =>
                        {
                            var discard = DiscardLocalPotion(player, held);
                            nativeTasks.Add(discard);
                            replacement = new(screen.GetInstanceId(), button.GetInstanceId(), discard);
                        });
                }
            }
            else if (!full)
            {
                string label = reward is CardReward ? "打开选牌：" : "领取奖励：";
                Add(button, label + Text(reward.Description), "reward", details, () =>
                {
                    openedRewardCards = reward is CardReward;
                    Click(button);
                });
            }
        }
        // Toy Box creates independent wax rewards. Wait for every remaining button to be actionable.
        if (buttons.Length > 0 && buttons.All(b => b.Reward is RelicReward { Relic.IsWax: true }
            && ExclusiveGroup(b, screen) == null))
        {
            ToyScreen = rewardScreenId;
            if (buttons.Any(b => !Enabled(b)))
            {
                selectionWaiting = true;
                Status = "等待蜡制遗物就绪";
            }
        }
        AddProgressButtons(screen, settled > 0 && settled == buttons.Length);
        return new { rewards = offers, pendingPotions = PendingPotionInfo(), canLeave };
    }

    private static ulong? ExclusiveGroup(NRewardButton button, NRewardsScreen screen)
    {
        for (Node? parent = button.GetParent(); parent != null && parent != screen; parent = parent.GetParent())
            if (parent is NLinkedRewardSet) return parent.GetInstanceId();
        return null;
    }
}
