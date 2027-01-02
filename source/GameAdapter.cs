using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

/// <summary>All entry points run on the Godot main thread. Reads live native models and dispatches native UI semantics.</summary>
public sealed partial class GameAdapter
{
    private readonly Dictionary<string, Action> dispatch = new(StringComparer.Ordinal);
    private readonly List<LegalAction> actions = new();
    private readonly List<Task> nativeTasks = new();
    private string? nativeFailure;
    private bool selectionWaiting;
    public bool AllowNativeUiFallback { get; set; }
    public string Status { get; private set; } = "等待游戏场景。";
    public bool InCombat => CombatManager.Instance.IsInProgress;
    public bool RunActive => RunManager.Instance.IsInProgress;
    // The last survivor can briefly have zero HP before Fairy in a Bottle
    // resolves. Do not pause the whole party or write a loss during that hit.
    public bool RunFinished => RunManager.Instance.HasRunEnded ||
        RunManager.Instance.IsGameOver && !CombatManager.Instance.IsInProgress;
    public string? RunIdentity => RunManager.Instance.DebugOnlyGetState() is { } run && CoopRun.Local(run) != null
        ? NativeRunIdentity(run) : null;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, RunInstanceIdentity> UnsavedRunIds = new();
    private sealed class RunInstanceIdentity { public string Value { get; } = Guid.NewGuid().ToString("N"); }
    private static string NativeRunIdentity(MegaCrit.Sts2.Core.Runs.IRunState run)
    {
        // Native RunManager persists _startTime as SerializableRun.StartTime and restores it on continuation.
        // Scope includes character/seed for older saves and a per-object fallback for isolated unsaved bootstraps.
        string start = Member(RunManager.Instance, "_startTime") is long timestamp && timestamp > 0
            ? timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "session-" + UnsavedRunIds.GetValue(run, static _ => new RunInstanceIdentity()).Value;
        var player = CoopRun.Local(run);
        string seat = player != null && CoopRun.IsMultiplayer(run) ? ":coop-" + (CoopRun.Seat(run, player) + 1) : "";
        return "run-v2:" + start + ":" + run.Rng.StringSeed + ":" + player?.Character.Id + ":" + run.AscensionLevel + seat;
    }
    public object? CaptureRunObservation()
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        var player = CoopRun.Local(run);
        return run == null || player == null ? null : new
        {
            runKey = RunIdentity, run.CurrentActIndex, run.ActFloor, run.TotalFloor,
            player = SnapshotPlayer(player), team = CoopRun.Team(run),
            currentMapPoint = run.CurrentMapCoord is { } point ? new { row = point.row, column = point.col } : null,
            room = run.CurrentRoom?.GetType().Name
        };
    }

    public bool TryHandleTutorial()
    {
        if (NModalContainer.Instance?.OpenModal is not Node modal || !LiveVisible(modal)
            || !modal.GetType().Name.Contains("Ftue", StringComparison.Ordinal)) return false;
        var confirm = Walk(modal).OfType<NClickableControl>().FirstOrDefault(n => Enabled(n)
            && n.Name.ToString().Contains("Confirm", StringComparison.Ordinal));
        if (confirm == null) return false;
        Click(confirm);
        return true;
    }

    public DecisionFrame? Capture()
    {
        WaitingForTeammates = false;
        CurrentShop = null;
        SelectedShopCard = null;
        SelectionScope = null;
        RemovingShopCard = false;
        CurrentUpgrade = null;
        SelectionReadyToConfirm = false;
        picker = null;
        SubmittedConfirmation = null;
        ToyScreen = 0;
        dispatch.Clear();
        actions.Clear();
        selectionWaiting = false;
        foreach (var task in nativeTasks.Where(t => t.IsCompleted).ToArray())
        {
            if (task.IsFaulted) nativeFailure = task.Exception?.GetBaseException().Message;
            nativeTasks.Remove(task);
        }
        if (nativeFailure != null)
        {
            Status = "原生动作反馈：" + nativeFailure;
            nativeFailure = null;
            throw new InvalidOperationException(Status);
        }
        if (!RunActive || NRun.Instance == null) { Status = "等待进入一局游戏。"; return null; }
        if (RunFinished) { Status = "本局已结束。"; return null; }
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run == null) return null;
        var hex = HexOverlay;
        if (InCombat && hex == null) { Status = "战斗交由 CombatSolver 执行。"; return null; }
        if (RunManager.Instance.IsPaused || RunManager.Instance.IsChangingRooms && hex == null && !HexNestedChoice(run))
        { Status = "等待场景转换或继续游戏。"; return null; }
        var player = CoopRun.Local(run);
        if (player == null || !CoopRun.CanAct(run)) { Status = "等待本机角色与对局同步。"; return null; }
        bool coop = CoopRun.IsMultiplayer(run);
        Node? scene = hex ?? ActiveScreenContext.Instance.GetCurrentScreen() as Node;
        if (scene == null || !LiveVisible(scene)) { Status = "等待可操作场景。"; return null; }
        // Menu/settings/deck inspection screens intentionally have no gameplay actions.
        string sceneType = scene is NMapScreen ? nameof(NMapScreen) : scene.GetType().Name;
        if (IsBlocked(sceneType)) { Status = "等待返回游戏决策界面。"; return null; }
        if (sceneType is "NEventRoom" or "NMapScreen" && HexStagePending(run))
        { Status = "等待本幕海克斯与遗物效果结算"; return null; }
        if (hex == null && coop && AwaitParty(scene, player)) return null;
        if (scene is not (NRewardsScreen or NCardRewardSelectionScreen)) openedRewardCards = false;
        object extra;
        object[]? capturedMap = null;
        if (hex != null)
        {
            var selection = CaptureHex(hex);
            if (selection == null || actions.Count == 0) return null;
            extra = selection;
        }
        else if (NModalContainer.Instance?.OpenModal is Node modal && ReferenceEquals(modal, scene))
        {
            if (sceneType.Contains("Ftue", StringComparison.Ordinal))
                foreach (var confirm in Walk(scene).OfType<NClickableControl>().Where(n => Enabled(n) && n.Name.ToString().Contains("Confirm", StringComparison.Ordinal)))
                    Add(confirm, "确认教学提示", "tutorial", null, () => Click(confirm));
            extra = new { text = VisibleTexts(scene), modal = true };
        }
        else if (scene is NMapScreen mapScreen)
        {
            // Also applies when revalidating a queued travel action just before voting.
            if (PendingRestChoice(run)) { Status = "等待本机完成休息点操作。"; return null; }
            extra = CaptureMap(mapScreen, run, out capturedMap);
            // Browsing the map and the travel animation expose side controls, never a route decision.
            if (actions.Count == 0) { Status = "等待地图开放移动。"; return null; }
        }
        else if (scene is NCombatRoom or NPlayerHand)
        {
            // The room outlives CombatManager.IsInProgress. During victory effects its
            // combat controls are still visible. Only visual-only rooms have a real proceed.
            AddProgressButtons(scene);
            if (actions.Count == 0) { Status = "等待战斗结算。"; return null; }
            extra = new { text = VisibleTexts(scene) };
        }
        else if (scene is NCrystalSphereScreen)
        {
            extra = CaptureCrystalSphere(scene);
        }
        else if (scene is NSimpleCardsViewScreen)
        {
            // Pandora's Box and similar effects show the transformed cards on a
            // read-only capstone. Its View Upgrades toggle does not close it.
            // Use the native confirm button that is wired to OnReturnButtonPressed.
            if (Member(scene, "_confirmButton") is NClickableControl confirm && Enabled(confirm))
                Add(confirm, "关闭卡牌展示并继续", "continue", null, () => Click(confirm));
            else
            {
                selectionWaiting = true;
                Status = "等待卡牌展示确认按钮就绪。";
            }
            extra = new { text = VisibleTexts(scene) };
        }
        else if (scene is ICardSelectionScreen or NCardRewardSelectionScreen or NCardGridSelectionScreen or NChooseABundleSelectionScreen)
        {
            extra = CaptureCards(scene, player);
        }
        else if (scene is NRewardsScreen rewardsScreen)
        {
            extra = CaptureRewards(rewardsScreen, player);
            // A reward transition can briefly leave only the scrolling and navigation controls.
            if (actions.Count == 0 && !selectionWaiting) { Status = "等待奖励选项就绪。"; return null; }
        }
        else if (coop && scene is NTreasureRoom sharedChest && run.Players.Count > 1)
        {
            extra = CaptureSharedChest(sharedChest);
            if (actions.Count == 0) { Status = "等待共享宝箱结算。"; return null; }
        }
        else if (scene is NChooseARelicSelection || sceneType == "NTreasureRoom")
        {
            foreach (var node in Walk(scene).OfType<NClickableControl>().Where(Enabled))
            {
                if (node.GetType().Name is "NRelicBasicHolder" or "NTreasureRoomRelicHolder")
                {
                    var relic = Member(Member(node, "Relic"), "Model") ?? Member(node, "RelicModel");
                    Add(node, "选择遗物：" + ModelTitle(relic), "relic", SnapshotModel(relic), () => Click(node));
                }
                else if (node.Name.ToString() == "Chest" || node.GetType().Name == "NTreasureButton")
                    Add(node, "打开宝箱", "open_chest", null, () => Click(node));
            }
            AddProgressButtons(scene);
            // Skip unlocks 2.5 s after the chest opens. A single enabled holder can resolve immediately.
            if (scene is NTreasureRoom treasure && (actions.Count == 0 ||
                Member(scene, "_isRelicCollectionOpen") is true && !Enabled(treasure.ProceedButton) &&
                (actions is not [{ Kind: "relic" }] || Member(treasure, "_relicCollection") is not NTreasureRoomRelicCollection { HoldersInUse.Count: 1 })))
            { Status = "等待宝箱选项就绪。"; return null; }
            extra = new { text = VisibleTexts(scene) };
        }
        else if (Walk(scene).OfType<NMerchantInventory>().FirstOrDefault(i => i.IsOpen) is { } inventory)
        {
            extra = CaptureShop(inventory, player);
        }
        else if ((scene is NMerchantRoom or MegaCrit.Sts2.Core.Nodes.Events.Custom.NFakeMerchant)
            && CaptureMerchantChoice(scene, player))
        {
            if (actions.Count == 0) return null;
            extra = new { choice = "开店前在投掷污浊药水和保留药水之间选择。", text = VisibleTexts(scene) };
        }
        else if (scene is NMerchantRoom merchantRoom)
        {
            var merchant = merchantRoom.MerchantButton;
            if (Enabled(merchant))
                Add(merchant, "查看商店商品", "open_shop", null, merchantRoom.OpenInventory);
            AddProgressButtons(scene);
            extra = new { text = VisibleTexts(scene) };
        }
        else if (scene is NRestSiteRoom restSite)
        {
            extra = CaptureRestSite(restSite, player);
        }
        else if (sceneType == "NEventRoom" || Walk(scene).OfType<NEventOptionButton>().Any(LiveVisible))
        {
            extra = CaptureEvent(scene);
        }
        else
        {
            foreach (var merchant in Walk(scene).OfType<NClickableControl>().Where(b => Enabled(b) && b.GetType().Name == "NMerchantButton"))
                Add(merchant, "查看商店商品", "open_shop", null, () => Click(merchant));
            AddProgressButtons(scene);
            if (AllowNativeUiFallback && !coop) AddNativeFallback(scene);
            extra = new { text = VisibleTexts(scene) };
        }
        if (selectionWaiting) return null;
        if (actions.Count == 0)
        {
            if (AllowNativeUiFallback && !coop) AddNativeFallback(scene);
            if (actions.Count == 0) { Status = "等待原生可用动作：" + sceneType; return null; }
        }
        if (LocalAdvisorPotions && hex == null && ToyScreen == 0 && !ShopActionPending &&
            actions.Any(a => a.Kind is "travel" or "reward" or "rest" or "event" or "relic" or "purchase" or "remove_card" ||
                a.Kind.StartsWith("replace_potion_", StringComparison.Ordinal)))
            CaptureLocalPotions(scene, player);
        var state = new
        {
            runKey = NativeRunIdentity(run), dread = DreadSnapshot(run),
            currentMapPoint = run.CurrentMapCoord is { } coordinate ? new { row = coordinate.row, column = coordinate.col } : null,
            sceneType, sceneInstance = scene.GetInstanceId(), run.CurrentActIndex, run.ActFloor,
            run.TotalFloor, run.AscensionLevel, room = run.CurrentRoom?.GetType().Name,
            actMap = capturedMap ?? (GravityMap.Active(run) ? [] : SnapshotActMap(run)),
            player = SnapshotPlayer(player), context = extra, team = (object?)null, votes = (object?)null,
            // Visible controls include enabled/selection state, but exclude position, animation, frame clock and VFX.
            // On a virtualized map only the travel actions matter. Scrolling can recycle distant controls.
            controls = scene is NMapScreen ? [] : Walk(CardSelectionScope(scene)).Where(n => n is NClickableControl || n is NCardHolder).Where(LiveVisible)
                .Select(n => new { id = n.GetInstanceId(), type = n.GetType().Name, enabled = n is NClickableControl b ? b.IsEnabled : Member(n, "_isClickable") }).ToArray()
        };
        // The full display state is still sent to the model. Ignore animated
        // previews and hover labels when validating a deck operation.
        string? pickerKey = picker?.Key;
        var stable = pickerKey == null ? JsonSerializer.Serialize(new { state, actions })
            : JsonSerializer.Serialize(new { pickerKey, bindings = actions.Select(a => new { a.Id, card = (a.Details as ShopCardChoice)?.cardKey }) });
        string token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stable)));
        Status = "可决策：" + sceneType;
        // Votes and team resources inform a local decision. Peer activity alone must not
        // invalidate a pending local action or repeatedly start a new model request.
        return new DecisionFrame(token, sceneType,
            coop ? state with { team = CoopRun.Team(run), votes = PartyVotes(scene, player) } : state,
            actions.ToArray()) { PickerKey = pickerKey };
    }

    public Task ExecuteAsync(string token, string actionId)
    {
        if (!TryExecuteCurrent(token, actionId))
            throw new InvalidOperationException("游戏状态已更新，请使用新场景重新决策。");
        return Task.CompletedTask;
    }

    internal bool TryExecuteCurrent(string token, string actionId, bool keepPotions = false, DecisionFrame? request = null)
    {
        var fresh = Capture();
        if (fresh == null) return false;
        if (token != fresh.Token)
        {
            if (request?.Token != token || RebindPickerAction(request, fresh, actionId) is not { } bound) return false;
            actionId = bound.Id;
        }
        if (!dispatch.TryGetValue(actionId, out var execute))
            throw new InvalidOperationException("动作需要来自当前场景的合法动作列表。");
        // A native purchase/event may await another card-selection screen. Dispatch without awaiting that nested choice.
        var selectedAction = fresh.Actions.First(a => a.Id == actionId);
        var submitted = NextSubmittedSelection(selectedAction);
        bool keep = fresh.Scene == "NRewardsScreen" && (selectedAction.Kind == "continue" || keepPotions && selectedAction.Kind == "reward")
            || fresh.Scene == "NCardRewardSelectionScreen" && openedRewardCards && keepPotions;
        execute();
        submittedSelection = submitted;
        if (keep) KeepPendingPotions();
        Status = "已提交原生动作：" + actionId;
        return true;
    }

    private object CaptureMap(NMapScreen screen, IRunState run, out object[] graph)
    {
        var points = Walk(screen).OfType<NMapPoint>().Where(n => n.Point != null && !n.IsQueuedForDeletion()).ToArray();
        var gravity = GravityMap.Read(run);
        if (gravity != null)
        {
            graph = [];
            var legal = points.Where(p => p.IsEnabled && p.State == MapPointState.Travelable && gravity.Available.Contains(p.Point.coord))
                .OrderBy(p => p.Point.coord.row).ThenBy(p => p.Point.coord.col).ThenByDescending(LiveVisible)
                .DistinctBy(p => p.Point.coord).ToArray();
            var offer = gravity.Offer(legal.Any(p => p.Point.PointType == MapPointType.Boss));
            var progress = !offer.started ? "本幕起点" : offer.bossAvailable ? "首领已解锁" :
                $"再过 {offer.remaining} 间解锁首领";
            // Don't decide on a partial set while the map or a new round of voting is being built.
            if (screen.IsTravelEnabled && !screen.IsTraveling && legal.Length == gravity.Available.Count)
                foreach (var point in legal)
                {
                    var p = point.Point;
                    var detail = new GravityDestination(p.coord.row, p.coord.col, p.PointType.ToString(),
                        p.Quests.Select(q => new { id = q.Id.ToString(), name = ModelTitle(q) }).ToArray());
                    Add(point, $"前往{MapRoomName(detail.type)} · {progress}", "travel",
                        detail, () => SelectMapPoint(screen, point));
                }
            return new { screen.IsTravelEnabled, screen.IsTraveling, gravity = offer };
        }
        if (screen.IsTravelEnabled && !screen.IsTraveling)
            foreach (var point in points.Where(p => p.IsEnabled && p.State == MapPointState.Travelable)
                .OrderBy(p => p.Point.coord.row).ThenBy(p => p.Point.coord.col).ThenByDescending(LiveVisible)
                .DistinctBy(p => p.Point.coord))
                Add(point, $"前往 {point.Point.coord.row} 层 {point.Point.coord.col} 列 · {MapRoomName(point.Point.PointType.ToString())}", "travel",
                    MapInfo(point.Point), () => SelectMapPoint(screen, point));
        graph = SnapshotActMap(run, points.Select(n => n.Point));
        return new { screen.IsTravelEnabled, screen.IsTraveling, map = graph };
    }

    private static string MapRoomName(string type) => type switch
    {
        "Monster" => "战斗", "Elite" => "精英", "Boss" => "首领", "Unknown" => "问号",
        "RestSite" => "休息点", "Shop" => "商店", "Treasure" => "宝箱", "Ancient" => "先古",
        _ => type
    };

    // Event buttons expose a relic directly or describe the exchange in public hover tips.
    // Keep costs separate from rewards. Never inspect the event's RNG, state or callback.
    private static object EventOffer(NEventOptionButton button, bool lethal)
    {
        var option = button.Option;
        var evt = button.Event;
        string eventId = evt.Id.ToString();
        string optionId = option.TextKey[(option.TextKey.LastIndexOf('.') + 1)..];
        bool ancient = evt is AncientEventModel;
        RelicModel? relic = option.Relic;
        object? card = null, costCard = null, costRelic = null;
        if (!ancient && !option.IsProceed && relic == null)
        {
            // These three choices explicitly omit the tea's own hover tip.
            relic = option.TextKey switch
            {
                "TEA_MASTER.pages.INITIAL.options.BONE_TEA" => ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.BoneTea>(),
                "TEA_MASTER.pages.INITIAL.options.EMBER_TEA" => ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.EmberTea>(),
                "TEA_MASTER.pages.INITIAL.options.TEA_OF_DISCOURTESY" => ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.TeaOfDiscourtesy>(),
                _ => null
            };
            foreach (var tip in option.HoverTips)
            {
                if (tip.CanonicalModel is RelicModel item)
                {
                    if (evt is MegaCrit.Sts2.Core.Models.Events.RanwidTheElder ||
                        evt is MegaCrit.Sts2.Core.Models.Events.RelicTrader && costRelic == null)
                        costRelic = SnapshotModel(item);
                    else relic ??= item;
                }
                else if (tip is MegaCrit.Sts2.Core.HoverTips.CardHoverTip preview)
                {
                    var c = preview.Card;
                    if (evt is MegaCrit.Sts2.Core.Models.Events.SlipperyBridge or MegaCrit.Sts2.Core.Models.Events.WarHistorianRepy ||
                        c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse)
                        costCard ??= SnapshotCard(c);
                    else if (relic == null) card ??= SnapshotCard(c);
                }
            }
        }
        return new { eventId, optionId, eventKey = $"{eventId}.{optionId}", ancient, shared = evt.IsShared,
            description = Text(option.Description), lethal, relic = SnapshotModel(relic), card, costRelic, costCard };
    }

    private object CaptureEvent(Node scene)
    {
        foreach (var option in Walk(scene).OfType<NEventOptionButton>().Where(b => Enabled(b) && !b.Option.IsLocked))
        {
            var o = option.Option;
            bool lethal = o.WillKillPlayer != null && option.Event.Owner != null && o.WillKillPlayer(option.Event.Owner);
            Add(option, Text(o.Title), o.IsProceed ? "continue" : "event", EventOffer(option, lethal), () => Click(option));
        }
        if (actions.Count == 0)
        {
            foreach (var dialogue in Walk(scene).OfType<NClickableControl>().Where(n => Enabled(n) && n.Name.ToString() == "DialogueHitbox"))
                Add(dialogue, "继续古神对话", "dialogue", null, () => Click(dialogue));
            AddProgressButtons(scene);
        }
        return new { text = VisibleTexts(scene), options = Walk(scene).OfType<NEventOptionButton>().Where(LiveVisible).Select(n => new { title = Text(n.Option.Title), description = Text(n.Option.Description), n.Option.IsLocked }).ToArray() };
    }

    private static Node CardSelectionScope(Node scene)
    {
        if (scene is not ICardSelectionScreen) return scene;
        foreach (string name in new[] { "_previewContainer", "_upgradeSinglePreviewContainer", "_upgradeMultiPreviewContainer", "_enchantSinglePreviewContainer", "_enchantMultiPreviewContainer", "_bundlePreviewContainer" })
            if (Member(scene, name) is Control preview && LiveVisible(preview)) return preview;
        return scene;
    }

    internal bool SelectionReadyToConfirm { get; private set; }
    internal string? SelectionScope { get; private set; }
    internal bool RemovingShopCard { get; private set; }

    // STS2Mobile pins a single choice and enables this specific native button
    // synchronously. Ordinary card holders, skip and deck pickers are unrelated.
    private static NConfirmButton? TouchCardConfirm(Node scene) =>
        scene is NCardRewardSelectionScreen or NChooseACardSelectionScreen &&
        scene.GetNodeOrNull<NConfirmButton>("AndroidMobileConfirm") is { } button && Enabled(button)
            ? button : null;

    private static void PressSingleCard(Node scene, object? completion, NCardHolder holder, CardModel card)
    {
        holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
        // Vanilla completes at Pressed. Only finish a mobile preview still
        // owned by this invocation and this exact card, before yielding input.
        if (Member(completion, "Task") is not Task { IsCompleted: false } ||
            !LiveVisible(scene) || !ReferenceEquals(scene, ActiveScreenContext.Instance.GetCurrentScreen()) ||
            !ReferenceEquals(completion, Member(scene, "_completionSource")) ||
            !LiveVisible(holder) || !ReferenceEquals(holder.CardModel, card) || !scene.IsAncestorOf(holder) ||
            TouchCardConfirm(scene) is not { } confirm) return;
        Click(confirm);
    }

    private object CaptureCards(Node scene, Player? player = null, bool localCombatChoice = false)
    {
        object? completion = Member(scene, "_completionSource");
        if (Member(completion, "Task") is Task { IsCompleted: true }
            || Member(scene, "_screenComplete") is true)
        { selectionWaiting = true; Status = "等待选牌结果进入原生动作队列。"; return new { selectionCompleted = true }; }
        if (scene is NChooseACardSelectionScreen && Member(scene, "_openedTicks") is ulong opened
            && Time.GetTicksMsec() - opened <= 350)
        { selectionWaiting = true; Status = "等待选牌界面入场完成。"; return new { selectionEntering = true }; }
        var selected = Items(Member(scene, "_selectedCards")).OfType<CardModel>().ToArray();
        if (scene is NDeckCardSelectScreen && selected.Length == 1)
            SelectedShopCard = ShopObjectKey(selected[0]);
        var prefs = Member(scene, "_prefs");
        // The game reuses the picker, including its card models, on a second visit.
        // Its completion source identifies a single invocation even after cancelling.
        SelectionScope = ShopObjectKey(completion ?? scene);
        RemovingShopCard = scene is NDeckCardSelectScreen && ShopVisit != null &&
            Member(Member(prefs, "Prompt"), "LocEntryKey") as string == "TO_REMOVE";
        Node selectionScope = CardSelectionScope(scene);
        bool preview = !ReferenceEquals(selectionScope, scene);
        bool deckOperation = !localCombatChoice && scene is NDeckTransformSelectScreen or NDeckEnchantSelectScreen;
        bool confirmSubmitted = false;
        if (player != null && completion != null && (deckOperation || scene is NDeckCardSelectScreen))
        {
            picker = ReadPicker(scene, player, completion, selected, prefs, preview, deckOperation);
            confirmSubmitted = preview && picker.OwnedBy(submittedSelection);
        }
        var grid = Walk(scene).OfType<NCardGrid>().FirstOrDefault();
        var holders = Walk(scene).OfType<NCardHolder>().Where(LiveVisible).Where(h => h.CardModel != null && h.GetType().Name != "NPreviewCardHolder").ToArray();
        if (scene is NCardRewardSelectionScreen or NChooseACardSelectionScreen)
        {
            // The alternatives appear first. During the native 350 ms input lock, a skip-only frame is incomplete.
            var options = scene is NChooseACardSelectionScreen
                ? Items(Member(scene, "_cards")).OfType<CardModel>()
                : Items(Member(scene, "_options")).Select(o => Member(o, "Card")).OfType<CardModel>();
            var pickable = holders.Where(h => Member(h, "_isClickable") is true && h.Hitbox.IsEnabled).Select(h => h.CardModel).ToHashSet();
            if (completion == null || options.Any(card => !pickable.Contains(card)))
            {
                selectionWaiting = true;
                Status = "等候奖励卡牌就绪。";
                return new { selectionEntering = true };
            }
        }
        if (!preview)
        {
            foreach (var bundle in Walk(scene).OfType<NCardBundle>().Where(LiveVisible).Where(b => Enabled(b.Hitbox)))
                Add(bundle, "选择卡牌组合：" + string.Join("、", bundle.Bundle.Select(c => c.Title)), "select_bundle",
                    new { cards = bundle.Bundle.Select(SnapshotCard).ToArray() }, () => bundle.EmitSignal(NCardBundle.SignalName.Clicked, bundle));
            foreach (var holder in holders.Where(h => scene is not NChooseABundleSelectionScreen && Member(h, "_isClickable") is not false && h.Hitbox.IsEnabled))
            {
                var card = holder.CardModel!;
                bool isSelected = selected.Contains(card);
                Add(holder, (isSelected ? "取消选择：" : "选择卡牌：") + card.Title, "select_card",
                    new ShopCardChoice(localCombatChoice ? card.Id.Entry : SnapshotCard(card), isSelected, ShopObjectKey(card)), () =>
                {
                    if (!LiveVisible(holder) || holder.CardModel != card || !holder.Hitbox.IsEnabled ||
                        Member(holder, "_isClickable") is false)
                        throw new InvalidOperationException("卡牌位置已更新，重新评估。");
                    if (scene is NCardGridSelectionScreen && grid != null) grid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder);
                    else if (scene is NCardRewardSelectionScreen or NChooseACardSelectionScreen)
                        PressSingleCard(scene, completion, holder, card);
                    else holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
                });
            }
            // A large deck has native holders for only the visible rows. The same
            // selection callback accepts any card in the grid's filtered list.
            if (scene is NDeckCardSelectScreen or NDeckUpgradeSelectScreen or NDeckTransformSelectScreen or NDeckEnchantSelectScreen or NSimpleCardSelectScreen &&
                grid != null && actions.Any(action => action.Kind == "select_card"))
            {
                var displayed = holders.Select(holder => holder.CardModel).ToHashSet(ReferenceEqualityComparer.Instance);
                var pick = scene.GetType().GetMethod("OnCardClicked", BindingFlags.NonPublic | BindingFlags.Instance,
                    null, [typeof(CardModel)], null);
                if (pick != null)
                    foreach (var card in grid.SortedCards.Where(card => !displayed.Contains(card)))
                    {
                        bool isSelected = selected.Contains(card);
                        string key = ShopObjectKey(card);
                        var details = new ShopCardChoice(localCombatChoice ? card.Id.Entry : SnapshotCard(card), isSelected, key);
                        string id = $"select_card:{grid.GetInstanceId()}:{key}";
                        actions.Add(new LegalAction(id, (isSelected ? "取消选择：" : "选择卡牌：") + card.Title, "select_card", details));
                        dispatch[id] = () => pick.Invoke(scene, [card]);
                    }
            }
        }
        foreach (var button in Walk(selectionScope).OfType<NClickableControl>().Where(Enabled))
        {
            string type = button.GetType().Name;
            if (type is "NConfirmButton" or "NChoiceSelectionSkipButton" or "NCardRewardAlternativeButton")
                Add(button, type == "NConfirmButton" ? (preview ? "确认当前选牌结果" : "确认已选卡牌") : ButtonText(button, type == "NChoiceSelectionSkipButton" ? "跳过选牌" : "选择替代奖励"), type == "NConfirmButton" ? "confirm" : "alternative", new { text = VisibleTexts(button), alternative = SnapshotModel(Member(button, "_alternative")), confirmSubmitted }, () => Click(button));
            else if (type == "NBackButton")
                Add(button, preview ? "返回选牌" : "取消本次选牌", "cancel_selection", null, () => Click(button));
        }
        if (localCombatChoice) return scene.GetType().Name;
        if (deckOperation && picker != null)
        {
            BindPickerActions();
            if (preview && !actions.Any(a => a.Kind == "confirm"))
            {
                selectionWaiting = true;
                Status = "等待选牌预览确认按钮就绪。";
                return new { selectionEntering = true };
            }
        }
        // A native picker can leave its other tiles clickable during confirmation.
        // Once the requested count is reached, another click can undo a valid pick.
        SelectionReadyToConfirm = preview || TouchCardConfirm(scene) != null ||
            scene is NChooseABundleSelectionScreen && Member(scene, "_selectedBundle") is NCardBundle ||
            selected.Length > 0 && Member(prefs, "MaxSelect") is int limit && limit > 0 && selected.Length >= limit;
        if (player != null && (scene is NDeckUpgradeSelectScreen ||
            (scene is NDeckCardSelectScreen or NDeckTransformSelectScreen or NDeckEnchantSelectScreen or NSimpleCardSelectScreen &&
             Member(prefs, "MaxSelect") is int max && max > 1)))
            return CaptureUpgradeSelection(scene, player, selected, preview, prefs);
        return new
        {
            pendingPotions = openedRewardCards && scene is NCardRewardSelectionScreen ? PendingPotionInfo() : null,
            selectionScreen = scene.GetType().Name, selectionInstance = scene.GetInstanceId(),
            selectionSession = completion == null ? (int?)null : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(completion),
            promptKey = Member(Member(prefs, "Prompt"), "LocEntryKey") as string,
            prompt = Text(Member(prefs, "Prompt")), minSelect = Member(prefs, "MinSelect"), maxSelect = Member(prefs, "MaxSelect"),
            cancelable = Member(prefs, "Cancelable"), manualConfirmation = Member(prefs, "RequireManualConfirmation"), preview,
            selected = selected.Select(SnapshotCard).ToArray(),
            selectedCardKey = SelectedShopCard,
            transformPreview = preview && scene is NDeckTransformSelectScreen ? "确认执行随机变化；轮播卡牌为动画示意" : null,
            text = preview && scene is NDeckTransformSelectScreen ? Array.Empty<string>() : VisibleTexts(selectionScope)
        };
    }

    private void AddProgressButtons(Node scene, bool rewardsSettled = false)
    {
        foreach (var button in Walk(scene).OfType<NClickableControl>().Where(Enabled))
            if (button.GetType().Name is "NProceedButton" or "NChoiceSelectionSkipButton")
                Add(button, ButtonText(button, "继续前进"), button.GetType().Name == "NProceedButton" ? "continue" : "skip",
                    new { skipsRewards = scene is NRewardsScreen or NTreasureRoom && Member(button, "IsSkip") is true, rewardsSettled }, () => Click(button));
    }

    private string? crystalObservationKey;
    private ScryAnalysis? crystalAnalysis;
    private string? crystalToolSwitchKey;

    private object CaptureCrystalSphere(Node scene)
    {
        var entity = Member(scene, "_entity");
        bool finished = Member(entity, "IsFinished") is true;
        int remaining = Member(entity, "DivinationCount") is int count ? count : 0;
        string current = Text(Member(entity, "CrystalSphereTool"));
        var cells = Walk(scene).OfType<NCrystalSphereCell>().Where(LiveVisible).OrderBy(c => c.Entity.Y).ThenBy(c => c.Entity.X).ToArray();
        // Read Item only after its cell is exposed. Never read item.Position or the hidden cells' Item.
        // Intrinsic icon size distinguishes small/large gold and common/rare potion artwork.
        var visibleIds = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        var observation = cells.Select(c =>
        {
            if (c.Entity.IsHidden) return new ScryCell(c.Entity.X, c.Entity.Y, true, null, null);
            var item = c.Entity.Item;
            if (item == null) return new ScryCell(c.Entity.X, c.Entity.Y, false, null, null);
            if (!visibleIds.TryGetValue(item, out string? id))
                visibleIds[item] = id = "visible-" + c.Entity.X + "-" + c.Entity.Y;
            string kind = item.GetType().Name;
            if (kind == "CrystalSphereGold" && item.Size.X == 2) kind += "Large";
            if (kind == "CrystalSpherePotion" && item.Size.X == 2) kind += "Rare";
            return new ScryCell(c.Entity.X, c.Entity.Y, false, id, kind);
        }).ToArray();
        string observationKey = scene.GetInstanceId() + ":" + remaining + ":" + JsonSerializer.Serialize(observation);
        if (crystalAnalysis == null || crystalObservationKey != observationKey)
        {
            crystalAnalysis = CrystalSpherePlanner.Analyze(observation,
                cells.Length == 0 ? 0 : cells.Max(c => c.Entity.X) + 1,
                cells.Length == 0 ? 0 : cells.Max(c => c.Entity.Y) + 1, remaining);
            crystalObservationKey = observationKey;
        }
        var analysis = crystalAnalysis;
        var candidates = analysis.candidates.ToDictionary(c => (c.x, c.y, c.tool));
        var legalCells = cells.Where(c => Enabled(c) && c.Entity.IsHidden).ToArray();
        if (!finished)
        {
            foreach (var cell in legalCells)
            {
                candidates.TryGetValue((cell.Entity.X, cell.Entity.Y, current), out var evaluation);
                Add(cell, $"水晶球占卜格子（{cell.Entity.X}, {cell.Entity.Y}）", "scry_cell",
                    new { x = cell.Entity.X, y = cell.Entity.Y, newCells = evaluation?.newCells }, () => Click(cell));
            }
            foreach (var tool in Walk(scene).OfType<NClickableControl>().Where(n => Enabled(n) && n.GetType().Name == "NDivinationButton" && crystalToolSwitchKey != observationKey))
            {
                bool big = tool.Name.ToString().Contains("Big");
                if ((big && current == "Big") || (!big && current == "Small")) continue;
                Add(tool, big ? "切换大范围占卜工具" : "切换单格占卜工具", "scry_tool", new { tool = big ? "Big" : "Small", cost = 0 }, () => { Click(tool); crystalToolSwitchKey = observationKey; });
            }
        }
        AddProgressButtons(scene);
        var legalCoordinates = legalCells.Select(c => (c.Entity.X, c.Entity.Y)).ToHashSet();
        var best = finished ? null : analysis.candidates.FirstOrDefault(c => legalCoordinates.Contains((c.x, c.y)) && (c.tool == current || crystalToolSwitchKey != observationKey));
        string? recommendation = null;
        if (best != null)
        {
            if (best.tool == current)
                recommendation = "scry_cell:" + legalCells.First(c => c.Entity.X == best.x && c.Entity.Y == best.y).GetInstanceId();
            else
                recommendation = actions.FirstOrDefault(a => a.Kind == "scry_tool"
                    && JsonSerializer.SerializeToElement(a.Details).GetProperty("tool").GetString() == best.tool)?.Id;
        }
        return new
        {
            text = VisibleTexts(scene), remaining, tool = current, finished,
            rules = "每次点击消耗 1 次占卜。Big 揭开中心及相邻的 3×3 格；Small 揭开 1 格；切换免费。物品占满固定矩形，全部揭开才领取；诅咒 2×2 全揭开获得疑虑。每次揭开后依据新的局部图案重新选择。候选概率是与已露格兼容的位置均匀估计；未知格保留探索风险。",
            cells = observation, visibleItems = analysis.items,
            recommendedActionId = recommendation,
            recommendationIsCertain = best?.certain == true && recommendation != null,
            recommendation = best,
            alternatives = analysis.candidates.Take(8).ToArray()
        };
    }

    private void AddNativeFallback(Node scene)
    {
        foreach (var button in Walk(scene).OfType<NClickableControl>().Where(Enabled))
        {
            // Rewards use the native inventory and explicit availability checks above.
            if (button is NRewardButton) continue;
            if (IsBlocked(button.GetType().Name) || IsBlocked(button.Name.ToString())) continue;
            string nodeSuffix = ":" + button.GetInstanceId();
            if (dispatch.Keys.Any(id => id.EndsWith(nodeSuffix, StringComparison.Ordinal))) continue;
            var text = ButtonText(button, "");
            if (text.Length == 0 || text.Length > 1200 || IsBlocked(text)) continue;
            // Only the active gameplay subtree is traversed. Top-bar menus and the autopilot panel are outside this subtree.
            Add(button, text, "native_ui", new { nativeType = button.GetType().Name, text = VisibleTexts(button) }, () => Click(button));
        }
    }

    private void Add(Node node, string label, string kind, object? details, Action execute)
    {
        string id = kind + ":" + node.GetInstanceId();
        if (dispatch.ContainsKey(id)) return;
        actions.Add(new LegalAction(id, label, kind, details));
        dispatch[id] = execute;
    }

    private static void Click(NClickableControl button)
    {
        if (!Enabled(button)) throw new InvalidOperationException("请等待按钮进入可操作状态。");
        // Native controller semantic input invokes both virtual OnRelease and Released signals, exactly once.
        using var press = new InputEventAction { Action = MegaInput.select, Pressed = true };
        using var release = new InputEventAction { Action = MegaInput.select, Pressed = false };
        button._GuiInput(press);
        button._GuiInput(release);
    }
}
