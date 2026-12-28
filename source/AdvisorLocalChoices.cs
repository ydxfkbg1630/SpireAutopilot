using System.Text.Json;

namespace SpireAutopilot;

// For native choices outside the local policy's action vocabulary. This only ranks the
// captured legal actions. The host still rechecks the frame token and owns execution.
internal static class AdvisorLocalChoices
{
    private sealed record Row(LegalAction Action, JsonElement Data)
    {
        public string Kind => Action.Kind;
        public JsonElement Card => Data.Get("card");
        public string Key => Card.Text("id") + Data.Text("id") + Data.Text("eventKey") + Data.Text("cardKey");
    }

    private static JsonElement Get(this JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;
    private static string Text(this JsonElement element, string key) => element.Get(key).ToString();
    private static int Number(this JsonElement element, string key, int fallback = 0) =>
        element.Get(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : fallback;
    private static bool Yes(this JsonElement element, string key) => element.Get(key).ValueKind == JsonValueKind.True;
    private static IEnumerable<JsonElement> Items(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];

    // Reward buttons can still be visible while being removed. A disabled row
    // is not permission to skip it, nor does a hidden proceed button mean a
    // potion must be discarded. Use only the choices on this fresh frame.
    internal static LegalAction? HybridReward(DecisionFrame frame)
    {
        if (frame.IsCombatDecision || frame.Actions.Count == 0) return null;
        if (frame.Scene == "NCardRewardSelectionScreen")
        {
            var picks = frame.Actions.Where(a => a.Kind is "select_card" or "alternative" or "confirm").ToArray();
            if (!picks.Any(a => a.Kind is "select_card" or "confirm")) return null;
            return Choose(frame with { Actions = picks });
        }
        if (frame.Scene != "NRewardsScreen") return null;
        if (frame.Actions.FirstOrDefault(a => a.Kind == "claim_replacement") is { } claim) return claim;
        var context = JsonSerializer.SerializeToElement(frame.State).Get("context");
        if (context.Get("rewards") is not { ValueKind: JsonValueKind.Array } rewards ||
            rewards.Items().Any(r => !r.Yes("enabled") && r.Text("blockedReason") != "already_skipped")) return null;
        var choice = Choose(frame);
        if (choice == null) return null;
        if (choice.Kind == "reward") return choice;
        if (choice.Kind is "continue" or "skip")
        {
            if (!context.Yes("canLeave") && rewards.GetArrayLength() != 0) return null;
            return rewards.Items().All(r => r.Text("blockedReason") is "already_skipped" or "potion_inventory_full") ? choice : null;
        }
        if (!choice.Kind.StartsWith("replace_potion_", StringComparison.Ordinal)) return null;
        var details = JsonSerializer.SerializeToElement(choice.Details);
        if (context.Yes("canLeave") && Potion(details.Get("reward").Get("item")) <= Potion(details.Get("held"))) return null;
        return choice;
    }

    // The bundled policy was trained on solo offers. At the start of a Dread
    // party run, monster scaling and the extra curses make dead draws costly.
    // Keep policy order within each group and only consider mapped, unbanned rows.
    internal static LegalAction? DreadPartyChoice(DecisionFrame frame, IReadOnlyList<LegalAction> ranked)
    {
        if (ranked.Count < 2 || frame.IsCombatDecision ||
            frame.Scene is not ("NEventRoom" or "NCardRewardSelectionScreen" or "NDeckCardSelectScreen" or "NMapScreen" or "NRestSiteRoom")) return null;
        var state = JsonSerializer.SerializeToElement(frame.State);
        if (state.Get("dread").Text("mode") != "Dread" || !state.Get("team").Get("allies").Items().Any()) return null;
        if (frame.Scene == "NMapScreen")
        {
            if (ranked[0].Kind != "travel") return null;
            var route = PartyForecast(state, ranked);
            return route.Length == 0 ? null : ranked.FirstOrDefault(a => a.Kind == "travel" &&
                Point(JsonSerializer.SerializeToElement(a.Details)) == route[0]);
        }
        var context = state.Get("context");
        if (context.Yes("preview") || context.Yes("Preview") || context.Get("selected").Items().Any() ||
            context.Get("SelectedCardKeys").Items().Any() || context.Text("selectedCardKey").Length != 0) return null;
        var rows = ranked.Select(a => new Row(a, JsonSerializer.SerializeToElement(a.Details))).ToArray();
        var first = rows[0];
        var player = state.Get("player");
        if (frame.Scene == "NRestSiteRoom")
        {
            if (first.Kind != "rest" || first.Data.Text("option") is "HEAL" or "REST" or "MEND") return null;
            // In Dread a forced boss can take multiple players' remaining health.
            // At the last fire, prefer a near-full heal over another upgrade.
            if (Life(player) < .76 && BossNext(state) &&
                rows.FirstOrDefault(r => r.Kind == "rest" && r.Data.Text("option") is "HEAL" or "REST") is { } recovery)
                return recovery.Action;
            if (first.Data.Text("option") != "SMITH") return null;
            // Each seat can normally rest for itself. Spend a second player's
            // fire only when the ally needs more than a single heal.
            if (Life(player) < .55)
                return rows.FirstOrDefault(r => r.Kind == "rest" && r.Data.Text("option") is "HEAL" or "REST")?.Action;
            var allies = state.Get("team").Get("allies").Items().ToArray();
            var fragile = allies.Where(p => p.Number("hp") > 0 && Life(p) < .25)
                .OrderBy(Life).ThenBy(p => p.Number("seat")).FirstOrDefault();
            return fragile.ValueKind == JsonValueKind.Object
                ? rows.FirstOrDefault(r => r.Kind == "rest" && r.Data.Text("option") == "MEND" &&
                    r.Data.Number("targetSeat", -1) == fragile.Number("seat"))?.Action
                : null;
        }
        static bool Curse(JsonElement c) => c.Text("type") == "Curse" || c.Text("rarity") == "Curse";
        if (frame.Scene == "NEventRoom")
        {
            static bool Costly(Row r) => r.Data.Yes("lethal") || Curse(r.Data.Get("costCard")) ||
                Curse(r.Card) || r.Data.Text("eventKey") == "EVENT.WATERFALL_OF_OBVIOUS_SECRETS.BEAT_UP";
            if (first.Kind != "event" || !Costly(first)) return null;
            var safe = rows.Where(r => r.Kind is "event" or "continue" && !Costly(r)).ToArray();
            // BEAT_UP grants two Guilty cards even when its hover tip only shows the relic.
            return (safe.FirstOrDefault(r => r.Data.Text("eventKey") == "EVENT.WATERFALL_OF_OBVIOUS_SECRETS.BE_NICE")
                ?? safe.FirstOrDefault())?.Action;
        }
        var deck = player.Get("deck").Items().ToArray();
        if (deck.Length == 0 || first.Data.Yes("selected")) return null;
        var cards = rows.Where(r => r.Kind == "select_card" && !r.Data.Yes("selected")).ToArray();
        if (frame.Scene == "NDeckCardSelectScreen")
        {
            if (first.Kind != "select_card" || Curse(first.Card) ||
                !(context.Text("promptKey") == "TO_REMOVE" || context.Text("Operation") == "删牌")) return null;
            return cards.FirstOrDefault(r => Curse(r.Card) && r.Card.Text("id") != "CARD.ASCENDERS_BANE")?.Action;
        }
        if (state.Number("CurrentActIndex", -1) != 0 || first.Kind is not ("select_card" or "alternative")) return null;
        static bool Attack(JsonElement c) => c.Text("type") == "Attack" && c.Text("rarity") != "Basic" &&
            !c.Yes("costsX") && c.Number("cost", -1) is >= 0 and <= 2 && c.Number("starCost") <= 0 &&
            c.Text("id") is not ("CARD.GRAND_FINALE" or "CARD.CLASH" or "CARD.BODY_SLAM");
        int additions = deck.Count(Attack);
        if (Attack(first.Card) || first.Card.Text("rarity") == "Rare" || additions >= 3 ||
            additions >= 2 && deck.Count(c => c.Text("type") == "Attack") * 2 >= deck.Length) return null;
        return cards.FirstOrDefault(r => Attack(r.Card))?.Action;
    }

    internal static LegalAction? Choose(DecisionFrame frame)
    {
        var choice = ChooseLocal(frame);
        if (choice == null || frame.Scene is not ("NEventRoom" or "NCardRewardSelectionScreen" or "NDeckCardSelectScreen" or "NMapScreen" or "NRestSiteRoom"))
            return choice;
        return DreadPartyChoice(frame, frame.Actions.OrderByDescending(a => a == choice).ToArray()) ?? choice;
    }

    private static LegalAction? ChooseLocal(DecisionFrame frame)
    {
        if (frame.IsCombatDecision || frame.Actions.Count == 0 || frame.Scene == "HextechRuneSelectionScreen" ||
            frame.Actions.Any(a => a.Kind is "open_shop" or "close_shop" or "throw_foul_potion" or "purchase" or "remove_card"
                || a.Kind.StartsWith("discard_potion_", StringComparison.Ordinal) || a.Kind.StartsWith("hex_", StringComparison.Ordinal)))
            return null;

        var rows = frame.Actions.Select(a => new Row(a, JsonSerializer.SerializeToElement(a.Details)))
            .Where(r => !r.Data.Yes("lethal")).ToArray();
        LegalAction? First(string kind) => rows.FirstOrDefault(r => r.Kind == kind)?.Action;
        var proceed = First("continue") ?? First("skip");
        if ((First("claim_replacement") ?? First("tutorial") ?? First("dialogue")) is { } immediate) return immediate;
        var state = JsonSerializer.SerializeToElement(frame.State);
        var context = state.Get("context");
        var player = state.Get("player");
        var role = player.Get("character").Text("id").Split('.').Last();

        if (frame.Scene == "NMapScreen") return Travel(rows, state, player, role);
        if (frame.Scene == "NCrystalSphereScreen")
        {
            if (context.Yes("finished")) return proceed;
            var recommended = context.Text("recommendedActionId");
            return rows.FirstOrDefault(r => r.Kind is "scry_cell" or "scry_tool" && r.Action.Id == recommended)?.Action
                ?? rows.Where(r => r.Kind == "scry_cell").MaxBy(r => r.Data.Number("newCells"))?.Action ?? proceed;
        }
        if (rows.Any(r => r.Kind == "rest"))
            return Rest(rows, player, state.Get("team"));
        if (rows.Any(r => r.Kind is "select_card" or "select_bundle" or "alternative"))
            return SelectCards(rows, frame.Scene, context, player, role) ?? proceed;
        if (First("open_chest") is { } open) return open;
        if (rows.Any(r => r.Kind == "relic"))
            return Best(rows.Where(r => r.Kind == "relic"), r => Relic(r.Data, role))?.Action;
        if (frame.Scene == "NRewardsScreen") return Reward(rows, role, proceed);
        if (rows.Any(r => r.Kind == "event"))
            return Best(rows.Where(r => r.Kind is "event" or "continue"), r => Event(r, player, role))?.Action;

        // A fallback UI row can also be a view-upgrades toggle, a back button or an
        // inspect action. Only progress controls with a known native type are safe here.
        return First("confirm") ?? proceed ?? rows.FirstOrDefault(r => r.Kind == "native_ui" &&
            r.Data.Text("nativeType") is "NConfirmButton" or "NProceedButton")?.Action;
    }

    private static Row? Best(IEnumerable<Row> rows, Func<Row, double> score) =>
        rows.OrderByDescending(score).ThenBy(r => r.Key, StringComparer.Ordinal)
            .ThenBy(r => r.Action.Label, StringComparer.Ordinal).FirstOrDefault();

    private static double Life(JsonElement player) =>
        player.Number("hp", 1) / (double)Math.Max(1, player.Number("maxHp", 1));

    private static RouteStep? Point(JsonElement p) => p.Number("row", -1) >= 0 && p.Number("column", -1) >= 0
        ? new RouteStep(p.Number("row"), p.Number("column")) : null;

    private static bool BossNext(JsonElement state)
    {
        if (Point(state.Get("currentMapPoint")) is not { } here) return false;
        var map = state.Get("actMap").Items().ToArray();
        var fire = map.FirstOrDefault(p => Point(p) == here);
        if (fire.Text("type") != "RestSite") return false;
        var exits = fire.Get("children").Items().ToArray();
        return exits.Length > 0 && exits.All(child => Point(child) is { } step && step.Row > here.Row &&
            map.Any(p => Point(p) == step && p.Text("type") == "Boss"));
    }

    internal static RouteStep[]? PartyPreview(DecisionFrame frame, LegalAction first)
    {
        if (frame.Scene != "NMapScreen" || first.Kind != "travel") return null;
        var state = JsonSerializer.SerializeToElement(frame.State);
        if (state.Get("dread").Text("mode") != "Dread" || !state.Get("team").Get("allies").Items().Any()) return null;
        var path = PartyForecast(state, [first]);
        return path.Length > 0 ? path : null;
    }

    // Evaluate the same public resources on both seats. Keep the order of
    // supplies and fights: a shop after an elite cannot prepare us for it.
    private static RouteStep[] PartyForecast(JsonElement state, IReadOnlyList<LegalAction> ranked)
    {
        var team = state.Get("team").Get("allies").Items().Append(state.Get("player")).ToArray();
        int hp = Math.Clamp((int)Math.Round(100 * team.Min(Life)), 0, 100);
        int gold = team.Max(p => p.Number("Gold", p.Number("gold")));
        int potions = team.Min(p => p.Get("potions").Items().Count(x => x.ValueKind == JsonValueKind.Object ||
            x.ValueKind == JsonValueKind.String && x.GetString()?.Length > 0));
        int relics = team.Min(p => p.Get("relics").Items().Count());
        int act = Math.Clamp(state.Number("CurrentActIndex"), 0, 2);
        var graph = new Dictionary<RouteStep, (string Type, RouteStep[] Next)>();
        foreach (var node in state.Get("context").Get("map").Items())
            if (Point(node) is { } step)
                graph[step] = (node.Text("type"), node.Get("children").Items().Select(Point).OfType<RouteStep>()
                    .Where(c => c.Row > step.Row).OrderBy(c => c.Column).ToArray());
        if (graph.Count == 0) return [];
        int last = graph.Keys.Max(k => k.Row);
        // Use a conservative fraction of observed party damage, since the weakest
        // seat won't take every hit. Re-anchor to actual HP on each new vote.
        int Reserve(string type, int life) => type switch
        {
            "Monster" => life - (7 + 3 * act),
            "Unknown" => life - (2 + act),
            "Elite" => life - (22 + 4 * act),
            "RestSite" when life < 72 => Math.Min(100, life + 25),
            _ => life
        };
        var cache = new Dictionary<(RouteStep Step, bool Bought, int Life, bool Exposed), (double Score, RouteStep? Next)>();
        (double Score, RouteStep? Next) Walk(RouteStep step, bool bought, int life, bool exposed)
        {
            var key = (step, bought, life, exposed);
            if (cache.TryGetValue(key, out var cached)) return cached;
            if (!graph.TryGetValue(step, out var node)) return (double.NegativeInfinity, null);
            int after = Reserve(node.Type, life);
            bool early = act == 0 && step.Row <= 9;
            double value = node.Type switch
            {
                "Shop" when bought => -.4,
                "Shop" => gold switch { >= 340 => 10, >= 230 => 6, >= 150 => 3, >= 95 => 1, _ => -.4 },
                "RestSite" => 1.4 + .27 * Math.Max(0, 72 - life),
                "Elite" => (life < 40 ? -16 : life < 65 ? -8 : early ? -3 : 1.5)
                    - (exposed ? 8 : 0) - (!bought && gold >= 220 ? 5 : 0)
                    - (potions == 0 && !bought ? 2 : 0) - (early && relics < 3 && !bought ? 2 : 0),
                "Monster" => life < 40 ? -3 : early ? 1 : .3,
                "Unknown" => life < 40 ? .2 : .7,
                "Boss" => -.25 * Math.Max(0, 55 - life),
                _ => 0
            };
            // Charge the danger before awarding any later campfire. Even routes
            // with no safe exit remain comparable, so a legal vote is possible.
            if (after < life)
            {
                // Losing HP to make the next fire more valuable is never a gain.
                value -= .23 * (Math.Min(72, life) - Math.Min(72, after));
                value -= .5 * Math.Max(0, 20 - after);
                if (after <= 0) value -= 24;
            }
            double future = node.Next.Length == 0 && (node.Type == "Boss" || step.Row == last)
                ? 0 : double.NegativeInfinity;
            RouteStep? best = null;
            foreach (var child in node.Next)
            {
                var next = Walk(child, bought || node.Type == "Shop" && gold >= 95, Math.Max(0, after),
                    node.Type == "Elite" || exposed && node.Type != "RestSite");
                if (next.Score > future) (future, best) = (next.Score, child);
            }
            return cache[key] = (value + .82 * future, best);
        }
        bool priorElite = Point(state.Get("currentMapPoint")) is { } previous &&
            graph.TryGetValue(previous, out var prior) && prior.Type == "Elite";
        var current = ranked.Where(r => r.Kind == "travel").Select(a => Point(JsonSerializer.SerializeToElement(a.Details)))
            .OfType<RouteStep>().Select(s => (Step: s, Walk(s, false, hp, priorElite).Score))
            .Where(x => double.IsFinite(x.Score)).OrderByDescending(x => x.Score)
            .ThenBy(x => x.Step.Row).ThenBy(x => x.Step.Column).FirstOrDefault().Step;
        List<RouteStep> result = [];
        bool shop = false, risk = priorElite;
        int reserve = hp;
        while (current != null)
        {
            result.Add(current);
            var type = graph[current].Type;
            current = Walk(current, shop, reserve, risk).Next;
            shop |= type == "Shop" && gold >= 95;
            reserve = Math.Max(0, Reserve(type, reserve));
            risk = type == "Elite" || risk && type != "RestSite";
        }
        return result.ToArray();
    }

    private static LegalAction? Travel(Row[] rows, JsonElement state, JsonElement player, string role)
    {
        static RouteStep? At(JsonElement p) => p.Number("row", -1) >= 0 && p.Number("column", -1) >= 0
            ? new RouteStep(p.Number("row"), p.Number("column")) : null;
        var travel = rows.Where(r => r.Kind == "travel").ToArray();
        if (travel.Length < 2) return travel.FirstOrDefault()?.Action;
        var preference = RouteGuide.PreviewPreference(role, state.Get("dread").ValueKind == JsonValueKind.Object,
            state.Number("CurrentActIndex"), Life(player), player.Number("Gold", player.Number("gold")));
        var graph = state.Get("context").Get("map").Items().Where(p => At(p) != null)
            .Select(p => (At(p)!, p.Text("type"), p.Get("children").Items().Select(At).OfType<RouteStep>().ToArray()));
        var route = RoutePlanner.Forecast(graph, travel.Select(r => At(r.Data)).OfType<RouteStep>(), preference);
        if (route.Length != 0) return travel.First(r => At(r.Data) == route[0]).Action;
        return Best(travel, r => preference(r.Data.Text("type")))?.Action;
    }

    private static LegalAction? Rest(Row[] rows, JsonElement player, JsonElement team)
    {
        // Compare healing across valid local targets. A spent campfire only offers proceed.
        double Score(Row row)
        {
            var option = row.Data.Text("option");
            if (option == "MEND")
            {
                var ally = team.Get("allies").Items().FirstOrDefault(p => p.Number("seat") == row.Data.Number("targetSeat"));
                return (1 - Life(ally)) * 100;
            }
            return option switch
            {
                "HEAL" or "REST" => (1 - Life(player)) * 100 + 1,
                "SMITH" => 45,
                _ => 36
            };
        }
        return Best(rows.Where(r => r.Kind == "rest"), Score)?.Action;
    }

    // Use the bundled, floor-adjusted lift as a small tie-breaker. Shrink sparse
    // samples and use pooled data only when the role has little or no history.
    private static readonly Lazy<Dictionary<(string Role, string Id), double>> Scores = new(() =>
    {
        var scores = new Dictionary<(string, string), double>();
        using var stream = typeof(AdvisorLocalChoices).Assembly.GetManifestResourceStream("SpireAutopilot.OfferStats.json");
        if (stream == null) return scores;
        using var stats = JsonDocument.Parse(stream);
        foreach (var group in stats.RootElement.GetProperty("all").EnumerateObject())
        foreach (var item in group.Value.EnumerateObject())
        {
            var row = item.Value;
            if (row.GetArrayLength() < 4 || row[2].ValueKind != JsonValueKind.Number ||
                row[3].ValueKind != JsonValueKind.Number || row[3].GetInt32() < 20) continue;
            var count = row[3].GetInt32();
            scores[(group.Name, item.Name)] = Math.Clamp(row[2].GetDouble() * count / (count + 120d), -5, 5);
        }
        return scores;
    });

    internal static double Lift(string role, string id) => string.IsNullOrEmpty(id) ? 0 :
        Scores.Value.TryGetValue((role, id), out var score) ? score : Scores.Value.GetValueOrDefault(("*", id)) * .5;

    private static double Rarity(JsonElement item) => item.Text("rarity") switch
    {
        "Rare" or "Ancient" => 4, "Uncommon" => 2, "Basic" => -2, _ => 0
    };

    private static double Relic(JsonElement item, string role) =>
        item.Yes("isMelted") || item.Yes("isUsedUp") ? 0 : 8 + Rarity(item) + Lift(role, item.Text("id"));

    private static double CardValue(JsonElement card, string role)
    {
        if (card.Text("type") is "Curse" or "Status" || card.Text("rarity") == "Curse") return -20;
        var id = card.Text("id");
        var key = id.Split('.').Last();
        var starter = key is "STRIKE" or "DEFEND" ||
            card.Text("rarity") == "Basic" && key.Split('_').First() is ("STRIKE" or "DEFEND");
        return (starter ? -3 : 4 + Rarity(card) + Lift(role, id))
            + (card.Yes("IsUpgraded") || card.Number("upgradeLevel") > 0 ? 3 : 0)
            + (card.Get("enchantment").ValueKind == JsonValueKind.Object ? 3 : 0)
            - (card.Get("affliction").ValueKind == JsonValueKind.Object ? 3 : 0);
    }

    private static LegalAction? SelectCards(Row[] rows, string scene, JsonElement context, JsonElement player, string role)
    {
        var confirm = rows.FirstOrDefault(r => r.Kind == "confirm")?.Action;
        if (context.Yes("preview") || context.Yes("Preview")) return confirm;
        var selectedKeys = context.Get("SelectedCardKeys").Items().Select(k => k.ToString()).ToHashSet();
        if (context.Text("selectedCardKey") is { Length: > 0 } selectedKey) selectedKeys.Add(selectedKey);
        var picked = Math.Max(Math.Max(selectedKeys.Count, context.Get("selected").Items().Count()),
            rows.Count(r => r.Kind == "select_card" && r.Data.Yes("selected")));
        int max = context.Number("RequiredCount", context.Number("maxSelect", 1));
        int min = context.Number("MinimumCount", context.Number("minSelect", max));
        if (picked >= max && max > 0) return confirm;

        var operation = context.Text("Operation");
        var promptKey = context.Get("promptKey").ValueKind == JsonValueKind.String
            ? context.Text("promptKey") : context.Text("PromptKey");
        var prompt = context.Text("prompt") + context.Text("Prompt");
        bool upgrade = scene == "NDeckUpgradeSelectScreen" || operation == "升级" || promptKey == "TO_UPGRADE";
        bool transform = scene == "NDeckTransformSelectScreen" || operation == "变化" || promptKey == "TO_TRANSFORM";
        bool enchant = scene == "NDeckEnchantSelectScreen" || operation == "附魔" || promptKey == "TO_ENCHANT";
        bool remove = operation == "删牌" || ForcedChoicePolicy.LosesCard(promptKey) || promptKey.Length == 0 &&
            new[] { "移除", "删除", "删去", "删牌", "消耗", "弃置", "献祭", "吸收", "remove", "discard", "exhaust", "sacrifice", "absorb" }
                .Any(key => prompt.Contains(key, StringComparison.OrdinalIgnoreCase));
        var reward = scene == "NCardRewardSelectionScreen";
        var alternatives = rows.Where(r => r.Kind == "alternative").ToArray();
        var skip = alternatives.FirstOrDefault(r => r.Action.Label.Contains("跳过") ||
            r.Action.Label.Contains("skip", StringComparison.OrdinalIgnoreCase) || r.Data.Get("alternative").Text("type").Contains("Skip"));
        double Value(JsonElement card)
        {
            double value = CardValue(card, role);
            if (transform || remove)
                return transform && card.Text("type") == "Curse" ? -10 : -value;
            if (upgrade)
            {
                int cost = card.Number("cost"), stars = card.Number("starCost");
                return value + 8 * Math.Max(0, cost - card.Number("upgradeCost", cost))
                    + 4 * Math.Max(0, stars - card.Number("upgradeStarCost", stars));
            }
            if (enchant) return value + (card.Number("cost") == 0 ? 1 : 0);
            if (reward)
            {
                int copies = player.Get("deck").Items().Count(c => c.Text("id") == card.Text("id"));
                value -= copies * (card.Text("type") == "Power" ? 3 : 1);
            }
            return value;
        }
        double Score(Row row) => row.Kind == "select_bundle"
            ? row.Data.Get("cards").Items().Sum(Value) : Value(row.Card);
        var available = rows.Where(r => r.Kind == "select_bundle" || r.Kind == "select_card"
            && !r.Data.Yes("selected") && !selectedKeys.Contains(r.Data.Text("cardKey"))
            && (!upgrade || r.Card.Get("canUpgrade").ValueKind != JsonValueKind.False));
        var best = Best(available, Score);
        if (best == null) return confirm ?? skip?.Action ?? alternatives.FirstOrDefault()?.Action;
        if (Score(best) <= 0 && !upgrade && !enchant)
        {
            if (picked >= min && confirm != null) return confirm;
            if (picked == 0 && (reward || min == 0) && skip != null) return skip.Action;
        }
        return best.Action;
    }

    private static double Event(Row row, JsonElement player, string role)
    {
        var offer = row.Data;
        var key = offer.Text("eventKey");
        if (row.Kind == "continue") return 0;
        if (key is "EVENT.SLIPPERY_BRIDGE.HOLD_ON_LOOP" or "EVENT.ABYSSAL_BATHS.LINGER"
            or "EVENT.TINKER_TIME.CHOOSE_CARD_TYPE") return -30;
        double score = 1 + Lift(role, key);
        if (offer.Get("relic") is { ValueKind: JsonValueKind.Object } relic) score += Relic(relic, role);
        if (offer.Get("costRelic") is { ValueKind: JsonValueKind.Object } lost) score -= Relic(lost, role);
        if (offer.Get("card") is { ValueKind: JsonValueKind.Object } card) score += CardValue(card, role);
        if (offer.Get("costCard") is { ValueKind: JsonValueKind.Object } cost)
            score -= cost.Text("type") == "Curse" ? 10 : CardValue(cost, role);
        if (Life(player) < .4)
        {
            if (offer.Text("optionId") is "REST" or "HEAL" or "BATHE" or "EXIT_BATHS") score += 8;
            if (offer.Text("optionId") is "FIGHT" or "PICK_FIGHT" or "CONFRONT") score -= 8;
        }
        return score;
    }

    internal static double Potion(JsonElement item) => item.Text("id") switch
        {
            "POTION.FAIRY_IN_A_BOTTLE" or "POTION.FRUIT_JUICE" => 9,
            "POTION.ENTROPIC_BREW" or "POTION.GHOST_IN_A_JAR" => 8,
            _ => 2 + Rarity(item)
        };

    private static LegalAction? Reward(Row[] rows, string role, LegalAction? proceed)
    {
        double Score(Row row)
        {
            var reward = row.Data;
            var item = reward.Get("item");
            return reward.Text("type") switch
            {
                "RelicReward" => Relic(item, role),
                "GoldReward" => Math.Clamp(reward.Number("amount") / 20d, 1, 10),
                "PotionReward" => Potion(item),
                "CardReward" => 5,
                _ => 3
            };
        }
        // Take independent rewards before resolving linked mutually exclusive offers.
        var rewards = rows.Where(r => r.Kind == "reward").ToArray();
        var independent = rewards.Where(r => r.Data.Get("exclusiveGroup").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);
        if ((Best(independent, Score) ?? Best(rewards, Score)) is { } reward) return reward.Action;

        // A replacement already binds the held slot and one specific reward button.
        // The adapter submits the discard and exposes claim_replacement when ready.
        static double Gain(Row row) => Potion(row.Data.Get("reward").Get("item")) - Potion(row.Data.Get("held"));
        var swap = Best(rows.Where(r => r.Kind.StartsWith("replace_potion_", StringComparison.Ordinal)
            && r.Data.Get("held").ValueKind == JsonValueKind.Object
            && r.Data.Get("reward").Get("item").ValueKind == JsonValueKind.Object), Gain);
        if (swap != null && (Gain(swap) > 0 || proceed == null)) return swap.Action;
        return proceed;
    }
}
