using Godot;

namespace SpireAutopilot;

public partial class AutopilotMonitor : Control
{
    private const int PageSize = 12;
    private DshPetBubble pet = null!;
    private DshPetPortrait portrait = null!;
    private PanelContainer popup = null!;
    private VBoxContainer rows = null!;
    private HBoxContainer pager = null!;
    private ScrollContainer scroll = null!;
    private Button modeButton = null!, runButton = null!, journalButton = null!, newer = null!, older = null!;
    private Label pageNumber = null!, listTitle = null!;
    internal event Action? ChatRequested, SettingsRequested, SupportRequested, RunRequested;
    internal event Action<bool>? ModeRequested;
    internal event Action? DeckRequested;
    private Button deckButton = null!;
    internal void SetDeckOpen(bool open) => deckButton.Text = open ? "收起牌组" : "展开牌组";
    private IReadOnlyList<DecisionEntry> entries = Array.Empty<DecisionEntry>();
    private readonly List<DecisionEntry> displayed = new();
    private bool dragging, moved, initialized, browsing, advisor, paused, showReasons = true;
    private int recentCount = 3, page;
#if SPIRE_AUTOPILOT_ANDROID
    private int touchIndex = -1;
#endif
    private Vector2 dragOffset, pressPosition;
    private string? currentKey;
    private string motion = "idle", phase = "待命", details = "点我打开菜单", reason = "", metrics = "";

    public void Initialize()
    {
        if (initialized) return;
        initialized = true;
        Name = "AutopilotDecisionMonitor";
        Theme = AutopilotTheme.Create();
        Position = homePosition;
        MouseFilter = MouseFilterEnum.Ignore;
        pet = new DshPetBubble { Name = "DshPetBubble" };
        AddChild(pet);
        PaintBubble();
        portrait = pet.GetNode<DshPetPortrait>("PetPortrait");
        portrait.MouseFilter = MouseFilterEnum.Stop;
        portrait.MouseDefaultCursorShape = CursorShape.PointingHand;
        portrait.TooltipText = "点击打开菜单 · 拖动调整位置";
        portrait.GuiInput += PortraitInput;
        portrait.MouseEntered += () => pet.Highlight(true);
        portrait.MouseExited += () => pet.Highlight(dragging || popup.Visible);
        pet.MinimumSizeChanged += QueueFit;
        pet.LayoutChanged += QueueFit;
        popup = new PanelContainer { Name = "PetMenu", Visible = false, MouseFilter = MouseFilterEnum.Stop };
        popup.AddThemeStyleboxOverride("panel", AutopilotTheme.MenuSurface(14));
        popup.VisibilityChanged += () => { pet.Highlight(popup.Visible); QueueFit(); };
        AddChild(popup);
        var column = Stack(10);
        popup.AddChild(column);
        var actions = new GridContainer { Columns = 3 };
        actions.AddThemeConstantOverride("h_separation", 7);
        actions.AddThemeConstantOverride("v_separation", 6);
        column.AddChild(actions);
        modeButton = SmallButton("切到顾问", () => { CloseMenu(); ModeRequested?.Invoke(!advisor); });
        modeButton.Name = "SwitchMode";
        modeButton.AddThemeColorOverride("font_color", AutopilotTheme.Model);
        actions.AddChild(modeButton);
        runButton = SmallButton("开始", () => { CloseMenu(); RunRequested?.Invoke(); });
        runButton.Name = "ToggleRun";
        actions.AddChild(runButton);
        deckButton = SmallButton("展开牌组", () => { CloseMenu(); DeckRequested?.Invoke(); });
        deckButton.Name = "ToggleDeck";
        actions.AddChild(deckButton);
        actions.AddChild(SmallButton("对话", () => { CloseMenu(); ChatRequested?.Invoke(); }));
        actions.AddChild(SmallButton("设置", () => { CloseMenu(); SettingsRequested?.Invoke(); }));
        actions.AddChild(SmallButton("公告", () => { CloseMenu(); SupportRequested?.Invoke(); }));
        column.AddChild(AutopilotTheme.Divider());
        var heading = new HBoxContainer();
        heading.AddThemeConstantOverride("separation", 6);
        column.AddChild(heading);
        listTitle = TextLabel("最近建议", 17, AutopilotTheme.Paper);
        listTitle.AddThemeFontOverride("font", AutopilotTheme.BoldFont);
        listTitle.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        heading.AddChild(listTitle);
        journalButton = SmallButton("本局记录", ToggleJournal);
        heading.AddChild(journalButton);
        var collapse = SmallButton("收起", CloseMenu);
        AutopilotTheme.GhostButton(collapse);
        collapse.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        journalButton.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        heading.AddChild(collapse);
        scroll = new ScrollContainer
        {
            Name = "MonitorScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        column.AddChild(scroll);
        rows = Stack(7);
        scroll.AddChild(rows);
        pager = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        column.AddChild(pager);
        newer = SmallButton("较新", () => ChangePage(-1));
        older = SmallButton("较早", () => ChangePage(1));
        pageNumber = TextLabel("", 14, AutopilotTheme.Muted);
        pager.AddChild(newer);
        pager.AddChild(pageNumber);
        pager.AddChild(older);
        pager.Hide();
        rows.MinimumSizeChanged += QueueFit;
        popup.MinimumSizeChanged += QueueFit;
        VisibilityChanged += () =>
        {
            if (IsVisibleInTree()) return;
            dragging = false;
#if SPIRE_AUTOPILOT_ANDROID
            touchIndex = -1;
#endif
            CloseMenu();
        };
        Hide();
    }

    internal void SetMode(bool value)
    {
        advisor = value;
        modeButton.Text = advisor ? "切到全自动" : "切到顾问";
        PaintBubble();
    }

    internal void SetRunning(bool running)
    {
        string text = running ? "暂停" : "开始";
        if (runButton.Text != text) runButton.Text = text;
    }

    internal void CloseMenu() => popup.Hide();

    internal void ToggleMenu()
    {
        if (popup.Visible) { CloseMenu(); return; }
        browsing = false;
        page = 0;
        scroll.ScrollVertical = 0;
        popup.Show();
        RenderRows(true);
        FitViewport();
    }

    public void SetOptions(int count, bool show, int petPercent)
    {
        float side = Mathf.Round(DshPetBubble.BaseSide * petPercent / 100f);
        if (portrait.CustomMinimumSize.X != side)
        {
            portrait.CustomMinimumSize = new Vector2(side, side);
            QueueFit();
        }
        count = Math.Clamp(count, 1, AutopilotConfig.MaxRecentDecisions);
        if (recentCount == count && showReasons == show) return;
        recentCount = count;
        showReasons = show;
        RenderRows(true);
        PaintBubble();
    }

    public void SetDecisionHistory(IReadOnlyList<DecisionEntry> history)
    {
        entries = history;
        page = Math.Min(page, PageCount - 1);
        if (entries.Count == 0)
        {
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
        }
        SetPhase(stage);
    }

    public void SetModelChoice(string action, string summary)
    {
        details = action;
        reason = summary;
        if (!paused) motion = "result";
        if (popup.Visible && !browsing) RenderRows(false);
        PaintBubble();
    }

    internal void SetForecast(string text) => pet.SetForecast(text);

    private void PaintBubble()
    {
        string mode = advisor ? "顾问" : "全自动";
        string stage = phase.Trim();
        string heading = stage is "等你操作" or "顾问模式 · 等你操作" or "待命" or "" ? mode :
            stage.StartsWith(mode, StringComparison.Ordinal) ? stage : mode + " · " + stage;
        string action = details.Trim();
        string explanation = showReasons ? Explanation(reason) : "";
        string extra = metrics.Trim();
        if (extra == stage || extra == action || extra == "等你操作") extra = "";
        pet.Render(motion, heading, action, explanation, extra);
    }

    private static string Explanation(string text)
    {
        const string prefix = "API 解读 · ";
        text = text.Trim();
        return text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..].TrimStart() : text;
    }

    private static bool IsSuggestion(DecisionEntry entry) =>
        entry.Source == "模型" || entry.Source == "SpireAdvisor" && entry.Scene != "战斗";

    public void SetPaused(string message, bool cancelled)
    {
        currentKey = null;
        paused = true;
        motion = "paused";
        var last = entries.LastOrDefault(IsSuggestion);
        SetPhase(cancelled && last is not null ? "本次决策已取消 · 上一条建议" : cancelled ? "本次决策已取消" : "领航已暂停");
        if (last != null) SetModelChoice(last.Action, last.Reason);
        else SetCurrentDetails("");
        SetCurrentMetrics(message);
    }

    public void SetCurrentDetails(string text)
    {
        details = text;
        reason = "";
        if (popup.Visible && !browsing) RenderRows(false);
        PaintBubble();
    }

    public void SetCurrentMetrics(string text)
    {
        metrics = text;
        PaintBubble();
    }

    public void SetSolverProgress(SolverProgressView view)
    {
        bool executing = view.Mode is "deploy" or "deployment";
        currentKey = null;
        motion = view.Mode == "search" ? "solving" : "idle";
        phase = view.Phase;
        string action = view.CurrentAction?.Trim() ?? "";
        string detail = view.Detail?.Trim() ?? "";
        details = action.Length > 0 ? action : detail;
        reason = action.Length > 0 && detail != action ? detail : "";
        var values = new List<string>();
        if (view.Mode == "search")
        {
            if (view.ElapsedSeconds is double elapsed && elapsed >= .05) values.Add($"{elapsed:F1} 秒");
            if (view.ExpandedNodes is long nodes && nodes > 0) values.Add($"{nodes:N0} 节点");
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
        browsing = !browsing;
        page = 0;
        scroll.ScrollVertical = 0;
        RenderRows(true);
    }

    private void RenderRows(bool force)
    {
        if (!popup.Visible) return;
        var latest = entries.Reverse();
        var visibleEntries = (browsing ? latest.Skip(page * PageSize).Take(PageSize) : latest.Where(IsSuggestion).Take(recentCount)).ToList();
        // The bubble is still on screen while the menu is open.
        if (!browsing && visibleEntries.FirstOrDefault() is { } first && first.Action.Trim() == details.Trim() &&
            (!showReasons || Explanation(first.Reason) == Explanation(reason)))
            visibleEntries.RemoveAt(0);
        journalButton.Text = browsing ? "最近建议" : "本局记录";
        listTitle.Text = browsing ? $"本局记录  ·  {entries.Count} 条" : "最近建议";
        pager.Visible = browsing && PageCount > 1;
        pageNumber.Text = $" {page + 1} / {PageCount} ";
        newer.Disabled = page == 0;
        older.Disabled = page + 1 == PageCount;
        if (!force && visibleEntries.SequenceEqual(displayed)) return;
        displayed.Clear();
        displayed.AddRange(visibleEntries);
        foreach (var child in rows.GetChildren()) { rows.RemoveChild(child); child.QueueFree(); }
        foreach (var entry in visibleEntries)
        {
            if (rows.GetChildCount() > 0) rows.AddChild(AutopilotTheme.Divider());
            var body = Stack(4);
            rows.AddChild(body);
            string location = entry.Floor > 0 ? $"第 {entry.Floor} 层  ·  {entry.Scene}" : entry.Scene;
            body.AddChild(Wrapped(browsing ? location + "  ·  " + entry.Source : location, 15,
                AutopilotTheme.Muted));
            var action = Wrapped(entry.Action, 19, AutopilotTheme.Paper);
            action.AddThemeFontOverride("font", AutopilotTheme.BoldFont);
            body.AddChild(action);
            if (showReasons && !string.IsNullOrWhiteSpace(entry.Reason))
            {
                body.AddChild(Wrapped(browsing ? entry.Reason : Explanation(entry.Reason), 17, AutopilotTheme.Soft));
            }
            if (browsing && !string.IsNullOrWhiteSpace(entry.Outcome))
                body.AddChild(Wrapped(entry.Outcome, 14, AutopilotTheme.Model));
        }
        scroll.Visible = visibleEntries.Count > 0;
        listTitle.Visible = browsing || visibleEntries.Count > 0;
        QueueFit();
    }

    public override void _Ready()
    {
        if (!initialized) Initialize();
        FitViewport();
        GetViewport().SizeChanged += FitViewport;
    }

    private bool fitQueued;
    private Vector2 homePosition = new(20, 170);
    private IReadOnlyList<Rect2>? routeAreas;
    private enum MapDock { Home, LowerRight, UpperRight, UpperLeft, LowerLeft }
    private MapDock mapDock;
    internal void SetRouteObstacles(IReadOnlyList<Rect2>? areas)
    {
        if (ReferenceEquals(routeAreas, areas)) return;
        routeAreas = areas;
        if (areas == null) mapDock = MapDock.Home;
        QueueFit();
    }

    private Vector2 MapPosition(Vector2 viewport)
    {
        var home = ClampPosition(homePosition);
        if (routeAreas == null) return home;
        // Reserve room for the explanation before it arrives. Keep the portrait at the same
        // anchor when short and long messages alternate or the player scrolls the map.
        var space = new Vector2(Mathf.Max(Size.X, portrait.Size.X + DshPetBubble.Gap + DshPetBubble.FullWidth(viewport.X)),
            Mathf.Max(Size.Y, Mathf.Min(viewport.Y * .225f, 247)));
        float right = viewport.X - space.X - 22;
        float bottom = viewport.Y * .887f - space.Y;
        Vector2 At(MapDock dock) => dock switch
        {
            MapDock.LowerRight => ClampPosition(new Vector2(right, bottom).Round()),
            MapDock.UpperRight => ClampPosition(new Vector2(right, viewport.Y * .085f).Round()),
            MapDock.UpperLeft => ClampPosition(new Vector2(20, viewport.Y * .145f).Round()),
            MapDock.LowerLeft => ClampPosition(new Vector2(20, bottom).Round()),
            _ => home
        };
        bool Clear(MapDock dock)
        {
            var bounds = new Rect2(At(dock), dock == MapDock.Home ? Size : space);
            for (int i = 0; i < routeAreas.Count; i++)
                if (bounds.Intersects(routeAreas[i])) return false;
            return true;
        }
        if (!Clear(mapDock))
            mapDock = Clear(MapDock.Home) ? MapDock.Home :
                Clear(MapDock.LowerRight) ? MapDock.LowerRight :
                Clear(MapDock.UpperRight) ? MapDock.UpperRight :
                Clear(MapDock.UpperLeft) ? MapDock.UpperLeft :
                Clear(MapDock.LowerLeft) ? MapDock.LowerLeft : MapDock.Home;
        return At(mapDock);
    }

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
        float side = portrait.CustomMinimumSize.X + DshPetBubble.Gap;
        float width = Mathf.Min(pet.PreferredWidth(viewport.X) + side, viewport.X - 16);
        pet.FitSpeech(viewport.Y, width - side);
        pet.Size = new Vector2(width, pet.GetCombinedMinimumSize().Y);
        Size = pet.Size;
        Position = dragging || popup.Visible ? ClampPosition(Position) : MapPosition(viewport);
        if (!popup.Visible) return;
        float freeBelow = viewport.Y - Position.Y - Size.Y - 14;
        float freeAbove = Position.Y - 14;
        float room = Mathf.Max(freeBelow, freeAbove);
        float chrome = Mathf.Max(100, popup.GetCombinedMinimumSize().Y - (scroll.Visible ? scroll.CustomMinimumSize.Y : 0));
        float limit = Mathf.Clamp(room - chrome, 72, browsing ? 435 : 266);
        scroll.CustomMinimumSize = new(0, scroll.Visible ? Mathf.Clamp(rows.GetCombinedMinimumSize().Y, 28, limit) : 0);
        float targetWidth = Mathf.Max(browsing ? 580 : 504, pet.Size.X - portrait.Size.X - DshPetBubble.Gap);
        popup.Size = new(Mathf.Min(targetWidth, viewport.X - 16), popup.GetCombinedMinimumSize().Y);
        float top = freeBelow >= popup.Size.Y || freeBelow >= freeAbove ? Position.Y + Size.Y + 6 : Position.Y - popup.Size.Y - 6;
        popup.Position = new Vector2(Mathf.Clamp(Position.X + Size.X - popup.Size.X, 8, Math.Max(8, viewport.X - popup.Size.X - 8)),
            Mathf.Clamp(top, 8, Math.Max(8, viewport.Y - popup.Size.Y - 8))) - Position;
    }

    public override void _ExitTree()
    {
        if (GetViewport() is {} viewport) viewport.SizeChanged -= FitViewport;
    }

    public override void _Input(InputEvent e)
    {
        if (!IsVisibleInTree()) return;
#if SPIRE_AUTOPILOT_ANDROID
        if (e is InputEventScreenTouch { Pressed: true } tap && popup.Visible
            && !popup.GetGlobalRect().HasPoint(tap.Position) && !portrait.GetGlobalRect().HasPoint(tap.Position)) CloseMenu();
        if (touchIndex >= 0)
        {
            if (e is InputEventScreenDrag drag && drag.Index == touchIndex)
            {
                moved |= pressPosition.DistanceSquaredTo(drag.Position) >= 144;
                if (moved)
                {
                    CloseMenu();
                    Position = ClampPosition(drag.Position - dragOffset);
                }
            }
            else if (e is InputEventScreenTouch { Pressed: false } end && end.Index == touchIndex)
            {
                touchIndex = -1;
                if (!end.Canceled && !moved && portrait.GetGlobalRect().HasPoint(end.Position)) ToggleMenu();
            }
            else return;
            GetViewport().SetInputAsHandled();
            return;
        }
#endif
        if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right } click && popup.Visible
            && !popup.GetGlobalRect().HasPoint(click.Position) && !portrait.GetGlobalRect().HasPoint(click.Position)) CloseMenu();
        if (!dragging) return;
        if (e is InputEventMouseMotion motionEvent)
        {
            moved |= pressPosition.DistanceSquaredTo(motionEvent.Position) >= 25;
            if (moved)
            {
                CloseMenu();
                mapDock = MapDock.Home;
                homePosition = Position = ClampPosition(motionEvent.Position - dragOffset);
            }
        }
        else if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } release)
        {
            dragging = false;
            pet.Highlight(portrait.GetGlobalRect().HasPoint(release.Position));
            if (moved && routeAreas != null) QueueFit();
            if (!moved && portrait.GetGlobalRect().HasPoint(release.Position)) ToggleMenu();
        }
        else return;
        GetViewport().SetInputAsHandled();
    }

    private void PortraitInput(InputEvent e)
    {
#if SPIRE_AUTOPILOT_ANDROID
        if (touchIndex >= 0) return;
        if (e is InputEventScreenTouch { Pressed: true, Canceled: false } touch)
        {
            dragging = false;
            touchIndex = touch.Index;
            moved = false;
            pressPosition = portrait.GlobalPosition + touch.Position;
            dragOffset = pressPosition - GlobalPosition;
            portrait.AcceptEvent();
            return;
        }
#endif
        if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press) return;
        dragging = true;
        moved = false;
        pressPosition = portrait.GlobalPosition + press.Position;
        dragOffset = pressPosition - GlobalPosition;
        portrait.AcceptEvent();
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
    public void SetUsage(string text) => SetCurrentMetrics(text);

    private static VBoxContainer Stack(int separation)
    {
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass };
        box.AddThemeConstantOverride("separation", separation);
        return box;
    }

    private static Label TextLabel(string text, int size, Color color)
    {
#if SPIRE_AUTOPILOT_ANDROID
        size += 4;
#endif
        var label = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    private static Label Wrapped(string text, int size, Color color)
    {
        var label = TextLabel(text, size, color);
        label.AddThemeConstantOverride("line_spacing", 2);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        return label;
    }

    private static Button SmallButton(string title, Action action)
    {
        var button = new Button { Text = title, MouseDefaultCursorShape = CursorShape.PointingHand, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        AutopilotTheme.GhostButton(button, AutopilotTheme.Model);
        button.CustomMinimumSize = new(140, 54);
        button.AddThemeFontSizeOverride("font_size", 20);
        button.Pressed += action;
        return button;
    }
}
