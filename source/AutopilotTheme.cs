using Godot;

namespace SpireAutopilot;

internal static class AutopilotTheme
{
    public static readonly Color Ink = new("#122031"), Slate = new("#1d3042"), Gold = new("#e2c286");
    public static readonly Color Paper = new("#f3ede0"), Muted = new("#adbfcb"), Soft = new("#d5e4ee");
    public static readonly Color Amber = Gold, Model = new("#7de6cf");

    public static readonly Color Abyss = new("#0c1623"), Surface = new("#162639"), Rim = new("#4c6d86");

    private static readonly Color Inset = Abyss, Edge = new("#2a4156"), Hover = new("#22384d");
    private static readonly Color Active = new("#193a45"), Disabled = new("#657d92");
    private static readonly string[] FontStack = ["Noto Sans CJK SC", "Noto Sans SC", "Roboto", "Microsoft YaHei UI", "sans-serif"];

    private static SystemFont? regularFont, boldFont;

    public static Font RegularFont => regularFont ??= CreateFont(400);
    public static Font BoldFont => boldFont ??= CreateFont(600);

    private static SystemFont CreateFont(int weight) => new()
    {
        FontNames = FontStack,
        FontWeight = weight
    };

    private static StyleBoxFlat Box(Color fill, int radius, int x, int y, Color? border = null, int borderWidth = 1)
    {
        var box = new StyleBoxFlat
        {
            BgColor = fill,
            ContentMarginLeft = x,
            ContentMarginRight = x,
            ContentMarginTop = y,
            ContentMarginBottom = y,
            CornerDetail = 10,
            AntiAliasing = true,
            AntiAliasingSize = 1f
        };
        box.SetCornerRadiusAll(radius);
        if (border is Color line && borderWidth > 0)
        {
            box.BorderColor = line;
            box.SetBorderWidthAll(borderWidth);
        }
        return box;
    }

    private static StyleBoxFlat FocusRing(Color color, int radius = 8)
    {
        var ring = Box(Colors.Transparent, radius, 0, 0, new Color(color, .88f), 2);
        ring.DrawCenter = false;
        ring.SetExpandMarginAll(1f);
        return ring;
    }

    private static ImageTexture? SvgTexture(string svg)
    {
        using var image = new Image();
        return image.LoadSvgFromString(svg) == Error.Ok ? ImageTexture.CreateFromImage(image) : null;
    }

    public static StyleBoxFlat Panel(int padding = 14)
    {
        if (padding < 10) return ComposerFrame(padding);
        var panel = Box(new Color("#111d2bf5"), 12, padding, padding, new Color("#2a4156"));
        panel.ShadowColor = new("#02081088");
        panel.ShadowSize = 12;
        panel.ShadowOffset = new(0, 4);
        return panel;
    }

    public static StyleBoxFlat ComposerFrame(int padding = 8)
    {
        var frame = Box(new Color("#0d1826f2"), 9, padding, padding, new Color("#395872"));
        frame.ShadowColor = new("#040a1452");
        frame.ShadowSize = 4;
        frame.ShadowOffset = new(0, 2);
        return frame;
    }

    public static StyleBoxFlat ChatBubble(bool fromUser, Color? accent = null)
    {
        Color tint = accent ?? (fromUser ? Gold : Model);
        Color fill = fromUser ? new Color(Slate.Lerp(tint, .08f), .93f) : new Color(Ink.Lerp(tint, .075f), .94f);
        var bubble = Box(fill, 11, 13, 9);
        if (fromUser) bubble.CornerRadiusBottomRight = 4;
        else bubble.CornerRadiusBottomLeft = 4;
        bubble.ShadowColor = new("#040a1450");
        bubble.ShadowSize = 0;
        bubble.ShadowOffset = new(0, 2);
        return bubble;
    }

    public static StyleBoxFlat MenuItemHover(Color? accent = null)
    {
        Color fill = accent is Color tint ? Hover.Lerp(tint, .08f) : Hover;
        return Box(new Color(fill, .92f), 6, 10, 6);
    }

    public static StyleBoxFlat MenuSurface(int padding = 6)
    {
        var menu = Box(new Color("#111d2bf7"), 10, padding, padding, new Color("#2e475e"));
        menu.ShadowColor = new("#02081096");
        menu.ShadowSize = 10;
        menu.ShadowOffset = new(0, 4);
        return menu;
    }

    public static void Primary(Button button)
    {
        button.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        button.AddThemeFontOverride("font", BoldFont);

        button.AddThemeStyleboxOverride("normal", Box(new("#6fd6bf"), 7, 12, 7));
        button.AddThemeStyleboxOverride("hover", Box(new("#86e4cf"), 7, 12, 7));
        button.AddThemeStyleboxOverride("pressed", Box(new("#55b5a0"), 7, 12, 7));
        button.AddThemeStyleboxOverride("hover_pressed", Box(new("#55b5a0"), 7, 12, 7));
        button.AddThemeStyleboxOverride("disabled", Box(new("#223847"), 7, 12, 7));
        button.AddThemeStyleboxOverride("focus", FocusRing(Model, 7));

        var ink = new Color("#0a1a24");
        foreach (var key in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_hover_pressed_color", "font_focus_color" })
            button.AddThemeColorOverride(key, ink);
        button.AddThemeColorOverride("font_disabled_color", new("#6e899c"));
    }

    public static void GhostButton(Button button, Color? hoverText = null)
    {
        button.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        var idle = Box(Colors.Transparent, 7, 9, 5);
        var hover = Box(new Color(Hover, .72f), 7, 9, 5, new Color("#557891", .48f));
        var pressed = Box(new Color(Active, .88f), 7, 9, 5, new Color(Model, .68f));

        button.AddThemeStyleboxOverride("normal", idle);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", pressed);
        button.AddThemeStyleboxOverride("hover_pressed", pressed);
        button.AddThemeStyleboxOverride("disabled", idle);
        button.AddThemeStyleboxOverride("focus", FocusRing(Model, 7));

        Color activeText = hoverText ?? Paper;
        button.AddThemeColorOverride("font_color", Soft);
        button.AddThemeColorOverride("font_hover_color", activeText);
        button.AddThemeColorOverride("font_pressed_color", Model);
        button.AddThemeColorOverride("font_hover_pressed_color", Model);
        button.AddThemeColorOverride("font_focus_color", Paper);
        button.AddThemeColorOverride("font_disabled_color", Disabled);
    }

    public static HSeparator Divider(Color? color = null)
    {
        var line = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        line.AddThemeStyleboxOverride("separator", new StyleBoxLine
        {
            Color = color ?? new Color("#335068"),
            Thickness = 1,
            ContentMarginTop = 3,
            ContentMarginBottom = 3
        });
        return line;
    }

    public static HBoxContainer SectionHeader(string title)
    {
        var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        var heading = new Label { Text = title, MouseFilter = Control.MouseFilterEnum.Ignore };
        heading.AddThemeFontOverride("font", BoldFont);
        heading.AddThemeFontSizeOverride("font_size", 16);
        heading.AddThemeColorOverride("font_color", Muted);
        heading.AddThemeStyleboxOverride("normal", new StyleBoxEmpty
        {
            ContentMarginTop = 10, ContentMarginBottom = 3, ContentMarginLeft = 6
        });
        row.AddChild(heading);
        return row;
    }

    public static StyleBoxFlat RowHover() => Box(new Color("#22384dc8"), 6, 6, 4);

    private static Theme? shared;
    public static Theme Create() => shared ??= BuildTheme();

    private static Theme BuildTheme()
    {
        var theme = new Theme
        {
            DefaultFont = RegularFont,
#if SPIRE_AUTOPILOT_ANDROID
            // Configure the shared theme before any window is measured.
            DefaultFontSize = 21
#else
            DefaultFontSize = 18
#endif
        };

        theme.SetColor("font_color", "Label", Paper);
        theme.SetColor("font_shadow_color", "Label", new Color("#040b1478"));
        theme.SetConstant("shadow_offset_x", "Label", 0);
        theme.SetConstant("shadow_offset_y", "Label", 1);
        theme.SetConstant("shadow_outline_size", "Label", 1);
        theme.SetConstant("line_spacing", "Label", 3);

        var focus = FocusRing(Model, 8);

        theme.SetColor("default_color", "RichTextLabel", Soft);
        theme.SetColor("font_shadow_color", "RichTextLabel", new Color("#040b1470"));
        theme.SetColor("selection_color", "RichTextLabel", new Color("#295c68b8"));
        theme.SetConstant("line_separation", "RichTextLabel", 4);
        theme.SetConstant("shadow_offset_x", "RichTextLabel", 0);
        theme.SetConstant("shadow_offset_y", "RichTextLabel", 1);
        theme.SetStylebox("normal", "RichTextLabel", new StyleBoxEmpty());
        theme.SetStylebox("focus", "RichTextLabel", focus);

        var buttonNormal = Box(Slate, 7, 11, 6);
        var optionNormal = Box(new Color("#1a2c3d"), 7, 11, 6, Edge);
        var hover = Box(Hover, 7, 11, 6, Rim);
        var pressed = Box(Active, 8, 11, 6, Model);
        var muted = Box(new Color("#0e1927"), 8, 11, 6, new Color(Edge, .55f));

        foreach (var type in new[] { "Button", "OptionButton", "CheckBox" })
        {
            theme.SetColor("font_color", type, Paper);
            theme.SetColor("font_hover_color", type, Colors.White);
            theme.SetColor("font_pressed_color", type, Model);
            theme.SetColor("font_hover_pressed_color", type, Model);
            theme.SetColor("font_focus_color", type, Paper);
            theme.SetColor("font_disabled_color", type, Disabled);
            theme.SetStylebox("focus", type, focus);
            theme.SetConstant("h_separation", type, 8);
            if (type == "CheckBox")
            {
                theme.SetColor("font_pressed_color", type, Paper);
                theme.SetColor("font_hover_pressed_color", type, Colors.White);
                continue;
            }
            theme.SetStylebox("normal", type, type == "Button" ? buttonNormal : optionNormal);
            theme.SetStylebox("hover", type, hover);
            theme.SetStylebox("pressed", type, pressed);
            theme.SetStylebox("hover_pressed", type, pressed);
            theme.SetStylebox("disabled", type, muted);
        }

        if (SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="14" height="14"><path d="M3.2 5.2L7 9l3.8-3.8" fill="none" stroke="#d5e4ee" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>""") is ImageTexture arrow)
            theme.SetIcon("arrow", "OptionButton", arrow);

        var check = Box(Colors.Transparent, 7, 6, 4);
        var checkHover = RowHover();
        foreach (var type in new[] { "CheckBox" })
        {
            foreach (var state in new[] { "normal", "pressed", "disabled" }) theme.SetStylebox(state, type, check);
            foreach (var state in new[] { "hover", "hover_pressed" }) theme.SetStylebox(state, type, checkHover);
        }

        // Crisp deep-sea checkbox and radio icons with clear contrast on dark surfaces.
        var checkedTex = SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><rect x="1.5" y="1.5" width="17" height="17" rx="4.5" fill="#7de6cf" stroke="#b9f6e8" stroke-width="1.4"/><path d="M5.6 10.2l2.9 2.9 5.9-6.1" fill="none" stroke="#0b1f29" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"/></svg>""");
        var uncheckedTex = SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><rect x="1.5" y="1.5" width="17" height="17" rx="4.5" fill="#0d1826" stroke="#7090aa" stroke-width="1.5"/><line x1="5" y1="3" x2="15" y2="3" stroke="#b9e2eb" stroke-opacity="0.22" stroke-width="1"/></svg>""");
        var checkedDisTex = SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><rect x="1.5" y="1.5" width="17" height="17" rx="4.5" fill="#2c4957" stroke="#476678" stroke-width="1.4"/><path d="M5.6 10.2l2.9 2.9 5.9-6.1" fill="none" stroke="#7d9bad" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"/></svg>""");
        var uncheckedDisTex = SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><rect x="1.5" y="1.5" width="17" height="17" rx="4.5" fill="#0d1724" stroke="#3c5468" stroke-width="1.4"/></svg>""");
        var radioCheckedTex = SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><circle cx="10" cy="10" r="8.2" fill="#0d1826" stroke="#7de6cf" stroke-width="1.6"/><circle cx="10" cy="10" r="4.3" fill="#7de6cf"/><circle cx="8.6" cy="8.5" r="1.2" fill="#f3ede0" fill-opacity="0.82"/></svg>""");
        var radioUncheckedTex = SvgTexture("""<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><circle cx="10" cy="10" r="8.2" fill="#0d1826" stroke="#6f8fa8" stroke-width="1.5"/></svg>""");

        if (checkedTex != null) theme.SetIcon("checked", "CheckBox", checkedTex);
        if (uncheckedTex != null) theme.SetIcon("unchecked", "CheckBox", uncheckedTex);
        if (checkedDisTex != null) theme.SetIcon("checked_disabled", "CheckBox", checkedDisTex);
        if (uncheckedDisTex != null) theme.SetIcon("unchecked_disabled", "CheckBox", uncheckedDisTex);
        if (radioCheckedTex != null) theme.SetIcon("radio_checked", "CheckBox", radioCheckedTex);
        if (radioUncheckedTex != null) theme.SetIcon("radio_unchecked", "CheckBox", radioUncheckedTex);


        var inputNormal = Box(Inset, 8, 10, 7, new Color("#36526b"));
        var inputFocus = FocusRing(Model, 8);
        var inputReadOnly = Box(new Color("#0f1b29"), 8, 10, 7, new Color(Edge, .55f));
        foreach (var type in new[] { "LineEdit", "TextEdit" })
        {
            theme.SetStylebox("normal", type, inputNormal);
            theme.SetStylebox("focus", type, inputFocus);
            theme.SetStylebox("read_only", type, inputReadOnly);
            theme.SetColor("font_color", type, Paper);
            theme.SetColor("font_placeholder_color", type, Muted);
            theme.SetColor("caret_color", type, Model);
            theme.SetColor("selection_color", type, new Color("#295c68cc"));
            theme.SetColor("font_selected_color", type, Colors.White);
            theme.SetConstant("caret_width", type, 2);
        }
        theme.SetColor("font_uneditable_color", "LineEdit", Muted);
        theme.SetColor("font_readonly_color", "TextEdit", Muted);
        theme.SetConstant("line_spacing", "TextEdit", 4);

        theme.SetStylebox("panel", "PopupMenu", MenuSurface(8));
        theme.SetStylebox("hover", "PopupMenu", MenuItemHover(Model));
        theme.SetStylebox("separator", "PopupMenu", new StyleBoxLine { Color = new Color("#2e4860"), Thickness = 1 });
        theme.SetColor("font_color", "PopupMenu", Paper);
        theme.SetColor("font_hover_color", "PopupMenu", Model);
        theme.SetColor("font_disabled_color", "PopupMenu", Disabled);
        theme.SetColor("font_accelerator_color", "PopupMenu", Gold);
        theme.SetColor("font_separator_color", "PopupMenu", Gold);
        theme.SetConstant("v_separation", "PopupMenu", 8);
        theme.SetConstant("h_separation", "PopupMenu", 8);
        if (checkedTex != null) theme.SetIcon("checked", "PopupMenu", checkedTex);
        if (uncheckedTex != null) theme.SetIcon("unchecked", "PopupMenu", uncheckedTex);
        if (radioCheckedTex != null) theme.SetIcon("radio_checked", "PopupMenu", radioCheckedTex);
        if (radioUncheckedTex != null) theme.SetIcon("radio_unchecked", "PopupMenu", radioUncheckedTex);

        var tabSelected = Box(Colors.Transparent, 0, 23, 9, Model);
        tabSelected.SetBorderWidthAll(0);
        tabSelected.BorderWidthBottom = 2;
        var tabUnselected = Box(Colors.Transparent, 0, 23, 9);
        var tabHovered = Box(new Color(Hover, .6f), 6, 23, 9);
        var tabPanel = Box(Colors.Transparent, 0, 0, 10, Edge);
        tabPanel.SetBorderWidthAll(0);
        tabPanel.BorderWidthTop = 1;
        theme.SetStylebox("panel", "TabContainer", tabPanel);
        theme.SetStylebox("tabbar_background", "TabContainer", new StyleBoxEmpty());
        foreach (var type in new[] { "TabContainer", "TabBar" })
        {
            theme.SetStylebox("tab_selected", type, tabSelected);
            theme.SetStylebox("tab_unselected", type, tabUnselected);
            theme.SetStylebox("tab_hovered", type, tabHovered);
            theme.SetStylebox("tab_focus", type, new StyleBoxEmpty());
            theme.SetColor("font_selected_color", type, Model);
            theme.SetColor("font_hovered_color", type, Paper);
            theme.SetColor("font_unselected_color", type, Muted);
            theme.SetColor("font_disabled_color", type, Disabled);
        }

        var tooltipPanel = Box(new Color("#0f1c2df5"), 9, 10, 7, new Color("#557892"));
        tooltipPanel.ShadowColor = new("#030811a8");
        tooltipPanel.ShadowSize = 10;
        tooltipPanel.ShadowOffset = new(0, 4);
        theme.SetStylebox("panel", "TooltipPanel", tooltipPanel);
        theme.SetColor("font_color", "TooltipLabel", Paper);
        theme.SetColor("font_shadow_color", "TooltipLabel", new Color("#040a1480"));

        theme.SetStylebox("separator", "HSeparator", new StyleBoxLine { Color = new Color("#2f4b63"), Thickness = 1 });
        theme.SetStylebox("separator", "VSeparator", new StyleBoxLine { Color = new Color("#2f4b63"), Thickness = 1, Vertical = true });

        foreach (var type in new[] { "VScrollBar", "HScrollBar" })
        {
            var track = Box(new Color("#0b152199"), 5, 4, 4);
            theme.SetStylebox("scroll", type, track);
            theme.SetStylebox("scroll_focus", type, track);
            theme.SetStylebox("grabber", type, Box(new("#46647d"), 5, 4, 4));
            theme.SetStylebox("grabber_highlight", type, Box(new("#69ada9"), 5, 4, 4));
            theme.SetStylebox("grabber_pressed", type, Box(Model, 5, 4, 4));
        }

        return theme;
    }
}
