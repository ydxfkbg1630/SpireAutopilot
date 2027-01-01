using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

// Only the host relays group messages. A private conversation stays on its
// originating device; only the parsed order travels to the authoritative seat.
public struct PilotTeamMessage : INetMessage
{
    public string Body;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;
    public void Serialize(PacketWriter writer) => writer.WriteString(Body ?? "");
    public void Deserialize(PacketReader reader) => Body=reader.ReadString();
}

internal static class PartyLink
{
    private sealed record Packet(string Kind, int From=0, int To=0, string Text="", string Value="", int Serial=0);
    private static INetGameService? net;
    private static IRunState? current;
    private static AutopilotPanel? panel;
    private static long checkAt, askAt;
    private static int serial;
    private static bool gotNames;
    private static readonly HashSet<ulong> joined = [];
    private static readonly Dictionary<int,TaskCompletionSource<string?>> waiting = [];
    internal static void Tick(AutopilotPanel ui)
    {
        if (System.Environment.TickCount64 < checkAt) return;
        checkAt=System.Environment.TickCount64+450;
        try
        {
            var rm=RunManager.Instance;
            var run=rm.DebugOnlyGetState();
            var service=rm.NetService;
            if (!PartyBot.Available || service is not {IsConnected:true,Type:NetGameType.Host or NetGameType.Client} ||
                run==null || !run.Players.Any(p=>PartyBot.IsBot(p.NetId))) { if (net!=null) Reset(); return; }
            if (current!=run || !ReferenceEquals(net,service))
            {
                Reset();
                current=run;
                panel=ui;
                service.RegisterMessageHandler<PilotTeamMessage>(Receive);
                net=service;
                PartyNames.Refresh();
            }
            if (!gotNames && service.Type==NetGameType.Client && System.Environment.TickCount64>=askAt)
            {
                askAt=System.Environment.TickCount64+3000;
                Send(new("hello"));
            }
        }
        catch (Exception ex) { Reset(); GD.PrintErr("[SpireAutopilot] party link "+ex.GetType().Name); }
    }
    private static void Reset()
    {
        try {net?.UnregisterMessageHandler<PilotTeamMessage>(Receive);} catch {}
        foreach (var done in waiting.Values.ToArray()) done.TrySetResult(null);
        waiting.Clear();joined.Clear();net=null;current=null;panel=null;gotNames=false;askAt=0;
        PartyNames.ClearRemote();
    }
    private static void Send(Packet data,ulong? to=null)
    {
        var wire=new PilotTeamMessage{ Body=JsonSerializer.Serialize(data) };
        if (to is ulong peer) net?.SendMessage(wire,peer);
        else net?.SendMessage(wire);
    }
    internal static void PublishNames()
    {
        if (net?.Type!=NetGameType.Host || current==null || joined.Count==0) return;
        var names=current.Players.Select(p=>PartyBot.IsBot(p.NetId)?PartyNames.Name(p.NetId):"").ToArray();
        var msg=new Packet("names",Text:JsonSerializer.Serialize(names));
        foreach(var peer in joined.ToArray())
            try {Send(msg,peer);} catch {joined.Remove(peer);}
    }
    private static void Fanout(Packet line, ulong? except=null)
    {
        foreach(var peer in joined.ToArray())
            if (peer!=except) try {Send(line,peer);} catch {joined.Remove(peer);}
    }
    internal static void Share(string text, PartyChatSeat? speaker=null)
    {
        if (net==null || current==null || current!=RunManager.Instance.DebugOnlyGetState() || string.IsNullOrWhiteSpace(text)) return;
        int from=CoopRun.Local(current) is {} local? CoopRun.Seat(current,local)+1:0;
        if (from==0) return;
        var msg=new Packet("line",from,speaker?.Number??0,text.Length>1200?text[..1200]:text);
        try
        {
            if (net.Type==NetGameType.Host) Fanout(msg);
            else if(gotNames) Send(msg);
        }catch (Exception ex){ GD.PrintErr("[SpireAutopilot] group delivery "+ex.GetType().Name); }
    }
    internal static async Task<string?> Direct(PartyChatSeat target,PartyOrders.Order order,CancellationToken token)
    {
        if (GameAdapter.ChatBot(target) is not {} bot || token.IsCancellationRequested) return null;
        if (RunManager.Instance.NetService.Type==NetGameType.Host) return PartyOrders.Accept(bot,order);
        if (net?.Type!=NetGameType.Client || !gotNames) return null;
        int id=++serial;
        var done=waiting[id]=new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Send(new("order",To:target.Number,Text:order.Kind,Value:order.Value,Serial:id));
            return await done.Task.WaitAsync(TimeSpan.FromSeconds(4),token);
        }
        catch(TimeoutException){return null;}
        finally{waiting.Remove(id);}
    }
    private static void Receive(PilotTeamMessage msg,ulong sender)
    {
        try
        {
            if (net==null || current is not {} run || run!=RunManager.Instance.DebugOnlyGetState() ||
                msg.Body is not {Length:>0 and <=16000} || JsonSerializer.Deserialize<Packet>(msg.Body) is not {} p ||
                p.Text==null || p.Value==null || p.To<0 || p.To>run.Players.Count) return;
            bool ai=p.To>0 && PartyBot.IsBot(run.Players[p.To-1].NetId);
            if (net.Type==NetGameType.Host)
            {
                var person=run.Players.FirstOrDefault(x=>x.NetId==sender);
                if(person==null || PartyBot.IsBot(sender) || sender==net.NetId) return;
                if (p.Kind=="hello"){joined.Add(sender);PublishNames();return;}
                if (!joined.Contains(sender))return;
                if (p.Kind=="order" && ai)
                {
                    var ack=PartyOrders.Accept(run.Players[p.To-1],new(p.Text,p.Value));
                    Send(new("ack",Text:ack??"",Serial:p.Serial),sender);
                    return;
                }
                p=p with {From=CoopRun.Seat(run,person)+1};
            }
            else
            {
                if (net is not NetClientGameService client || client.HostNetId!=sender) return;
                if (p.Kind=="names")
                {
                    if (JsonSerializer.Deserialize<string[]>(p.Text) is not {} names || names.Length!=run.Players.Count) return;
                    for(int i=0;i<names.Length;i++) if(!string.IsNullOrWhiteSpace(names[i])) PartyNames.SetRemote(run.Players[i].NetId,names[i]);
                    gotNames=true;
                    PartyNames.Refresh();
                    panel?.NamesUpdated();
                    return;
                }
                if (p.Kind=="ack"){if (waiting.TryGetValue(p.Serial,out var ack)) ack.TrySetResult(p.Text.Length>0?p.Text:null); return;}
            }
            if(p.Kind!="line" || p.From<=0 || p.From>run.Players.Count || (p.To>0 && !ai) || p.Text.Length is 0 or >1200) return;
            if (net.Type==NetGameType.Host) Fanout(p,sender);
            if(GodotObject.IsInstanceValid(panel)) panel!.GroupLine(p.From,p.To,p.Text);
        }
        catch(Exception ex){GD.PrintErr("[SpireAutopilot] group message "+ex.GetType().Name);}
    }
}
