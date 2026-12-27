using System.Globalization;
using Godot;

namespace SpireAutopilot;

/// <summary>Edits only explicitly changed native solver values; the parent owns scrolling and visibility.</summary>
public partial class SolverParametersPanel : VBoxContainer
{
    private readonly Dictionary<string, object?> dirty = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, object?> values = new Dictionary<string, object?>();
    private IReadOnlyList<SolverParameter> fields = Array.Empty<SolverParameter>();
    private readonly Dictionary<string, Func<object?>> editors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> complexDrafts = new(StringComparer.Ordinal);
    private OptionButton category = null!;
    private LineEdit filter = null!;
    private VBoxContainer fieldHost = null!;
    private Label status = null!;
    private string[] groups = Array.Empty<string>();
    private bool initialized;
    public int FieldCount => fields.Count;
    internal bool HasPending => dirty.Count > 0;

    public override void _Ready()
    {
        if (initialized) return;
        initialized = true; SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 6);
        var tools = new HFlowContainer(); AddChild(tools);
        category = new OptionButton { CustomMinimumSize = new(158, 38) };
        tools.AddChild(category);
        filter = new LineEdit { Name = "SolverSearch", PlaceholderText = "搜索参数或字段", ClearButtonEnabled = true,
            CustomMinimumSize = new(180, 38), SizeFlagsHorizontal = SizeFlags.ExpandFill };
        tools.AddChild(filter);
        var buttons = new HBoxContainer(); AddChild(buttons);
        var reload = new Button { Text = "重新读取", TooltipText = "放弃本页草稿，读取已保存的参数" };
        AutopilotTheme.GhostButton(reload);
        reload.Pressed += Reload; buttons.AddChild(reload);
        var reset = new Button { Text = "恢复默认", TooltipText = "将所有求解器参数恢复为默认值" };
        AutopilotTheme.GhostButton(reset, AutopilotTheme.Gold);
        reset.Pressed += () =>
        {
            try { SolverSettingsAccess.ResetDefaults(); Reload(); SetStatus("已恢复默认，下次搜索生效。", false); }
            catch (Exception ex) { SetStatus("恢复默认：" + ex.Message, true); }
        }; buttons.AddChild(reset);
        status = Wrap("读取参数…");
        status.VerticalAlignment = VerticalAlignment.Center;
        status.AddThemeFontSizeOverride("font_size", 15);
        buttons.AddChild(status);
        buttons.MoveChild(status, 0);
        fieldHost = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        fieldHost.AddThemeConstantOverride("separation", 3);
        AddChild(fieldHost);
        category.ItemSelected += _ => Rebuild(); filter.TextChanged += _ => Rebuild();
        Reload();
    }

    public void Reload()
    {
        if (!initialized) return;
        try
        {
            var loadedFields = SolverSettingsAccess.GetFields();
            var loadedValues = SolverSettingsAccess.ReadValues();
            fields = loadedFields; values = loadedValues; dirty.Clear(); editors.Clear(); complexDrafts.Clear();
            string? selected = category.Selected > 0 && category.Selected - 1 < groups.Length ? groups[category.Selected - 1] : null;
            groups = fields.Select(f => f.Group).Distinct(StringComparer.Ordinal).ToArray();
            category.Clear(); category.AddItem("全部分类");
            foreach (var group in groups) category.AddItem(GroupLabel(group));
            int index = selected == null ? -1 : Array.IndexOf(groups, selected); category.Select(index + 1);
            Rebuild();
        }
        catch (Exception ex) { SetStatus("等待求解器参数：" + ex.Message, true); }
    }

    private void Rebuild()
    {
        editors.Clear();
        foreach (var child in fieldHost.GetChildren()) { fieldHost.RemoveChild(child); child.QueueFree(); }
        string? group = category.Selected > 0 ? groups[category.Selected - 1] : null;
        string query = filter.Text.Trim(); int visible = 0;
        string? heading = null;
        foreach (var field in fields.Where(f => (group == null || f.Group == group) && (query.Length == 0 || f.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))))
        {
            if (group == null && heading != field.Group)
            {
                heading = field.Group;
                fieldHost.AddChild(AutopilotTheme.SectionHeader(GroupLabel(heading)));
            }
            object? value = dirty.TryGetValue(field.Name, out var pending) ? pending : values.GetValueOrDefault(field.Name);
            BuildEditor(fieldHost, field, value);
            visible++;
        }
        if (dirty.Count == 0) SetStatus($"{visible} 项参数", false);
        if (visible == 0) fieldHost.AddChild(Wrap("试试其他关键词或切换到全部分类"));
    }

    private void BuildEditor(VBoxContainer host, SolverParameter field, object? original)
    {
        Type type = Nullable.GetUnderlyingType(field.Type) ?? field.Type;
        bool nullable = Nullable.GetUnderlyingType(field.Type) != null;
        string hint = string.IsNullOrWhiteSpace(field.Description) ? field.Name : field.Description + "\n" + field.Name;
        var row = new HBoxContainer { TooltipText = hint, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        host.AddChild(row);
        if (type != typeof(bool))
        {
            var title = Wrap(field.Label);
            title.VerticalAlignment = VerticalAlignment.Center;
            title.MouseFilter = MouseFilterEnum.Ignore;
            row.AddChild(title);
        }
        CheckBox? custom = null;
        if (nullable)
        {
            custom = new CheckBox { Text = "自定义", ButtonPressed = original != null,
                TooltipText = "勾选后手动设置，取消勾选后由求解器决定", MouseDefaultCursorShape = CursorShape.PointingHand };
            row.AddChild(custom);
        }
        Func<object?> read; Action<bool> editable; Func<object?> complete = () => original;
        if (type == typeof(bool))
        {
            var input = new CheckBox { Text = field.Label, ButtonPressed = original is true, TooltipText = hint,
                AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = SizeFlags.ExpandFill,
                CustomMinimumSize = new(0, 38), MouseDefaultCursorShape = CursorShape.PointingHand };
            row.AddChild(input);
            read = () => input.ButtonPressed; editable = enabled => input.Disabled = !enabled;
            input.Toggled += _ => Mark();
        }
        else if (type.IsEnum)
        {
            var input = new OptionButton { CustomMinimumSize = new(188, 38), TooltipText = hint };
            var options = Enum.GetValues(type).Cast<object>().ToArray();
            foreach (var option in options) input.AddItem(EnumLabel(option.ToString()!));
            int index = original == null ? 0 : Array.FindIndex(options, item => item.Equals(original));
            input.Select(Math.Max(0, index));
            row.AddChild(input);
            AutopilotPanel.BindRow(row, input);
            read = () => options[input.Selected]; editable = enabled => input.Disabled = !enabled;
            input.ItemSelected += _ => Mark();
        }
        else if (Numeric(type))
        {
            var input = new SpinBox
            {
                MinValue = Convert.ToDouble(field.Minimum ?? -1000000000d, CultureInfo.InvariantCulture),
                MaxValue = Convert.ToDouble(field.Maximum ?? 1000000000d, CultureInfo.InvariantCulture),
                Step = Convert.ToDouble(field.Step ?? (type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? .1 : 1), CultureInfo.InvariantCulture),
                Value = original == null ? 0 : Convert.ToDouble(original, CultureInfo.InvariantCulture),
                CustomMinimumSize = new(188, 38), TooltipText = hint
            };
            row.AddChild(input);
            AutopilotPanel.BindRow(row, input);
            read = () => Convert.ChangeType(input.Value, type, CultureInfo.InvariantCulture); editable = enabled => input.Editable = enabled;
            input.ValueChanged += _ => Mark();
        }
        else if (type == typeof(string))
        {
            var input = new LineEdit { Text = original as string ?? "", TooltipText = hint, CustomMinimumSize = new(188, 38) };
            row.AddChild(input);
            AutopilotPanel.BindRow(row, input);
            read = () => input.Text; editable = enabled => input.Editable = enabled;
            input.TextChanged += _ => Mark();
        }
        else
        {
            var input = new TextEdit { Text = complexDrafts.GetValueOrDefault(field.Name) ?? SolverSettingsAccess.FormatComplex(original),
                TooltipText = hint, CustomMinimumSize = new(0, 130), WrapMode = TextEdit.LineWrappingMode.Boundary,
                SizeFlagsHorizontal = SizeFlags.ExpandFill };
            host.AddChild(input);
            read = () => SolverSettingsAccess.ParseComplex(field.Name, input.Text); editable = enabled => input.Editable = enabled;
            input.TextChanged += () => { complexDrafts[field.Name] = input.Text; Mark(); };
        }
        complete = () => custom is { ButtonPressed: false } ? null : read();
        editors[field.Name] = complete;
        if (custom != null) { editable(custom.ButtonPressed); custom.Toggled += enabled => { editable(enabled); Mark(); }; }
        void Mark()
        {
            try
            {
                var changed = complete(); var saved = values.GetValueOrDefault(field.Name);
                bool equal = Equals(changed, saved) || changed != null && saved != null && SolverSettingsAccess.FormatComplex(changed) == SolverSettingsAccess.FormatComplex(saved);
                if (equal) dirty.Remove(field.Name); else dirty[field.Name] = changed;
                SetStatus(dirty.Count > 0 ? $"已修改 {dirty.Count} 项，保存后生效" : "已还原", false);
            }
            catch (Exception ex) { dirty[field.Name] = new PendingInvalid(ex.Message); SetStatus(field.Label + "：" + ex.Message, true); }
        }
    }

    public bool CommitPending()
    {
        if (!initialized) return true;
        try
        {
            foreach (string name in dirty.Keys.ToArray())
                if (editors.TryGetValue(name, out var read)) dirty[name] = read();
            foreach (var pair in dirty) if (pair.Value is PendingInvalid invalid) throw new InvalidOperationException(pair.Key + "：" + invalid.Message);
            if (dirty.Count == 0) { SetStatus("设置已保存", false); return true; }
            int count = dirty.Count; SolverSettingsAccess.Save(new Dictionary<string, object?>(dirty, StringComparer.Ordinal)); Reload();
            SetStatus($"已应用 {count} 项，下次搜索生效。", false); return true;
        }
        catch (Exception ex) { SetStatus("设置校验：" + ex.Message, true); return false; }
    }

    private void SetStatus(string text, bool error) { if (status == null) return; status.Text = text; status.AddThemeColorOverride("font_color", error ? new Color("#ed9999") : AutopilotTheme.Muted); }
    private static Label Wrap(string text) => new() { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = SizeFlags.ExpandFill };
    private static bool Numeric(Type type) => type == typeof(byte) || type == typeof(short) || type == typeof(int) || type == typeof(long) || type == typeof(float) || type == typeof(double) || type == typeof(decimal) || type == typeof(uint) || type == typeof(ulong);
    private static string GroupLabel(string value) => value.ToLowerInvariant() switch { "search" => "搜索与性能", "battle" or "combat" => "战斗与自动执行", "growth" => "成长与遗物", "potion" or "potions" => "药水策略", "display" or "ui" or "overlay" => "界面与显示", "diagnostics" or "logs" => "日志与反馈", "notification" or "notifications" => "通知", _ => value };
    private static string EnumLabel(string value) => value switch { "Low" => "低", "Medium" => "中", "High" => "高", "VeryHigh" => "极高", "Custom" => "自定义", "FollowGame" => "跟随游戏", "Normal" => "普通", "Fast" => "快速", "Instant" => "即时", "OnlyWhenGameInBackground" => "仅游戏位于后台", "Always" => "始终", "Dark" => "深色", "Light" => "浅色", "Disabled" => "关闭", "Smart" => "智能", "RequireAtLeastOne" => "至少使用一瓶", "ProgressionFirst" => "优先推进", "MinimizeHpLoss" => "减少生命损失", _ => value };
    private sealed record PendingInvalid(string Message);
}
