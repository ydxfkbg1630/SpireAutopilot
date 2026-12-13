using Godot;

namespace SpireAutopilot;

public partial class DshPetBubble : HBoxContainer
{
    internal const int BaseSide = 88;
    private static readonly Color BubbleFill = new("#ece8da");
    private static readonly Color BubbleEdge = new("#baa890");
    private static readonly Color BubbleTitle = new("#315963");
    private static readonly Color BubbleInk = new("#252832");
    private static readonly Color BubbleNote = new("#4e5055");
    private static readonly Color BubbleMeta = new("#57514a");
    private DshPetPortrait portrait = null!;
    private Label phaseLabel = null!, decisionLabel = null!, reasonLabel = null!, statusLabel = null!;

    public override void _Ready() => EnsureBuilt();

    public void Render(string motion, string phase, string decision, string reason, string status)
    {
        EnsureBuilt();
        portrait.SelectMotion(motion);
        SetLine(phaseLabel, phase);
        SetLine(decisionLabel, decision);
        SetLine(reasonLabel, reason);
        SetLine(statusLabel, status);
    }

    private void EnsureBuilt()
    {
        if (portrait != null) return;
        Name = "DshPetBubble";
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 9);
        portrait = new DshPetPortrait
        {
            Name = "PetPortrait",
            CustomMinimumSize = new Vector2(BaseSide, BaseSide),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
            TextureFilter = TextureFilterEnum.Linear
        };
        AddChild(portrait);
        var bubble = new MarginContainer
        {
            Name = "PetSpeech",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        bubble.AddThemeConstantOverride("margin_left", 12);
        bubble.AddThemeConstantOverride("margin_right", 12);
        bubble.AddThemeConstantOverride("margin_top", 8);
        bubble.AddThemeConstantOverride("margin_bottom", 9);
        var shape = new StyleBoxFlat { BgColor = BubbleFill, BorderColor = BubbleEdge, CornerDetail = 6 };
        shape.SetBorderWidthAll(1);
        shape.SetCornerRadiusAll(10);
        bubble.Draw += () =>
        {
            bubble.DrawStyleBox(shape, new Rect2(Vector2.Zero, bubble.Size));
            float y = bubble.Size.Y * .5f;
            Vector2[] tail = [new(1, y - 4), new(-7, y + 2), new(1, y + 5)];
            bubble.DrawColoredPolygon(tail, BubbleFill);
            bubble.DrawPolyline(tail, BubbleEdge, 1, true);
        };
        AddChild(bubble);
        var lines = new VBoxContainer { Name = "PetSpeechLines", MouseFilter = MouseFilterEnum.Ignore };
        lines.AddThemeConstantOverride("separation", 3);
        bubble.AddChild(lines);
        phaseLabel = Line(lines, "PetPhase", 14, BubbleTitle);
        decisionLabel = Line(lines, "PetDecision", 18, BubbleInk);
        reasonLabel = Line(lines, "PetReason", 15, BubbleNote);
        statusLabel = Line(lines, "PetStatus", 13, BubbleMeta);
    }

    private static Label Line(VBoxContainer parent, string name, int size, Color color)
    {
        var label = new Label
        {
            Name = name,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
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
