using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;

namespace SpireAutopilot;

internal static partial class PartyBot
{
    private static StartRunLobby? room;
    private static Control? picker;
    private static SeatExpansion? expansion;
    private static VBoxContainer? seatList;
    private static ulong editing;
    private static string rendered = "";
    private static void InstallSeats()
    {
        Hook(typeof(NCharacterSelectButton),"Select",before:nameof(ChooseHero));
        Hook(typeof(StartRunLobby),"CleanUp",before:nameof(ClosePicker));
        // Each mode owns a separate screen and button container.
        foreach (var screen in new[] { typeof(NCharacterSelectScreen), typeof(NDreadScreen),
                                      typeof(NBlitzScreen), typeof(NCustomRunScreen) })
        {
            try
            {
                Hook(screen,"AfterInitialized",after:nameof(NewPicker));
            }
            catch (Exception e) { ReportOnce(e); }
        }
    }
    private static StartRunLobby? ScreenLobby(Control? screen) => screen switch
    {
        NCharacterSelectScreen normal => normal.Lobby,
        NDreadScreen dread => dread.Lobby,
        NBlitzScreen blitz => blitz.Lobby,
        NCustomRunScreen custom => custom.Lobby,
        _ => null
    };
    private static IEnumerable<NCharacterSelectButton> HeroButtons()
    {
        string path = picker switch
        {
            NDreadScreen => "%ButtonContainer",
            NCustomRunScreen => "LeftContainer/CharSelectButtons/ButtonContainer",
            _ => "CharSelectButtons/ButtonContainer"
        };
        return picker?.GetNodeOrNull<Control>(path)?.GetChildren().OfType<NCharacterSelectButton>() ?? [];
    }
    private static void ClosePicker(StartRunLobby __instance)
    {
        if (GodotObject.IsInstanceValid(lobby) && ScreenLobby(lobby) == __instance) lobby = null;
        if (room != __instance) return;
        if (GodotObject.IsInstanceValid(seatList) && seatList!.GetParent() is Control shell)
        {
            shell.Hide();
            shell.GetParent()?.RemoveChild(shell);
            shell.QueueFree();
        }
        room=null;picker=null;seatList=null;editing=0;expansion=null;
    }
    private static void NewPicker(Control __instance)
    {
        if (!BuiltIn) return;
        var current = ScreenLobby(__instance);
        if (room!=null) ClosePicker(room);
        lobby = current?.NetService.Type is NetGameType.Host or NetGameType.Client ? __instance : null;
        if (current?.NetService.Type != NetGameType.Host) return;
        picker=__instance;
        room=current;
        expansion = SeatExpansion.ForHost(current);
        var position = picker is NDreadScreen ? new Vector2(580,246) : new Vector2(580,48);
        var shell=new MarginContainer { Name="__AiTeammateContainer", Position=position, ZIndex=10 };
        picker.AddChild(shell);
        seatList=new VBoxContainer {CustomMinimumSize=new Vector2(337,0)};
        shell.AddChild(seatList);
        rendered="";
        UpdateSeats();
    }
    internal static bool IsEditingAi(Control screen) => screen==picker && editing!=0;
    // Intercept just the chosen portrait, before the game changes local selection.
    // This also allows choosing the host's own highlighted portrait for the AI.
    private static bool ChooseHero(NCharacterSelectButton __instance)
    {
        if (!BuiltIn || editing==0 || room==null || !GodotObject.IsInstanceValid(picker) ||
            ScreenLobby(picker)!=room || !HeroButtons().Contains(__instance)) return true;
        if (__instance.IsLocked || !__instance.Visible || __instance.Character==null) return false;
        int index=room.Players.FindIndex(p=>p.id==editing && IsBot(p.id));
        editing=0;
        if (index>=0 && !room.LocalPlayer.isReady)
        {
            var entry=room.Players[index];
            entry.character=__instance.Character is RotatingCharacter
                ? AscensionHelper.GetNextRotatingDreadCharacter(true) : __instance.Character;
            entry.isRotatingDread=false;
            entry.isReady=true;
            room.Players[index]=entry;
            room.LobbyListener.PlayerChanged(entry);
            SeatBroadcast(entry.id,new LobbyPlayerChangedCharacterMessage { character=entry.character });
            SeatBroadcast(entry.id,new LobbyPlayerSetReadyMessage { ready=true });
        }
        UpdateSeats();
        return false;
    }
    private static readonly FieldInfo? MaxSeats = typeof(StartRunLobby).GetField("_maxPlayers", BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public);
    private static int Capacity(StartRunLobby owner)
    {
        int native = MaxSeats?.GetValue(owner) is int count ? Math.Clamp(count,1,255) : 4;
        return expansion?.Capacity(owner, native) ?? native;
    }
    private static void AddSeat()
    {
        if (room==null || room.LocalPlayer.isReady || editing!=0 || room.Players.Count>=Capacity(room)) return;
        var next=room.LocalPlayer;
        next.id=FirstSeat;
        while (room.Players.Any(p=>p.id==next.id)) next.id++;
        next.slotId=Enumerable.Range(0,Capacity(room)).First(slot=>room.Players.All(p=>p.slotId!=slot));
        // The join message carries both character and readiness, including for late joiners.
        var hero=HeroButtons().Where(c=>!c.IsRandom && !c.IsLocked && c.Visible && c.Character!=null)
            .MinBy(c=>room.Players.Count(p=>p.character==c.Character));
        if (hero==null) return;
        next.character=hero.Character;
        next.isReady=true;
        next.isRotatingDread=false;
        var msg=new PlayerJoinedMessage { lobbyPlayer=next };
        if (expansion?.Add(room,next.id,next.slotId) == false) return;
        try { Invoke(room,"HandlePlayerJoinedMessage",msg,room.NetService.NetId); }
        catch (Exception e)
        {
            if (room.Players.All(p=>p.id!=next.id)) expansion?.Remove(next.id);
            ReportOnce(e);
            return;
        }
        room.NetService.SendMessage(msg);
        UpdateSeats();
    }
    private static void RemoveSeat(ulong id)
    {
        if (room==null || !IsBot(id) || room.Players.All(p=>p.id!=id) || room.LocalPlayer.isReady) return;
        var msg=new PlayerLeftMessage(id);
        Invoke(room,"HandlePlayerLeftMessage",msg,room.NetService.NetId);
        expansion?.Remove(id);
        room.NetService.SendMessage(msg);
        if (editing==id) editing=0;
        UpdateSeats();
    }
    private static void UpdateSeats()
    {
        if (room==null || !GodotObject.IsInstanceValid(picker) || !GodotObject.IsInstanceValid(seatList) || ScreenLobby(picker)!=room) return;
        int capacity=Capacity(room);
        if (editing!=0 && (room.LocalPlayer.isReady || room.Players.All(p=>p.id!=editing))) editing=0;
        string next=string.Join("|",room.Players.Select(p=>$"{p.id}/{p.character?.Id}/{p.isReady}"))+$":{editing}:{capacity}";
        if (next==rendered) return;
        rendered=next;
        foreach(var child in seatList!.GetChildren()){seatList.RemoveChild(child);child.QueueFree();}
        bool full=room.Players.Count>=capacity;
        var add=new Button { Name="AddAI", Text=full?"房间已满": "＋ 添加 AI 队友", Disabled=full||room.LocalPlayer.isReady||editing!=0, CustomMinimumSize=new(0,40) };
        AutopilotTheme.Primary(add);
        add.Pressed+=AddSeat;
        seatList.AddChild(add);
        var bots=room.Players.Where(p=>IsBot(p.id)).ToArray();
        if (bots.Length==0) return;
        var scroll=new ScrollContainer { CustomMinimumSize=new(0,Math.Min(picker is NDreadScreen ? 300 : 360,bots.Length*50)),HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled };
        var rows=new VBoxContainer {SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
        seatList.AddChild(scroll); scroll.AddChild(rows);
        foreach(var p in bots)
        {
            var row=new HBoxContainer();rows.AddChild(row);
            bool hot=p.id==editing;
            var edit=new Button {Name=$"EditAI{p.slotId}",Text=$"{PartyNames.Name(p.id)} · {p.character.Title.GetFormattedText()}"+(hot?"  取消":p.isReady?"  ✓":"  选角"),
                ClipText=true,CustomMinimumSize=new(0,45),SizeFlagsHorizontal=Control.SizeFlags.ExpandFill,Disabled=room.LocalPlayer.isReady};
            edit.AddThemeFontSizeOverride("font_size",18);
            edit.Pressed+=()=>{
                if (room==null || picker==null || room.LocalPlayer.isReady) return;
                editing=editing==p.id?0:p.id;
                UpdateSeats();
            };
            row.AddChild(edit);
            var remove=new Button{Name=$"RemoveAI{p.slotId}",Text="×",TooltipText="移除队友",CustomMinimumSize=new(44,0),Disabled=room.LocalPlayer.isReady};
            remove.Pressed+=()=>RemoveSeat(p.id);
            row.AddChild(remove);
        }
        var help=new Label{Text=editing==0?"AI 已自动准备，点名字换角色":"点角色头像换角，再点名字取消"};
        help.AddThemeFontSizeOverride("font_size",16);
        seatList.AddChild(help);
    }
}
