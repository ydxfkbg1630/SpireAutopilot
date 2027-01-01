using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal const string HexScreen = "HextechRuneSelectionScreen";
    // The mod pushes this overlay while room changes, reward claims and occasionally combat
    // are still awaiting its result. Only the front overlay owns this player's choice.
    private static Node? HexOverlay => NOverlayStack.Instance?.Peek() is Node node &&
        GodotObject.IsInstanceValid(node) && node.GetType().FullName == "HextechRunes." + HexScreen ? node : null;
    internal bool ChoosingHex => HexOverlay != null;

    private static bool HexNestedChoice(RunState run)
    {
        var overlay = NOverlayStack.Instance?.Peek();
        return overlay is Node node &&
            node is ICardSelectionScreen or NCardRewardSelectionScreen or NCardGridSelectionScreen or
                NChooseABundleSelectionScreen or NChooseARelicSelection or NSimpleCardsViewScreen or NRewardsScreen &&
            LiveVisible(node) && ReferenceEquals(node, ActiveScreenContext.Instance.GetCurrentScreen()) && HexStagePending(run);
    }

    // An act can grant several runes. Between overlays the previous room is clickable
    // while RelicCmd.Obtain is still resolving rewards and may open another picker.
    internal static bool HexStagePending(RunState run)
    {
        var mod = run.Modifiers.FirstOrDefault(m => m.GetType().FullName == "HextechRunes.HextechMayhemModifier");
        var coordinator = mod?.GetType().Assembly.GetType("HextechRunes.HextechRuneSelectionCoordinator");
        return coordinator?.GetMethod("GetInFlightStageSelection", BindingFlags.Static | BindingFlags.NonPublic |
            BindingFlags.Public, [typeof(RunState)])?.Invoke(null, [run]) is Task { IsCompleted: false };
    }

    // The native counter advances only if the candidate changed. Block a no-op at
    // that counter value, not subsequent legal rerolls of the same slot.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Node, HashSet<(string Kind, int Slot, int Used)>> hexAttempts = new();

    private static readonly Lazy<HexRemovalBudget> HexRemovals = new(() => new HexRemovalBudget(
        Path.Combine(OS.GetUserDataDir(), "spire_autopilot_hex"), issue =>
            GD.PrintErr("[SpireAutopilot] Enemy hex counter: " + issue)));
    private static int HexRemovalLimit =>
        NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost")?.PartySettings?.EnemyHexRemovalLimit ?? -1;

    private static bool? EnemyRemoved(Node screen, int slot)
    {
        if (!GodotObject.IsInstanceValid(screen)) return null;
        // The synchronizer can clear the old rune ID after a successful removal.
        // In that case the presenter no longer has an information card for this slot.
        if (Member(screen, "CurrentMonsterHexSlots") is System.Collections.IList slots &&
            (uint)slot < (uint)slots.Count) return slots[slot] == null;
        return Member(HexCall(screen, "PresenterEnemyHex", slot), "Removed") as bool?;
    }

    private static int HexRerollsLeft(int limit, int used) =>
        Math.Max(0, (limit == -1 ? 3 : limit) - used); // Bound automatic calls on unlimited presets.

    // CardHoverTip stores a card, not a title and description. Only include
    // extra tips here; the rune's own description is already on the action.
    private static object[]? HexRelatedEffects(RelicModel relic)
    {
        var effects = new List<object>();
        try
        {
            foreach (var tip in Items(Member(relic, "ExtraHoverTips")))
            {
                if (tip is CardHoverTip { Card: { } card })
                {
                    effects.Add(new { id = card.Id.ToString(), name = card.Title,
                        cost = card.EnergyCost.CostsX ? "X" : card.EnergyCost.GetResolved().ToString(),
                        stars = card.HasStarCostX ? "X" : card.CurrentStarCost > 0 ? card.CurrentStarCost.ToString() : null,
                        description = card.GetDescriptionForPile(PileType.Deck) });
                }
                else if (Text(Member(tip, "Title")) is { Length: > 0 } name)
                    effects.Add(new { name, description = Text(Member(tip, "Description")) });
            }
        }
        catch (Exception) { /* Optional mod tips may require an owner before the rune is obtained. */ }
        return effects.Count == 0 ? null : effects.ToArray();
    }

    private static object? HexCall(object target, string name, params object[] args)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var method = target.GetType().GetMethod(name, flags, args.Select(a => a.GetType()).ToArray());
        return method?.Invoke(target, args);
    }

    private static bool HexButtonReady(Button? b) => b != null && LiveVisible(b) && !b.Disabled;
    private static bool HexReady(Node screen)
    {
        if (!LiveVisible(screen) || !ReferenceEquals(HexOverlay, screen) ||
            Member(screen, "_closed") is not false || Member(screen, "PresenterLocked") is not false ||
            Member(screen, "_mapPreviewActive") is true) return false;
        var current = ActiveScreenContext.Instance.GetCurrentScreen();
        if (!ReferenceEquals(current, screen) && !(current is NMapScreen && Member(screen, "IsExternallyPresented") is true)) return false;
        return HexCall(screen, "IsSelectionConfirmGuardActive") is false;
    }

    // Invoke the same signal/session as a human. The overlay owns reroll costs, persistence,
    // synchronization and close animations. The game's choice synchronizer stays in charge.
    private void AddHexButton(Node screen, Button button, string label, string kind, object? detail)
    {
        Add(button, label, kind, detail, () =>
        {
            if (!HexReady(screen) || !HexButtonReady(button) || !screen.IsAncestorOf(button))
                throw new InvalidOperationException("海克斯选项已更新。");
            button.EmitSignal(BaseButton.SignalName.Pressed);
        });
    }

    internal static string PartyHexLabel(RelicModel relic)
    {
        try
        {
            string effect = Text(Member(relic, "DynamicDescription") ?? Member(relic, "Description"));
            return ModelTitle(relic) + " · " + effect;
        }
        catch { return relic.Id.Entry; }
    }

    private object? CaptureHex(Node screen)
    {
        if (!HexReady(screen))
        {
            WaitingForTeammates = Member(screen, "PresenterLocked") is true;
            Status = WaitingForTeammates ? "已选好海克斯，等待队友确认" : "等待海克斯选项就绪";
            return null;
        }
        var session = Member(screen, "_presenterSession");
        var attempts = hexAttempts.GetOrCreateValue(screen);
        bool self = Member(screen, "SelfPickMode") is true;
        bool forge = Text(Member(screen, "_metadataMode")) == "Forge";
        bool enemyOnly = Member(screen, "PresenterEnemyOnly") is true;
        bool canAdjust = Member(screen, "PresenterEnemyControls") is true;
        bool nextOnly = Member(screen, "_continueOnly") is true;
        var pool = Member(screen, self ? "_selfPickPool" : "CurrentRelics") as IReadOnlyList<RelicModel>;
        var buttons = Member(screen, self ? "_selfPickButtons" : "_holders") as IReadOnlyList<Button>;
        var rerolls = Member(screen, "_rerollButtons") as IReadOnlyList<Button>;
        var refresh = Member(screen, "_playerRuneRerollCounts") as IReadOnlyList<int>;
        var enemyRefresh = Member(screen, "EnemyHexRerollCounts") as IReadOnlyList<int>;
        int playerLimit = Member(screen, "_playerRuneRerollLimit") as int? ?? 1;
        int enemyLimit = Member(screen, "_enemyHexRerollLimit") as int? ?? 1;
        bool golden = Member(screen, "PresenterGoldenRerollActive") is true;
        var enemies = new List<object>();
        var removable = new Dictionary<int, string>();
        int enemyCount = Member(screen, "PresenterEnemyHexCount") as int? ?? 0;
        for (int i = 0; i < enemyCount; i++)
        {
            var entry = HexCall(screen, "PresenterEnemyHex", i);
            if (entry == null) continue;
            if (canAdjust && Member(entry, "Removed") is false) removable[i] = Text(Member(entry, "Title"));
            enemies.Add(new { slot = i + 1, name = Text(Member(entry, "Title")),
                description = Text(Member(entry, "Description")), removed = Member(entry, "Removed") is true,
                rarity = Text(Member(entry, "Rarity")), rerolls = enemyRefresh?.ElementAtOrDefault(i) ?? 0 });
        }
        // Only the native authority gets enemy controls. Bot seats select their own
        // runes without granting extra removal actions or charging the host twice.
        string? owner = removable.Count != 0 ? RunIdentity : null;
        int left = owner == null ? 0 : HexRemovals.Value.Remaining(owner, HexRemovalLimit);
        string enemyRule = left switch
        {
            0 => "本轮只按列表中的合法选项决策，可以刷新时再考虑刷新。",
            -1 => "先评估敌方效果，可移除或刷新高威胁项，保留有利项。",
            _ => $"本局还可移除 {left} 个敌方海克斯，优先留给高威胁项。刷新另算。"
        };
        object Context(string stage) => new
        {
            stage, title = Text(Member(screen, "_titleOverride")), enemies, selfPick = self, golden,
            instruction = forge ? "选择最适合当前牌组和血量的锻造。" :
                enemyRule + "再按牌组、已有符文与血量比较候选，计入新增卡牌的费用与配合。" +
                "金色刷新能提高稀有度且有多格可选时，保留最适配的一格，先刷新最弱的一格争取更好效果。普通刷新用于候选与构筑不合时。每次只换该格，拿到新选项后重新比较。remaining 为该格可用次数，选定或确认会结束选择。"
        };

        if (enemyOnly && !canAdjust && !nextOnly)
        {
            WaitingForTeammates = true;
            Status = "等待队友确认敌方海克斯";
            return null;
        }
        // Pending selections have exactly one continuation. They must not incur a second model call.
        var picked = self ? Member(screen, "_selfPickSelected") as RelicModel
            : Member(screen, "_pendingPlayerRuneSlot") is int pending ? pool?.ElementAtOrDefault(pending) : null;
        if (picked != null)
        {
            if (Member(screen, self ? "_selfPickConfirm" : "_playerRuneConfirm") is Button ok && HexButtonReady(ok))
                AddHexButton(screen, ok, "确认海克斯 · " + ModelTitle(picked), "confirm", new { id = picked.Id.ToString() });
            return Context("确认已选效果");
        }
        if (!self && !enemyOnly && Member(screen, "_signalNoise") is { } noise &&
            Member(noise, "Slot") is int noisy)
        {
            // The noise card itself writes to the clipboard. Its refresh restores the real option for free.
            if (rerolls?.ElementAtOrDefault(noisy) is Button restore && HexButtonReady(restore))
                AddHexButton(screen, restore, "恢复受干扰的海克斯选项", "hex_restore", new { slot = noisy + 1 });
            return Context("恢复选项");
        }

        if (enemyOnly)
        {
            if (session != null)
                Add(screen, "确认敌方海克斯", "confirm", null, () => HexCall(session, "ConfirmEnemyHexes"));
            else if (Member(screen, "_enemyOnlyConfirm") is Button confirm && HexButtonReady(confirm))
                AddHexButton(screen, confirm, nextOnly ? "继续探索" : "确认敌方海克斯", "confirm", null);
            if (actions.Count == 0 || nextOnly) return Context("继续");
        }
        else
        {
            if (pool == null || pool.Count == 0 || session == null && buttons?.Count != pool.Count)
            {
                Status = "等待海克斯候选加载";
                return null;
            }
            for (int index = 0; index < pool.Count; ++index)
            {
                int slot = index;
                var relic = pool[slot];
                var button = buttons?.ElementAtOrDefault(slot);
                if (session == null && !HexButtonReady(button)) continue;
                string name = ModelTitle(relic);
                var label = (forge ? "选择锻造 · " : "选择海克斯 · ") + name;
                var details = new
                {
                    slot = slot + 1, id = relic.Id.ToString(), name,
                    description = Text(Member(relic, "DynamicDescription") ?? Member(relic, "Description")),
                    relatedEffects = HexRelatedEffects(relic),
                    rarity = Text(self ? Member(relic, "Rarity") : HexCall(screen, "PresenterOptionRarity", slot)),
                    footer = self ? HexCall(relic, "GetSelectionFooterText") as string : HexCall(screen, "PresenterOptionFooter", slot) as string
                };
                var kind = forge ? "hex_forge" : "hex_rune";
                if (session != null)
                {
                    var id = kind + ":" + screen.GetInstanceId() + ":" + slot;
                    actions.Add(new LegalAction(id, label, kind, details));
                    dispatch.Add(id, () => HexCall(session, "Choose", slot));
                }
                else AddHexButton(screen, button!, label, kind, details);
            }
            if (actions.Count == 0) return null;
            if (!self && !forge)
                for (int index = 0; index < pool.Count; ++index)
                {
                    int slot = index;
                    int used = refresh?.ElementAtOrDefault(slot) ?? 0;
                    int remaining = HexRerollsLeft(playerLimit, used);
                    if (remaining == 0 || attempts.Contains(("hex_refresh", slot, used)) ||
                        HexCall(screen, "PresenterCanRerollOption", slot) is not true) continue;
                    string label = (golden ? "金色刷新 · " : "刷新符文 · ") + ModelTitle(pool[slot]);
                    var details = new { slot = slot + 1, golden, used, remaining,
                        upgradeTo = golden ? Text(Member(screen, "PresenterGoldenRerollRarity")) : null };
                    if (session != null)
                    {
                        string id = "hex_refresh:" + screen.GetInstanceId() + ":" + slot;
                        actions.Add(new LegalAction(id, label, "hex_refresh", details));
                        dispatch.Add(id, () => HexCall(session, "RerollOption", slot));
                    }
                    else if (rerolls?.ElementAtOrDefault(slot) is Button refreshButton && HexButtonReady(refreshButton))
                        AddHexButton(screen, refreshButton, label, "hex_refresh", details);
                }
        }
        if (canAdjust && actions.Count > 0)
        {
            var enemyButtons = Member(screen, "_enemyHexRerollButtons") as IReadOnlyList<Button>;
            var removeButtons = Member(screen, "_enemyHexRemoveButtons") as IReadOnlyList<Button>;
            for (int index = 0; index < enemyCount; ++index)
            {
                int slot = index;
                if (!removable.TryGetValue(slot, out string? title)) continue;
                int used = enemyRefresh?.ElementAtOrDefault(slot) ?? 0;
                if (left != 0 && !attempts.Contains(("hex_enemy_remove", slot, used)))
                {
                    string remove = $"移除敌方海克斯 · {title}";
                    var target = new { slot = slot + 1, used, removalsLeft = left };
                    if (session != null)
                    {
                        string id = "hex_enemy_remove:" + screen.GetInstanceId() + ":" + slot;
                        actions.Add(new LegalAction(id, remove, "hex_enemy_remove", target));
                        dispatch.Add(id, () => HexCall(session, "ToggleEnemyHexRemoved", slot));
                    }
                    else if (removeButtons?.ElementAtOrDefault(slot) is Button removeButton && HexButtonReady(removeButton))
                        AddHexButton(screen, removeButton, remove, "hex_enemy_remove", target);
                }
                int remaining = HexRerollsLeft(enemyLimit, used);
                if (remaining == 0 || attempts.Contains(("hex_enemy_refresh", slot, used)) ||
                    HexCall(screen, "PresenterCanRerollEnemyHex", slot) is not true) continue;
                string label = $"刷新第 {slot + 1} 个敌方海克斯 · {title}";
                var details = new { slot = slot + 1, used, remaining };
                if (session != null)
                {
                    string id = "hex_enemy_refresh:" + screen.GetInstanceId() + ":" + slot;
                    actions.Add(new LegalAction(id, label, "hex_enemy_refresh", details));
                    dispatch.Add(id, () => HexCall(session, "RerollEnemyHex", slot));
                }
                else if (enemyButtons?.ElementAtOrDefault(slot) is Button enemyButton && HexButtonReady(enemyButton))
                    AddHexButton(screen, enemyButton, label, "hex_enemy_refresh", details);
            }
        }
        foreach (var action in actions.Where(a => a.Kind is "hex_refresh" or "hex_enemy_refresh" or "hex_enemy_remove"))
        {
            if (Member(action.Details, "slot") is not int number) continue;
            int used = Member(action.Details, "used") as int? ?? 0;
            var submit = dispatch[action.Id];
            dispatch[action.Id] = () =>
            {
                if (action.Kind != "hex_enemy_remove")
                {
                    submit();
                    attempts.Add((action.Kind, number - 1, used));
                    return;
                }

                int slot = number - 1;
                if (owner == null || RunIdentity != owner || !HexReady(screen) ||
                    Member(screen, "PresenterEnemyControls") is not true ||
                    !attempts.Add((action.Kind, slot, used))) return;
                HexRemovals.Value.TryRemove(owner, HexRemovalLimit, () => EnemyRemoved(screen, slot), submit);
            };
        }
        return Context(enemyOnly ? "敌方海克斯" : forge ? "锻造" : self ? "符文自选" : "选择海克斯");
    }
}
