using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private const string WindowLayoutPath = "user://spire_autopilot_window.cfg";
    private const int MousePointer = -1;
    private static readonly Vector2 WindowMargin = new(16, 16);
    private static readonly Vector2 WindowMinimum = new(510, 420);
    private static readonly Vector2 WindowMaximum = new(652, 730);
    private Vector2 windowAnchor = new(.5f, .5f);
    private Vector2 windowDragOffset;
    private int? windowPointer;
    private bool windowMoved;

    private void BindWindowDrag(Control header)
    {
        header.Name = "SettingsDragHandle";
        header.MouseFilter = Control.MouseFilterEnum.Stop;
        header.MouseDefaultCursorShape = Control.CursorShape.Move;
        header.TooltipText = "拖动标题栏移动设置窗";
        header.GuiInput += input =>
        {
            if (windowPointer.HasValue) return;
            // GUI coordinates are relative to the header, including the small-screen scale.
            Vector2 local;
            switch (input)
            {
                case InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true, Canceled: false } mouse:
                    windowPointer = MousePointer;
                    local = mouse.Position;
                    break;
                case InputEventScreenTouch { Pressed: true, Canceled: false } touch when !Input.EmulateMouseFromTouch:
                    windowPointer = touch.Index;
                    local = touch.Position;
                    break;
                default: return;
            }
            windowDragOffset = header.GetGlobalTransform() * local - body.Position;
            header.AcceptEvent();
        };
        body.VisibilityChanged += () => { if (!body.IsVisibleInTree()) EndWindowDrag(); };
        using var layout = new ConfigFile();
        if (!Godot.FileAccess.FileExists(WindowLayoutPath) || layout.Load(WindowLayoutPath) != Error.Ok) return;
        using var saved = layout.GetValue("settings", "anchor", windowAnchor);
        if (saved.VariantType != Variant.Type.Vector2) return;
        var anchor = saved.AsVector2();
        if (anchor.IsFinite()) windowAnchor = anchor.Clamp(Vector2.Zero, Vector2.One);
    }

    private bool settingsFitQueued;

    private void QueueSettingsFit()
    {
        // A launcher can enlarge controls after the window has already opened.
        // Wait for the container to finish measuring, then fit once for the whole change.
        if (settingsFitQueued || !body.IsVisibleInTree()) return;
        settingsFitQueued = true;
        Callable.From(() =>
        {
            settingsFitQueued = false;
            if (GodotObject.IsInstanceValid(body) && body.IsVisibleInTree()) FitSettings();
        }).CallDeferred();
    }

    private void FitSettings()
    {
        var viewport = GetViewport().GetVisibleRect().Size;
        if (viewport.X <= 0 || viewport.Y <= 0) return;
        var available = (viewport - WindowMargin * 2).Max(Vector2.One);
        var minimum = body.GetCombinedMinimumSize().Max(WindowMinimum);
        float scale = Math.Min(1.45f, Math.Min(available.X / minimum.X, available.Y / minimum.Y));
        var size = (available / scale).Floor().Min(WindowMaximum).Max(minimum);
        if (body.Scale != Vector2.One * scale || body.Size != size) EndWindowDrag();
        body.Scale = Vector2.One * scale;
        body.Size = size;
        body.Position = WindowMargin + (WindowTravel() * windowAnchor).Round();
    }

    private Vector2 WindowTravel() =>
        (GetViewport().GetVisibleRect().Size - WindowMargin * 2 - body.Size * body.Scale).Max(Vector2.Zero).Floor();

    private bool HandleWindowDrag(InputEvent input)
    {
        if (windowPointer is not int pointer) return false;
        Vector2 position;
        switch (input)
        {
            case InputEventMouseMotion motion when pointer == MousePointer:
                if ((motion.ButtonMask & MouseButtonMask.Left) == 0) { EndWindowDrag(); return false; }
                position = motion.Position;
                break;
            case InputEventScreenDrag drag when pointer == drag.Index:
                position = drag.Position;
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } when pointer == MousePointer:
            case InputEventScreenTouch { Pressed: false } touch when pointer == touch.Index:
                EndWindowDrag();
                GetViewport().SetInputAsHandled();
                return true;
            default: return false;
        }

        var travel = WindowTravel();
        var offset = (GetFinalTransform().AffineInverse() * position - windowDragOffset - WindowMargin)
            .Round().Clamp(Vector2.Zero, travel);
        if (body.Position != WindowMargin + offset)
        {
            body.Position = WindowMargin + offset;
            // Keep the old preference on an axis that currently has no room to move.
            if (travel.X > 0) windowAnchor.X = offset.X / travel.X;
            if (travel.Y > 0) windowAnchor.Y = offset.Y / travel.Y;
            windowMoved = true;
        }
        GetViewport().SetInputAsHandled();
        return true;
    }

    private void EndWindowDrag()
    {
        windowPointer = null;
        if (!windowMoved) return;
        windowMoved = false;
        using var layout = new ConfigFile();
        layout.SetValue("settings", "anchor", windowAnchor);
        var result = layout.Save(WindowLayoutPath);
        if (result != Error.Ok) GD.PushWarning($"[SpireAutopilot] 保存设置窗位置失败：{result}");
    }

    public override void _Notification(int what)
    {
        if (what == NotificationWMWindowFocusOut || what == NotificationApplicationFocusOut || what == NotificationApplicationPaused)
        {
            EndWindowDrag();
            if (recording != null || recognizing) StopVoice();
        }
    }
}
