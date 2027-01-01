using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using GD = Godot.GD;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    // Mayhem 0.11 listens to PlayerChoiceReceived directly. Capture the actual
    // offer in the async scope of the caller, then answer the registered wait.
    // The mod retains its own IDs, validator, journal, grants and stage barrier.
    private sealed record HexOffer(Player Seat, string Context, uint? Id,
        Func<uint, CancellationToken, Task<PlayerChoiceResult>> Answer);
    private static readonly AsyncLocal<HexOffer?> hexOffer = new();
    private static Type hexCodec = null!, hexCoordinator = null!;
    private static void InstallHexSeats()
    {
        var lib = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
            a.GetType("HextechRunes.HextechRuneSelectionCoordinator") != null);
        if (lib == null) return;
        Type Require(string name) => lib.GetType("HextechRunes." + name, true)!;
        hexCoordinator = Require("HextechRuneSelectionCoordinator");
        hexCodec = Require("HextechChoiceCodec");
        void Scope(Type type, string name, string before)
        {
            Harmony.Patch(AccessTools.Method(type, name) ?? throw new MissingMethodException(type.Name,name),
                prefix: new HarmonyMethod(typeof(PartyBot),before),
                finalizer: new HarmonyMethod(typeof(PartyBot),nameof(CloseHexOffer)));
        }
        Hook(hexCoordinator,"WaitForRemoteChoiceByEvent",after:nameof(AnswerHexWait));
        Scope(hexCoordinator,"SelectRuneMultiplayer",nameof(BeginRuneOffer));
        Scope(hexCoordinator,"WaitForRemoteActSelectionApplied",nameof(BeginRuneApplied));
        Scope(Require("HextechSyncedRelicChoice"),"SelectAsync",nameof(BeginHexRelic));
        Scope(Require("HextechRuneGrantHelper"),"TryObtainRandomRunesMultiplayer",nameof(BeginRandomGrant));
        Hook(Require("HextechForgeGrantHelper"),"ObtainSelectedForge",before:nameof(SeatForgeReward));
        GD.Print("[SpireAutopilot] PARTY_HEX ready");
    }
    private static object HexMember(object source, string name) =>
        AccessTools.Property(source.GetType(),name)?.GetValue(source) ?? throw new MissingMemberException(source.GetType().Name,name);
    private static object HexStatic(Type type,string name,params object?[] args) =>
        AccessTools.Method(type,name)!.Invoke(null,args)!;
    private static PlayerChoiceResult EncodeHex(string method,params object?[] args) =>
        (PlayerChoiceResult)HexStatic(hexCodec,method,args);
    private static void CloseHexOffer(HexOffer? __state) => hexOffer.Value = __state;
    private static void BeginRuneOffer(object modifier, object selection, int actIndex, int choiceOrdinal,
        out HexOffer? __state)
    {
        __state=hexOffer.Value;
        hexOffer.Value=null;
        if (!Host || HexMember(selection,"IsLocal") is true ||
            HexMember(selection,"Player") is not Player p || !Own(p)) return;
        var options=(IReadOnlyList<RelicModel>)HexMember(selection,"Options");
        var choiceId=(uint)HexMember(selection,"ChoiceId");
        hexOffer.Value=new(p,"rune-choice",choiceId,async (_,ct) =>
        {
            var pool=HexStatic(hexCoordinator,"BuildSelfPickPool",modifier,p,options) as IReadOnlyList<RelicModel>;
            var seen=HexStatic(hexCoordinator,"CreateSeenOptionIds",options,null);
            IReadOnlyList<RelicModel> final=options;
            int index=await PickHex(p,pool ?? options,$"第{actIndex+1}幕第{choiceOrdinal+1}次符文选择",ct);
            if (pool is { Count: > 0 })
            {
                // Mirror ConfirmSelfPick: only the selected rune, with the original character weight.
                List<RelicModel> chosen=[pool[index]];
                final=options.GetType().GetProperty("CharacterWeightPercent")?.GetValue(options) is int weight
                    ? (IReadOnlyList<RelicModel>)Activator.CreateInstance(options.GetType(),chosen,weight)! : chosen;
                index=0;
            }
            return EncodeHex("CreateRuneSelection",actIndex,choiceOrdinal,index,Array.Empty<int>(),final,seen);
        });
    }
    private static void BeginRuneApplied(Player player,uint choiceId,int actIndex,int choiceOrdinal,out HexOffer? __state)
    {
        __state=hexOffer.Value;
        hexOffer.Value=Own(player) ? new(player,"act-selection-applied",choiceId,(_,_) =>
            Task.FromResult(EncodeHex("CreateActSelectionApplied",actIndex,choiceOrdinal))) : null;
    }
    private static void BeginRandomGrant(Player player,IReadOnlyList<Type> candidateTypes,int count,
        IReadOnlySet<ModelId>? blockedIds,string operationContext,out HexOffer? __state)
    {
        __state=hexOffer.Value;
        hexOffer.Value=Own(player) ? new(player,"random-rune-grant",null,(id,_) =>
        {
            int token=(int)HexStatic(hexCodec,"ComputeOperationToken","random-rune-grant",id,player.NetId,operationContext);
            var helper=hexCodec.Assembly.GetType("HextechRunes.HextechRuneGrantHelper",true)!;
            var ids=HexStatic(helper,"SelectRandomRuneIds",player,candidateTypes,count,blockedIds);
            return Task.FromResult(EncodeHex("CreateRandomRuneGrant",token,ids));
        }) : null;
    }
    private static bool BeginHexRelic(object kind,Player player,IReadOnlyList<RelicModel> options,
        string context,bool syncMultiplayerChoice,ref Task<RelicModel?> __result,out HexOffer? __state)
    {
        __state=hexOffer.Value;
        hexOffer.Value=null;
        if (!Own(player) || options.Count==0) return true;
        if (!syncMultiplayerChoice)
        {
            if (context!="reward") return true;
            __result=PickReward();
            return false;
        }
        hexOffer.Value=new(player,(string)HexMember(kind,"ContextPrefix"),null,async (id,ct) =>
        {
            int token=(int)HexStatic(hexCodec,"ComputeOperationToken",HexMember(kind,"OperationKind"),id,player.NetId,context);
            int index=await PickHex(player,options,context,ct);
            return EncodeHex("CreateRelicChoice",HexMember(kind,"CodecKind"),token,index,options);
        });
        return true;

        async Task<RelicModel?> PickReward()
        {
            int index=await PickHex(player,options,"锻造奖励",default);
            return Own(player) ? options[index] : null;
        }
    }

    // Reward pickups use the relic channel rather than a player choice. Route
    // the grant under the bot's seat instead of attributing it to the host.
    private static void SeatForgeReward(Player player,RelicModel forge,ref bool syncObtainedRelic)
    {
        if (!syncObtainedRelic || !Own(player)) return;
        syncObtainedRelic=false;
        SeatBroadcast(player.NetId,new RewardObtainedMessage { rewardType=RewardType.Relic,
            relicModel=forge, wasSkipped=false, location=RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation });
    }

    private static async Task<int> PickHex(Player p,IReadOnlyList<RelicModel> options,string context,CancellationToken token)
    {
        if (options.Count==0) throw new InvalidOperationException("Empty Hextech offer");
        if (options.Count==1) return 0;
        object?[] args=[options.Select(GameAdapter.PartyHexLabel).ToArray(),options.Select(r=>r.Id.Entry).ToArray(),context];
        try
        {
            var plan=await PlanRoomAsync(p,"hex",args,token);
            if (plan?.Item1 is [var index] && (uint)index<(uint)options.Count) return index;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { throw; }
        catch(Exception e) { ReportOnce(e); }
        token.ThrowIfCancellationRequested();
        if (!Own(p)) throw new OperationCanceledException();
        try
        {
            if (PartyOffer.Build((RunState)p.RunState,p,"hex",args,"seat-hex").Local(p) is [var local] &&
                (uint)local<(uint)options.Count) return local;
        }
        catch(Exception e) { ReportOnce(e); }
        return 0;
    }

    private static void AnswerHexWait(PlayerChoiceSynchronizer synchronizer,RunState runState,Player player,
        uint choiceId,string context,Func<bool>? shouldRemainActive,CancellationToken cancellationToken,
        ref Task<(PlayerChoiceResult,uint)> __result)
    {
        var offer=hexOffer.Value;
        if (offer==null || __result.IsCompleted || offer.Seat!=player || !Own(player) ||
            offer.Id is uint reserved && reserved!=choiceId ||
            !context.StartsWith(offer.Context+" ",StringComparison.Ordinal)) return;
        hexOffer.Value=null;
        __result=Answer(__result);
        async Task<(PlayerChoiceResult,uint)> Answer(Task<(PlayerChoiceResult,uint)> waiting)
        {
            var result=await offer.Answer(choiceId,cancellationToken);
            if (waiting.IsCompleted) return await waiting;
            cancellationToken.ThrowIfCancellationRequested();
            if (!Own(player) || !ReferenceEquals(player.RunState,runState) ||
                RunManager.Instance.PlayerChoiceSynchronizer!=synchronizer || shouldRemainActive?.Invoke()==false)
                throw new OperationCanceledException();
            var data=result.ToNetData();
            SeatBroadcast(player.NetId,new PlayerChoiceMessage { choiceId=choiceId,result=data });
            synchronizer.ReceiveReplayChoice(player,choiceId,data);
            var confirmed=await waiting;
            GD.Print($"[SpireAutopilot] PARTY_HEX seat={CoopRun.Seat(runState,player)+1} choice={choiceId} {context}");
            return confirmed;
        }
    }
}
