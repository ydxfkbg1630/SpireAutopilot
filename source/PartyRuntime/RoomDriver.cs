using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using System.Runtime.CompilerServices;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    private sealed class SeatRoom
    {
        internal bool Pending;
        internal int Rewards;
        internal object? LastOption;
        internal object? Shop;
        internal object? Rest;
        internal object? Treasure;
        internal MapLocation? Vote;
    }
    private static readonly ConditionalWeakTable<Player,SeatRoom> seats=new();
    private static void InstallRooms()
    {
        Hook(typeof(RewardsSetSynchronizer),"BeginRewardsSet",after:nameof(BotRewards));
    }
    private static async void BotRewards(RewardsSetSynchronizer __instance,RewardsSet __0)
    {
        var p=__0.Player;
        if(!Own(p))return;
        var state=seats.GetOrCreateValue(p);
        state.Rewards++;
        try
        {
            await Task.Yield();
            foreach(var reward in __0.Rewards.ToArray())
            {
                if(!Own(p)||__instance.IsRewardsSetCompleted(__0))return;
                int index=__0.Rewards.IndexOf(reward);
                if(reward.SuccessfullySelected || index<0 || reward is PotionReward && p.PotionSlots.All(pot=>pot!=null))continue;
                var msg=new RewardSelectedMessage{location=RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation,setId=__0.Id,rewardIndex=index};
                SeatBroadcast(p.NetId,msg);
                var method=AccessTools.Method(typeof(RewardsSetSynchronizer),"SelectRewardForPlayer",[typeof(Player),typeof(int)]);
                await (Task)method.Invoke(__instance,[p,index])!;
            }
        }
        catch(Exception e){ReportOnce(e);}
        finally
        {
            state.Rewards--;
            try
            {
                if(Own(p)&&!__instance.IsRewardsSetCompleted(__0)){
                    var skip=new RewardSetSkippedMessage{location=RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation,setId=__0.Id};
                    SeatBroadcast(p.NetId,skip);
                    __instance.HandleRewardSetSkippedMessage(skip,p.NetId);
                }
            }
            catch(Exception e){ReportOnce(e);}
        }
    }
    private static async void ProcessRoom(RunState run,Player p)
    {
        var state=seats.GetOrCreateValue(p);
        if(state.Pending || state.Rewards>0) return;
        state.Pending=true;
        try
        {
            var rm=RunManager.Instance;
            var current=run.CurrentRoom;
            var source=run.MapLocation;
            bool Current()=>Own(p)&&!rm.IsChangingRooms&&run.CurrentRoom==current&&run.MapLocation==source;
            var loc=rm.RunLocationTargetedBuffer.CurrentLocation;
            if(current is EventRoom && rm.EventSynchronizer.Events.FirstOrDefault(e=>e.Owner==p) is {IsFinished:false} ev)
            {
                var choices=ev.CurrentOptions.Where(x=>!x.IsLocked && !x.IsProceed).ToArray();
                if(choices.Length>0)
                {
                    if(ReferenceEquals(state.LastOption,choices[0])||rm.EventSynchronizer.GetPlayerVote(p)!=null)return;
                    var labels=choices.Select(c=>c.Title.GetFormattedText()+" · "+c.Description.GetFormattedText()).ToArray();
                    var result=await PlanRoomAsync(p,"event",[labels],default);
                    if(!Current()||ev.IsFinished)return;
                    var selected=choices.ElementAtOrDefault(result?.Item1.FirstOrDefault()??0)??choices[0];
                    int choice=ev.CurrentOptions.ToList().IndexOf(selected);
                    if(choice<0 || selected.IsLocked)return;
                    state.LastOption=choices[0];
                    var sync=rm.EventSynchronizer;
                    if(sync.IsShared)
                    {
                        var page=(uint)AccessTools.Field(typeof(EventSynchronizer),"_pageIndex").GetValue(sync)!;
                        var vote=new VotedForSharedEventOptionMessage{location=loc,pageIndex=page,optionIndex=(uint)choice};
                        SeatBroadcast(p.NetId,vote);
                        Invoke(sync,"HandleVotedForSharedEventOptionMessage",vote,p.NetId);
                    }
                    else
                    {
                        var pick=new OptionIndexChosenMessage{type=OptionIndexType.Event,location=loc,optionIndex=(uint)choice};
                        SeatBroadcast(p.NetId,pick);
                        Invoke(sync,"HandleEventOptionChosenMessage",pick,p.NetId);
                    }
                    return;
                }
            }
            if(current is RestSiteRoom && state.Rest!=current)
            {
                var sync=rm.RestSiteSynchronizer;
                var options=sync.GetOptionsForPlayer(p);
                if(options.Count>0)
                {
                    var choice=await PlanRoomAsync(p,"rest",[options],default);
                    if(!Current())return;
                    int i=choice?.Item1.FirstOrDefault(-1)??-1;
                    if(i>=0&&i<options.Count&&options[i].IsEnabled)
                    {
                        SeatBroadcast(p.NetId,new OptionIndexChosenMessage{type=OptionIndexType.RestSite,location=loc,optionIndex=(uint)i});
                        if(await (Task<bool>)Invoke(sync,"ChooseOption",p,i)!)return;
                    }
                    var skip=new RestSiteSkippedMessage{Location=loc};
                    SeatBroadcast(p.NetId,skip);Invoke(sync,"HandleRestSiteSkippedMessage",skip,p.NetId);
                }
                state.Rest=current;
            }
            if(current is MerchantRoom && state.Shop!=current)
            {
                var inventory=rm.MerchantSynchronizer.GetInventoryFor(p);
                if(inventory==null)return;
                var entries=inventory.AllEntries.Where(e=>e.Id.HasValue&&e.IsStocked&&e.EnoughGold).ToArray();
                if(entries.Length>0)
                {
                    var stock=entries.Select(e=>e switch {MerchantCardEntry c=>(AbstractModel?)c.CreationResult?.Card,MerchantRelicEntry r=>r.Model,MerchantPotionEntry a=>a.Model,_=>null}).ToArray();
                    var buy=await PlanRoomAsync(p,"shop",[stock.Select(x=>x?.Id.Entry??"删牌").ToArray(),stock,entries.Select(e=>e is MerchantCardRemovalEntry).ToArray(),entries.Select(e=>e.Cost).ToArray()],default);
                    foreach(int i in buy?.Item1??[])
                    {
                        if(!Current())return;
                        if(i<0||i>=entries.Length||!entries[i].IsStocked||!entries[i].EnoughGold||entries[i].Id is not uint id)continue;
                        SeatBroadcast(p.NetId,new MerchantEntryPurchasedMessage{Location=loc,id=id});
                        await inventory.TryPurchaseEntryWithIdUnsynchronized(id);
                    }
                }
                if(!Current())return;
                var leaving=new ExitingMerchantRoomMessage{Location=loc};
                SeatBroadcast(p.NetId,leaving);Invoke(rm.MerchantSynchronizer,"HandleExitingMerchantRoomMessage",leaving,p.NetId);
                state.Shop=current;
            }
            var treasure=rm.TreasureRoomRelicSynchronizer;
            if(treasure.CurrentRelics is {Count:>0} relics && !treasure.GetPlayerVote(p).voteReceived && state.Treasure!=relics)
            {
                var round=(int)AccessTools.Field(typeof(TreasureRoomRelicSynchronizer),"_currentRound").GetValue(treasure)!;
                var chosen=await PlanRoomAsync(p,"treasure",[relics,round],default);
                if(!Current() || !ReferenceEquals(treasure.CurrentRelics,relics))return;
                state.Treasure=relics;
                rm.ActionQueueSynchronizer.RequestEnqueue(new PickRelicAction(p,chosen?.Item1.FirstOrDefault()??0,round));
                return;
            }
            var map=rm.MapSelectionSynchronizer;
            if(map.GetVote(p).HasValue||state.Vote==source||run.Map==null||state.Rewards>0)return;
            var leader=CoopRun.Local(run);
            if(leader==null||map.GetVote(leader) is not {} travel||GameAdapter.HexStagePending(run))return;
            var points=run.CurrentMapPoint?.Children.ToArray()??[];
            if(points.Length==0 || points.All(x=>x.coord!=travel.coord))points=[run.Map.GetPoint(travel.coord)!];
            if(points[0]==null)return;
            var plan=await PlanRoomAsync(p,"map",[points.Select(x=>x.PointType.ToString()).ToArray(),points],default);
            if(!Current()||map.GetVote(leader)==null||GameAdapter.HexStagePending(run))return;
            var point=points.ElementAtOrDefault(plan?.Item1.FirstOrDefault()??0)??points[0];
            state.Vote=source;
            rm.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(p,source,new MapVote{coord=point.coord,mapGenerationCount=map.MapGenerationCount}));
        }
        catch(Exception e){ReportOnce(e);}
        finally{state.Pending=false;}
    }
}
