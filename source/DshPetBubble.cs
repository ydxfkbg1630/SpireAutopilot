using Godot;

namespace SpireAutopilot;

public partial class DshPetBubble : BoxContainer
{
    internal const int BaseSide = 88, Gap = 10;

    private static readonly Color Fill = new("#101d2bf8"), Edge = new("#354d60");
    private static readonly Color BaseShadow = new("#02081070"), ActiveShadow = new("#02081099");
    private static readonly Color TitleInk = new("#fff7e4"), BodyInk = new("#d5e4ee"), StatusInk = new("#9cb6ca");
    private static readonly Color ForecastInk = new("#fae2ae"), TextShadow = new("#040b1496");

    private DshPetPortrait portrait = null!;
    private Control portraitSlot = null!;
    internal DshPetPortrait Portrait => portrait;
    private int widthPercent = 100, fontPercent = 100;
    private MarginContainer bubble = null!;
    private VBoxContainer body = null!;
    private ScrollContainer reader = null!;
    private VBoxContainer lines = null!;
    private BoxContainer heading = null!;
    private Label forecastLabel = null!, phaseLabel = null!, decisionLabel = null!, reasonLabel = null!, statusLabel = null!;
    private Label extendedStatus = null!;
    private StyleBoxFlat shape = null!;
    private Control indicator = null!;
    private Color accent = AutopilotTheme.Model;
    private bool pulsing;
    private float pulsePhase;
    private ulong nextPulse;

    internal event Action? LayoutChanged;

    internal float PreferredWidth(float viewportWidth) =>
        Mathf.Round(Mathf.Clamp(viewportWidth * .255f, 372, 448) * widthPercent / 100f);

    internal void SetPortraitSide(float side)
    {
        portraitSlot.CustomMinimumSize = portrait.CustomMinimumSize = new(side, side);
        portrait.Size = portrait.CustomMinimumSize;
    }

    internal Rect2 SpeechBounds => bubble.GetGlobalRect();

    internal void SwimTo(Vector2 offset, float tilt)
    {
        bool wasAway = portrait.Position.LengthSquared() > 144;
        portrait.Position = offset;
        portrait.SwimTilt = tilt;
        if (wasAway != (offset.LengthSquared() > 144)) bubble.QueueRedraw();
    }

    internal void SetTextOptions(int width, int font)
    {
        EnsureBuilt();
        widthPercent = Math.Clamp(width, 70, 180);
        font = Math.Clamp(font, 75, 150);
        if (fontPercent == font) return;
        fontPercent = font;
        void ScaleLine(Label label, int basis) =>
            label.AddThemeFontSizeOverride("font_size", Mathf.RoundToInt(basis * font / 100f));
        ScaleLine(phaseLabel, 15);
        ScaleLine(forecastLabel, 16);
        ScaleLine(decisionLabel, 20);
        ScaleLine(reasonLabel, 17);
        ScaleLine(extendedStatus, 15);
        ScaleLine(statusLabel, 14);
    }

    private static float TextWidth(Label label, string text) => Mathf.Ceil(label.GetThemeFont("font")
        .GetStringSize(text, HorizontalAlignment.Left, -1, label.GetThemeFontSize("font_size")).X);

    internal void FitSpeech(float height, float width)
    {
        // Reserve the scroll bar before wrapping so it cannot make the heading oscillate
        // between two layouts. Use the actual system font including CJK fallbacks.
        float usable = width - 30;
        float inline = usable - reader.GetVScrollBar().GetCombinedMinimumSize().X - 27;
        bool stacked = forecastLabel.Visible && (phaseLabel.Text.Contains('\n') || forecastLabel.Text.Contains('\n')
            || TextWidth(phaseLabel, phaseLabel.Text) + TextWidth(forecastLabel, forecastLabel.Text) > inline);
        heading.Vertical = stacked;
        forecastLabel.SizeFlagsHorizontal = stacked ? SizeFlags.ExpandFill : SizeFlags.ShrinkEnd;
        forecastLabel.AutowrapMode = stacked ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off;
        forecastLabel.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        string status = statusLabel.Visible ? statusLabel.Text : extendedStatus.Text;
        bool extended = status.Contains('\n') || TextWidth(statusLabel, status) > usable - 4;
        SetLine(statusLabel, extended ? "" : status);
        SetLine(extendedStatus, extended ? status : "");
        float content = Mathf.Ceil(lines.GetCombinedMinimumSize().Y);
        float footer = statusLabel.Visible ? statusLabel.GetCombinedMinimumSize().Y + 5 : 0;
        float ideal = Mathf.Max(height * .225f, 180f * fontPercent / 100);
        float limit = Mathf.Max(1, Mathf.Min(ideal, height - 16) - 20 - footer);
        // Keep the decision visible below a stacked heading on short phone screens.
        limit = Mathf.Max(limit, Mathf.Min(height - footer - 36,
            heading.GetCombinedMinimumSize().Y + 5 + decisionLabel.GetLineHeight() * 2 + 3));
        // A little extra height is preferable to a scroll bar hiding just one line.
        if (content <= height - footer - 36 && content <= limit + reasonLabel.GetLineHeight() + 4)
            limit = content;
        if (content > limit)
        {
            float top = heading.GetCombinedMinimumSize().Y;
            FitLines(decisionLabel);
            FitLines(reasonLabel);
            FitLines(extendedStatus);
            void FitLines(Label label)
            {
                if (!label.Visible || top >= limit) return;
                float bottom = top + 5 + label.GetCombinedMinimumSize().Y;
                if (bottom > limit)
                {
                    int spacing = label.GetThemeConstant("line_spacing");
                    float whole = top;
                    for (int i = 0; i < label.GetLineCount(); i++)
                    {
                        float next = whole + (i == 0 ? 5 : spacing) + label.GetLineHeight(i);
                        if (next > limit) break;
                        whole = next;
                    }
                    if (whole > 0) limit = whole;
                }
                top = bottom;
            }
        }
        var target = new Vector2(0, Mathf.Min(content, limit));
        if (reader.CustomMinimumSize != target) reader.CustomMinimumSize = target;
        reader.MouseFilter = content > limit ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
    }

    internal void SetForecast(string text)
    {
        EnsureBuilt();
        if (forecastLabel.Text == text) return;
        SetLine(forecastLabel, text);
        LayoutChanged?.Invoke();
    }

    internal void Highlight(bool active)
    {
        EnsureBuilt();
        shape.BorderColor = active ? AutopilotTheme.Rim : Edge;
        shape.ShadowColor = active ? ActiveShadow : BaseShadow;
        shape.ShadowSize = 8;
        bubble.QueueRedraw();
    }

    public override void _Ready() => EnsureBuilt();

    public override void _Process(double delta)
    {
        if (!pulsing || !IsVisibleInTree()) return;
        ulong now = Time.GetTicksMsec();
        if (now < nextPulse) return;
        nextPulse = now + 50;
        pulsePhase = (now % 2600) * (Mathf.Tau / 2600f);
        indicator.QueueRedraw();
    }

    public void Render(string motion, string phase, string decision, string reason, string status)
    {
        EnsureBuilt();
        portrait.SelectMotion(motion);
        var tint = motion == "paused" ? AutopilotTheme.Muted :
            motion is "thinking" or "solving" ? AutopilotTheme.Amber : AutopilotTheme.Model;
        bool shouldPulse = motion is "thinking" or "solving";
        if (shouldPulse != pulsing)
        {
            pulsing = shouldPulse;
            SetProcess(pulsing);
            if (!pulsing)
            {
                pulsePhase = 0f;
                indicator.QueueRedraw();
                bubble.QueueRedraw();
            }
        }
        if (tint != accent)
        {
            accent = tint;
            indicator.QueueRedraw();
            bubble.QueueRedraw();
            phaseLabel.AddThemeColorOverride("font_color", pulsing ? accent : StatusInk);
        }
        bool sameAction = phaseLabel.Text == phase && decisionLabel.Text == decision;
        bool statusChanged = (statusLabel.Visible ? statusLabel.Text : extendedStatus.Text) != status;
        if (sameAction && reasonLabel.Text == reason && !statusChanged) return;
        if (!sameAction) reader.ScrollVertical = 0;
        SetLine(phaseLabel, phase);
        SetLine(decisionLabel, decision);
        SetLine(reasonLabel, reason);
        if (statusChanged)
        {
            bool extended = status.Contains('\n') || TextWidth(statusLabel, status) > bubble.Size.X - 34;
            SetLine(statusLabel, extended ? "" : status);
            SetLine(extendedStatus, extended ? status : "");
        }
        bubble.QueueRedraw();
        LayoutChanged?.Invoke();
    }

    private void EnsureBuilt()
    {
        if (portrait != null) return;
        Name = "DshPetBubble";
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", Gap);
        SetProcess(false);

        portraitSlot = new Control
        {
            Name = "PetAnchor",
            CustomMinimumSize = new(BaseSide, BaseSide),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkBegin,
            MouseFilter = MouseFilterEnum.Ignore
        };
        AddChild(portraitSlot);
        portrait = new DshPetPortrait
        {
            Name = "PetPortrait",
            Size = new Vector2(BaseSide, BaseSide),
            CustomMinimumSize = new Vector2(BaseSide, BaseSide),
            SizeFlagsVertical = SizeFlags.ShrinkBegin,
            MouseFilter = MouseFilterEnum.Ignore,
            TextureFilter = TextureFilterEnum.Linear
        };
        portraitSlot.AddChild(portrait);

        bubble = new MarginContainer
        {
            Name = "PetSpeech",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        bubble.AddThemeConstantOverride("margin_left", 15);
        bubble.AddThemeConstantOverride("margin_right", 15);
        bubble.AddThemeConstantOverride("margin_top", 10);
        bubble.AddThemeConstantOverride("margin_bottom", 10);

        shape = new StyleBoxFlat
        {
            BgColor = Fill,
            BorderColor = Edge,
            CornerDetail = 12,
            AntiAliasing = true,
            AntiAliasingSize = 1f,
            ShadowColor = BaseShadow,
            ShadowSize = 8,
            ShadowOffset = new(0, 3)
        };
        shape.SetBorderWidthAll(1);
        shape.SetCornerRadiusAll(12);

        bubble.Draw += DrawBubbleChrome;
        portrait.Resized += bubble.QueueRedraw;
        bubble.ItemRectChanged += bubble.QueueRedraw;
        AddChild(bubble);

        body = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        body.AddThemeConstantOverride("separation", 5);
        body.Resized += bubble.QueueRedraw;
        bubble.AddChild(body);

        reader = new ScrollContainer
        {
            Name = "PetReader",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            MouseFilter = MouseFilterEnum.Ignore
        };
        body.AddChild(reader);

        lines = new VBoxContainer
        {
            Name = "PetSpeechLines",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        lines.AddThemeConstantOverride("separation", 5);
        reader.AddChild(lines);
        lines.MinimumSizeChanged += () => LayoutChanged?.Invoke();

        heading = new BoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        heading.AddThemeConstantOverride("separation", 8);
        heading.Resized += bubble.QueueRedraw;
        lines.AddChild(heading);

        var stage = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stage.AddThemeConstantOverride("separation", 7);
        heading.AddChild(stage);

        indicator = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            CustomMinimumSize = new(8, 8),
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        indicator.Draw += DrawPearlIndicator;
        stage.AddChild(indicator);

        phaseLabel = Line(stage, "PetPhase", 15, StatusInk);
        phaseLabel.VerticalAlignment = VerticalAlignment.Center;

        forecastLabel = Line(heading, "PetForecast", 16, ForecastInk, bold: true);
        forecastLabel.HorizontalAlignment = HorizontalAlignment.Center;
        heading.MinimumSizeChanged += () => LayoutChanged?.Invoke();

        decisionLabel = Line(lines, "PetDecision", 20, TitleInk, bold: true);
        reasonLabel = Line(lines, "PetReason", 17, BodyInk);
        extendedStatus = Line(lines, "PetMessage", 15, StatusInk);

        statusLabel = Line(body, "PetStatus", 14, StatusInk);
        statusLabel.MinimumSizeChanged += () => LayoutChanged?.Invoke();
    }

    private void DrawPearlIndicator()
    {
        var center = (indicator.Size * .5f).Round();
        float alpha = pulsing ? .42f + .58f * (.5f + .5f * Mathf.Sin(pulsePhase)) : .82f;
        indicator.DrawCircle(center, 2.8f, new Color(accent, alpha), true, -1f, true);
    }

    private void DrawBubbleChrome()
    {
        var size = bubble.Size;
        if (size.X < 28f || size.Y < 24f) return;

        bubble.DrawStyleBox(shape, new Rect2(Vector2.Zero, size));
        if (portrait.Position.LengthSquared() > 144) return;

        if (Vertical)
        {
            float x = Mathf.Clamp(portrait.Size.X * .5f, 19, size.X - 19);
            bubble.DrawColoredPolygon([new(x - 7, 1), new(x, -7), new(x + 7, 1)], Fill);
            bubble.DrawPolyline([new(x - 7, 0), new(x, -7), new(x + 7, 0)], shape.BorderColor, 1f, true);
            return;
        }

        // 无缝指向左侧大肥鱼的简洁尖尾（距圆角留足安全余量，零多余装饰）
        float maxY = Mathf.Max(19f, size.Y - 19f);
        float y = Mathf.Clamp(portrait.Size.Y * .5f - bubble.Position.Y, 19f, maxY);
        Vector2[] tailFill = [new(1.5f, y - 6.5f), new(-3.2f, y - 3.0f), new(-7.6f, y), new(-3.2f, y + 3.0f), new(1.5f, y + 6.5f)];
        Vector2[] tailEdge = [new(0.5f, y - 6.5f), new(-3.2f, y - 3.0f), new(-7.6f, y), new(-3.2f, y + 3.0f), new(0.5f, y + 6.5f)];
        bubble.DrawColoredPolygon(tailFill, Fill);
        bubble.DrawPolyline(tailEdge, shape.BorderColor, 1f, true);
    }

    private static Label Line(BoxContainer parent, string name, int size, Color color, bool bold = false)
    {
#if SPIRE_AUTOPILOT_ANDROID
        size += 5;
#endif
        var label = new Label
        {
            Name = name,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        label.AddThemeFontOverride("font", bold ? AutopilotTheme.BoldFont : AutopilotTheme.RegularFont);
        label.AddThemeConstantOverride("line_spacing", 3);
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", TextShadow);
        label.AddThemeConstantOverride("shadow_offset_x", 0);
        label.AddThemeConstantOverride("shadow_offset_y", 1);
        parent.AddChild(label);
        return label;
    }

    private static void SetLine(Label line, string text)
    {
        if (line.Text != text) line.Text = text;
        bool visible = !string.IsNullOrWhiteSpace(text);
        if (line.Visible != visible) line.Visible = visible;
    }
}
