using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Models;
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
    private static bool HexStagePending(RunState run)
    {
        var mod = run.Modifiers.FirstOrDefault(m => m.GetType().FullName == "HextechRunes.HextechMayhemModifier");
        var coordinator = mod?.GetType().Assembly.GetType("HextechRunes.HextechRuneSelectionCoordinator");
        return coordinator?.GetMethod("GetInFlightStageSelection", BindingFlags.Static | BindingFlags.NonPublic |
            BindingFlags.Public, [typeof(RunState)])?.Invoke(null, [run]) is Task { IsCompleted: false };
    }

    // The native reroll counter only advances when the candidate actually changes.
    // Remember attempts on the overlay as well, including empty replacement pools.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Node, HashSet<(string Kind, int Slot)>> hexAttempts = new();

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

    private object? CaptureHex(Node screen)
    {
        if (!HexReady(screen)) { Status = "等待海克斯选项就绪或队友确认"; return null; }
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
        object Context(string stage) => new
        {
            stage, title = Text(Member(screen, "_titleOverride")), enemies, selfPick = self, golden,
            instruction = "结合牌组、已有符文、血量与敌方效果选一项。优先选适配的强化。可移除高威胁的敌方强化，保留对自己有利的效果。仅在收益明显时刷新，随后按新候选判断。"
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
                    rarity = Text(self ? Member(relic, "Rarity") : HexCall(screen, "PresenterOptionRarity", slot)),
                    footer = self ? null : HexCall(screen, "PresenterOptionFooter", slot) as string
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
            // At most one speculative refresh per slot, even for infinite-reroll presets.
            if (!self && !forge && (pool.Count > 1 || golden))
                for (int index = 0; index < pool.Count; ++index)
                {
                    int slot = index;
                    if (attempts.Contains(("hex_refresh", slot)) || refresh?.ElementAtOrDefault(slot) > 0 ||
                        HexCall(screen, "PresenterCanRerollOption", slot) is not true) continue;
                    string label = (golden ? "金色刷新 · " : "刷新符文 · ") + ModelTitle(pool[slot]);
                    var details = new { slot = slot + 1, golden };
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
                if (removable.TryGetValue(slot, out string? title) && !attempts.Contains(("hex_enemy_remove", slot)))
                {
                    string remove = $"移除敌方海克斯 · {title}";
                    var target = new { slot = slot + 1 };
                    if (session != null)
                    {
                        string id = "hex_enemy_remove:" + screen.GetInstanceId() + ":" + slot;
                        actions.Add(new LegalAction(id, remove, "hex_enemy_remove", target));
                        dispatch.Add(id, () => HexCall(session, "ToggleEnemyHexRemoved", slot));
                    }
                    else if (removeButtons?.ElementAtOrDefault(slot) is Button removeButton && HexButtonReady(removeButton))
                        AddHexButton(screen, removeButton, remove, "hex_enemy_remove", target);
                }
                if (attempts.Contains(("hex_enemy_refresh", slot)) || enemyRefresh?.ElementAtOrDefault(slot) > 0 ||
                    HexCall(screen, "PresenterCanRerollEnemyHex", slot) is not true) continue;
                string label = $"刷新第 {slot + 1} 个敌方海克斯";
                var details = new { slot = slot + 1 };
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
            var submit = dispatch[action.Id];
            dispatch[action.Id] = () =>
            {
                submit();
                attempts.Add((action.Kind, number - 1));
            };
        }
        return Context(enemyOnly ? "敌方海克斯" : forge ? "锻造" : self ? "符文自选" : "选择海克斯");
    }
}
