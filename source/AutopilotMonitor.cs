using Godot;

namespace SpireAutopilot;

public partial class AutopilotMonitor : PanelContainer
{
    private const int PageSize = 12;
    private Label chip = null!, listTitle = null!, pageNumber = null!;
    private DshPetBubble pet = null!;
    private ScrollContainer scroll = null!;
    private VBoxContainer content = null!, current = null!, recent = null!, rows = null!;
    private HBoxContainer pager = null!;
    private Button collapse = null!, journalButton = null!, newer = null!, older = null!;
    private VBoxContainer approvalCard = null!;
    private Label approvalText = null!;
    private Action<ApprovalChoice>? answerApproval;
    public event Action? ChatRequested;
    private IReadOnlyList<DecisionEntry> entries = Array.Empty<DecisionEntry>();
    private readonly List<DecisionEntry> displayed = new();
    private bool folded, dragging, initialized, browsing, paused, showReasons = true;
    private int recentCount = 3, page;
    private Vector2 dragOffset;
    private string? currentKey;
    private string motion = "idle", phase = "等待启动", details = "F9 启停", reason = "", metrics = "";
    private long? bubbleEntry;

    public void Initialize()
    {
        if (initialized) return;
        initialized = true;
        Name = "AutopilotDecisionMonitor";
        Theme = AutopilotTheme.Create();
        Position = new(18, 180);
        Size = new(396, 130);
        MouseFilter = MouseFilterEnum.Stop;
        AddThemeStyleboxOverride("panel", AutopilotTheme.Panel(12));
        var column = Stack(7);
        AddChild(column);
        var header = new HBoxContainer { Name = "MonitorHeader", MouseFilter = MouseFilterEnum.Stop, MouseDefaultCursorShape = CursorShape.Move };
        column.AddChild(header);
        header.GuiInput += HeaderInput;
        var title = TextLabel("尖塔领航", 22, AutopilotTheme.Paper);
        title.AddThemeFontOverride("font", new SystemFont { FontNames = new[] { "SimSun", "Noto Serif CJK SC", "Microsoft YaHei UI" }, FontWeight = 650 });
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        header.AddChild(title);
        chip = TextLabel("待命", 14, AutopilotTheme.Model);
        header.AddChild(chip);
        journalButton = SmallButton("本局记录", ToggleJournal);
        header.AddChild(journalButton);
        header.AddChild(SmallButton("对话", () => ChatRequested?.Invoke()));
        collapse = SmallButton("收起", ToggleFold);
        collapse.TooltipText = "拖动标题移动窗口";
        header.AddChild(collapse);
        scroll = new ScrollContainer
        {
            Name = "MonitorScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        column.AddChild(scroll);
        content = Stack(8);
        scroll.AddChild(content);
        current = Stack(3);
        content.AddChild(current);
        pet = new DshPetBubble { Name = "DshPetBubble" };
        current.AddChild(pet);
        PaintBubble();
        approvalCard = Stack(7);
        current.AddChild(approvalCard);
        approvalCard.AddChild(new HSeparator());
        approvalText = Wrapped("", 15, AutopilotTheme.Amber);
        approvalCard.AddChild(approvalText);
        var approvalActions = new HBoxContainer();
        approvalCard.AddChild(approvalActions);
        approvalActions.AddChild(SmallButton("一直允许", () => answerApproval?.Invoke(ApprovalChoice.Always)));
        approvalActions.AddChild(SmallButton("允许一次", () => answerApproval?.Invoke(ApprovalChoice.Once)));
        approvalActions.AddChild(SmallButton("拒绝", () => answerApproval?.Invoke(ApprovalChoice.Deny)));
        approvalCard.Hide();
        recent = Stack(6);
        content.AddChild(recent);
        recent.AddChild(new HSeparator());
        listTitle = Wrapped("最近决策", 14, AutopilotTheme.Model);
        recent.AddChild(listTitle);
        rows = Stack(7);
        recent.AddChild(rows);
        recent.Hide();
        pager = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        column.AddChild(pager);
        newer = SmallButton("较新", () => ChangePage(-1));
        older = SmallButton("较早", () => ChangePage(1));
        pageNumber = TextLabel("", 14, AutopilotTheme.Muted);
        pager.AddChild(newer);
        pager.AddChild(pageNumber);
        pager.AddChild(older);
        pager.Hide();
        content.MinimumSizeChanged += QueueFit;
        Hide();
    }

    public void SetOptions(int count, bool show)
    {
        count = Math.Clamp(count, 1, AutopilotConfig.MaxRecentDecisions);
        if (recentCount == count && showReasons == show) return;
        recentCount = count;
        showReasons = show;
        RenderRows(true);
        PaintBubble();
    }

    internal void SetApproval(string text, Action<ApprovalChoice>? answer)
    {
        answerApproval = answer;
        approvalText.Text = text;
        approvalCard.Visible = answer != null;
        if (answer != null)
        {
            if (folded) ToggleFold();
            if (browsing) ToggleJournal();
            ShowMonitor();
        }
        QueueFit();
    }

    public void SetDecisionHistory(IReadOnlyList<DecisionEntry> history)
    {
        entries = history;
        page = Math.Min(page, PageCount - 1);
        if (entries.Count == 0)
        {
            bubbleEntry = null;
            details = reason = metrics = "";
            motion = "idle";
            PaintBubble();
        }
        RenderRows(false);
    }

    public void BeginCurrent(string owner, string stage, string contextKey)
    {
        if (paused)
        {
            paused = false;
            RenderRows(true);
        }
        string key = owner + "\n" + stage + "\n" + contextKey;
        if (currentKey != key)
        {
            currentKey = key;
            details = reason = metrics = "";
            motion = owner switch
            {
                "模型" or "model" => "thinking",
                "执行" => "working",
                _ => "idle"
            };
            ClearBubbleEntry();
            if (!browsing) scroll.ScrollVertical = 0;
        }
        bool combat = owner.Contains("战斗", StringComparison.Ordinal) || owner.Contains("solver", StringComparison.OrdinalIgnoreCase) || owner.Contains("combat", StringComparison.OrdinalIgnoreCase);
        SetChip(combat ? "战斗" : owner is "model" ? "模型" : owner, combat ? AutopilotTheme.Amber : AutopilotTheme.Model);
        SetPhase(stage);
    }

    public void SetModelChoice(string action, string summary)
    {
        details = action;
        reason = summary;
        if (!paused) motion = "result";
        var last = entries.LastOrDefault(e => e.Source == "模型");
        long? id = last != null && last.Action == action && last.Reason == summary ? last.Id : null;
        if (bubbleEntry != id)
        {
            bubbleEntry = id;
            RenderRows(false);
        }
        PaintBubble();
    }

    private void ClearBubbleEntry()
    {
        if (bubbleEntry == null) return;
        bubbleEntry = null;
        RenderRows(false);
    }

    private void PaintBubble() => pet.Render(motion, phase, details, showReasons ? reason : "", metrics);

    public void SetPaused(string message, bool cancelled)
    {
        currentKey = null;
        paused = true;
        motion = "paused";
        SetChip("已暂停", AutopilotTheme.Amber);
        var last = entries.LastOrDefault(e => e.Source == "模型");
        SetPhase(cancelled && last is not null ? "本次决策已取消 · 上一条建议" : cancelled ? "本次决策已取消" : "领航已暂停");
        if (last != null) SetModelChoice(last.Action, last.Reason);
        else SetCurrentDetails("");
        SetCurrentMetrics(message);
    }

    public void SetCurrentDetails(string text)
    {
        details = text;
        reason = "";
        ClearBubbleEntry();
        PaintBubble();
    }

    public void SetCurrentMetrics(string text)
    {
        metrics = text.Replace('\r', ' ').Replace('\n', ' ');
        PaintBubble();
    }

    public void SetSolverProgress(SolverProgressView view)
    {
        bool executing = view.Mode is "deploy" or "deployment";
        currentKey = null;
        motion = view.Mode switch
        {
            "search" or "deploy" or "deployment" => "working",
            "advice" => "waiting",
            "paused" => "paused",
            _ => "idle"
        };
        SetChip(executing ? "出牌" : view.Mode == "paused" ? "已暂停" : "战斗", AutopilotTheme.Amber);
        SetPhase(view.Phase);
        string details = string.Join("\n", new[] { view.CurrentAction, view.Detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
        SetCurrentDetails(details.Length > 0 ? details : view.Mode == "search" ? "正在比较出牌路线。" : executing ? "正在执行当前路线。" : "等待下一步开始。");
        var values = new List<string>();
        if (view.Mode == "search")
        {
            if (view.ElapsedSeconds is double elapsed) values.Add($"{elapsed:F1} 秒");
            if (view.ExpandedNodes is long nodes) values.Add($"{nodes:N0} 节点");
        }
        else if (executing && view.CompletedActions is int done && view.TotalActions is int total) values.Add($"{done}/{total} 步");
        SetCurrentMetrics(string.Join("  ·  ", values));
    }

    private int PageCount => Math.Max(1, (entries.Count + PageSize - 1) / PageSize);

    private void ChangePage(int delta)
    {
        page = Math.Clamp(page + delta, 0, PageCount - 1);
        scroll.ScrollVertical = 0;
        RenderRows(true);
    }

    private void ToggleJournal()
    {
        if (folded) ToggleFold();
        browsing = !browsing;
        page = 0;
        scroll.ScrollVertical = 0;
        journalButton.Text = browsing ? "返回直播" : "本局记录";
        current.Visible = !browsing;
        RenderRows(true);
    }

    private void RenderRows(bool force)
    {
        var latest = entries.Reverse();
        var visibleEntries = (browsing ? latest.Skip(page * PageSize).Take(PageSize) : latest.Where(e => e.Source == "模型").Take(recentCount).Where(e => e.Id != bubbleEntry)).ToList();
        recent.Visible = browsing || visibleEntries.Count > 0;
        listTitle.Text = browsing ? $"本局记录  ·  {entries.Count} 条" : (bubbleEntry.HasValue ? "此前决策" : "最近决策") + $"  ·  {visibleEntries.Count} 轮";
        pager.Visible = browsing && !folded && PageCount > 1;
        pageNumber.Text = $" {page + 1} / {PageCount} ";
        newer.Disabled = page == 0;
        older.Disabled = page + 1 == PageCount;
        if (!force && visibleEntries.SequenceEqual(displayed)) return;
        displayed.Clear();
        displayed.AddRange(visibleEntries);
        foreach (var child in rows.GetChildren()) { rows.RemoveChild(child); child.QueueFree(); }
        foreach (var entry in visibleEntries)
        {
            var card = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
            card.AddThemeStyleboxOverride("panel", AutopilotTheme.DecisionCard(entry.Source == "模型" ? AutopilotTheme.Model : AutopilotTheme.Gold));
            rows.AddChild(card);
            var body = Stack(2);
            card.AddChild(body);
            string location = entry.Floor > 0 ? $"第 {entry.Floor} 层  ·  {entry.Scene}" : entry.Scene;
            body.AddChild(Wrapped(browsing ? location + "  ·  " + entry.Source : location, 13, AutopilotTheme.Muted));
            body.AddChild(Wrapped(entry.Action, 17, AutopilotTheme.Paper));
            if (showReasons && !string.IsNullOrWhiteSpace(entry.Reason))
            {
                string summary = entry.Reason;
                if (!browsing && !(paused && entry == visibleEntries[0]) && summary.Length > 46)
                    summary = string.Concat(summary.AsSpan(0, char.IsHighSurrogate(summary[45]) ? 45 : 46), "…");
                var note = Wrapped(summary, 15, AutopilotTheme.Soft);
                body.AddChild(note);
            }
            if (browsing && !string.IsNullOrWhiteSpace(entry.Outcome))
                body.AddChild(Wrapped(entry.Outcome, 14, AutopilotTheme.Model));
        }
        if (browsing && visibleEntries.Count == 0)
            rows.AddChild(Wrapped("本局的第一条建议会显示在这里。", 15, AutopilotTheme.Muted));
        QueueFit();
    }

    private void ToggleFold()
    {
        folded = !folded;
        collapse.Text = folded ? "展开" : "收起";
        scroll.Visible = !folded;
        pager.Visible = !folded && browsing && PageCount > 1;
        FitViewport();
    }

    public override void _Ready()
    {
        if (!initialized) Initialize();
        FitViewport();
        GetViewport().SizeChanged += FitViewport;
    }

    private bool fitQueued;
    private void QueueFit()
    {
        if (fitQueued || !IsInsideTree()) return;
        fitQueued = true;
        Callable.From(() => { fitQueued = false; if (IsInsideTree()) FitViewport(); }).CallDeferred();
    }

    private void FitViewport()
    {
        if (!IsInsideTree()) return;
        Vector2 viewport = GetViewportRect().Size;
        float width = Mathf.Clamp(viewport.X - 20, 240, browsing && !folded ? 490 : 396);
        float heightLimit = browsing ? Mathf.Min(570, viewport.Y * .70f) : Mathf.Min(440, viewport.Y * .55f);
        float bodyHeight = Mathf.Clamp(content.GetCombinedMinimumSize().Y, 34, Math.Max(34, heightLimit));
        scroll.CustomMinimumSize = new(0, bodyHeight);
        Size = new(width, GetCombinedMinimumSize().Y);
        Position = ClampPosition(Position);
    }

    public override void _ExitTree()
    {
        if (GetViewport() is {} viewport) viewport.SizeChanged -= FitViewport;
    }

    public override void _Input(InputEvent e)
    {
        if (!dragging) return;
        if (e is InputEventMouseMotion) Position = ClampPosition(GetViewport().GetMousePosition() - dragOffset);
        else if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false }) dragging = false;
        else return;
        GetViewport().SetInputAsHandled();
    }

    private void HeaderInput(InputEvent e)
    {
        if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) return;
        dragging = true;
        dragOffset = GetViewport().GetMousePosition() - GlobalPosition;
        AcceptEvent();
    }

    private Vector2 ClampPosition(Vector2 p)
    {
        Vector2 v = GetViewportRect().Size;
        return new(Mathf.Clamp(p.X, 8, Math.Max(8, v.X - Size.X - 8)), Mathf.Clamp(p.Y, 8, Math.Max(8, v.Y - Size.Y - 8)));
    }

    public void ShowMonitor() { FitViewport(); Show(); }
    public void ToggleMonitor() { if (Visible) Hide(); else ShowMonitor(); }
    public void SetPhase(string text)
    {
        phase = text;
        PaintBubble();
    }
    public void SetPetMotion(string value)
    {
        motion = value;
        PaintBubble();
    }
    public void SetDecision(string text) => SetCurrentDetails(text);
    public void SetUsage(string text) => SetCurrentMetrics(text.Split('\n').FirstOrDefault() ?? "");

    private void SetChip(string text, Color color)
    {
        if (chip.Text == text) return;
        Set(chip, text);
        chip.AddThemeColorOverride("font_color", color);
    }

    private static VBoxContainer Stack(int separation)
    {
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass };
        box.AddThemeConstantOverride("separation", separation);
        return box;
    }

    private static void Set(Label label, string text) { if (label.Text != text) label.Text = text; }

    private static Label TextLabel(string text, int size, Color color)
    {
        var label = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    private static Label Wrapped(string text, int size, Color color)
    {
        var label = TextLabel(text, size, color);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        return label;
    }

    private static Button SmallButton(string title, Action action)
    {
        var button = new Button { Text = title };
        button.AddThemeFontSizeOverride("font_size", 13);
        button.Pressed += action;
        return button;
    }
}
