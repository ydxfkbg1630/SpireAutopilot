using System.Text.Json;
using System.Text.Json.Nodes;
using SpireAutopilot;

var failures = new List<string>(); int passed = 0;
void Check(bool condition, string detail) { if (!condition) throw new Exception(detail); }
void Test(string name, Action body) { try { body(); passed++; Console.WriteLine("PASS " + name); } catch (Exception ex) { failures.Add(name + ": " + ex.Message); Console.WriteLine("FAIL " + name + ": " + ex.Message); } }
void Reject(Action body) { try { body(); } catch (ModelProtocolException) { return; } throw new Exception("Expected ModelProtocolException"); }
RouteStep[] Full() => new[] { new RouteStep(1, 0), new RouteStep(2, 0), new RouteStep(3, 0) };
JsonObject Card(string id = "CARD.STRIKE") => new() { ["id"] = id, ["name"] = "Strike", ["description"] = "Deal 6 damage", ["cost"] = 1, ["upgradeDescription"] = "Deal 9 damage", ["dynamicVars"] = new JsonObject { ["damage"] = 6 } };
DecisionFrame Frame(string run = "run-one", int act = 0, int hp = 70, int currentRow = 0, bool changed = false)
{
    var map = new JsonArray();
    for (int row = 0; row <= 3; row++) map.Add(new JsonObject { ["row"] = row, ["column"] = 0, ["type"] = row == 3 ? "Boss" : "Monster", ["children"] = row == 3 ? new JsonArray() : new JsonArray(new JsonObject { ["row"] = row + 1, ["column"] = changed && row == 1 ? 1 : 0 }) });
    map.Add(new JsonObject { ["row"] = 1, ["column"] = 1, ["type"] = "Elite", ["children"] = new JsonArray(new JsonObject { ["row"] = 2, ["column"] = 0 }) });
    var state = new JsonObject { ["runKey"] = run, ["CurrentActIndex"] = act, ["currentMapPoint"] = new JsonObject { ["row"] = currentRow, ["column"] = 0 }, ["player"] = new JsonObject { ["hp"] = hp, ["maxHp"] = 100, ["deck"] = new JsonArray(Card(), Card()) }, ["context"] = new JsonObject { ["map"] = map }, ["sceneInstance"] = 999, ["controls"] = new JsonArray() };
    var actions = new List<LegalAction> { new("travel-next", "Travel", "travel", new { row = currentRow + 1, column = 0 }) };
    if (currentRow == 0) actions.Add(new("travel-other", "Other", "travel", new { row = 1, column = 1 }));
    return new DecisionFrame("token-one", "NMapScreen", state, actions);
}
ModelDecision Plan(string id = "travel-next", RouteStep[]? route = null) => new(id, "safe", route ?? Full(), "Reach boss");

Test("Gravity discards old edges, highlights a single legal ball, and replans after a party detour", () =>
{
    var planner = new RoutePlanner();
    var ordinary = Frame();
    planner.Observe(ordinary, "s");
    planner.Accept(ordinary, Plan());
    var state = (JsonObject)Frame().State;
    state["context"] = new JsonObject { ["gravity"] = new JsonObject { ["required"] = 4, ["completed"] = 0 } };
    state["actMap"] = new JsonArray();
    var fire = new LegalAction("high", "火堆", "travel", new { row = 14, column = 1, type = "RestSite" });
    var chest = new LegalAction("low", "宝箱", "travel", new { row = 1, column = 1, type = "Treasure" });
    var free = new DecisionFrame("free", "NMapScreen", state, [fire, chest]);
    planner.Observe(free, "s");
    var request = new DecisionContext().Prepare(free, planner);
    Check(planner.IsGravity && !planner.PlanningRequired && planner.Remaining.Count == 0 &&
        planner.PlannedTravel(free) == null && request.ValidateRoute == null && request.Segments == null &&
        ((JsonObject)request.State)["mapPlanningRequired"]!.GetValue<bool>() == false, "free selection requested a native path");
    Check(!planner.PreviewTravel(free, fire with { Id = "stale" }, _ => 0), "accepted stale target");
    Check(planner.PreviewTravel(free, fire, _ => 0) && planner.Remaining is [{ Row: 14, Column: 1 }], "single ball preview");
    state["currentMapPoint"] = JsonSerializer.SerializeToNode(chest.Details);
    var moved = free with { Token = "moved", Actions = [fire] };
    planner.Observe(moved, "s");
    Check(planner.DisplayPlan == null && planner.PlannedTravel(moved) == fire, "stale preview after teammate selection");
    planner.Observe(ordinary, "s");
    Check(!planner.IsGravity && planner.PlanningRequired, "ordinary map must restore edge validation");
    Reject(() => planner.Accept(ordinary, Plan(route: [new(1, 0), new(3, 0)])));
});

Test("Gravity drops a free-route preview on restored encounter or lock changes at the same point", () =>
{
    var planner = new RoutePlanner();
    var chest = new LegalAction("chest", "宝箱", "travel", new { row = 2, column = 3, type = "Treasure" });
    var boss = new LegalAction("boss", "首领", "travel", new { row = 16, column = 3, type = "Boss" });
    var state = (JsonObject)Frame().State;
    var rules = new JsonObject { ["required"] = 0, ["completed"] = 0, ["started"] = true,
        ["lockedAfterUnlock"] = false, ["bossAvailable"] = true };
    state["context"] = new JsonObject { ["gravity"] = rules };
    var frame = new DecisionFrame("none", "NMapScreen", state, [chest, boss]);
    planner.Observe(frame, "s");
    Check(planner.PreviewTravel(frame, chest, _ => 0), "preview a legal chest");
    planner.Observe(frame, "s");
    Check(planner.DisplayPlan != null && planner.PlannedTravel(frame) == null, "stable preview may not auto-select");
    rules["required"] = 1;
    rules["bossAvailable"] = false;
    var custom = frame with { Token = "custom", Actions = [chest] };
    planner.Observe(custom, "s");
    Check(planner.DisplayPlan == null && planner.PlannedTravel(custom) == chest, "free preview survived a rule change");
    Check(planner.PreviewTravel(custom, chest, _ => 0), "preview a sole exit");
    rules["lockedAfterUnlock"] = true;
    planner.Observe(custom, "s");
    Check(planner.DisplayPlan == null, "preview retained obsolete optional stops");
});

Test("local choice follows the immediate API handoff across patch and snapshot, then expires", () =>
{
    var context = new DecisionContext();
    var route = new RoutePlanner();
    var room = Frame() with { Scene = "NRestSiteRoom" };
    context.Commit(context.Prepare(room, route));
    var selection = room with { Scene = "NDeckUpgradeSelectScreen", Token = "upgrade" };
    var request = context.Prepare(selection, route, "锻造");
    var delta = (JsonObject)request.State;
    var snapshot = (JsonObject)request.FullState!;
    Check(delta["updateType"]!.ToString() == "patch" && delta["advisorPrevious"]!.ToString() == "锻造" &&
        snapshot["advisorPrevious"]!.ToString() == "锻造", "local action should survive a session rebase");
    context.Commit(request);
    var next = context.Prepare(Frame(), route);
    Check(!((JsonObject)next.State).ContainsKey("advisorPrevious") && !((JsonObject)next.FullState!).ContainsKey("advisorPrevious"),
        "an old choice must not appear in the next screen");
});

Test("only forced Architect dialogue and Waterfall entrance advance locally", () =>
{
    const string architect = "EVENT.THE_ARCHITECT", waterfall = "EVENT.WATERFALL_OF_OBVIOUS_SECRETS";
    LegalAction Option(string eventId, string optionId, bool lethal = false, object? costCard = null) =>
        new("event:" + optionId, "继续", "event", new { eventId, optionId, lethal, costCard });
    LegalAction? Choose(params LegalAction[] actions) =>
        LocalDecisionPolicy.Choose(new DecisionFrame("story", "NEventRoom", new { }, actions));

    foreach (var step in new[] { Option(architect, "0"), Option(architect, "12"), Option(architect, "PROCEED"), Option(waterfall, "ENTER") })
        Check(Choose(step) == step, "forced " + step.Id);
    Check(Choose(Option(waterfall, "ENTER"), Option(waterfall, "EXIT")) == null, "preserve alternative actions");
    Check(Choose(Option(waterfall, "NEGOTIATE")) == null, "preserve paid follow-up");
    Check(Choose(Option(architect, "0", lethal: true)) == null, "lethal choice");
    Check(Choose(Option(architect, "1", costCard: new { id = "CARD.DEFEND" })) == null, "modified card cost");
    Check(Choose(Option("EVENT.OTHER", "PROCEED")) == null, "unrelated event with same label");
    Check(Choose(Option(architect, "REWARD")) == null, "unknown Architect option");
    Check(Choose(new LegalAction("unknown", "继续", "event", new { eventId = architect, optionId = "0" })) == null,
        "incomplete event snapshot");
});

Test("forced Ancient is local, then plan from healed HP even on a legacy save", () =>
{
    var initial = Frame(act: 1, hp: 5);
    var state = (JsonObject)initial.State;
    state["currentMapPoint"] = null;
    var ancient = state["context"]!["map"]![0]!.AsObject();
    ancient["type"] = "Ancient";
    var entry = new LegalAction("entry", "Ancient", "travel", ancient);
    var pending = initial with { Actions = new[] { entry } };
    var planner = new RoutePlanner();
    planner.Observe(pending, "safe");
    Check(!planner.PlanningRequired && planner.PlannedTravel(pending) == entry && planner.RouteBranches.Length == 0, "only Ancient is a free transition");
    var branched = initial with { Actions = new[] { entry, initial.Actions[1] } };
    var old = new RoutePlanner();
    old.Observe(branched, "safe");
    Check(old.PlanningRequired && old.PlannedTravel(branched) == null, "preserve multiple choices");
    old.Accept(branched, Plan("entry", new[] { new RouteStep(0, 0) }.Concat(Full()).ToArray()));
    state["player"]!["hp"] = 57;
    state["currentMapPoint"] = new JsonObject { ["row"] = 0, ["column"] = 0 };
    foreach (var p in new[] { old, planner })
    {
        p.Observe(initial, "safe");
        Check(p.PlanningRequired && p.PlannedTravel(initial) == null, "plan after rewards");
        p.Accept(initial, Plan());
        Check(p.DisplayPlan?.PlannedHp == 57, "use healed baseline");
    }
});
Test("complete DAG route accepted and adjacent layer reused", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); Check(p.PlanningRequired, "first map requests plan"); p.Accept(f, Plan()); Check(!p.PlanningRequired && p.Remaining.Count == 3, "complete route accepted"); var next = Frame(currentRow: 1); p.Observe(next, "safe"); Check(!p.PlanningRequired && p.Remaining.Count == 2 && p.PlannedTravel(next)?.Id == "travel-next", "next layer bypasses model"); });
Test("first step must match chosen legal action ID", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); Reject(() => p.Accept(f, Plan("travel-other"))); });
DecisionFrame PreviewMap(int currentRow = 0)
{
    var frame = Frame(currentRow: currentRow);
    var map = ((JsonObject)frame.State)["context"]!["map"]!.AsArray();
    JsonObject At(int row, int column) => new() { ["row"] = row, ["column"] = column };
    map[0]!["children"]!.AsArray().Add(At(1, 1));
    map[1]!["children"]!.AsArray().Add(At(2, 1));
    map[1]!["children"]!.AsArray().Add(At(2, 2));
    map[3]!["children"]!.AsArray().Add(At(4, 0));
    map.Add(new JsonObject { ["row"] = 2, ["column"] = 1, ["type"] = "RestSite", ["children"] = new JsonArray() });
    map.Add(new JsonObject { ["row"] = 2, ["column"] = 2, ["type"] = "RestSite", ["children"] = new JsonArray(At(3, 0)) });
    map.Add(new JsonObject { ["row"] = 4, ["column"] = 0, ["type"] = "Boss", ["children"] = new JsonArray() });
    return currentRow == 0 ? frame : frame with { Actions = [
        frame.Actions[0], new("camp", "Camp", "travel", At(2, 2)) ] };
}
double PreviewScore(string type) => type == "RestSite" ? 0.9 : 0.2;
Test("SpireAdvisor preview follows the chosen entrance, ignores a dead end and reaches both bosses", () =>
{
    var frame = PreviewMap();
    var planner = new RoutePlanner();
    planner.Observe(frame, "local");
    Check(planner.PreviewTravel(frame, frame.Actions[0], PreviewScore), "preview with a fork");
    RouteStep[] expected = [new(1, 0), new(2, 2), new(3, 0), new(4, 0)];
    Check(planner.DisplayPlan is { IsPreview: true } && planner.Remaining.SequenceEqual(expected), "reachable camp and both bosses");
    planner.Observe(frame, "local");
    Check(planner.PreviewTravel(frame, frame.Actions[1], PreviewScore), "other entrance");
    Check(planner.Remaining.SequenceEqual([new RouteStep(1, 1), new(2, 0), new(3, 0), new(4, 0)]),
        "higher-scoring camps are unreachable from the selected entrance");
});
Test("SpireAdvisor preview survives a reload while the next fork still asks for a fresh decision", () =>
{
    var path = Path.Combine(Path.GetTempPath(), $"spire-preview-{Guid.NewGuid():N}.json");
    try
    {
        var frame = PreviewMap();
        var planner = new RoutePlanner(path);
        planner.Observe(frame, "local");
        Check(planner.PreviewTravel(frame, frame.Actions[0], PreviewScore), "first preview");
        var next = PreviewMap(currentRow: 1);
        foreach (var active in new[] { planner, new RoutePlanner(path) })
        {
            Check(active.MatchesDisplayPlan("run-one", 0, "local"), "map peek before travel");
            Check(!active.MatchesDisplayPlan("new-run", 0, "local") && !active.MatchesDisplayPlan("run-one", 1, "local")
                && !active.MatchesDisplayPlan("run-one", 0, "api"), "run, act and strategy isolated");
            active.Observe(next, "local");
            Check(active.DisplayPlan is { IsPreview: true } plan && plan.Route.Contains(new RouteStep(2, 2)), "camp still visible");
            Check(active.PlanningRequired && active.PlannedTravel(next) == null, "let the advisor reassess the fork");
        }
        Check(planner.PreviewTravel(next, next.Actions[0], PreviewScore) && planner.Remaining[0] == new RouteStep(2, 0),
            "fresh choice overrides the projected camp");
    }
    finally { File.Delete(path); }
});
Test("SpireAdvisor preview waits for Ancient rewards and rejects an entrance ending early", () =>
{
    var frame = Frame();
    var state = (JsonObject)frame.State;
    state["currentMapPoint"] = null;
    var map = state["context"]!["map"]!.AsArray();
    map[0]!["type"] = "Ancient";
    var entry = new LegalAction("entry", "Ancient", "travel", map[0]);
    var pending = frame with { Actions = [entry] };
    var planner = new RoutePlanner();
    planner.Observe(pending, "local");
    Check(!planner.PreviewTravel(pending, entry, PreviewScore) && planner.PlannedTravel(pending) == entry
        && planner.DisplayPlan == null, "allow immediate entry before evaluating the route");
    state["currentMapPoint"] = new JsonObject { ["row"] = 0, ["column"] = 0 };
    map[1]!["children"] = new JsonArray();
    planner.Observe(frame, "local");
    Check(!planner.PreviewTravel(frame, frame.Actions[0], PreviewScore) && planner.DisplayPlan == null,
        "a dead end cannot substitute the other entrance");
});
Test("snake follows the full native chain through consecutive camps, shortcuts, and a second boss", () =>
{
    RouteStep[] chain = [new(0,3), new(1,0), new(1,4), new(2,4), new(2,2), new(2,0), new(3,3), new(4,3)];
    object At(RouteStep p) => new { row = p.Row, column = p.Column };
    var map = chain.Select((p, i) => new { row = p.Row, column = p.Column,
        type = i switch { 0 => "Ancient", 1 or 2 => "Unknown", 3 or 4 or 5 => "RestSite", _ => "Boss" },
        children = chain.Skip(i+1).Take(1).Select(At).ToArray() }).Reverse().ToArray();
    DecisionFrame Here(int i, params int[] targets) => new("snake", "NMapScreen",
        new { runKey = "S", CurrentActIndex = 0, currentMapPoint = At(chain[i]), actMap = map,
            player = new { hp = i == 3 ? 1 : 72, maxHp = 80 } },
        targets.Select(t => new LegalAction("go"+t,"travel","travel",At(chain[t]))).ToArray());
    var p = new RoutePlanner();
    for (int i = 0; i < chain.Length-1; ++i)
    {
        var frame = i is 3 or 4 ? Here(i, 6, i+1) : Here(i, i+1);
        p.Observe(frame, "api");
        Check(!p.PlanningRequired && p.PlannedTravel(frame)?.Id == "go"+(i+1)
            && p.Remaining.SequenceEqual(chain.Skip(i+1)), "follow native edge at "+i);
    }
    var reloaded = new RoutePlanner();
    var fork = Here(3, 6, 4);
    reloaded.Observe(fork, "local");
    Check(reloaded.PlannedTravel(fork)?.Id == "go4", "resume without a saved plan");
    reloaded.Observe(Here(6) with { Scene = "NRewardsScreen" }, "local");
    Check(reloaded.Remaining.SequenceEqual(chain.Skip(7)), "manual boss shortcut drops skipped camps");
    reloaded.Observe(Here(6, 7), "local");
    Check(reloaded.PlannedTravel(Here(6, 7))?.Id == "go7", "second boss");
    var ordinaryFork = Here(1, 2, 3);
    p.Observe(Here(0, 1), "api");
    p.Observe(ordinaryFork, "api");
    Check(p.PlanningRequired && p.PlannedTravel(ordinaryFork) == null, "even a saved chain must yield to genuine extra exits");
});
Test("a long folded map uses native links, including bosses below the tallest row and partial UI clones", () =>
{
    var path = Enumerable.Range(0, 1024).Select(i => new RouteStep(1024 - i / 2, i % 2)).ToArray();
    var map = path.Select((p, i) => new { row = p.Row, column = p.Column,
        type = i >= path.Length - 3 ? "Boss" : "Monster",
        children = path.Skip(i + 1).Take(1).Select(q => new { row = q.Row, column = q.Column }).ToArray() }).ToArray();
    var entrance = new LegalAction("start", "room", "travel", map[0]);
    var state = new { runKey = "folded", CurrentActIndex = 0, actMap = map,
        context = new { map = new[] { map[0], map[0], map[^1] } }, currentMapPoint = new { row = 0, column = 0 } };
    var frame = new DecisionFrame("long", "NMapScreen", state, [entrance]);
    var planner = new RoutePlanner();
    planner.Observe(frame, "local");
    Check(planner.RouteBranches.Length == 1 && planner.PreviewTravel(frame, entrance, PreviewScore)
        && planner.Remaining.SequenceEqual(path), "full native path despite virtualized UI");
    Check(planner.CaptureSegments(frame)?.Expand([1])?.SequenceEqual(path) == true, "descending forced links");
    planner.Accept(frame, Plan("start", path));
    var next = frame with { State = state with { currentMapPoint = new { row = path[0].Row, column = path[0].Column } },
        Actions = [new LegalAction("sideways", "room", "travel", map[1])] };
    planner.Observe(next, "local");
    Check(planner.PlannedTravel(next)?.Id == "sideways" && planner.Remaining.Count == 1023, "horizontal step reuses saved plan");
});
Test("a loop with a real exit preserves the boss path and a missing future only requests the next step", () =>
{
    var frame = Frame();
    var map = ((JsonObject)frame.State)["context"]!["map"]!.AsArray();
    map[2]!["children"]!.AsArray().Add(new JsonObject { ["row"] = 1, ["column"] = 0 });
    var planner = new RoutePlanner();
    planner.Observe(frame, "local");
    Check(planner.PreviewTravel(frame, frame.Actions[0], PreviewScore) && planner.Remaining.SequenceEqual(Full()),
        "a backward edge must not hide a valid exit");
    map.RemoveAt(2);
    planner.Observe(frame, "local");
    var input = new DecisionContext().Prepare(frame, planner);
    Check(!planner.PlanningRequired && planner.DisplayPlan == null && input.ValidateRoute == null,
        "a dynamically generated graph can accept a legal single step");
    planner.Observe(Frame(), "local");
    Check(planner.PlanningRequired && planner.PreviewTravel(frame, frame.Actions[0], PreviewScore), "planner resumes when the next page is known");
});
Test("a branching map retains every route and validates the exact chosen path before commit", () =>
{
    var f = Frame();
    var map = ((JsonObject)f.State)["context"]!["map"]!.AsArray();
    map.Clear();
    for (int row = 1; row <= 9; row++)
        for (int col = 0; col <= 1; col++)
            map.Add(JsonSerializer.SerializeToNode(new { row, column = col, type = col == 0 ? "Elite" : "RestSite", quests = Array.Empty<string>(),
                children = Enumerable.Range(0, row == 9 ? 1 : 2).Select(c => new { row = row + 1, column = c }) }));
    map.Add(JsonSerializer.SerializeToNode(new { row = 10, column = 0, type = "Boss", quests = Array.Empty<string>(), children = Array.Empty<object>() }));
    var p = new RoutePlanner();
    p.Observe(f,"test");
    var prepared = new DecisionContext().Prepare(f,p);
    var state = JsonSerializer.SerializeToNode(prepared.FullState)!;
    var entries = state["routeBranches"]!.AsArray();
    Check(entries.Count == 2 && entries.All(e => e!["paths"]!.ToString() == "256") && state["routeOptions"] == null, "512 paths with shared suffixes");
    var segments = prepared.Segments!;
    var byStart = segments.Paths.Select((path,i) => (path, i)).ToDictionary(x => x.path[0], x => x.i + 1);
    for (int bits = 0; bits < 512; bits++)
    {
        var path = Enumerable.Range(1,9).Select(r => new RouteStep(r, (bits >> (r - 1)) & 1)).Append(new RouteStep(10,0)).ToArray();
        var expanded = segments.Expand(path.Take(9).Select(node => byStart[node]));
        Check(expanded!.SequenceEqual(path), "all branches resolve including the forced boss");
        prepared.ValidateRoute!(Plan((bits & 1) == 0 ? "travel-next" : "travel-other", expanded));
    }
    Check(segments.Expand([0]) == null && segments.Expand([2, 2]) == null, "unknown and duplicate segments");
    Reject(() => prepared.ValidateRoute!(Plan("travel-next", segments.Expand([1, 5])!)));
    var chosen = Enumerable.Range(1,10).Select(i => new RouteStep(i, i % 2)).ToArray();
    var plan = Plan("travel-other",chosen);
    prepared.ValidateRoute!(plan);
    Reject(() => prepared.ValidateRoute!(plan with { RoutePlan = chosen.Where(p => p.Row != 6).ToArray() }));
    p.Accept(f,plan);
    Check(p.Remaining.SequenceEqual(chosen), "exact route retained");
});
Test("upgrade retains only the endpoint, model and protected API key", () =>
{
    var directory = Path.Combine(Path.GetTempPath(), "release-defaults-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var defaults = AutopilotConfig.Load(Path.Combine(directory, "first-run.json"));
        var expected = JsonSerializer.SerializeToNode(defaults)!.AsObject();
        expected["BaseUrl"] = "https://gateway.example/v1";
        expected["Model"] = "custom-model";
        foreach (int previousVersion in new[] { 0, 1, 2 })
        {
            var path = Path.Combine(directory, $"profile-{previousVersion}.json");
            var old = new JsonObject
            {
                ["BaseUrl"] = "https://gateway.example/v1", ["Model"] = "custom-model",
                ["ApiKeyProtected"] = "preserved-credential-envelope", ["ApiMode"] = "ChatCompletions",
                ["UseClaudeCode"] = true, ["PersistentSession"] = false, ["DeepSeekEconomy"] = false,
                ["SessionMaxTurns"] = 7, ["SessionMaxInputBytes"] = 81920, ["SessionMaxHistoryRatio"] = 1.5,
                ["RequestTimeoutSeconds"] = 67, ["UseJsonMode"] = true, ["Temperature"] = 0.5,
                ["ThinkingEnabled"] = !defaults.ThinkingEnabled, ["Strategy"] = "旧策略",
                ["AutoCombat"] = false, ["BattleMethod"] = 1, ["PetSizePercent"] = 125
            };
            if (previousVersion > 0) old["ReleaseDefaultsVersion"] = previousVersion;
            File.WriteAllText(path, old.ToJsonString());

            var upgraded = AutopilotConfig.Load(path);
            Check(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(upgraded), expected), "all other fields match fresh install");
            var saved = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Check(saved["ApiKeyProtected"]?.GetValue<string>() == "preserved-credential-envelope", "protected credential retained verbatim");
            Check(saved["ReleaseDefaultsVersion"]?.GetValue<int>() == 3, "migration marker persists");

            // F8 rebuilds the settings object when the player saves.
            var edited = new AutopilotConfig { BaseUrl = upgraded.BaseUrl, Model = upgraded.Model,
                ThinkingEnabled = !defaults.ThinkingEnabled, AutoCombat = false, CardChoicePreviewSeconds = 7,
                ApiMode = "ChatCompletions", Strategy = "新策略" };
            edited.PreserveCredentialFrom(upgraded);
            edited.Save(path);
            var reopened = AutopilotConfig.Load(path);
            Check(reopened.ThinkingEnabled == !defaults.ThinkingEnabled && !reopened.AutoCombat &&
                reopened.CardChoicePreviewSeconds == 7 && reopened.Strategy == "新策略" && reopened.ApiMode == "ChatCompletions",
                "manual changes survive restart after the one-time upgrade");
        }
    }
    finally { Directory.Delete(directory, true); }
});
Test("premature nonBoss sink is rejected and excluded from options", () => { var p = new RoutePlanner(); var f = Frame(); var state = (JsonObject)f.State; var map = state["context"]!["map"]!.AsArray(); var sink = map.OfType<JsonObject>().Single(n => n["row"]!.GetValue<int>() == 1 && n["column"]!.GetValue<int>() == 0); sink["children"] = new JsonArray(); p.Observe(f, "safe"); Reject(() => p.Accept(f, Plan(route: new[] { new RouteStep(1, 0) }))); Check(p.RouteBranches.All(o => JsonSerializer.SerializeToNode(o)!["firstActionId"]!.ToString() != "travel-next"), "early sink excluded"); });
Test("disconnected route rejected", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); Reject(() => p.Accept(f, Plan(route: new[] { new RouteStep(1, 0), new RouteStep(3, 0) }))); });
Test("premature nonterminal route rejected", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); Reject(() => p.Accept(f, Plan(route: new[] { new RouteStep(1, 0) }))); });
Test("actual map edge mutation triggers replan", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); p.Accept(f, Plan()); p.Observe(Frame(changed: true), "safe"); Check(p.PlanningRequired, "changed native connection"); });
Test("map room type and quests mutations invalidate prior route semantics", () => { foreach (var field in new[] { "type", "quests" }) { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); p.Accept(f, Plan()); var changed = Frame(); var point = ((JsonObject)changed.State)["context"]!["map"]!.AsArray().OfType<JsonObject>().Single(n => n["row"]!.GetValue<int>() == 2); if (field == "type") point["type"] = "RestSite"; else point["quests"] = new JsonArray("QUEST.CHANGED"); p.Observe(changed, "safe"); Check(p.PlanningRequired, field + " semantic change requests replan"); var actual = JsonSerializer.SerializeToNode(p.MapContext)!.AsArray().OfType<JsonObject>().Single(n => n["row"]!.GetValue<int>() == 2); Check(actual[field]!.ToJsonString() == point[field]!.ToJsonString(), field + " refreshed stable map"); } });
Test("act and strategy changes require new route", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); p.Accept(f, Plan()); p.Observe(Frame(act: 1), "safe"); Check(p.PlanningRequired, "act changed"); p.Accept(Frame(act: 1), Plan()); p.Observe(Frame(act: 1), "aggressive"); Check(p.PlanningRequired, "strategy changed"); });
Test("substantial low HP drop requests exactly one accepted replan", () => { var p = new RoutePlanner(); var f = Frame(); p.Observe(f, "safe"); p.Accept(f, Plan()); var low = Frame(hp: 30); p.Observe(low, "safe"); Check(p.PlanningRequired, "drop triggers"); p.Accept(low, Plan()); p.Observe(low with { Token = "new" }, "safe"); Check(!p.PlanningRequired, "new baseline suppresses repeat"); });
Test("healing resets the risk baseline across a save, then replan once at a fork", () =>
{
    var path = Path.Combine(Path.GetTempPath(), "route-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var p = new RoutePlanner(path);
        var start = Frame(hp: 20);
        p.Observe(start, "safe");
        var elite = Plan("travel-other", [new(1, 1), new(2, 0), new(3, 0)]);
        p.Accept(start, elite);
        var legacy = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        legacy.Remove("PeakHp");
        File.WriteAllText(path, legacy.ToJsonString());
        p = new RoutePlanner(path);
        Check(p.DisplayPlan?.PeakHp == 20, "legacy saves start from the planned HP");
        var healed = Frame(hp: 72);
        p.Observe(healed, "safe");
        Check(p.PlannedTravel(healed)?.Id == "travel-other", "healing keeps an existing route");
        p = new RoutePlanner(path);
        var low = Frame(hp: 12);
        ((JsonObject)low.State)["player"]!["maxHp"] = 102;
        p.Observe(low, "safe");
        Check(p.PlanningRequired && p.PlannedTravel(low) == null && p.RouteBranches.Length == 2, "reconsider the elite after losing 60 HP");
        p.Accept(low, Plan());
        p = new RoutePlanner(path);
        p.Observe(low, "safe");
        Check(p.PlannedTravel(low)?.Id == "travel-next", "accepted low-HP route resets the high-water mark");
    }
    finally { if (File.Exists(path)) File.Delete(path); }
});
Test("low HP waits for a choice of reachable destinations", () =>
{
    var p = new RoutePlanner();
    var f = Frame();
    p.Observe(f, "safe");
    p.Accept(f, Plan());
    var low = Frame(hp: 12);
    var forced = low with { Actions = [low.Actions[0]] };
    p.Observe(forced, "safe");
    Check(p.PlannedTravel(forced)?.Id == "travel-next", "a forced step stays local");
    var duplicate = low with { Actions = [low.Actions[0], low.Actions[0] with { Id = "duplicate" }] };
    p.Observe(duplicate, "safe");
    Check(p.PlannedTravel(duplicate)?.Id == "travel-next", "two actions pointing to one room are still forced");
    p.Observe(low, "safe");
    Check(p.PlanningRequired, "retain the risk signal until the fork is actionable");
});
Test("saved route restores on process restart", () => { var path = Path.Combine(Path.GetTempPath(), "route-" + Guid.NewGuid().ToString("N") + ".json"); try { var p = new RoutePlanner(path); var f = Frame(); p.Observe(f, "safe"); p.Accept(f, Plan()); var loaded = new RoutePlanner(path); var next = Frame(currentRow: 1); loaded.Observe(next, "safe"); Check(!loaded.PlanningRequired && loaded.Remaining.Count == 2, "restore valid route"); } finally { if (File.Exists(path)) File.Delete(path); } });
Test("card dictionary deduplicates and preserves native semantics", () => { var f = Frame(); var p = new RoutePlanner(); p.Observe(f, "safe"); var prepared = new DecisionContext().Prepare(f with { Actions = f.Actions.Concat(new[] { new LegalAction("card", "card", "card", Card()) }).ToArray() }, p); var stable = JsonSerializer.SerializeToNode(prepared.StableContext)!; var dictionary = stable["cardDictionary"]!.AsArray(); Check(dictionary.Count == 1, "3 appearances share one definition"); Check(dictionary[0]!["definition"]!["upgradeDescription"]!.ToString() == "Deal 9 damage" && dictionary[0]!["definition"]!["dynamicVars"]!["damage"]!.GetValue<int>() == 6, "semantic fields preserved"); Check(JsonSerializer.Serialize(prepared.State).Contains("card_001"), "compact state references dictionary"); });
Test("volatile token and history stay outside stable context and map only stable", () => { var f = Frame(); var p = new RoutePlanner(); p.Observe(f, "safe"); var context = new DecisionContext(); var a = context.Prepare(f, p); var b = context.Prepare(f with { Token = "token-two" }, p); var stable = JsonSerializer.Serialize(a.StableContext); Check(stable == JsonSerializer.Serialize(b.StableContext), "stable prefix identical"); Check(!stable.Contains("token-one") && !stable.Contains("history-one"), "volatile excluded"); var state = JsonSerializer.SerializeToNode(a.State)!; Check(state["game"]!["context"]!["map"] == null && JsonSerializer.SerializeToNode(a.StableContext)!["actMap"] is JsonArray, "map moved once"); });
Test("new run resets append-only card dictionary", () => { var context = new DecisionContext(); var p = new RoutePlanner(); var a = Frame(); p.Observe(a, "safe"); context.Prepare(a, p); var b = Frame(run: "new-run"); var state = (JsonObject)b.State; state["player"]!["deck"] = new JsonArray(Card("CARD.DEFEND")); p.Observe(b, "safe"); var next = context.Prepare(b, p); var dictionary = JsonSerializer.SerializeToNode(next.StableContext)!["cardDictionary"]!.AsArray(); Check(dictionary.Count == 1 && dictionary[0]!["definition"]!["id"]!.ToString() == "CARD.DEFEND", "run dictionary reset"); });

Test("combat and card-choice context retain effects, piles, position and lessons", () =>
{
    var raw = Frame() with { Scene = "Combat" };
    var state = (JsonObject)raw.State;
    var map = state["context"]!["map"]!.DeepClone();
    state["actMap"] = map;
    state["player"]!["relics"] = new JsonArray(new JsonObject { ["id"] = "RELIC.TEST", ["description"] = "Gain 1 strength each turn", ["counter"] = 2 });
    state["observation"] = new JsonObject { ["hand"] = new JsonArray(Card()), ["drawPile"] = new JsonObject { ["orderKnown"] = false, ["cards"] = new JsonArray(Card("CARD.DEFEND")) }, ["discardPile"] = new JsonArray(Card("CARD.BASH")), ["exhaustPile"] = new JsonArray(Card("CARD.EXHAUST")), ["enemies"] = new JsonArray(new JsonObject { ["hp"] = 20, ["intents"] = new JsonArray(new JsonObject { ["totalDamage"] = 12, ["repeats"] = 2 }) }) };
    var context = new DecisionContext { RunLessons = "Observed: block mitigated a two-hit attack." };
    var route = new RoutePlanner(); route.Observe(raw, "safe");
    var prepared = context.Prepare(raw, route);
    var stable = JsonSerializer.SerializeToNode(prepared.FullStableContext)!;
    var game = JsonSerializer.SerializeToNode(prepared.FullState)!["game"]!;
    Check(JsonNode.DeepEquals(stable["actMap"], map), "actual complete map retained");
    Check(stable["runExperience"]!.ToString().Contains("two-hit"), "lessons survive new-run context reset");
    Check(stable["cardDictionary"]!.AsArray().Count == 4, "all four card-pile definitions preserved");
    Check(game["observation"]!["drawPile"]!["orderKnown"]!.GetValue<bool>() == false && game["currentMapPoint"]!["row"]!.GetValue<int>() == 0, "hidden order and position preserved");
    Check(game["player"]!["relics"]![0]!["description"]!.ToString().Contains("strength") && game["observation"]!["enemies"]![0]!["intents"]![0]!["totalDamage"]!.GetValue<int>() == 12, "effects and actual damage retained");
    context.Commit(prepared);
    var choice = context.Prepare(raw with { Scene = "NSimpleCardSelectScreen" }, route);
    Check(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(choice.FullState)!["game"], game), "card selection retains complete same battle context");
});
Test("combat card forms round-trip repeated and modified copies, prompts and legal targets", () =>
{
    object Copy(string cardId, int cost, string enchantment) => new
    {
        cardId, modelId = "CARD.TEST", name = "挥击", cost, description = "造成 9 点伤害。",
        enchantment = new { id = enchantment, amount = 3 }, modField = new { counter = 7 }
    };
    var hand = new[] { Copy("a",1,"E1"), Copy("b",0,"E1"), Copy("c",1,"E2") };
    var action = new LegalAction("pick:b", "选择挥击", "select_card", new { card = hand[1], targetId = "enemy-2" });
    var raw = new DecisionFrame("token","CombatOpening", new { snapshot = new
    {
        Hand = hand, DrawPile = new { orderKnown = false, cards = new[] { Copy("d",1,"E1") } },
        DiscardPile = new[] { Copy("e",1,"E1") }, ExhaustPile = new[] { Copy("f",1,"E1") },
        Enemies = new[] { new { hp = 18, intent = "attack" } }
    } }, [action], IsCombatDecision: true);
    var packed = DecisionContext.CombatTurn(raw);
    var forms = JsonSerializer.SerializeToNode(packed.StableContext)!["cardForms"]!.AsObject();
    var snapshot = JsonSerializer.SerializeToNode(packed.State)!["snapshot"]!;
    Check(forms.Count == 3 && packed.Token == raw.Token, "distinct cost and enchantment forms");
    JsonObject Restore(JsonNode? item)
    {
        var definition = forms[item!["form"]!.ToString()]!.DeepClone().AsObject();
        definition["cardId"] = item["cardId"]!.DeepClone();
        return definition;
    }
    foreach (string pile in new[] { "Hand", "DiscardPile", "ExhaustPile" })
        snapshot[pile] = new JsonArray(snapshot[pile]!.AsArray().Select(Restore).ToArray());
    snapshot["DrawPile"]!["cards"] = new JsonArray(snapshot["DrawPile"]!["cards"]!.AsArray().Select(Restore).ToArray());
    Check(JsonNode.DeepEquals(snapshot, JsonSerializer.SerializeToNode(raw.State)!["snapshot"]), "all piles and enemy state");
    var details = JsonSerializer.SerializeToNode(packed.Actions[0].Details)!;
    details["card"] = Restore(details["card"]);
    Check(JsonNode.DeepEquals(details, JsonSerializer.SerializeToNode(action.Details)) && packed.Actions[0].Id == action.Id, "actual legal target");
});
Test("merchant planning keeps prices, restrictions, native effects and modded columns", () =>
{
    var frame = Frame() with { Scene = "NMerchantInventory", PlanProperty = "shopPlan", Actions = [new("shop-plan","购买","shop_plan")] };
    var item = new JsonObject { ["node"] = 4321, ["offerId"] = "offer:m1:m2:f2", ["cost"] = 95,
        ["kind"] = "hextech_forge", ["name"] = "锻造", ["isStocked"] = false, ["modelId"] = "RELIC.FORGE",
        ["entryType"] = "ForgeEntry", ["purchaseActionId"] = null, ["item"] = new JsonObject { ["effect"] = "second tier" } };
    var state = (JsonObject)frame.State;
    state["context"] = new JsonObject { ["stock"] = new JsonArray(item) };
    JsonNode Packed() => JsonSerializer.SerializeToNode(new DecisionContext().Prepare(frame, new RoutePlanner()).FullState)!["game"]!["context"]!;
    var table = Packed();
    var restored = table["stockColumns"]!.AsArray().Select((k,i) => (k:k!.ToString(), data:table["stock"]![0]![i]))
        .ToDictionary(x => x.k, x => x.data);
    foreach (var entry in item.Where(e => e.Key is not ("node" or "purchaseActionId")))
        Check(JsonNode.DeepEquals(restored[entry.Key],entry.Value), "shop column " + entry.Key);
    item["moddedPrice"] = 21;
    Check(JsonNode.DeepEquals(Packed()["stock"]![0], item), "unknown shop data stays intact");
});
Test("chat keeps old and current costs distinct and counts repeated copies", () =>
{
    var old = Card();
    old["cost"] = 2;
    var raw = new DecisionFrame("chat","PilotChat",new { current = new { deck = new[] { Card(), Card() } },
        lastDecision = new { state = new { deck = new[] { old, old } } }, question = "费用变了吗？" }, []);
    var chat = DecisionContext.ChatTurn(raw);
    var forms = JsonSerializer.SerializeToNode(chat.StableContext)!["cardForms"]!;
    var state = (JsonObject)chat.State;
    foreach (var (deck,cost) in new[] { (state["current"]!["deck"]!,1), (state["lastDecision"]!["state"]!["deck"]!,2) })
        Check(deck.AsArray().Count == 2 && deck.AsArray().All(c => (int)forms[c!["form"]!.ToString()]!["cost"]! == cost), "card count and price");
});
Test("HTTP payload reconstructs latest full state and effects across patch, rebase and retry", () =>
{
    foreach (string protocol in new[] { "Responses", "ChatCompletions" })
    foreach (int maxTurns in new[] { 1, 12 })
    {
        JsonObject? receipt = null;
        using var handler = new ContextHandler(); using var http = new HttpClient(handler); using var client = new ProviderClient(http);
        client.RequestPrepared += r => receipt = r;
        var config = new AutopilotConfig { BaseUrl = "https://example.test/v1", Model = "test", ApiKey = "private-context-key", ApiMode = protocol, SessionMaxTurns = maxTurns };
        var context = new DecisionContext(); var planner = new RoutePlanner();
        var raw = Frame(); planner.Observe(raw, "safe"); planner.Accept(raw, Plan());
        for (int step = 0; step < 3; step++)
        {
            var state = (JsonObject)((JsonObject)raw.State).DeepClone();
            state["player"]!["hp"] = 70 - step;
            var card = Card(); card["description"] = "Current damage " + (6 + step); card["starCost"] = step; card["upgradeStarCost"] = 4;
            state["player"]!["deck"] = new JsonArray(card);
            state["player"]!["relics"] = new JsonArray(new JsonObject { ["id"] = "RELIC.AIM", ["description"] = "Gain aim", ["counter"] = step, ["relatedEffects"] = new JsonArray(new JsonObject { ["description"] = "Aim multiplies arrow damage" }) });
            var actions = new[] { new LegalAction("choose-" + step, "Select card", "card", card.DeepClone()) };
            var prepared = context.Prepare(raw with { Token = "wire-" + step, State = state, Scene = "NSimpleCardSelectScreen", Actions = actions }, planner);
            client.DecideAsync(config, prepared, CancellationToken.None).GetAwaiter().GetResult();
            Check(JsonNode.DeepEquals(receipt!["httpBody"], handler.Body), "receipt is the actual serialized HTTP body");
            Check(!receipt.ToJsonString().Contains(config.ApiKey), "context receipt excludes authorization");
            var rebuilt = ContextHandler.Rebuild(handler.Body!, protocol);
            Check(JsonNode.DeepEquals(rebuilt.Game, JsonSerializer.SerializeToNode(prepared.FullState)!["game"]), "wire history reconstructs the exact latest native DTO");
            var expected = JsonSerializer.SerializeToNode(prepared.FullStableContext)!.AsObject();
            var expectedCards = expected["cardDictionary"]!.AsArray();
            var actualCards = rebuilt.Stable!["cardDictionary"]!.AsArray();
            var currentRef = rebuilt.Game!["player"]!["deck"]![0]!["cardRef"];
            Check(JsonNode.DeepEquals(actualCards.Single(c => JsonNode.DeepEquals(c!["cardRef"], currentRef)),
                expectedCards.Single(c => JsonNode.DeepEquals(c!["cardRef"], currentRef))), "current reference resolves to the exact native definition");
            Check(actualCards.Count == (maxTurns == 1 ? 1 : step + 1), "rebase retains live cards, patches preserve history");
            expected["cardDictionary"] = actualCards.DeepClone();
            Check(JsonNode.DeepEquals(rebuilt.Stable, expected), "map, experience and remaining stable fields survive compaction");
            Check(rebuilt.Actions!.Single()!["id"]!.ToString() == "choose-" + step, "wire legal actions match the latest screen");
            Check(rebuilt.Stable!.ToJsonString().Contains("Aim multiplies arrow damage") == false, "live relic data stays in current game state");
            Check(rebuilt.Game!.ToJsonString().Contains("Aim multiplies arrow damage"), "relic terminology reaches the model");
            if (step == 1)
            {
                client.DiscardLastDecision();
                client.DecideAsync(config, prepared, CancellationToken.None).GetAwaiter().GetResult();
                Check(JsonNode.DeepEquals(ContextHandler.Rebuild(handler.Body!, protocol).Game, rebuilt.Game), "retry retains the same current full state");
            }
            context.Commit(prepared);
        }
    }
});
Test("native map packing preserves branches and quests; manual deviation refreshes only the live snapshot", () =>
{
    var raw = Frame(); var state = (JsonObject)raw.State;
    var map = (JsonArray)state["context"]!["map"]!;
    foreach (var node in map) node!["quests"] = new JsonArray();
    map[0]!["quests"]!.AsArray().Add("Quest");
    state["actMap"] = map.DeepClone();
    var planner = new RoutePlanner(); planner.Observe(raw, "safe");
    var context = new DecisionContext(); var first = context.Prepare(raw, planner); context.Commit(first);
    var stable = JsonSerializer.SerializeToNode(first.FullStableContext)!;
    var nodes = stable["actMap"]!.AsArray();
    Check(nodes.Count == map.Count && nodes[0]![3]![0]![0]!.GetValue<int>() == 1 && nodes[0]![4]![0]!.ToString() == "Quest", "native graph");
    context.RequireSnapshot(); state["player"]!["hp"] = 21;
    var actual = context.Prepare(raw, planner); var current = JsonSerializer.SerializeToNode(actual.State)!;
    Check(current["updateType"]!.ToString() == "snapshot" && current["game"]!["player"]!["hp"]!.GetValue<int>() == 21, "current hp");
    Check(JsonNode.DeepEquals(stable, JsonSerializer.SerializeToNode(actual.FullStableContext)), "stable prefix retained");
    state["actMap"]![0]!["modField"] = 42;
    Check(JsonSerializer.SerializeToNode(context.Prepare(raw, planner).FullStableContext)!["actMap"]![0]!["modField"]!.GetValue<int>() == 42, "modded fields");
});
Console.WriteLine($"RESULT passed={passed} failed={failures.Count}");
return failures.Count == 0 ? 0 : 1;

sealed class ContextHandler : HttpMessageHandler
{
    public JsonObject? Body { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
        bool responses = Body.ContainsKey("input");
        var latest = Rebuild(Body, responses ? "Responses" : "ChatCompletions");
        string id = latest.Actions!.Single()!["id"]!.ToString();
        string text = JsonSerializer.Serialize(new { actionId = id, reason = "current state" });
        object result = responses ? new { output_text = text } : (object)new { choices = new[] { new { message = new { role = "assistant", content = text } } } };
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result)) };
    }
    public static (JsonNode? Game, JsonNode? Stable, JsonArray? Actions) Rebuild(JsonObject body, string protocol)
    {
        JsonNode? game = null, stable = null; JsonArray? actions = null;
        foreach (var item in (JsonArray)body[protocol == "Responses" ? "input" : "messages"]!)
        {
            if (item?["role"]?.ToString() != "user") continue;
            var envelope = JsonNode.Parse(item["content"]!.ToString())!;
            if (envelope["stableContext"] != null) stable = envelope["stableContext"]!.DeepClone();
            if (envelope["contextUpdate"] is JsonObject updates)
                foreach (var pair in updates)
                    if (pair.Key == "newCardDefinitions") foreach (var def in (JsonArray)pair.Value!) ((JsonArray)stable!["cardDictionary"]!).Add(def!.DeepClone());
                    else stable![pair.Key] = pair.Value?.DeepClone();
            if (envelope["state"] is not JsonObject state) continue;
            actions = envelope["actions"]!.DeepClone().AsArray();
            if (state["updateType"]?.ToString() == "snapshot") game = state["game"]?.DeepClone();
            else foreach (var patch in (JsonArray)state["gamePatch"]!)
            {
                var path = patch!["path"]!.ToString();
                if (path == "") { game = patch["value"]?.DeepClone(); continue; }
                var parts = path[1..].Split('/').Select(s => s.Replace("~1", "/").Replace("~0", "~")).ToArray();
                JsonNode parent = game!;
                foreach (var name in parts[..^1])
                    parent = (parent is JsonArray array ? array[int.Parse(name, System.Globalization.CultureInfo.InvariantCulture)] : parent[name])!;
                string operation = patch["op"]!.ToString();
                if (parent is JsonArray target)
                {
                    int index = int.Parse(parts[^1], System.Globalization.CultureInfo.InvariantCulture);
                    if (operation == "add") target.Insert(index, patch["value"]?.DeepClone());
                    else if (operation == "remove") target.RemoveAt(index);
                    else if (operation == "replace") target[index] = patch["value"]?.DeepClone();
                    else throw new InvalidDataException(operation);
                }
                else if (operation == "remove") parent.AsObject().Remove(parts[^1]);
                else if (operation == "replace") parent[parts[^1]] = patch["value"]?.DeepClone();
                else throw new InvalidDataException("Unsupported patch operation: " + operation);
            }
        }
        return (game, stable, actions);
    }
}
