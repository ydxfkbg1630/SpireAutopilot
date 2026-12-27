using Godot;
namespace SpireAutopilot;
internal static class AutopilotTheme
{
    public static readonly Color Ink = new("#201c29"), Slate = new("#302b38"), Gold = new("#a68b56"), Paper = new("#e9dfc6"), Muted = new("#b0a797"), Amber = new("#d9a44c"), Model = new("#8bb5b3");
    public static readonly Color Soft = new("#d0c5b2");
    public static StyleBoxFlat DecisionCard(Color accent) => new()
    {
        BgColor = new("#2d2834"), BorderColor = new Color(accent, .75f), BorderWidthLeft = 2,
        ContentMarginLeft = 10, ContentMarginRight = 8, ContentMarginTop = 5, ContentMarginBottom = 6,
        CornerRadiusTopRight = 3, CornerRadiusBottomRight = 3
    };
    public static StyleBoxFlat Panel(int padding = 13) => new()
    {
        BgColor = Ink, BorderColor = new Color(Gold, .72f),
        BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
        CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4,
        ContentMarginLeft = padding, ContentMarginRight = padding, ContentMarginTop = padding, ContentMarginBottom = padding
    };
    public static Theme Create()
    {
#if SPIRE_AUTOPILOT_ANDROID
        var theme = new Theme { DefaultFont = new SystemFont { FontNames = new[] { "Noto Sans CJK SC", "Noto Sans SC", "Roboto", "Microsoft YaHei UI", "sans-serif" } }, DefaultFontSize = 18 };
#else
        var theme = new Theme { DefaultFont = new SystemFont { FontNames = new[] { "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Hiragino Sans GB", "Segoe UI" } }, DefaultFontSize = 17 };
#endif
        theme.SetColor("font_color", "Label", Paper); theme.SetColor("font_color", "Button", Paper); theme.SetColor("font_color", "CheckBox", Paper);
        theme.SetStylebox("normal", "Button", ButtonStyle(Slate)); theme.SetStylebox("hover", "Button", ButtonStyle(new Color("#413747"))); theme.SetStylebox("pressed", "Button", ButtonStyle(new Color("#51422f")));
        var field = ButtonStyle(new Color("#302b38"));
        theme.SetStylebox("normal", "OptionButton", field);
        theme.SetStylebox("normal", "LineEdit", field);
        var check = new StyleBoxEmpty { ContentMarginLeft = 4, ContentMarginTop = 3, ContentMarginBottom = 3 };
        theme.SetStylebox("normal", "CheckBox", check);
        theme.SetStylebox("pressed", "CheckBox", check);
        theme.SetStylebox("hover", "CheckBox", ButtonStyle(Slate));
        theme.SetStylebox("hover_pressed", "CheckBox", ButtonStyle(Slate));
        theme.SetStylebox("panel", "TabContainer", new StyleBoxFlat { BgColor = new("#25212b"), ContentMarginLeft = 10, ContentMarginRight = 8, ContentMarginTop = 10, ContentMarginBottom = 8 });
        theme.SetStylebox("tab_selected", "TabContainer", ButtonStyle(new Color("#413747")));
        theme.SetStylebox("tab_unselected", "TabContainer", ButtonStyle(Ink));
        return theme;
    }
    private static StyleBoxFlat ButtonStyle(Color color) => new() { BgColor = color, BorderColor = new Color(Gold, .45f), BorderWidthBottom = 1, ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 6, ContentMarginBottom = 6, CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 };
}
