using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private readonly Dictionary<PartyChatSeat, PartyChatThread> chatThreads = [];
    private PartyChatThread chatThread = new(PartyChatSeat.Self);
    private PartyChatSeat[] chatRoster = [PartyChatSeat.Self];
    private OptionButton recipient = null!;
    private long nextRosterRefresh;
    private Button renameSeat = null!;
    private HBoxContainer renameRow = null!;
    private LineEdit seatName = null!;
    private bool groupUnread;

    private void AddChatRoster(VBoxContainer parent)
    {
        chatThreads.Add(PartyChatSeat.Self, chatThread);
        recipient = new OptionButton
        {
            Name = "ChatRecipient", FitToLongestItem = false, Visible = false, ClipText = true,
            CustomMinimumSize = new Vector2(0, 36), TooltipText = "选择队伍群聊、我的领航或单独一位 AI 队友"
        };
        recipient.AddItem(PartyChatSeat.Self.Label);
        recipient.GetPopup().MaxSize = new Vector2I(0, 360);
        recipient.ItemSelected += index =>
        {
            if (recording != null || recognizing || index < 0 || index >= chatRoster.Length)
            {
                recipient.Select(Array.IndexOf(chatRoster, chatThread.Target));
                return;
            }
            var target = chatRoster[index];
            RefreshChatRoster(true);
            if (chatRoster.Contains(target) && target != chatThread.Target) ShowChatThread(target);
        };
        var row = new HBoxContainer { Name="PartyRecipients", Visible=false };
        recipient.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        parent.AddChild(row);
        row.AddChild(recipient);
        renameSeat = new Button { Name="RenameAI", Text="改名", Visible=false };
        AutopilotTheme.GhostButton(renameSeat);
        row.AddChild(renameSeat);
        renameRow=new HBoxContainer{Visible=false};
        parent.AddChild(renameRow);
        seatName=new LineEdit{ Name="SeatName", MaxLength=12, PlaceholderText="最多 12 个字", SizeFlagsHorizontal=Control.SizeFlags.ExpandFill };
        renameRow.AddChild(seatName);
        var roll=new Button{Name="RollName",Text="随机"};
        var apply=new Button{Name="SaveName",Text="保存"};
        AutopilotTheme.GhostButton(roll);AutopilotTheme.Primary(apply);
        renameRow.AddChild(roll);renameRow.AddChild(apply);
        renameSeat.Pressed+=()=>{
            renameRow.Visible=!renameRow.Visible;
            if(renameRow.Visible){seatName.Text=chatThread.Target.Nick;seatName.GrabFocus();seatName.SelectAll();}
        };
        roll.Pressed+=()=>{ if(chatThread.Target.BotId is ulong id)seatName.Text=PartyNames.Roll(id); };
        void Commit()
        {
            if (chatThread.Target.BotId is not ulong id || GameAdapter.ChatBot(chatThread.Target)==null) return;
            chatStatus.Text=PartyNames.Change(id,seatName.Text);
            if(chatStatus.Text.Length==0){renameRow.Hide();NamesUpdated();chatInput.GrabFocus();}
        }
        apply.Pressed+=Commit;
        seatName.TextSubmitted+=_=>Commit();
    }

    internal void NamesUpdated()
    {
        if (!IsInstanceValid(recipient) || recipient.ItemCount!=chatRoster.Length) return;
        for(int i=0;i<chatRoster.Length;i++)
            recipient.SetItemText(i,chatRoster[i].Label+(chatRoster[i].IsGroup && groupUnread?"  •":""));
    }
    internal void GroupLine(int from,int bot,string text)
    {
        var group=PartyChatSeat.Group;
        if(!chatThreads.TryGetValue(group,out var channel)) chatThreads[group]=channel=new(group);
        var seat=GameAdapter.ChatRoster().FirstOrDefault(s=>s.Number==bot && s.BotId!=null);
        var who=bot>0 && seat.BotId!=null?seat.Label:$"{from}号玩家";
        AppendChat(channel,who,text,bot>0?AutopilotTheme.Model:AutopilotTheme.Gold);
        if (channel!=chatThread || !chatPanel.IsVisibleInTree()) {groupUnread=true;NamesUpdated();}
        channel.History.Add(new(bot>0?"assistant":"user",who+" · "+text));
        if(channel.History.Count>8)channel.History.RemoveAt(0);
    }

    private void RefreshChatRoster(bool force = false)
    {
        if (!IsInstanceValid(chatPanel) || !chatPanel.IsVisibleInTree() ||
            !force && System.Environment.TickCount64 < nextRosterRefresh) return;
        nextRosterRefresh = System.Environment.TickCount64 + 500;
        PartyChatSeat[] next;
        try { next = GameAdapter.ChatRoster(); }
        catch { return; } // Native seats may be transient while a client is rejoining.
        if (chatRoster.SequenceEqual(next)) return;
        chatRoster = next;
        recipient.GetPopup().Hide();
        recipient.Clear();
        foreach (var seat in chatRoster) recipient.AddItem(seat.Label);
        recipient.Visible = chatRoster.Length > 1;
        recipient.GetParent<Control>().Visible = recipient.Visible;
        NamesUpdated();
        foreach (var seat in chatThreads.Keys.Except(chatRoster).ToArray())
        {
            chatThreads[seat].Pending?.Cancel();
            chatThreads.Remove(seat);
        }
        int selected = Array.IndexOf(chatRoster, chatThread.Target);
        if (selected < 0) ShowChatThread(PartyChatSeat.Self);
        else recipient.Select(selected);
        FitChat();
    }

    internal bool HasChatThread(PartyChatThread thread) =>
        chatThreads.TryGetValue(thread.Target, out var active) && active == thread;

    private void ShowChatThread(PartyChatSeat target)
    {
        StopVoice();
        chatThread.Draft = chatInput.Text;
        if (!chatThreads.TryGetValue(target, out var next)) chatThreads[target] = next = new(target);
        chatThread = next;
        recipient.Select(Array.IndexOf(chatRoster, target));
        ClearChat();
        chatInput.Text = next.Draft;
        renameRow.Hide();
        renameSeat.Visible=target.BotId.HasValue && RunManager.Instance.NetService?.Type==NetGameType.Host;
        if (target.IsGroup) { groupUnread=false;NamesUpdated(); }
        chatInput.PlaceholderText = target.IsGroup?"大家都能看到，@名字 可点名":target.BotId == null ? "问问当前局面…" : "私聊，试试「先留着药水」";
        chatSend.Disabled = next.Pending != null;
        if (chatSend.Disabled) chatStatus.Text = "正在回答…";
        foreach (var line in next.Lines) RenderChatLine(line.Speaker, line.Text, line.Color);
        RefreshVoiceControls();
    }

    internal void ResetChatSession()
    {
        foreach (var thread in chatThreads.Values) thread.Pending?.Cancel();
        chatThreads.Clear();
        groupUnread=false;
        ShowChatThread(PartyChatSeat.Self);
        RefreshChatRoster(true);
    }

    private void AppendChat(PartyChatThread thread, string speaker, string text, Color color)
    {
        thread.Lines.Add(new(speaker, text, color));
        if (thread.Lines.Count > 24) thread.Lines.RemoveAt(0);
        if (thread == chatThread) RenderChatLine(speaker, text, color);
    }
}
