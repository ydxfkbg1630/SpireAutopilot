using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private const float ChatMargin = 12;
#if SPIRE_AUTOPILOT_ANDROID
    private static readonly Vector2 ChatDefaultSize = new(480, 370);
    private int chatFinger = -1;
#else
    private static readonly Vector2 ChatDefaultSize = new(386, 366);
#endif
    private static readonly Vector2 ChatMinimumSize = new(260, 210);
    private enum ChatPointerMode { None, Move, ResizeLeft, ResizeRight }
    private PanelContainer chatPanel = null!;
    private VBoxContainer chatMessages = null!;
    private ScrollContainer chatScroll = null!;
    private TextEdit chatInput = null!;
    private Button chatSend = null!;
    private Control? unreadChat;
    private Label chatStatus = null!;
    private Vector2? chatPosition;
    private Vector2 chatPreferredSize = ChatDefaultSize;
    private Vector2 chatDragOffset;
    private Vector2 chatResizeStart;
    private Rect2 chatResizeRect;
    private ChatPointerMode chatPointerMode;
    internal event Func<PartyChatThread, string, bool, Task<ChatReply>>? ChatAsked;
    internal event Action<PartyChatThread>? ChatCleared;

    private void InitializeChat()
    {
        chatPanel = new PanelContainer { Name = "ChatWindow", Theme = AutopilotTheme.Create(), MouseFilter = Control.MouseFilterEnum.Stop };
        chatPanel.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(16));
        AddChild(chatPanel);
        var content = new VBoxContainer();
        content.AddThemeConstantOverride("separation", 7);
        chatPanel.AddChild(content);
        var heading = Row(content, "领航对话");
        heading.GetChild<Label>(0).AddThemeFontOverride("font", AutopilotTheme.BoldFont);
        heading.GetChild<Label>(0).AddThemeColorOverride("font_color", AutopilotTheme.Model);
        heading.Name = "ChatDragHandle";
        heading.MouseFilter = Control.MouseFilterEnum.Stop;
        heading.MouseDefaultCursorShape = Control.CursorShape.Move;
        heading.TooltipText = "拖动标题栏移动对话窗";
        heading.GuiInput += input => BeginChatPointer(input, heading, ChatPointerMode.Move);
        var clear = new Button { Text = "新对话" };
        AutopilotTheme.GhostButton(clear);
        clear.Pressed += () =>
        {
            ChatCleared?.Invoke(chatThread);
            chatThreads.Remove(chatThread.Target);
            ShowChatThread(chatThread.Target);
        };
        heading.AddChild(clear);
        var close = new Button { Text = "收起" };
        AutopilotTheme.GhostButton(close);
        close.Pressed += chatPanel.Hide;
        heading.AddChild(close);
        AddChatRoster(content);
        chatScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        content.AddChild(chatScroll);
        chatMessages = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        chatMessages.AddThemeConstantOverride("separation", 11);
        chatScroll.AddChild(chatMessages);
        chatStatus = Wrap("");
        chatStatus.AddThemeFontSizeOverride("font_size", 14);
        chatStatus.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        content.AddChild(chatStatus);
        var composer = new HBoxContainer();
        content.AddChild(composer);
        AddChatResizeHandle(composer, true);
        chatInput = new TextEdit
        {
            PlaceholderText = "问问当前局面…",
            TooltipText = "Enter 发送，Shift + Enter 换行",
            WrapMode = TextEdit.LineWrappingMode.Boundary,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            ScrollFitContentHeight = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        chatInput.AddThemeStyleboxOverride("normal", AutopilotTheme.Panel(6));
        chatInput.AddThemeColorOverride("font_color", AutopilotTheme.Paper);
        AddVoiceButtons(composer);
        composer.AddChild(chatInput);
        chatSend = new Button { Text = "发送" };
        AutopilotTheme.Primary(chatSend);
        composer.AddChild(chatSend);
        AddChatResizeHandle(composer, false);
        chatSend.Pressed += () => _ = SendChatAsync();
        chatInput.GuiInput += input =>
        {
            if (input is not InputEventKey { Pressed: true, ShiftPressed: false, Keycode: Key.Enter or Key.KpEnter } key || chatInput.HasImeText()) return;
            chatInput.AcceptEvent();
            if (!key.Echo) _ = SendChatAsync();
        };
        chatInput.TextChanged += FitComposer;
        chatInput.Resized += FitComposer;
        chatPanel.Resized += FitComposer;
        // Wrapped labels first measure at their initial width. Restore the requested size once layout settles.
        chatPanel.MinimumSizeChanged += () =>
        {
            if (chatPanel.IsVisibleInTree() && chatPointerMode == ChatPointerMode.None) FitChat();
        };
        FitComposer();
        GetViewport().SizeChanged += FitChat;
        chatPanel.VisibilityChanged += () => { if (!chatPanel.IsVisibleInTree()) { EndChatPointer(); StopVoice(); } };
        chatPanel.VisibilityChanged += () =>
        {
            RefreshChatRoster(true);
            if (chatPanel.IsVisibleInTree() && initial.VoiceEnabled) _ = PetVoice.Shared.PrepareChat();
        };
        chatPanel.Hide();
    }

    private void ToggleChat()
    {
        ShowSurface(chatPanel.Visible ? null : chatPanel);
    }

    private void FitComposer()
    {
        int limit = chatPanel.Size.Y < 270 ? 2 : 3;
        int lines = Math.Clamp(chatInput.GetTotalVisibleLineCount(), 1, limit);
        chatInput.CustomMinimumSize = new(0, chatInput.GetLineHeight() * lines + 14);
    }

    private void FitChat()
    {
        var viewport = GetViewport().GetVisibleRect().Size;
        var available = viewport - new Vector2(ChatMargin * 2, ChatMargin * 2);
        chatPanel.Size = FitChatSize(chatPreferredSize, available);
        var start = new Vector2(viewport.X - chatPanel.Size.X - 18, (viewport.Y - chatPanel.Size.Y) * .5f);
        chatPanel.Position = ClampChatPosition(chatPosition ?? start);
    }

    private Vector2 FitChatSize(Vector2 preferred, Vector2 maximum)
    {
        var minimum = chatPanel.GetCombinedMinimumSize().Max(ChatMinimumSize);
        maximum = maximum.Max(minimum);
        return preferred.Clamp(minimum, maximum);
    }

    private void AddChatResizeHandle(HBoxContainer composer, bool left)
    {
        var handle = new Control
        {
            Name = left ? "ChatResizeLeft" : "ChatResizeRight",
#if SPIRE_AUTOPILOT_ANDROID
            CustomMinimumSize = new Vector2(44, 44),
#else
            CustomMinimumSize = new Vector2(19, 0),
#endif
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = left ? Control.CursorShape.Bdiagsize : Control.CursorShape.Fdiagsize,
            TooltipText = "拖动调整窗口大小"
        };
        handle.Draw += () =>
        {
            float edge = left ? 3 : handle.Size.X - 3;
            float inward = left ? 1 : -1;
            float bottom = handle.Size.Y - 4;
            foreach (float length in new[] { 5f, 10f })
                handle.DrawLine(new Vector2(edge, bottom - length), new Vector2(edge + inward * length, bottom), AutopilotTheme.Muted, 1.5f, true);
        };
        handle.GuiInput += input => BeginChatPointer(input, handle, left ? ChatPointerMode.ResizeLeft : ChatPointerMode.ResizeRight);
        composer.AddChild(handle);
    }

    private Vector2 ClampChatPosition(Vector2 position)
    {
        var viewport = GetViewport().GetVisibleRect().Size;
        return new Vector2(
            Mathf.Clamp(position.X, ChatMargin, Mathf.Max(ChatMargin, viewport.X - chatPanel.Size.X - ChatMargin)),
            Mathf.Clamp(position.Y, ChatMargin, Mathf.Max(ChatMargin, viewport.Y - chatPanel.Size.Y - ChatMargin)));
    }

    private void BeginChatPointer(InputEvent input, Control handle, ChatPointerMode mode)
    {
        Vector2 pos;
#if SPIRE_AUTOPILOT_ANDROID
        if (chatFinger >= 0) return;
        if (input is InputEventScreenTouch { Pressed: true, Canceled: false } touch)
        {
            chatFinger = touch.Index;
            pos = handle.GetGlobalTransformWithCanvas() * touch.Position;
        }
        else
#endif
        if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press)
            pos = press.GlobalPosition;
        else return;
        chatDragOffset = pos - chatPanel.Position;
        chatResizeStart = pos;
        chatResizeRect = new Rect2(chatPanel.Position, chatPanel.Size);
        chatPointerMode = mode;
        handle.AcceptEvent();
    }

    private void EndChatPointer()
    {
#if SPIRE_AUTOPILOT_ANDROID
        chatFinger = -1;
#endif
        chatPointerMode = ChatPointerMode.None;
    }

    public override void _Input(InputEvent input)
    {
        if (HandleWindowDrag(input)) return;
        if (chatPointerMode == ChatPointerMode.None) return;
        Vector2 pos;
#if SPIRE_AUTOPILOT_ANDROID
        if (chatFinger >= 0)
        {
            if (input is InputEventScreenTouch end && end.Index == chatFinger && (!end.Pressed || end.Canceled))
            {
                EndChatPointer();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (input is not InputEventScreenDrag drag || drag.Index != chatFinger) return;
            pos = drag.Position;
        }
        else
#endif
        if (input is InputEventMouseMotion motion) pos = motion.Position;
        else if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false })
        {
            EndChatPointer();
            GetViewport().SetInputAsHandled();
            return;
        }
        else return;
        if (chatPointerMode == ChatPointerMode.Move)
        {
            chatPosition = ClampChatPosition(pos - chatDragOffset);
            chatPanel.Position = chatPosition.Value;
        }
        else ResizeChat(pos);
        GetViewport().SetInputAsHandled();
    }

    private void ResizeChat(Vector2 pointer)
    {
        var delta = pointer - chatResizeStart;
        bool left = chatPointerMode == ChatPointerMode.ResizeLeft;
        var viewport = GetViewport().GetVisibleRect().Size;
        var fixedEdge = chatResizeRect.Position;
        var max = viewport - fixedEdge - new Vector2(ChatMargin, ChatMargin);
        if (left) max.X = chatResizeRect.End.X - ChatMargin;
        chatPreferredSize = FitChatSize(chatResizeRect.Size + new Vector2(left ? -delta.X : delta.X, delta.Y), max);
        chatPanel.Size = chatPreferredSize;
        if (left) fixedEdge.X = chatResizeRect.End.X - chatPanel.Size.X;
        chatPosition = ClampChatPosition(fixedEdge);
        chatPanel.Position = chatPosition.Value;
    }

    private void ClearChat()
    {
        unreadChat = null;
        foreach (var child in chatMessages.GetChildren()) { chatMessages.RemoveChild(child); child.QueueFree(); }
        chatStatus.Text = "";
    }

    private void RenderChatLine(string speaker, string text, Color color)
    {
        var message = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        message.AddThemeConstantOverride("separation", 3);
        var name = new Label { Text = speaker, Visible = speaker != "你" };
        name.AddThemeFontSizeOverride("font_size", 14);
        name.AddThemeColorOverride("font_color", color);
        message.AddChild(name);
        var body = Wrap(text);
        body.AddThemeConstantOverride("line_spacing", 4);
        message.AddChild(body);
        bool user = speaker == "你";
        var tile = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tile.AddThemeStyleboxOverride("panel", AutopilotTheme.ChatBubble(user, color));
        tile.AddChild(message);
        if (user) body.HorizontalAlignment = HorizontalAlignment.Right;
        chatMessages.AddChild(tile);
        if (chatMessages.GetChildCount() > 24)
        {
            var oldest = chatMessages.GetChild(0);
            chatMessages.RemoveChild(oldest);
            oldest.QueueFree();
        }
        unreadChat = tile;
        RevealChat();
    }

    private async void RevealChat()
    {
        if (unreadChat is not { } message || !chatPanel.IsVisibleInTree()) return;
        // The scrollbar can change the text width, causing a second layout pass.
        var tree = GetTree();
        for (int i = 0; i < 2; i++)
        {
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!IsInstanceValid(this) || !IsInsideTree() || unreadChat != message || !chatPanel.IsVisibleInTree()) return;
        }
        chatScroll.ScrollVertical = (int)message.Position.Y;
        unreadChat = null;
    }

    private async Task ReadChatLines(PartyLine[] lines,PartyChatThread thread)
    {
        foreach(var line in lines)
        {
            int before=voiceGeneration;
            await SpeakAsync(line.Text,target:line.Seat);
            if (!IsInstanceValid(this) || !IsInsideTree() || chatThread!=thread || !chatPanel.IsVisibleInTree() ||
                voiceGeneration!=before+1 || !initial.VoiceEnabled) break;
        }
    }
    private async Task SendChatAsync(bool spoken = false)
    {
        string question = chatInput.Text.Trim();
        if (recording != null || recognizing || chatSend.Disabled || question.Length == 0 || ChatAsked is not { } ask) return;
        if (question.Length > 1200) { chatStatus.Text = $"请将问题缩短至 1200 字（当前 {question.Length} 字）"; return; }
        if (initial.VoiceEnabled && dictatingTo == chatThread) spoken = true;
        StopVoice();
        int turn = voiceGeneration;
        var thread = chatThread;
        chatInput.Clear();
        chatSend.Disabled = true;
        RefreshVoiceControls();
        chatStatus.Text = spoken && !initial.VoiceUseChatModel ? "正在查看局面…" : "模型正在回答…";
        AppendChat(thread, "你", question, AutopilotTheme.Gold);
        try
        {
            var reply = await ask(thread, question, spoken);
            if (!IsInstanceValid(this) || !IsInsideTree() || !HasChatThread(thread)) return;
            if (thread == chatThread) chatStatus.Text = "";
            if (reply.Text.Length == 0) return;
            var lines = reply.Lines ?? [new PartyLine(thread.Target,reply.Text)];
            foreach(var line in lines)
            {
                AppendChat(thread, reply.IsError ? "对话提示" : line.Seat.Label, line.Text,
                    reply.IsError ? AutopilotTheme.Amber : AutopilotTheme.Model);
                if(thread.Target.IsGroup && !reply.IsError) PartyLink.Share(line.Text,line.Seat);
            }
            if (thread != chatThread) return;
            if (!reply.IsError && chatPanel.IsVisibleInTree()) monitor.ReactToChat();
            if (!reply.IsError && turn == voiceGeneration && chatPanel.IsVisibleInTree() &&
                initial.VoiceEnabled && (spoken || readReplies.ButtonPressed))
                _ = ReadChatLines(lines,thread);
        }
        finally
        {
            if (IsInstanceValid(this) && IsInsideTree() && thread == chatThread)
            {
                chatSend.Disabled = false;
                RefreshVoiceControls();
            }
        }
    }
}
