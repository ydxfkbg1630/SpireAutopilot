using SpireAutopilot;

int passed = 0;
var confirm = new LegalAction("yes", "确认", "confirm");
var cancel = new LegalAction("back", "撤销", "cancel_selection");
var leave = new LegalAction("leave", "继续", "continue");
var skip = new LegalAction("skip", "跳过", "alternative");
var hero = new { hp = 71, maxHp = 78, Gold = 45, character = new { id = "CHARACTER.IRONCLAD" } };
LegalAction Pick(string name, object card, bool selected = false) =>
    new(name, name, "select_card", new { card, selected, cardKey = name });
void Check(string scene, object state, LegalAction? expected, params LegalAction[] actions)
{
    // Stable across changes to button order and layouts.
    foreach (var choices in new[] { actions, actions.Reverse().ToArray() })
    {
        var actual = AdvisorLocalChoices.Choose(new("test", scene, state, choices));
        if (!ReferenceEquals(actual, expected)) throw new Exception($"{scene} expected {expected?.Id}, got {actual?.Id}");
        passed++;
    }
}

var basic = Pick("strike", new { id = "CARD.STRIKE_IRONCLAD", rarity = "Basic", type = "Attack" });
var core = Pick("core", new { id = "CARD.BARRICADE", rarity = "Rare", type = "Power", cost = 3, upgradeCost = 2 });
var curse = Pick("curse", new { id = "CARD.DOUBT", type = "Curse" });
var multi = new { Operation = "删牌", RequiredCount = 2, SelectedCardKeys = new[] { "curse" } };
Check("NDeckCardSelectScreen", new { context = new { prompt = "选择一张移除" } }, curse, core, curse, basic, cancel);
Check("NDeckCardSelectScreen", new { context = multi }, basic, core, curse, basic, cancel);
Check("NDeckCardSelectScreen", new { context = multi with { SelectedCardKeys = ["curse", "strike"] } }, confirm, core, curse, basic, cancel, confirm);
Check("NDeckTransformSelectScreen", new { }, basic, curse, core, basic);
Check("NDeckEnchantSelectScreen", new { }, core, basic, core, cancel);
Check("NDeckUpgradeSelectScreen", new { }, core, cancel, basic, core);
Check("NDeckUpgradeSelectScreen", new { context = new { Preview = true } }, confirm, cancel, confirm);
Check("NCardRewardSelectionScreen", new { player = hero }, core, skip, core, curse);
Check("NCardRewardSelectionScreen", new { player = hero }, skip, curse, skip, new("refresh", "刷新", "alternative"));
var pack = new LegalAction("pack", "组合", "select_bundle", new { cards = new[] { new { id = "CARD.BASH" } } });
Check("NChooseABundleSelectionScreen", new { }, pack, pack, skip);
Check("NChooseABundleSelectionScreen", new { }, confirm, cancel, confirm);
var heal = new LegalAction("heal", "休息", "rest", new { option = "HEAL" });
var smith = new LegalAction("forge", "锻造", "rest", new { option = "SMITH" });
Check("NRestSiteRoom", new { player = hero }, smith, heal, smith, leave);
Check("NRestSiteRoom", new { player = hero with { hp = 18 } }, heal, heal, smith, leave);
var mend = new LegalAction("mend", "队友", "rest", new { option = "MEND", targetSeat = 2 });
Check("NRestSiteRoom", new { player = hero, team = new { allies = new[] { new { hp = 9, maxHp = 60, seat = 2 } } } }, mend, heal, mend, smith);
var prompt = new { promptKey = "TO_REMOVE", minSelect = 1, maxSelect = 1 };
Check("NDeckCardSelectScreen", new { context = prompt }, basic, basic, core);
Check("NDeckCardSelectScreen", new { context = prompt with { promptKey = "TO_DUPLICATE" } }, core, basic, core);
Check("NDeckCardSelectScreen", new { context = new { PromptKey = "TO_ABSORB", RequiredCount = 2, SelectedCardKeys = new[] { "strike" } } }, curse, basic, core, curse);
var marked = Pick("previous", new { id = "CARD.DOUBT", type = "Curse" }, true);
Check("NSimpleCardSelectScreen", new { context = new { maxSelect = 2, minSelect = 2, promptKey = "TO_REMOVE" } }, basic, marked, core, basic);
Check("NDeckCardSelectScreen", new { context = new { maxSelect = 2, minSelect = 0, promptKey = "TO_REMOVE" } }, confirm, confirm, core, cancel);
Check("NSimpleCardSelectScreen", new { context = new { RequiredCount = 2, MinimumCount = 2, Operation = "删牌" } }, core, core, skip, cancel);
Check("NDeckCardSelectScreen", new { context = new { maxSelect = 1, selectedCardKey = "core" } }, confirm, confirm, basic, core);
if (AdvisorLocalChoices.Lift("IRONCLAD", "RELIC.TOY_BOX") == 0 || AdvisorLocalChoices.Lift("IRONCLAD", "") != 0)
    throw new Exception("Bundled offer statistics missing or invalid");

var bottle = new { id = "POTION.FAIRY_IN_A_BOTTLE", rarity = "Rare" };
var common = new { id = "POTION.BLOCK_POTION", rarity = "Common" };
LegalAction Swap(int slot, object held, object item) => new("swap" + slot, "替换", "replace_potion_" + slot, new { slot, held, reward = new { item } });
var improve = Swap(1, common, bottle);
var decline = Swap(0, bottle, common);
Check("NRewardsScreen", new { }, improve, leave, decline, improve);
Check("NRewardsScreen", new { }, leave, leave, decline, Swap(1, common, common));
var claim = new LegalAction("claim", "领取已选药水", "claim_replacement");
Check("NRewardsScreen", new { }, claim, leave, claim);
void CheckHybrid(string scene, object context, LegalAction? expected, params LegalAction[] actions)
{
    foreach (var choices in new[] { actions, actions.Reverse().ToArray() })
    {
        var frame = new DecisionFrame("test", scene, new { context, player = hero }, choices);
        if (AdvisorLocalChoices.HybridReward(frame) != expected)
            throw new Exception($"Hybrid {scene} expected {expected?.Id ?? "wait"}");
        passed++;
    }
}
var closedCards = new { enabled = false, blockedReason = "already_skipped" };
var fullBottle = new { enabled = true, blockedReason = "potion_inventory_full" };
var postSkip = new { rewards = new[] { closedCards, fullBottle }, canLeave = true };
CheckHybrid("NRewardsScreen", postSkip, leave, decline, leave);
CheckHybrid("NRewardsScreen", postSkip, improve, leave, decline, improve);
CheckHybrid("NRewardsScreen", postSkip, null, decline); // proceed button still animating
CheckHybrid("NRewardsScreen", postSkip with { canLeave = false }, decline, decline); // mandatory reward
CheckHybrid("NRewardsScreen", postSkip with { rewards = [fullBottle with { enabled = false }] }, null, leave);
CheckHybrid("NRewardsScreen", postSkip with { rewards = [fullBottle with { blockedReason = "" }] }, null, leave);
CheckHybrid("NRewardsScreen", new { pendingReplacement = 1 }, claim, claim);
CheckHybrid("NCardRewardSelectionScreen", new { }, skip, curse, skip);
CheckHybrid("NCardRewardSelectionScreen", new { }, core, curse, skip, core);
CheckHybrid("NCardRewardSelectionScreen", new { }, null, skip);
CheckHybrid("NEventRoom", postSkip, null, leave);
CheckHybrid("NRewardsScreen", new { }, null, leave);
var chestRelic = new { id = "RELIC.MANGO", rarity = "Rare" };
var gold = new LegalAction("gold", "金币", "reward", new { type = "GoldReward", exclusiveGroup = 123, amount = 15 });
var relic = new LegalAction("relic", "遗物", "reward", new { type = "RelicReward", exclusiveGroup = 123, item = chestRelic });
var free = new LegalAction("other", "独立奖励", "reward", new { type = "CardReward" });
Check("NRewardsScreen", new { }, free, leave, relic, gold, free, improve);
Check("NRewardsScreen", new { }, relic, leave, gold, relic);
var holder = new LegalAction("item", "拿取遗物", "relic", chestRelic);
Check("NTreasureRoom", new { }, holder, leave, holder);
Check("NChooseARelicSelection", new { }, holder, leave, holder, holder with { Details = new { isUsedUp = true } });

var risk = new LegalAction("risk", "交易", "event", new { lethal = true, relic = chestRelic });
var freeRelic = new LegalAction("prize", "领取", "event", new { lethal = false, relic = chestRelic });
Check("NEventRoom", new { }, leave, risk, leave);
Check("NEventRoom", new { }, freeRelic, risk, freeRelic, freeRelic with { Details = new { relic = chestRelic, costRelic = chestRelic } });
Check("NEventRoom", new { }, null, risk);
var ancient = new { ancient = true, shared = false, lethal = false, optionId = "MANGO", relic = chestRelic };
var offer = freeRelic with { Details = ancient };
void Recover(DecisionFrame frame, LegalAction? expected)
{
    if (AdvisorLocalChoices.RecoverAncient(frame) != expected) throw new Exception("Incorrect ancient fallback " + frame.Token);
    passed++;
}
var soloOffer = new DecisionFrame("personal", "NEventRoom", new { player = hero }, [risk, offer]);
Recover(soloOffer, offer);
Recover(soloOffer with { Actions = [offer with { Details = ancient with { shared = true } }] }, null);
Recover(soloOffer with { Actions = [offer with { Details = ancient with { lethal = true } }] }, null);
Recover(soloOffer with { Actions = [offer with { Details = ancient with { ancient = false } }] }, null);
Recover(soloOffer with { Actions = [offer, leave] }, null);
Recover(soloOffer with { IsCombatDecision = true }, null);
var removal = new { room = "EventRoom", ActFloor = 1, player = new { relics = new[] { new { id = "RELIC.PRECISE_SCISSORS" } } },
    context = new { promptKey = "TO_REMOVE", minSelect = 1, maxSelect = 1, cancelable = false } };
var scissors = new DecisionFrame("scissors", "NDeckCardSelectScreen", removal, [basic, curse, core]);
Recover(scissors, curse);
Recover(scissors with { State = removal with { room = "MerchantRoom" } }, null);
Recover(scissors with { State = removal with { context = removal.context with { maxSelect = 2 } } }, null);
Recover(scissors with { State = removal with { context = removal.context with { cancelable = true } } }, null);
Recover(scissors with { State = removal with { context = removal.context with { promptKey = "TO_DUPLICATE" } } }, null);
Recover(scissors with { State = removal with { ActFloor = 3 } }, null);
Recover(scissors with { PlanProperty = "upgradePlan" }, null);
Check("NEventRoom", new { }, leave, leave, new("repeat", "继续等待", "event", new { eventKey = "EVENT.SLIPPERY_BRIDGE.HOLD_ON_LOOP" }));
var cell = new LegalAction("cell", "占卜", "scry_cell");
var tool = new LegalAction("tool", "切换", "scry_tool");
Check("NCrystalSphereScreen", new { context = new { recommendedActionId = "tool" } }, tool, cell, tool, leave);
Check("NCrystalSphereScreen", new { context = new { recommendedActionId = "gone" } }, cell, cell, tool, leave);
Check("NCrystalSphereScreen", new { context = new { finished = true } }, leave, cell, tool, leave);

var boss = new { row = 3, column = 2, type = "Boss", children = Array.Empty<object>() };
var rest = new { row = 2, column = 2, type = "RestSite", children = new object[] { new { row = 3, column = 2 } } };
var danger = rest with { type = "Elite", column = 1 };
var safe = new LegalAction("camp", "休息", "travel", rest);
var elite = new LegalAction("elite", "精英", "travel", danger);
var map = new { context = new { map = new[] { rest, danger, boss } }, player = hero with { hp = 10 } };
Check("NMapScreen", map, safe, elite, safe);
Check("NMapScreen", map with { context = new { map = new[] { rest with { children = [] }, danger, boss } } }, elite, safe, elite);
Check("HextechRuneSelectionScreen", new { }, null, confirm);
Check("NEventRoom", new { }, null, leave, new("open", "商店", "open_shop"));
Check("NUnknown", new { }, null, new LegalAction("toggle", "查看升级", "native_ui", new { nativeType = "NUpgradeToggle" }));
Check("NUnknown", new { }, null, cancel);
var party = new { allies = new[] { new { seat = 2, hp = 35, maxHp = 80 } } };
var dread = new { mode = "Dread" };
var early = new { CurrentActIndex = 0, team = party, dread, player = new { deck = new object[] {
    new { id = "CARD.STRIKE_SILENT", type = "Attack", rarity = "Basic", cost = 1 },
    new { id = "CARD.DEFEND_SILENT", type = "Skill" }, new { id = "CARD.ASCENDERS_BANE", type = "Curse" } } } };
var beat = new LegalAction("beat", "揍他一顿", "event", new { eventKey = "EVENT.WATERFALL_OF_OBVIOUS_SECRETS.BEAT_UP", relic = chestRelic });
var nice = new LegalAction("nice", "友善", "event", new { eventKey = "EVENT.WATERFALL_OF_OBVIOUS_SECRETS.BE_NICE" });
var blast = Pick("slash", new { id = "CARD.ECHOING_SLASH", type = "Attack", rarity = "Uncommon", cost = 1 });
var dodge = Pick("dodge", new { id = "CARD.DODGE_AND_ROLL", type = "Skill", rarity = "Common", cost = 1 });
void Ranked(string scene, object state, LegalAction expected, bool banned, params LegalAction[] choices)
{
    var frame = new DecisionFrame("rank", scene, state, choices);
    var ranks = System.Text.Json.Nodes.JsonNode.Parse(banned ? """[{"row":0},{"row":1,"banned":true}]""" : """[{"row":0},{"row":1}]""")!.AsArray();
    var pick = SpireAdvisorStrategy.ResolveRanks(ranks, choices.Length, true, row => new ModelDecision(choices[row].Id, ""), out int rank, frame);
    if (pick.Decision?.ActionId != expected.Id || choices[rank] != expected) throw new Exception("Wrong Dread party choice in " + scene);
    passed++;
}
var injured = new { team = party, dread, player = new { hp = 25, maxHp = 75 } };
Ranked("NRestSiteRoom", injured, heal, false, smith, heal);
Ranked("NRestSiteRoom", injured, smith, true, smith, heal);
Ranked("NRestSiteRoom", new { team = party, injured.player }, smith, false, smith, heal);
Ranked("NRestSiteRoom", new { dread, injured.player }, smith, false, smith, heal);
Ranked("NRestSiteRoom", new { dread, player = hero, team = new { allies = new[] { new { seat = 2, hp = 9, maxHp = 61 } } } }, mend, false, smith, mend);
Ranked("NRestSiteRoom", new { dread, player = hero, team = party }, smith, false, smith, heal);
var lastFire = new { dread, player = hero with { hp = 51 }, team = party, currentMapPoint = rest, actMap = new[] { rest, boss } };
var train = new LegalAction("train", "锻炼", "rest", new { option = "LIFT" });
Ranked("NRestSiteRoom", lastFire, heal, false, train, heal);
Ranked("NRestSiteRoom", lastFire, train, true, train, heal);
Ranked("NRestSiteRoom", lastFire with { player = hero }, smith, false, smith, heal);
Ranked("NRestSiteRoom", lastFire with { actMap = new[] { rest, boss with { type = "Monster" } } }, smith, false, smith, heal);
Ranked("NRestSiteRoom", lastFire with { actMap = new[] { rest with { children = [] }, boss } }, smith, false, smith, heal);
Check("NRestSiteRoom", lastFire with { team = new { allies = new[] { new { seat = 2, hp = 70, maxHp = 80 } } } }, heal, smith, heal);
Ranked("NEventRoom", early, nice, false, beat, nice);
Ranked("NEventRoom", early, beat, true, beat, nice);
Ranked("NEventRoom", new { dread }, beat, false, beat, nice);
Ranked("NEventRoom", new { team = party }, beat, false, beat, nice);
Ranked("NCardRewardSelectionScreen", early, blast, false, dodge, blast);
Ranked("NCardRewardSelectionScreen", early, dodge, true, dodge, blast);
var developed = early with { player = new { deck = new object[] {
    new { id = "CARD.SUCKER_PUNCH", type = "Attack", rarity = "Common", cost = 1 },
    new { id = "CARD.ECHOING_SLASH", type = "Attack", rarity = "Uncommon", cost = 1 },
    new { id = "CARD.DEFEND_SILENT", type = "Skill" } } } };
Ranked("NCardRewardSelectionScreen", developed, dodge, false, dodge, blast);
Ranked("NCardRewardSelectionScreen", early, dodge, false, dodge,
    Pick("slam", new { id = "CARD.BODY_SLAM", type = "Attack", rarity = "Common", cost = 1 }));
Ranked("NCardRewardSelectionScreen", early with { CurrentActIndex = 1 }, dodge, false, dodge, blast);
Ranked("NCardRewardSelectionScreen", early, core, false, core, blast);
Ranked("NDeckCardSelectScreen", new { team = party, dread, early.player, context = prompt }, curse, false, basic, curse);
Ranked("NDeckCardSelectScreen", new { team = party, dread, early.player, context = prompt with { promptKey = "TO_DUPLICATE" } }, basic, false, basic, curse);
Check("NEventRoom", early, nice, beat, nice);
var rich = new { seat = 2, hp = 69, maxHp = 80, gold = 468 };
var shop = rest with { column = 3, type = "Shop" };
var merchant = new LegalAction("merchant", "商店", "travel", shop);
var start = rest with { row = 1, column = 2, type = "Monster", children = [new { row = 2, column = 1 }, new { row = 2, column = 3 }] };
var fork = new LegalAction("fork", "战斗", "travel", start);
var road = new { dread, team = new { allies = new[] { rich } }, CurrentActIndex = 0, player = hero,
    context = new { map = new[] { start, shop, rest, danger, boss } } };
Ranked("NMapScreen", road, merchant, false, elite, merchant);
Ranked("NMapScreen", road, merchant, false, safe, merchant);
Ranked("NMapScreen", road with { team = new { allies = new[] { rich with { hp = 15 } } } }, safe, false, merchant, safe);
Ranked("NMapScreen", road with { player = hero with { hp = 12 } }, safe, false, merchant, safe);
Ranked("NMapScreen", road, elite, true, elite, merchant);
Ranked("NMapScreen", new { road.team, road.player, road.context }, elite, false, elite, merchant);
Ranked("NMapScreen", new { dread, road.player, road.context }, elite, false, elite, merchant);
var forkFrame = new DecisionFrame("road", "NMapScreen", road, [fork]);
var expectedPath = AdvisorLocalChoices.PartyPreview(forkFrame, fork);
var planner = new RoutePlanner();
planner.Observe(forkFrame, "local");
if (!planner.PreviewTravel(forkFrame, fork, _ => 0, expectedPath) ||
    !planner.Remaining.SequenceEqual([new RouteStep(1, 2), new RouteStep(2, 3), new RouteStep(3, 2)]))
    throw new Exception("Dread party preview did not include the nearby merchant.");
planner.Observe(forkFrame with { Actions = [merchant, elite] }, "local");
if (!planner.PlanningRequired || planner.PlannedTravel(forkFrame) != null)
    throw new Exception("Dread party forecast locked in a route instead of reopening the vote.");
passed += 2;
// The UI offers a duplicate entrance and omits the upper floors. A lateral
// merchant followed by a descending row is the only route to either boss.
var sideShop = shop with { row = 1, column = 5, children = [new { row = 0, column = 5 }] };
var firstBoss = sideShop with { row = 0, type = "Boss", children = [new { row = 0, column = 6 }] };
var lastBoss = firstBoss with { column = 6, children = [] };
var sideStart = start with { children = [new { row = 1, column = 5 }] };
var dead = rest with { row = 10, children = [] };
var sideAction = fork with { Details = sideStart };
var deadAction = safe with { Details = dead };
var foldedRoad = new { road.dread, road.team, road.player, road.CurrentActIndex,
    actMap = new[] { sideStart, sideShop, firstBoss, lastBoss, dead }, context = new { map = new[] { sideStart, sideStart, dead } } };
Ranked("NMapScreen", foldedRoad, sideAction, false, deadAction, sideAction);
Check("NMapScreen", new { foldedRoad.actMap, foldedRoad.context, foldedRoad.player }, sideAction, deadAction, sideAction);
var foldedFrame = forkFrame with { State = foldedRoad, Actions = [sideAction, deadAction] };
if (AdvisorLocalChoices.PartyPreview(foldedFrame, sideAction) is not { } foldedRoute ||
    !foldedRoute.SequenceEqual([new RouteStep(1, 2), new(1, 5), new(0, 5), new(0, 6)]))
    throw new Exception("The party preview must follow real edges to the final boss.");
passed++;
// A rich party can afford a shop detour, but a wounded partner may never
// reach the shared fire behind two consecutive third-act encounters.
object Lane(int row, int column, string type, int next) => new
    { row, column, type, children = new[] { new { row = row + 1, column = next } } };
var detour = Lane(1, 0, "Shop", 0);
var bypass = Lane(1, 1, "Unknown", 1);
var shopVote = new LegalAction("spend", "商店", "travel", detour);
var avoidVote = new LegalAction("avoid", "问号", "travel", bypass);
var lanes = new { map = new object[] {
    Lane(0, 0, "Ancient", 0), detour, bypass, Lane(2, 0, "Monster", 0), Lane(3, 0, "Monster", 1),
    Lane(2, 1, "Treasure", 1), Lane(3, 1, "Unknown", 1), Lane(4, 1, "RestSite", 1),
    boss with { row = 5, column = 1 } } };
var injury = rich with { hp = 20 };
var wounded = new { dread, CurrentActIndex = 2, context = lanes, player = hero, team = new { allies = new[] { injury } } };
Ranked("NMapScreen", wounded, avoidVote, false, shopVote, avoidVote);
Ranked("NMapScreen", new { dread, wounded.CurrentActIndex, context = lanes,
    player = new { injury.hp, injury.maxHp, Gold = injury.gold },
    team = new { allies = new[] { new { hero.hp, hero.maxHp, gold = hero.Gold } } } }, avoidVote, false, avoidVote, shopVote);
Ranked("NMapScreen", wounded with { team = road.team }, shopVote, false, avoidVote, shopVote);
// A tied vote must agree even when each seat's model ranked its path first.
var left = new LegalAction("left", "问号", "travel", rest with { column = 1, type = "Unknown" });
var right = new LegalAction("right", "问号", "travel", rest with { column = 3, type = "Unknown" });
var tied = wounded with { context = new { map = new object[] { right.Details!, left.Details!, boss } } };
Ranked("NMapScreen", tied, left, false, right, left);
Ranked("NMapScreen", tied, left, false, left, right);

// Gravity exposes every remaining ball at once. Coordinate order, geometric
// neighbors and the 93-row policy limit have no bearing on legality.
var gravity = new { required = 15, completed = 0, remaining = 15, lockedAfterUnlock = true, bossAvailable = false };
var treasure = new LegalAction("treasure", "宝箱", "travel", new { row = 11, column = 5, type = "Treasure" });
var bossBall = new LegalAction("finish", "首领", "travel", boss);
var potionUse = new LegalAction("drink", "喝药", "use_potion_0");
var gravityState = new { player = hero, context = new { gravity }, CurrentActIndex = 0 };
void Gravity(object state, LegalAction? suggestion, LegalAction? expected, params LegalAction[] actions)
{
    foreach (var choices in new[] { actions, actions.Reverse().ToArray() })
    {
        var frame = new DecisionFrame("gravity", "NMapScreen", state, choices);
        var actual = AdvisorLocalChoices.GravityChoice(frame, suggestion);
        if (!ReferenceEquals(actual, expected))
            throw new Exception($"Gravity expected {expected?.Id ?? "wait"}, got {actual?.Id ?? "wait"}");
        passed++;
    }
}
Gravity(road, elite, null, elite, merchant);
Gravity(gravityState, null, null, potionUse);
Gravity(gravityState, potionUse, null, potionUse, fork);
Gravity(gravityState, left, right, right, potionUse);
Gravity(gravityState, right, right, left, right);
Gravity(gravityState, elite, fork, elite, safe, fork);
Gravity(gravityState, null, treasure, [.. Enumerable.Range(0, 120).Select(i => fork with
    { Id = $"mob{i}", Details = new { row = 1 + i / 10, column = i % 10, type = "Monster" } }), treasure with
    { Id = "bonus", Details = new { row = 20, column = 4, type = "Treasure" } }, treasure]);
Gravity(gravityState with { player = hero with { hp = 18 } }, treasure, safe, treasure, elite, safe);
Gravity(gravityState with { player = hero with { Gold = 300 } }, elite, merchant, fork, elite, merchant);
var built = new { hero.hp, hero.maxHp, developed.player.deck, potions = new object?[] { null, new { id = "POTION.FIRE_POTION" } } };
Gravity(new { player = built, gravityState.context }, fork, elite, fork, safe, elite);
Gravity(new { player = built with { potions = [null] }, gravityState.context }, elite, fork, fork, safe, elite);
Gravity(new { player = built with { potions = [new { id = "POTION.FOUL_POTION" }] }, gravityState.context },
    elite, merchant, fork, merchant, elite);
var extraFire = safe with { Id = "reserve", Details = rest with { column = 5 } };
var upgradeable = built with { deck = [new { type = "Attack", canUpgrade = true }, new { type = "Skill" }] };
var allRooms = gravity with { required = 61, remaining = 61 };
Gravity(new { player = upgradeable, context = new { gravity = allRooms } }, safe, elite,
    [safe, extraFire, elite, .. Enumerable.Range(0, 58).Select(i => fork with
        { Id = $"hall{i}", Details = new { row = 3 + i / 10, column = i % 10, type = "Monster" } })]);
Gravity(new { player = upgradeable, context = new { gravity = allRooms with { completed = 58, remaining = 3 } } },
    extraFire, extraFire, safe, extraFire, elite);
var preBoss = gravity with { completed = 14, remaining = 1 };
Gravity(new { player = built, context = new { gravity = preBoss } }, elite, safe, elite, fork, safe);
var openBoss = preBoss with { completed = 15, remaining = 0, bossAvailable = true, lockedAfterUnlock = false };
Gravity(new { player = built, context = new { gravity = openBoss } }, treasure, bossBall, treasure, safe, bossBall);
Gravity(new { player = hero, context = new { gravity = openBoss with { required = 0, completed = 0 } } },
    elite, bossBall, elite, bossBall);
var urgent = new { dread, player = hero, context = new { gravity = openBoss }, wounded.team };
Gravity(urgent, bossBall, safe, safe, bossBall, elite);
Gravity(urgent with { context = new { gravity = openBoss with { completed = 16 } } }, safe, bossBall, safe, bossBall);
Gravity(urgent with { context = new { gravity = openBoss with { lockedAfterUnlock = true } } }, null, bossBall, bossBall, potionUse);
// In a three-room Ironclad run the first chest left 64/80 HP and 132 gold.
// The old route went through two more chests and faced the boss with 199 gold,
// the starting deck and no potion. Check both the new route and that old save.
var shortRun = gravity with { required = 3, remaining = 3, lockedAfterUnlock = false };
var starter = new { hp = 64, maxHp = 80, Gold = 132, deck = new[] { new { type = "Attack", rarity = "Basic" } } };
var afterChest = new { player = starter, context = new { gravity = shortRun with { remaining = 2, completed = 1 } } };
Gravity(afterChest, treasure, fork, treasure, fork, safe, merchant);
Gravity(new { afterChest.player, afterChest.context, wounded.team }, fork, safe, treasure, fork, safe, merchant);
var lastPick = shortRun with { remaining = 1, completed = 2 };
Gravity(new { player = starter with { Gold = 150 }, context = new { gravity = lastPick } }, treasure, merchant,
    treasure, merchant, safe, fork);
Gravity(new { player = starter with { hp = 42 }, context = new { gravity = lastPick } }, fork, safe, treasure, fork, safe);
var shortOpen = shortRun with { remaining = 0, completed = 3, bossAvailable = true };
var oldSave = new { player = starter with { Gold = 199 }, context = new { gravity = shortOpen } };
// None and Custom=0 expose the boss immediately, even with a stale saved lock.
// The remaining rooms are opportunities, never a new minimum or a forced boss.
var freeRules = openBoss with { required = 0, completed = 0 };
foreach (var storedLock in new[] { false, true })
{
    var freeState = new { player = starter, context = new { gravity = freeRules with { lockedAfterUnlock = storedLock } } };
    Gravity(freeState, bossBall, treasure, bossBall, treasure, merchant, safe, fork);
    Gravity(freeState, bossBall, fork, bossBall, safe, fork);
    Gravity(freeState with { player = starter with { Gold = 199 } }, bossBall, merchant, merchant, bossBall, fork);
    Gravity(new { player = built, freeState.context, wounded.team }, bossBall, safe, bossBall, treasure, safe);
    Gravity(new { player = built, freeState.context }, fork, bossBall, bossBall, merchant, safe, fork);
    Gravity(new { player = upgradeable, freeState.context }, bossBall, safe, bossBall, safe, fork);
    Gravity(new { player = built, context = new { gravity = freeState.context.gravity with { completed = 21 } } },
        fork, bossBall, bossBall, safe, fork);
}
Gravity(oldSave, bossBall, merchant, bossBall, fork, merchant, treasure);
Gravity(new { oldSave.player, room = "MerchantRoom", context = new { gravity = shortOpen with { completed = 4 } } },
    merchant, fork, bossBall, fork, merchant);
Gravity(oldSave with { context = new { gravity = shortOpen with { completed = 5 } } }, fork, bossBall, bossBall, fork, merchant);
Gravity(new { player = built, oldSave.context }, fork, bossBall, treasure, fork, safe, bossBall);
Gravity(oldSave with { context = new { gravity = shortOpen with { lockedAfterUnlock = true } } }, fork, bossBall, bossBall, fork, merchant);
Gravity(new { oldSave.player, oldSave.context, wounded.team }, bossBall, safe, bossBall, safe, merchant, fork);
Gravity(new { oldSave.player, context = new { gravity = shortOpen with { completed = 6 } }, wounded.team },
    safe, bossBall, bossBall, safe, merchant, fork);
Gravity(new { player = upgradeable, room = "RestSiteRoom",
    context = new { gravity = gravity with { completed = 10, remaining = 5 } } }, extraFire, elite, safe, extraFire, elite);
Gravity(new { gravityState.context, road.team, player = hero }, fork, merchant, fork, merchant, safe);
Gravity(new { gravityState.context, votes = new[] { new { seat = 2, coord = new { row = 2, column = 1 } } } },
    right, left, left, right);
var urgentParty = urgent with { context = new { gravity } };
Check("NMapScreen", urgentParty, safe, merchant, safe, elite, potionUse);
if (AdvisorLocalChoices.PartyPreview(new("gravity", "NMapScreen", urgentParty, [safe]), safe) != null)
    throw new Exception("A Gravity vote must not use the vanilla party graph.");
passed++;

// Gravity balls jump between unrelated coordinates. Follow the current recommendation
// and Gravity's own boss sequence, even if the first boss has no vanilla children.
var bosses = new[] { boss, boss with { row = 1, column = 6 } };
DecisionFrame ForecastFrame(object rules, params LegalAction[] actions) =>
    new("balls", "NMapScreen", new { player = starter, context = new { gravity = rules } }, actions);
void ExpectGravity(DecisionFrame frame, LegalAction? first, params RouteStep[] steps)
{
    foreach (var actions in new[] { frame.Actions, frame.Actions.Reverse().ToArray() })
    {
        var path = AdvisorLocalChoices.GravityForecast(frame with { Actions = actions }, first);
        if (!path.SequenceEqual(steps))
            throw new Exception($"Gravity forecast mismatch: {string.Join(", ", path.AsEnumerable())}");
        passed++;
    }
}
var shortLocked = new { required = 3, completed = 0, remaining = 3, lockedAfterUnlock = true, bossAvailable = false, bosses };
var threeRooms = ForecastFrame(shortLocked, treasure, fork, merchant, safe, elite, potionUse);
// At 80% HP the projected monster damage puts us below the pre-boss rest threshold.
ExpectGravity(threeRooms, null, new(11, 5), new(1, 2), new(2, 2), new(3, 2), new(1, 6));
ExpectGravity(threeRooms, merchant, new(2, 3), new(1, 2), new(2, 2), new(3, 2), new(1, 6));
ExpectGravity(ForecastFrame(shortLocked, treasure, fork, merchant, elite), null,
    new(11, 5), new(1, 2), new(2, 3), new(3, 2), new(1, 6));
ExpectGravity(threeRooms, bossBall);
ExpectGravity(threeRooms, merchant with { Details = rest });
ExpectGravity(threeRooms, potionUse);
ExpectGravity(forkFrame, fork);
// No repeated balls and no boss shortcut when a partial frame has too few rooms.
ExpectGravity(ForecastFrame(shortLocked, treasure, treasure, fork), null, new(11, 5), new(1, 2));
var unlocked = shortLocked with { completed = 3, remaining = 0, bossAvailable = true, lockedAfterUnlock = false };
var immediate = unlocked with { required = 0, completed = 0, lockedAfterUnlock = true };
ExpectGravity(ForecastFrame(immediate, bossBall, treasure, merchant, fork, safe), null,
    new(11, 5), new(2, 3), new(1, 2), new(3, 2), new(1, 6));
ExpectGravity(ForecastFrame(immediate, bossBall, treasure, merchant, fork, safe), bossBall, new(3, 2), new(1, 6));
var secondBoss = new LegalAction("second", "第二首领", "travel", bosses[1]);
ExpectGravity(ForecastFrame(immediate, secondBoss), null, [new(1, 6)]);
// Only the start Ancient is an entry gate. Later Ancient points count as rooms
// in Gravity's progress, including "all encounters" and clamped custom runs.
var ancientBall = new LegalAction("ancient", "先古", "travel", new { row = 4, column = 4, type = "Ancient" });
ExpectGravity(ForecastFrame(new { started = false, required = 0, bosses }, ancientBall), null, [new(4, 4)]);
ExpectGravity(ForecastFrame(new { started = true, required = 2, lockedAfterUnlock = true, bosses }, ancientBall, fork),
    null, new(4, 4), new(1, 2), new(3, 2), new(1, 6));
ExpectGravity(ForecastFrame(unlocked, fork, bossBall, merchant), null, new(1, 2), new(2, 3), new(3, 2), new(1, 6));
ExpectGravity(ForecastFrame(unlocked, fork, bossBall), bossBall, new(3, 2), new(1, 6));
ExpectGravity(ForecastFrame(shortLocked with { completed = 1, remaining = 0, bossAvailable = true }, bossBall),
    null, new(3, 2), new(1, 6));
var allBallActions = Enumerable.Range(0, 120).Select(i => fork with
    { Id = $"all{i}", Details = new { row = 50 + i / 10, column = i % 10, type = "Monster" } }).ToArray();
var longGravity = ForecastFrame(shortLocked with { required = 120, remaining = 120 }, allBallActions);
ExpectGravity(longGravity, null, [.. Enumerable.Range(0, 120).Select(i => new RouteStep(50 + i / 10, i % 10)),
    new(3, 2), new(1, 6)]);

// Recorded opening frames, including a low baseline and an elite with a 20 HP allowance.
void VerifyHp(int current, int max, int cap, double drop, int expected, Dictionary<int, double> curve)
{
    var sampled = new HashSet<int>();
    var forecast = AdvisorHpBudget.Measure(current, AdvisorHpBudget.Limit(current, max, cap, true), drop,
        hp => sampled.Add(hp) && curve.TryGetValue(hp, out double value) ? value : null);
    if (forecast?.Floor != expected || expected > 0 && !sampled.Contains(expected))
        throw new Exception($"Unexpected HP target {forecast?.Floor} for {current}/{max}");
    passed++;
}
VerifyHp(60, 75, 12, 1, 57, new() { [60] = .3470342, [54] = .3299075, [57] = .3387550, [56] = .3358709 });
VerifyHp(60, 75, 10, .1, 0, new() { [60] = .0199829, [55] = .0076751, [58] = .0137507, [59] = .0166104 });
VerifyHp(75, 75, 20, 5, 55, new() { [75] = .8841045, [65] = .8778338, [55] = .8692046 });
// A change from 80% to 75% is exactly five percentage points.
VerifyHp(75, 75, 20, 5, 55, new() { [75] = .8, [65] = .78, [55] = .75 });
VerifyHp(75, 75, 10, 1, 65, new() { [75] = .2, [70] = .195, [65] = .19 });
if (AdvisorHpBudget.Limit(38, 75, 20, true) != 0 || AdvisorHpBudget.Limit(39, 75, 20, true) != 1 ||
    AdvisorHpBudget.Limit(35, 75, 20, true) != 0 || AdvisorHpBudget.Limit(35, 75, 20, false) != 20 ||
    AdvisorHpBudget.Limit(7, 75, 20, false) != 6 || AdvisorHpBudget.Limit(70, 75, 0, false) != 69 ||
    AdvisorHpBudget.Limit(35, 75, 0, false) != 34 || AdvisorHpBudget.Limit(35, 75, 0, true) != 0 ||
    AdvisorHpBudget.Limit(1, 75, 0, false) != 0 || AdvisorHpBudget.Limit(75, 75, 0, true) != 37 ||
    AdvisorHpBudget.Measure(70, AdvisorHpBudget.Limit(70, 75, 0, false), 5, hp => .80 - (70 - hp) * .001)?.Floor != 20 ||
    AdvisorHpBudget.Measure(75, 12, 0, _ => throw new Exception("Zero tolerance should skip inference")) != null ||
    AdvisorHpBudget.Measure(75, 12, 1, x => x == 75 ? .60 : .61) != null ||
    AdvisorHpBudget.Measure(75, 12, 1, x => x == 75 ? .60 : null) != null ||
    AdvisorHpBudget.Measure(75, 12, 1, _ => .75) != null ||
    AdvisorHpBudget.Measure(75, 12, 1, _ => double.NaN) != null)
    throw new Exception("Unsafe HP estimate accepted");
passed++;
Console.WriteLine($"RESULT passed={passed} failed=0");

// RoutePlanner's validation exception belongs to ProviderClient. These tests run offline.
namespace SpireAutopilot
{
    internal sealed class ModelProtocolException(string message) : Exception(message)
    {
        internal string? RetryHint { get; init; }
    }
}
