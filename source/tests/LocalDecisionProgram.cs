using SpireAutopilot;
int passed = 0;
void Check(bool condition) { if (!condition) throw new Exception("Local decision invariant failed"); passed++; }
DecisionFrame Frame(bool certain, string id = "cell", string kind = "scry_cell") => new("t", "NCrystalSphereScreen", new { context = new { recommendationIsCertain = certain, recommendedActionId = id } }, new[] { new LegalAction("cell", "cell", kind), new LegalAction("tool", "tool", "scry_tool") });
Check(LocalDecisionPolicy.Choose(Frame(true))?.Id == "cell");
Check(LocalDecisionPolicy.Choose(Frame(true,"tool"))?.Id == "tool");
Check(LocalDecisionPolicy.Choose(Frame(false)) == null);
Check(LocalDecisionPolicy.Choose(Frame(true,"expired")) == null);
Check(LocalDecisionPolicy.Choose(Frame(true,kind:"unrelated")) == null);
Check(LocalDecisionPolicy.Choose(Frame(true) with { Scene = "NEventRoom" }) == null);
Check(LocalDecisionPolicy.Choose(new("t","NEventRoom",new {},new[]{new LegalAction("go","go","continue")}))?.Id == "go");
Check(LocalDecisionPolicy.Choose(new("t", "NEventRoom", new { }, [new LegalAction("fatal", "leave", "continue", new { lethal = true })])) == null);
DecisionFrame Rewards(params LegalAction[] actions) => new("t","NRewardsScreen",new {}, actions);
var linkedGold = new LegalAction("linked","gold or relic","reward",new { type = "GoldReward", exclusiveGroup = 77, quickAction = (string?)null });
var eliteRelic = new LegalAction("relic","elite relic","reward",new { quickAction = "elite_relic" });
var potion = new LegalAction("pot","free slot","reward",new { quickAction = "potion" });
var card = new LegalAction("cards","open cards","reward",new { quickAction = "cards" });
var proceed = new LegalAction("go","keep inventory and leave","continue");
Check(LocalDecisionPolicy.Choose(Rewards(card,potion,eliteRelic,proceed)) == eliteRelic);
Check(LocalDecisionPolicy.Choose(Rewards(eliteRelic with { Details = new { exclusiveGroup = 77, quickAction = (string?)null } },proceed)) == null);
Check(LocalDecisionPolicy.Choose(Rewards(linkedGold,proceed)) == null);
Check(LocalDecisionPolicy.Choose(Rewards(linkedGold,potion,card,proceed)) == potion);
Check(LocalDecisionPolicy.Choose(Rewards(linkedGold,card,proceed)) == card);
Check(LocalDecisionPolicy.Choose(Rewards(new("swap","exchange","replace_potion_0"),proceed)) == null);
Check(LocalDecisionPolicy.Choose(Rewards(new LegalAction("target","claim chosen potion","claim_replacement")))?.Id == "target");
Check(LocalDecisionPolicy.Choose(Rewards(proceed with { Details = new { skipsRewards = true } })) == null);
Check(LocalDecisionPolicy.Choose(Rewards(proceed with { Details = new { skipsRewards = false } }))?.Id == "go");
var openShop = new LegalAction("open", "open merchant stock", "open_shop");
Check(LocalDecisionPolicy.Choose(new("t", "NStandardMerchantRoom", new { }, [openShop, proceed])) == openShop);
foreach (string merchant in new[] { "NStandardMerchantRoom", "NFakeMerchant" })
{
    var toss = new LegalAction("throw", "throw foul potion", "throw_foul_potion");
    Check(LocalDecisionPolicy.Choose(new("t", merchant, new {}, [openShop, proceed])) == openShop);
    Check(LocalDecisionPolicy.Choose(new("t", merchant, new {}, [toss, openShop])) == null);
    Check(LocalDecisionPolicy.Choose(new("t", merchant, new {}, [openShop, toss])) == null);
}
var dialogue = new LegalAction("dialogue", "continue dialogue", "dialogue");
Check(LocalDecisionPolicy.Choose(new("t", "NEventRoom", new { }, [dialogue])) == dialogue);
var back = new LegalAction("back", "back", "cancel_selection");
var confirm = new LegalAction("approve", "confirm", "confirm", new { confirmSubmitted = true });
foreach (var scene in new [] { "NDeckCardSelectScreen", "NDeckTransformSelectScreen", "NDeckEnchantSelectScreen" })
{
    DecisionFrame Preview(params LegalAction[] choices) => new("t", scene, new {}, choices);
    Check(LocalDecisionPolicy.Choose(Preview(back, confirm)) == confirm);
    Check(LocalDecisionPolicy.Choose(Preview(back, confirm with { Details = new { confirmSubmitted = false } })) == null);
    Check(LocalDecisionPolicy.Choose(Preview(back, confirm, new("alt", "alternative", "alternative"))) == null);
}
var boss = new LegalAction("boss", "boss", "travel", new { type = "Boss", children = Array.Empty<object>() });
DecisionFrame Map(params LegalAction[] choices) => new("t", "NMapScreen", new {}, choices);
Check(LocalDecisionPolicy.Choose(Map(boss)) == boss);
Check(LocalDecisionPolicy.Choose(Map(boss with { Details = new { type = "Boss", children = new [] { new { row = 17, column = 2 } } } })) == null);
Check(LocalDecisionPolicy.Choose(Map(boss, new("other", "other", "travel"))) == null);
Check(LocalDecisionPolicy.Choose(new("t", "NTreasureRoom", new {}, [proceed with { Details = new { skipsRewards = true } }])) == null);
var chest = new LegalAction("open", "chest", "open_chest");
var relic = new LegalAction("relic:a", "relic", "relic");
var skip = proceed with { Details = new { skipsRewards = true } };
DecisionFrame Treasure(params LegalAction[] choices) => new("t", "NTreasureRoom", new {}, choices);
Check(LocalDecisionPolicy.Choose(Treasure(chest, proceed)) == chest);
Check(LocalDecisionPolicy.Choose(Treasure(relic)) == relic);
Check(LocalDecisionPolicy.Choose(Treasure(skip, relic)) == relic);
Check(LocalDecisionPolicy.Choose(Treasure(relic, relic with { Id = "relic:b" }, skip)) == null);
Check(LocalDecisionPolicy.Choose(Treasure(relic, new("alt", "alternative", "alternative"))) == null);
Check(LocalDecisionPolicy.Choose(Treasure(relic, skip) with { Scene = "NChooseARelicSelection" }) == null);
Console.WriteLine($"RESULT passed={passed} failed=0");
