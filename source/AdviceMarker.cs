using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace SpireAutopilot;

internal partial class AdviceMarker : Node2D
{
    internal static readonly Color Gold = new("#ffda79"), Jade = new("#81f1dd"), Ink = new("#251f31df");
    private Func<Control?> resolve = null!;
    private Control? target;
    private Rect2 frame;
    private double refresh;
    private bool enemy, point;
    private double pulseTime;

    internal static AdviceMarker Attach(Node screen, Func<Control?> resolve, bool enemy = false, bool point = false)
    {
        var mark = new AdviceMarker { Name = enemy ? "SpireEnemyMarker" : "SpireAdviceMarker", enemy = enemy, point = point, ZIndex = 100, resolve = resolve };
        screen.AddChild(mark, false, InternalMode.Back);
        return mark;
    }

    public override void _Process(double delta)
    {
        if (ActiveScreenContext.Instance.GetCurrentScreen() != GetParent()) { Hide(); return; }
        refresh -= delta;
        if (refresh <= 0)
        {
            target = resolve();
            refresh = target == null ? .15 : .05;
        }
        if (target == null || !IsInstanceValid(target) || !target.IsVisibleInTree() || target.IsQueuedForDeletion())
        { Hide(); return; }
        var local = GetGlobalTransformWithCanvas().AffineInverse() * target.GetGlobalTransformWithCanvas();
        var bounds = local * new Rect2(Vector2.Zero, target.Size);
        if (!bounds.HasArea() || !bounds.IsFinite()) { Hide(); return; }
        Show();
        pulseTime += delta;
        if (frame.IsEqualApprox(bounds) && pulseTime < .04) return;
        pulseTime = 0;
        frame = bounds;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (!frame.HasArea()) return;
        float wave = .5f + .5f * Mathf.Sin(Time.GetTicksMsec() * .004f);
        var accent = enemy ? new Color("#ff674d") : new Color("#ffda53");
        var box = frame.Grow(5);
        DrawRect(box, new Color(accent, .04f + .05f * wave));
        DrawRect(box, Ink, false, 5f, true);
        DrawRect(box, new Color(accent, .75f + wave * .25f), false, 2.5f, true);
        if (enemy || point)
        {
            var tip = new Vector2(box.GetCenter().X, box.Position.Y - 7 - wave * 6);
            if (enemy || tip.Y < 36) tip.Y = box.Position.Y + 36;
            Vector2[] arrow = [tip + new Vector2(-20,-19), tip, tip + new Vector2(20,-19)];
            DrawPolyline(arrow, Ink, 14f, true);
            DrawPolyline(arrow, accent, 9f, true);
            DrawPolyline(arrow, Colors.White, 2f, true);
        }
        float arm = Mathf.Clamp(Mathf.Min(box.Size.X, box.Size.Y) * .26f, 9, 28);
        for (int index = 0; index < 4; ++index)
        {
            var corner = new Vector2(index % 2 == 0 ? box.Position.X : box.End.X, index < 2 ? box.Position.Y : box.End.Y);
            var horizontal = corner + Vector2.Right * (index % 2 == 0 ? arm : -arm);
            var vertical = corner + Vector2.Down * (index < 2 ? arm : -arm);
            DrawPolyline([horizontal, corner, vertical], Ink, 12f, true);
            DrawPolyline([horizontal, corner, vertical], accent, 7f, true);
        }
    }
}
