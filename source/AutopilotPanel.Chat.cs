using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private const float ChatMargin = 12;
    private static readonly Vector2 ChatDefaultSize = new(360, 300);
    private static readonly Vector2 ChatMinimumSize = new(260, 210);
    private enum ChatPointerMode { None, Move, ResizeLeft, ResizeRight }
    private PanelContainer chatPanel = null!;
    private VBoxContainer chatMessages = null!;
    private ScrollContainer chatScroll = null!;
    private LineEdit chatInput = null!;
    private Button chatSend = null!;
    private Button chatAdopt = null!;
    private Label chatStatus = null!;
    private Vector2? chatPosition;
    private Vector2 chatPreferredSize = ChatDefaultSize;
    private Vector2 chatDragOffset;
    private Vector2 chatResizeStart;
    private Rect2 chatResizeRect;
    private ChatPointerMode chatPointerMode;
    internal event Func<string, Task<ChatReply>>? ChatAsked;
    internal event Action? ChatCleared;
    internal event Action? ChatAdopted;

    private void InitializeChat()
    {
        chatPanel = new PanelContainer { Theme = AutopilotTheme.Create(), MouseFilter = Control.MouseFilterEnum.Stop };
        chatPanel.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(16));
        AddChild(chatPanel);
        var content = new VBoxContainer();
        content.AddThemeConstantOverride("separation", 7);
        chatPanel.AddChild(content);
        var heading = Row(content, "领航对话");
        heading.Name = "ChatDragHandle";
        heading.MouseFilter = Control.MouseFilterEnum.Stop;
        heading.MouseDefaultCursorShape = Control.CursorShape.Move;
        heading.TooltipText = "拖动标题栏移动对话窗";
        heading.GuiInput += BeginChatDrag;
        var clear = new Button { Text = "新对话" };
        clear.Pressed += () =>
        {
            ClearChat();
            ChatCleared?.Invoke();
        };
        heading.AddChild(clear);
        var close = new Button { Text = "收起" };
        close.Pressed += chatPanel.Hide;
        heading.AddChild(close);
        chatScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        content.AddChild(chatScroll);
        chatMessages = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        chatMessages.AddThemeConstantOverride("separation", 11);
        chatScroll.AddChild(chatMessages);
        chatStatus = Wrap("可以询问当前局面或上一条建议。");
        chatStatus.MaxLinesVisible = 2;
        chatStatus.AddThemeColorOverride("font_color", AutopilotTheme.Muted);
        content.AddChild(chatStatus);
        chatAdopt = new Button { Text = "查看这项操作的授权" };
        chatAdopt.Pressed += () => { chatAdopt.Hide(); chatPanel.Hide(); ChatAdopted?.Invoke(); };
        content.AddChild(chatAdopt);
        chatAdopt.Hide();
        var composer = new HBoxContainer();
        content.AddChild(composer);
        AddChatResizeHandle(composer, true);
        chatInput = new LineEdit
        {
            PlaceholderText = "问问领航…",
            MaxLength = 1200,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        composer.AddChild(chatInput);
        chatSend = new Button { Text = "发送" };
        composer.AddChild(chatSend);
        AddChatResizeHandle(composer, false);
        chatSend.Pressed += () => _ = SendChatAsync();
        chatInput.TextSubmitted += submitted => _ = SendChatAsync();
        GetViewport().SizeChanged += FitChat;
        chatPanel.VisibilityChanged += () => { if (!chatPanel.IsVisibleInTree()) chatPointerMode = ChatPointerMode.None; };
        chatPanel.Hide();
    }

    private void ToggleChat()
    {
        if (chatPanel.Visible) { chatPanel.Hide(); return; }
        FitChat();
        chatPanel.MoveToFront();
        chatPanel.Show();
        chatInput.GrabFocus();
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
            CustomMinimumSize = new Vector2(19, 0),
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
        handle.GuiInput += input =>
        {
            if (input is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press) return;
            chatPointerMode = left ? ChatPointerMode.ResizeLeft : ChatPointerMode.ResizeRight;
            chatResizeStart = press.GlobalPosition;
            chatResizeRect = new Rect2(chatPanel.Position, chatPanel.Size);
            handle.AcceptEvent();
        };
        composer.AddChild(handle);
    }

    private Vector2 ClampChatPosition(Vector2 position)
    {
        var viewport = GetViewport().GetVisibleRect().Size;
        return new Vector2(
            Mathf.Clamp(position.X, ChatMargin, Mathf.Max(ChatMargin, viewport.X - chatPanel.Size.X - ChatMargin)),
            Mathf.Clamp(position.Y, ChatMargin, Mathf.Max(ChatMargin, viewport.Y - chatPanel.Size.Y - ChatMargin)));
    }

    private void BeginChatDrag(InputEvent input)
    {
        if (input is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press) return;
        chatDragOffset = press.GlobalPosition - chatPanel.Position;
        chatPointerMode = ChatPointerMode.Move;
        GetViewport().SetInputAsHandled();
    }

    public override void _Input(InputEvent input)
    {
        if (chatPointerMode == ChatPointerMode.None) return;
        if (input is InputEventMouseMotion motion)
        {
            if (chatPointerMode == ChatPointerMode.Move)
            {
                chatPosition = ClampChatPosition(motion.Position - chatDragOffset);
                chatPanel.Position = chatPosition.Value;
            }
            else ResizeChat(motion.Position);
        }
        else if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false })
            chatPointerMode = ChatPointerMode.None;
        else return;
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
        foreach (var child in chatMessages.GetChildren()) { chatMessages.RemoveChild(child); child.QueueFree(); }
        chatStatus.Text = "可以询问当前局面或上一条建议。";
        chatAdopt.Hide();
    }

    private void AppendChat(string speaker, string text, Color color)
    {
        var message = new VBoxContainer();
        var name = new Label { Text = speaker };
        name.AddThemeColorOverride("font_color", color);
        message.AddChild(name);
        message.AddChild(Wrap(text));
        chatMessages.AddChild(message);
        if (chatMessages.GetChildCount() > 24)
        {
            var oldest = chatMessages.GetChild(0);
            chatMessages.RemoveChild(oldest);
            oldest.QueueFree();
        }
        Callable.From(() => { if (IsInsideTree()) chatScroll.ScrollVertical = (int)chatScroll.GetVScrollBar().MaxValue; }).CallDeferred();
    }

    private async Task SendChatAsync()
    {
        string question = chatInput.Text.Trim();
        if (chatSend.Disabled || question.Length == 0 || ChatAsked is not { } ask) return;
        chatInput.Clear();
        chatSend.Disabled = true;
        chatAdopt.Hide();
        chatStatus.Text = "模型正在回答…";
        AppendChat("你", question, AutopilotTheme.Model);
        try
        {
            var reply = await ask(question);
            if (!IsInsideTree() || reply.Text.Length == 0) return;
            if (reply.IsError) { chatStatus.Text = reply.Text; return; }
            AppendChat("领航", reply.Text, AutopilotTheme.Amber);
            chatStatus.Text = reply.Offer ?? "";
            chatAdopt.Visible = reply.Offer != null;
        }
        finally { if (IsInsideTree()) chatSend.Disabled = false; }
    }
}
