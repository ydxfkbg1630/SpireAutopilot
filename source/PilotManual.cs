using Godot;
using static SpireAutopilot.AutopilotTheme;
using static SpireAutopilot.PilotManualContent;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private PilotManual? manual;
    internal bool ReadingManual => manual != null;
    private int manualTopic, manualOffset;

    private void OpenManual()
    {
        if (Guiding) return;
        bool showPet = monitor.Visible;
        ShowSurface(null, enteringGuide: true);
        manual = new PilotManual { Name = "PilotManual" };
        GuideOpened?.Invoke(false);
        monitor.Hide();
        helpLayer.AddChild(manual);
        manual.Open(manualTopic, manualOffset, (topic, offset) =>
        {
            manualTopic = topic;
            manualOffset = offset;
            manual!.Hide();
            manual.QueueFree();
            manual = null;
            monitor.Visible = showPet;
            ShowSurface(body);
            GuideClosed?.Invoke();
        });
    }
}

internal sealed partial class PilotManual : ColorRect
{
    private readonly PanelContainer page = new();
    private readonly ScrollContainer index = Scroller("ManualIndex"), body = Scroller("ManualBody");
    private readonly VBoxContainer list = Column(3), article = Column(10);
    private readonly VBoxContainer reading = Column(8);
    private readonly LineEdit search = new()
    {
        Name = "ManualSearch", MaxLength = 80, VirtualKeyboardEnabled = true,
        SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new(90, 42)
    };
    private readonly Button back = ActionButton("ManualBack", "返回设置"),
        prev = ActionButton("ManualPrev", "上一节"), next = ActionButton("ManualNext", "下一节"),
        clear = ActionButton("ManualClear", "清空"), browse = ActionButton("ManualBrowse", "目录");
    private readonly Label position = Copy("", 16, Muted);
    private readonly Label title = Copy("使用说明", 24, Paper, true);
    private readonly VSeparator rule = new();
    private readonly List<(int Id, Button Button)> entries = new();
    private Action<int, int>? onClose;
    private int current, revision, homeTopic, homeOffset;
    private bool compact, browsing, searching;

    private static ScrollContainer Scroller(string name) => new()
    {
        Name = name, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        SizeFlagsVertical = SizeFlags.ExpandFill, FollowFocus = true, MouseFilter = MouseFilterEnum.Stop,
        MouseForcePassScrollEvents = false
    };

    private static VBoxContainer Column(int gap)
    {
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", gap);
        return box;
    }

    private static Button ActionButton(string name, string text)
    {
        var button = new Button { Name = name, Text = text, CustomMinimumSize = new(0, 42) };
        GhostButton(button);
        return button;
    }

    private static Label Copy(string text, int size, Color color, bool bold = false)
    {
        var label = new Label { Text = text, SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeConstantOverride("line_spacing", 5);
        if (bold) label.AddThemeFontOverride("font", BoldFont);
        return label;
    }

    public void Open(int topic, int offset, Action<int, int> close)
    {
        onClose = close;
        Theme = AutopilotTheme.Create();
        Color = new Color("#050c18bf");
        MouseFilter = MouseFilterEnum.Stop;
        MouseForcePassScrollEvents = false;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(page);
        page.AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(18));
        var stack = Column(10);
        page.AddChild(stack);
        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 10);
        stack.AddChild(header);
        title.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
        title.AutowrapMode = TextServer.AutowrapMode.Off;
        header.AddChild(title);
        header.AddChild(browse);
        header.AddChild(search);
        header.AddChild(clear);
        header.AddChild(back);
        back.AddThemeColorOverride("font_color", Model);
        stack.AddChild(Divider());
        var spread = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        spread.AddThemeConstantOverride("separation", 16);
        stack.AddChild(spread);
        spread.AddChild(index);
        index.AddChild(list);
        spread.AddChild(rule);
        spread.AddChild(reading);
        reading.AddChild(body);
        body.AddChild(article);
        reading.AddChild(Divider());
        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 8);
        position.VerticalAlignment = VerticalAlignment.Center;
        footer.AddChild(position);
        footer.AddChild(prev);
        footer.AddChild(next);
        reading.AddChild(footer);
        back.Pressed += CloseManual;
        browse.Pressed += () => { browsing = !browsing; LayoutPanes(); };
        clear.Pressed += () => { search.Clear(); search.ReleaseFocus(); };
        search.TextChanged += _ => Filter();
        search.TextSubmitted += _ => { search.ReleaseFocus(); browsing = false; LayoutPanes(); };
        prev.Pressed += () => MoveBy(-1);
        next.Pressed += () => MoveBy(1);
        current = homeTopic = Math.Clamp(topic, 0, Topics.Length - 1);
        homeOffset = Math.Max(0, offset);
        Resized += Fit;
        Fit();
        Filter();
    }

    internal void CloseManual()
    {
        var close = onClose;
        onClose = null;
        search.ReleaseFocus();
        close?.Invoke(entries.Count == 0 ? homeTopic : current, entries.Count == 0 ? homeOffset : body.ScrollVertical);
    }

    private void Fit()
    {
        if (Size.X < 1 || Size.Y < 1) return;
        var space = (Size - Vector2.One * (Size.Y < 550 ? 16 : 40)).Max(Vector2.One);
        float scale = Math.Min(1, Math.Min(space.X / 410, space.Y / 340));
        page.Scale = Vector2.One * scale;
        var target = (space / scale).Floor().Min(new Vector2(1040, 780));
        compact = target.X < 735;
        title.Visible = !compact;
        browse.Visible = compact;
        search.PlaceholderText = compact ? "搜索" : "搜索章节与正文，如商店、联机、API";
        LayoutPanes();
        page.Size = target;
        page.Position = ((Size - page.Size * scale) / 2).Round();
    }

    private void LayoutPanes()
    {
        if (!compact || entries.Count == 0) browsing = false;
        if (browsing) search.ReleaseFocus();
        browse.Text = browsing ? "正文" : "目录";
        browse.Disabled = entries.Count == 0;
        index.CustomMinimumSize = new(compact ? 0 : 244, 0);
        index.SizeFlagsHorizontal = compact ? SizeFlags.ExpandFill : SizeFlags.Fill;
        index.Visible = !compact || browsing;
        rule.Visible = !compact;
        reading.Visible = !browsing;
    }

    private static void Empty(Control box)
    {
        foreach (var node in box.GetChildren())
        {
            box.RemoveChild(node);
            node.QueueFree();
        }
    }

    private static int Rank(Topic topic, string term)
    {
        if (term.Length == 0 || Contains(topic.Title, term)) return 0;
        if (topic.Sections.Any(s => Contains(s.Heading, term))) return 1;
        if (Contains(topic.Keywords, term)) return 2;
        return topic.Sections.Any(s => Contains(s.Body, term)) ? 3 : 4;
    }

    private static bool Contains(string text, string term) =>
        text.Contains(term, StringComparison.OrdinalIgnoreCase);

    private void Filter()
    {
        string term = search.Text.Trim();
        if (!searching && term.Length > 0)
        {
            homeTopic = current;
            homeOffset = body.ScrollVertical;
        }
        searching = term.Length != 0;
        clear.Disabled = search.Text.Length == 0;
        Empty(list);
        entries.Clear();
        foreach (var hit in Topics.Select((topic, i) => (Id: i, Rank: Rank(topic, term)))
            .Where(h => h.Rank < 4).OrderBy(h => h.Rank))
        {
            int id = hit.Id;
            var item = ActionButton("Topic" + id, Topics[id].Title);
            item.ToggleMode = true;
            item.Alignment = HorizontalAlignment.Left;
            item.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            item.AddThemeFontSizeOverride("font_size", 17);
            item.Pressed += () => Display(id);
            list.AddChild(item);
            entries.Add((id, item));
        }
        index.ScrollVertical = 0;
        if (entries.Count > 0) Display(searching ? entries[0].Id : homeTopic, searching ? 0 : homeOffset);
        else
        {
            revision++;
            LayoutPanes();
            Empty(article);
            article.AddChild(Copy("没有匹配的章节", 23, Paper, true));
            article.AddChild(Copy("试试「商店」「联机」或「模型」，也可以点上方的「清空」返回原来的章节。", 18, Soft));
            position.Text = "0 个结果";
            prev.Disabled = next.Disabled = true;
        }
    }

    private void MoveBy(int delta)
    {
        int target = entries.FindIndex(e => e.Id == current) + delta;
        if ((uint)target < entries.Count) Display(entries[target].Id);
    }

    private void Display(int id, int offset = 0)
    {
        current = id;
        browsing = false;
        LayoutPanes();
        var topic = Topics[id];
        int slot = entries.FindIndex(e => e.Id == id);
        foreach (var row in entries) row.Button.SetPressedNoSignal(row.Id == id);
        position.Text = (searching ? "搜索结果  " : "章节  ") + $"{slot + 1} / {entries.Count}";
        prev.Disabled = slot == 0;
        next.Disabled = slot == entries.Count - 1;
        Empty(article);
        article.AddChild(Copy(topic.Title, 26, Paper, true));
        Control? anchor = null;
        string term = search.Text.Trim();
        foreach (var (heading, text) in topic.Sections)
        {
            var headingLabel = Copy(heading, 19, Model, true);
            if (anchor == null && searching && !Contains(topic.Title, term) &&
                (Contains(heading, term) || Contains(text, term))) anchor = headingLabel;
            article.AddChild(headingLabel);
            article.AddChild(Copy(text, 18, Soft));
            article.AddChild(new Control { CustomMinimumSize = new(0, 3), MouseFilter = MouseFilterEnum.Ignore });
        }

        // Wait for wrapping and scroll bars to settle. Ignore stale search results.
        int request = ++revision;
        body.ScrollVertical = 0;
        GetTree().ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame).OnCompleted(AfterLayout);
        void AfterLayout()
        {
            if (request != revision || onClose == null || !GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
            if (index.IsVisibleInTree()) index.EnsureControlVisible(entries[slot].Button);
            body.ScrollVertical = anchor == null ? offset : (int)anchor.Position.Y;
        }
    }
}
