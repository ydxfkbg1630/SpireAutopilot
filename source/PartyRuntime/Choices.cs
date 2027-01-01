using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using System.Reflection;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    // Capture the card offer for the asynchronous native choice. Each id
    // belongs to one player, including gifts sent during another player's turn.
    private sealed record ChoiceOffer(string Command,object[] Values);
    private static readonly AsyncLocal<ChoiceOffer?> pending = new();
    private static void InstallChoices()
    {
        foreach(var m in typeof(CardSelectCmd).GetMethods(BindingFlags.Static|BindingFlags.Public).Where(m=>m.Name.StartsWith("From")))
            Harmony.Patch(m, prefix:new HarmonyMethod(typeof(PartyBot),nameof(CardOffer)),postfix:new HarmonyMethod(typeof(PartyBot),nameof(EndOffer)));
        Hook(typeof(MendRestSiteOption),"OnSelect",before:nameof(HealOffer),after:nameof(EndOffer));
        Hook(typeof(CardReward),"OnSelect",before:nameof(RewardOffer),after:nameof(EndOffer));
        Hook(typeof(HookPlayerChoiceContext),"SignalPlayerChoiceBegun",before:nameof(AssignChoiceOwner));
        Hook(typeof(GameActionPlayerChoiceContext),"SignalPlayerChoiceEnded",before:nameof(ResumeSeatAction));
        Hook(typeof(PlayerChoiceSynchronizer),"WaitForRemoteChoice",before:nameof(WaitChoice));
    }
    // The game moves support potions and allied card choices onto the
    // recipient's queue. A hosted seat must drive its own hook and resume,
    // while the human's local player and the sender's queue stay untouched.
    private static void AssignChoiceOwner(Player __0, ref ulong ____localPlayerId)
    {
        if (Own(__0)) ____localPlayerId=__0.NetId;
    }
    private static void ResumeSeatAction(GameActionPlayerChoiceContext __instance)
    {
        if (Host && Owned().Any(p=>p.NetId==__instance.Action.OwnerId))
            RunManager.Instance.ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice(__instance.Action);
    }

    private static void CardOffer(MethodBase __originalMethod,object[] __args,out ChoiceOffer? __state)
    {
        __state=pending.Value;
        if(Host)pending.Value=new(__originalMethod.Name,__args);
    }
    private static void HealOffer(MendRestSiteOption __instance,out ChoiceOffer? __state)
    {
        __state=pending.Value;
        if(Host)pending.Value=new("mend",[]);
    }
    private static void RewardOffer(CardReward __instance,out ChoiceOffer? __state)
    {
        __state=pending.Value;
        if(Own(__instance.Player))pending.Value=new("reward",[__instance]);
    }
    private static void EndOffer(ChoiceOffer? __state) => pending.Value=__state;
    private static bool WaitChoice(Player __0,uint __1,ref Task<PlayerChoiceResult> __result)
    {
        if (!Own(__0)) return true;
        __result=Choose(__0,__1,pending.Value);
        return false;
    }
    private static async Task<PlayerChoiceResult> Choose(Player player,uint id,ChoiceOffer? offer)
    {
        var result=PlayerChoiceResult.FromIndex(0);
        try
        {
            if (offer!=null) result=await SelectCards(player,offer);
            else Godot.GD.Print($"[SpireAutopilot] PARTY_PICK generic={id} seat={player.NetId}");
        }
        catch(Exception e){ReportOnce(e);}
        if(Own(player)) SeatBroadcast(player.NetId,new PlayerChoiceMessage { choiceId=id,result=result.ToNetData() });
        return result;
    }
    private static async Task<PlayerChoiceResult> SelectCards(Player p,ChoiceOffer offer)
    {
        var op=offer.Command;
        var args=offer.Values;
        if(op=="mend"){
            var target=p.RunState.Players.Where(person=>person!=p && person.Creature.IsAlive)
                .MinBy(person=>(double)person.Creature.CurrentHp/Math.Max(1,person.Creature.MaxHp));
            return PlayerChoiceResult.FromPlayerId(target?.NetId);
        }
        if(op=="reward"){
            var reward=(CardReward)args[0];
            var offered=reward.Cards.ToArray();
            var picks=await PlanRoomAsync(p,"reward",[offered,reward],default);
            int pick=picks?.Item1.FirstOrDefault(-1)??-1;
            return PlayerChoiceResult.FromIndex(pick>=0&&pick<offered.Length?pick:reward.CanSkip?null:0);
        }
        if(op=="FromChooseABundleScreen"){
            var bundles=args.OfType<IReadOnlyList<IReadOnlyList<CardModel>>>().Single();
            var pick=await PlanRoomAsync(p,"bundle",[bundles],default);
            return PlayerChoiceResult.FromIndex(pick?.Item1.FirstOrDefault()??0);
        }
        var pref=args.OfType<CardSelectorPrefs>().FirstOrDefault();
        int min=pref.MaxSelect>0?pref.MinSelect:1, max=Math.Max(1,pref.MaxSelect);
        bool deck=op.StartsWith("FromDeck"),grid=op.StartsWith("FromSimpleGrid");
        var candidates=args.OfType<IReadOnlyList<CardModel>>().FirstOrDefault()?.AsEnumerable()
            ??args.OfType<List<CardCreationResult>>().FirstOrDefault()?.Select(c=>c.Card)
            ??args.OfType<CardPile>().FirstOrDefault()?.Cards.AsEnumerable()
            ??(deck?p.Deck.Cards:p.PlayerCombatState!.Hand.Cards);
        if (args.OfType<Func<CardModel,bool>>().FirstOrDefault() is {} filter) candidates=candidates.Where(c=>filter(c));
        if (op.Contains("Upgrade")) candidates=candidates.Where(c=>c.IsUpgradable);
        if (op.Contains("Transformation")) candidates=candidates.Where(c=>c.Type!=CardType.Quest && c.IsTransformable);
        var cards=candidates.ToArray();
        min=Math.Min(min,cards.Length); max=Math.Min(max,cards.Length);
        var prompt=pref.Prompt?.LocEntryKey??op;
        var choice=CombatManager.Instance.IsInProgress&&!deck
            ? await PlanRoomAsync(p,"battle-pick",[cards,min,max,op,prompt],default)
            : await PlanRoomAsync(p,"select",[cards,min,max,op],default);
        var indexes=(choice?.Item1??[]).Where(i=>i>=0&&i<cards.Length).Distinct().Take(max).ToList();
        for(int i=0;indexes.Count<min&&i<cards.Length;i++) if(!indexes.Contains(i)) indexes.Add(i);
        var selected=indexes.Select(i=>cards[i]);
        if(op=="FromChooseACardScreen")return PlayerChoiceResult.FromIndex(indexes.FirstOrDefault());
        if(grid)return PlayerChoiceResult.FromIndexes(indexes);
        return deck?PlayerChoiceResult.FromMutableDeckCards(selected):PlayerChoiceResult.FromMutableCombatCards(selected);
    }
}
