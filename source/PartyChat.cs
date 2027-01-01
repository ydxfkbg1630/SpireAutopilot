using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using System.Text.Json.Nodes;

namespace SpireAutopilot;

// Keep native IDs only in the UI's in-memory routing table. The model gets the
// displayed seat number, never a platform account ID or a list of conversations.
internal readonly record struct PartyChatSeat(ulong? BotId, int Number, string Character)
{
    internal static readonly PartyChatSeat Self = new(null, 0, "");
    internal static readonly PartyChatSeat Group = new(null, -1, "");
    internal bool IsGroup => Number == -1;
    public string Nick => BotId is ulong id ? PartyNames.Name(id) : IsGroup ? "队伍群聊" : "大肥鱼";
    public string Label => BotId == null ? (IsGroup ? Nick : "我的领航") : $"{Nick} · {Number}号 {Character}";

    public int VoiceIndex(int primary) => BotId == null ? primary :
        (primary + 1 + Math.Max(0, Number - 2) % (PetVoice.Voices.Length - 1)) % PetVoice.Voices.Length;
}

internal sealed class PartyChatThread(PartyChatSeat target)
{
    internal sealed record Message(string Role, string Text);
    internal sealed record Line(string Speaker, string Text, Godot.Color Color);
    public PartyChatSeat Target => target;
    public List<Line> Lines { get; } = [];
    public List<Message> History { get; } = [];
    public string Draft { get; set; } = "";
    public CancellationTokenSource? Pending { get; set; }

    internal ChatReply Remember(string question, string reply)
    {
        History.AddRange([new("user", question), new("assistant", reply)]);
        if (History.Count > 8) History.RemoveRange(0, History.Count - 8);
        return new(reply);
    }
}

public sealed partial class GameAdapter
{
    internal static PartyChatSeat[] ChatRoster()
    {
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run == null || !CoopRun.IsMultiplayer(run) || CoopRun.Local(run) is not { } me)
            return [PartyChatSeat.Self];
        List<PartyChatSeat> seats = [PartyChatSeat.Self];
        for (int i = 0; i < run.Players.Count; ++i)
        {
            var p = run.Players[i];
            if (p == me || !PartyBot.IsBot(p.NetId)) continue;
            string name;
            try { name = ModelTitle(p.Character); } catch { name = p.Character.Id.Entry; }
            seats.Add(new(p.NetId, i + 1, name));
        }
        if (seats.Count > 1) seats.Add(PartyChatSeat.Group);
        return seats.ToArray();
    }

    // Look up the same seat anew after async recognition or model calls. A
    // disconnect/reorder must never redirect an utterance to a different player.
    internal static Player? ChatBot(PartyChatSeat target)
    {
        if (target.BotId is not ulong id || RunManager.Instance.DebugOnlyGetState() is not { } run ||
            target.Number < 1 || target.Number > run.Players.Count || !CoopRun.IsMultiplayer(run) ||
            CoopRun.Local(run) is not { } me) return null;
        var p = run.Players[target.Number - 1];
        return p != me && p.NetId == id && PartyBot.IsBot(id) ? p : null;
    }

    // Read only the selected companion, without changing LocalContext, creating
    // card upgrade previews or dispatching another player's UI actions.
    internal static JsonObject? ChatBotSnapshot(PartyChatSeat target)
    {
        return ChatBot(target) is { } p ? SeatSnapshot(p,target.Number,target.Nick,target.Character) : null;
    }

    internal static JsonObject? SeatSnapshot(Player p, int number,string name,string character)
    {
        object Card(CardModel card, PileType pile)
        {
            try
            {
                return new { id = card.Id.Entry, name = card.Title, card.IsUpgraded,
                    description = ApiCardDescription(card, pile), cost = card.EnergyCost.GetResolved(),
                    costsX = card.EnergyCost.CostsX, starCost = card.CurrentStarCost };
            }
            catch { return new { id = card.Id.Entry, name = card.Id.Entry }; }
        }
        object? Item(AbstractModel? model)
        {
            if (model == null) return null;
            try { return new { id = model.Id.Entry, name = ModelTitle(model),
                description = model switch { RelicModel relic => relic.HoverTip.Description,
                    PotionModel potion => potion.HoverTip.Description, _ => null } }; }
            catch { return new { id = model.Id.Entry, name = model.Id.Entry }; }
        }
        var combat = p.PlayerCombatState;
        return ChatContext.Snapshot(new
        {
            seat = number, name, character, characterId = p.Character.Id.Entry, isAI = PartyBot.IsBot(p.NetId),
            hp = p.Creature.CurrentHp, maxHp = p.Creature.MaxHp, p.Creature.Block, p.Gold,
            p.Creature.IsAlive, energy = combat?.Energy, stars = combat?.Stars, turn = combat?.TurnNumber,
            powers = p.Creature.Powers.Where(power => power.IsVisible).Select(power => new { id = power.Id.Entry, power.Amount }).ToArray(),
            hand = combat?.Hand.Cards.Select(c => Card(c, PileType.Hand)).ToArray(),
            deck = p.Deck.Cards.Select(c => Card(c, PileType.Deck)).ToArray(),
            relics = p.Relics.Select(Item).ToArray(), potions = p.PotionSlots.Select(Item).ToArray(),
            latestDecision = PartyBot.Latest(p.NetId), instructions = PartyBot.IsBot(p.NetId) ? PartyOrders.For(p).Summary : ""
        });
    }
}
