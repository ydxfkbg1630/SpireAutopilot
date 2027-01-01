using System.Collections;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
#endif

namespace SpireAutopilot;

internal static class PartyRoomPolicy
{
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
    private static int serial;
    internal static async Task<int[]?> Choose(RunState run, Player bot, PartyOffer offer, object?[] args, CancellationToken ct)
    {
        if (!CoSpiralWorker.Installed || offer.Kind is "hex" or "select" ||
            NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost") is not { } host) return null;
        int seat = CoopRun.Seat(run, bot), id = Interlocked.Increment(ref serial);
        var snapshot = SpireAdvisorBridge.BotRoom(run, bot, seat, id, offer, args);
        if (snapshot == null || snapshot.Rows.All(a => a == null)) return null;
        var result = await Task.Run(() => host.PartyWorker.Score(id, snapshot.Team, [], seat, true, room:true), ct).WaitAsync(ct);
        if (result.scores is not { } scores || scores.Length != snapshot.Rows.Length) return null;
        var valid = Enumerable.Range(0, scores.Length).Where(i => float.IsFinite(scores[i]) &&
            scores[i] > -1e9f && snapshot.Rows[i] != null).OrderByDescending(i => scores[i])
            .Select(i => snapshot.Rows[i]!).ToArray();
        if (valid.Length == 0) return null;
        var pick = run.GameMode == GameMode.Dread ? AdvisorLocalChoices.DreadPartyChoice(offer.Frame, valid) ?? valid[0] : valid[0];
        if (offer.Kind == "shop")
        {
            var purchases = new List<int>();
            int budget = bot.Gold, slots = bot.PotionSlots.Count(p => p == null);
            foreach (var row in valid)
            {
                int i = int.Parse(row.Id.AsSpan(3));
                if (i < 0) break;
                if (offer.Prices[i] > budget || ((object?[])args[1]!)[i] is PotionModel && slots-- <= 0) continue;
                budget -= offer.Prices[i];
                purchases.Add(i);
            }
            return purchases.ToArray();
        }
        int chosen = int.Parse(pick.Id.AsSpan(3));
        return chosen < 0 ? [] : [chosen];
    }
#else
    internal static Task<int[]?> Choose(RunState run, Player bot, PartyOffer offer, object?[] args, CancellationToken ct)
        => Task.FromResult<int[]?>(null);
#endif
}

#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
internal sealed partial class SpireAdvisorBridge
{
    // AI seats have no visible native screen. Supply the room builders the actual actor's
    // inventory/reward/options and map native references back after the encoder sorts rows.
    internal static RoomSnapshot? BotRoom(RunState run, Player bot, int seat, int step, PartyOffer offer, object?[] args)
    {
        if (embedded is not { } assembly || binding is not { } api || !EnablePartyStrategy(assembly) || seat < 0 || seat >= 4) return null;
        EnsureRoomEncoder();
        Type Driver(string name) => RequireType(assembly, "SpireHost.Driver." + name);
        object Make(string name) => Activator.CreateInstance(Driver(name))!;
        var builders = RequireType(assembly,"SpireAdvisor.Decisions.RoomDecisions");
        var decision = Make("Decision");
        var dt = decision.GetType();
        var context = Activator.CreateInstance(Driver("RunContext"), run, Make("EpisodeCounters"))!;
        var lookup = new Dictionary<object,int>(ReferenceEqualityComparer.Instance);
        void Index(IEnumerable values)
        {
            int i = 0;
            foreach (var o in values) { if (o != null) lookup[o] = i; i++; }
        }
        switch (offer.Kind)
        {
            case "map":
                Index((IReadOnlyList<MapPoint>)args[1]!);
                if (Method(builders, "Map").Invoke(null, [run, Make("MapContext"), decision]) is not true) return null;
                break;
            case "event":
                var ev = RunManager.Instance.EventSynchronizer.GetEventForPlayer(bot);
                Index(ev.CurrentOptions.Where(o => !o.IsLocked));
                if (Method(builders, "Event").Invoke(null, [ev, bot, Make("EventContext"), decision]) is not true) return null;
                break;
            case "rest":
                Index((IReadOnlyList<RestSiteOption>)args[0]!);
                Method(builders, "Rest").Invoke(null, [run, bot, Make("RestContext"), decision]);
                break;
            case "treasure" when run.CurrentRoom is TreasureRoom room:
                Index((IReadOnlyList<RelicModel>)args[0]!);
                var treasure = Method(builders,"Treasure");
                treasure.Invoke(null, [room, Enum.ToObject(treasure.GetParameters()[1].ParameterType,2),args[0],false,Make("TreasureContext"),decision]);
                break;
            case "bundle":
                Index((IEnumerable)args[0]!);
                Method(builders,"Bundle").Invoke(null,[bot,args[0],false,Make("BundleContext"),decision]);
                break;
            case "shop" when args[4] is MerchantInventory inventory && args[5] is IEnumerable entries:
                Index(entries);
                Method(builders,"Shop").Invoke(null,[bot,run,inventory,Make("ShopContext"),decision]);
                break;
            case "reward" when args[1] is CardReward reward:
                var cards = (IReadOnlyList<CardModel>)args[0]!;
                Index(cards);
                var shown = CardRewardAlternative.Generate(reward).Where(a => a.OptionId.Contains("SKIP")).ToList();
                foreach (var skip in shown) lookup[skip] = -1;
                Method(builders,"CardReward").Invoke(null,[reward, cards.Select(c => new CardCreationResult(c)).ToList(),
                    shown,Make("CardRewardContext"),new List<CardRewardAlternative>(),decision]);
                break;
            default: return null;
        }
        if (api.Kind.GetValue(decision)?.ToString() is not { } kind ||
            api.Actions.GetValue(decision) is not IList actions) return null;
        AddRoomTeamActions(decision, kind, run, seat, offer.Frame);
        if (actions.Count is 0 or > 93) return null;
        Field(dt,"ActingSeat").SetValue(decision, seat);
        Field(dt,"Episode").SetValue(decision,context);
        var actionSeat = Field(api.Verb.DeclaringType!, "Seat");
        for (int i = 0; i < actions.Count; i++)
        {
            var row = actions[i]!;
            actionSeat.SetValue(row, seat);
            actions[i] = row;
        }
        Method(dt,"Seal").Invoke(decision,[false]);
        var rows = new LegalAction?[actions.Count];
        for (int i = 0; i < actions.Count; i++)
        {
            var row = actions[i]!;
            var src = api.Source.GetValue(row);
            var obj = src == null ? null : api.RefObject.GetValue(src);
            int idx = api.Verb.GetValue(row)?.ToString() == "Proceed" && kind == "Shop" ? -1 :
                obj != null && lookup.TryGetValue(obj, out var candidate) ? candidate : -2;
            rows[i] = offer.Frame.Actions.FirstOrDefault(a => a.Id == "opt" + idx);
        }
        if (offer.Frame.Actions.Any(a => !rows.Contains(a) && a.Id != "opt-1")) return null;
        try
        {
            encodingRoom = kind;
            var team = (byte[])Method(roomFrames!.GetType(),"Encode").Invoke(roomFrames, [decision, 1, step, 0])!;
            return new(team,kind,rows);
        }
        finally { encodingRoom = null; }
    }
}
#endif
