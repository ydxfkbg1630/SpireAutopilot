using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private Node2D? routeTrace;
    private NMapScreen? routeScreen;
    private RoutePlanner.SavedRoute? shownPlan;
    private (int Act, int? Row, int? Column, string Strategy) shownLocation;
    private ulong routeRetryAt;
    private readonly List<Rect2> routeAreas = [];
    private Transform2D? projectedCanvas;
    private Rect2 projectedViewport;
    private Rect2[]? visibleAreas;
    private ShaderMaterial? routeMask;
    private float routeTop = -1;

    // Clip fragments in screen space. The native map can pan and zoom between
    // Draw calls, while the top bar stays fixed in its own canvas.
    private ShaderMaterial RouteMask => routeMask ??= new ShaderMaterial
    {
        Shader = new Shader { Code = """
            shader_type canvas_item;
            uniform float visible_from;
            void fragment() {
                if (SCREEN_UV.y < visible_from) discard;
            }
            """ }
    };

    private Rect2 RouteViewport(Node2D trace)
    {
        var viewport = trace.GetViewportRect();
        if (viewport.Size.Y <= 0) return viewport;
        float top = viewport.Position.Y;
        if (NRun.Instance?.GlobalUi?.TopBar is { } bar && LiveVisible(bar))
        {
            var transform = bar.GetGlobalTransformWithCanvas();
            var bounds = transform * new Rect2(Vector2.Zero, bar.Size);
            // The background's torn edge extends below the button row. During
            // native layout the parent can also report the entire screen height.
            float row = 84f * transform.Y.Length();
            float edge = bounds.Size.Y <= viewport.Size.Y * .2f ? bounds.End.Y : bounds.Position.Y;
            top = Mathf.Clamp(Mathf.Ceil(Math.Max(edge, bounds.Position.Y + row)), top, viewport.End.Y);
        }
        float fraction = (top - viewport.Position.Y) / viewport.Size.Y;
        if (routeTop != fraction)
        {
            routeTop = fraction;
            RouteMask.SetShaderParameter("visible_from", fraction);
        }
        return new Rect2(viewport.Position.X, top, viewport.Size.X, viewport.End.Y - top);
    }

    // The map scrolls as a single canvas. Its Draw callback need not run when it moves.
    internal IReadOnlyList<Rect2>? VisibleRouteAreas()
    {
        if (routeAreas.Count == 0 || routeTrace == null || !LiveVisible(routeTrace)) return null;
        var canvas = routeTrace.GetGlobalTransformWithCanvas();
        var viewport = RouteViewport(routeTrace);
        if (projectedCanvas == canvas && projectedViewport == viewport) return visibleAreas;
        projectedCanvas = canvas;
        projectedViewport = viewport;
        var visible = new List<Rect2>();
        foreach (var local in routeAreas)
        {
            var area = (canvas * local).Intersection(viewport);
            if (area.HasArea()) visible.Add(area.Grow(12).Intersection(viewport));
        }
        return visibleAreas = visible.ToArray();
    }

    private static Func<string, double>? MapPreference(IRunState run) =>
        CoopRun.Local(run) is { } player ? RouteGuide.PreviewPreference(player.Character.Id.Entry,
            run.GameMode == GameMode.Dread, run.CurrentActIndex,
            (double)player.Creature.CurrentHp / Math.Max(1, player.Creature.MaxHp), player.Gold) : null;

    internal bool PreviewMapRoute(RoutePlanner planner, DecisionFrame frame, LegalAction choice) =>
        RunManager.Instance.DebugOnlyGetState() is { } run && MapPreference(run) is { } score &&
        planner.PreviewTravel(frame, choice, score, run.GameMode == GameMode.Dread && run.Players.Count > 1
            ? AdvisorLocalChoices.PartyPreview(frame, choice) : null);

    private static RouteStep At(MapPoint point) => new(point.coord.row, point.coord.col);

    // Read only the map. Capturing a decision frame here would disturb the combat dispatcher.
    internal void UpdateMapRoute(RoutePlanner planner, string strategy, bool localPreview = false)
    {
        var plan = planner.DisplayPlan;
        if (plan == null && !localPreview || NRun.Instance?.GlobalUi?.MapScreen is not { IsOpen: true } map
            || !LiveVisible(map) || !RunActive || RunFinished || RunManager.Instance.DebugOnlyGetState() is not { } run)
        {
            if (routeScreen != null) ClearMapRoute();
            return;
        }
        var coord = run.CurrentMapCoord;
        var location = (run.CurrentActIndex, coord?.row, coord?.col, strategy);
        if (routeScreen == map && ReferenceEquals(shownPlan, plan) && shownLocation == location
            && (routeTrace != null && LiveVisible(routeTrace) || Time.GetTicksMsec() < routeRetryAt)) return;
        ClearMapRoute();
        routeScreen = map;
        shownPlan = plan;
        shownLocation = location;
        routeRetryAt = Time.GetTicksMsec() + 500;
        bool matches = planner.MatchesDisplayPlan(NativeRunIdentity(run), run.CurrentActIndex, strategy);
        bool canProject = localPreview && !map.IsTravelEnabled && run.CurrentMapPoint is { coord.row: > 0 };
        if (!matches && !canProject) return;
        var points = Walk(map).OfType<NMapPoint>().Where(point => point.Point != null && LiveVisible(point))
            .ToLookup(point => At(point.Point));
        List<NMapPoint>? Resolve(IEnumerable<RouteStep> route)
        {
            var path = new List<NMapPoint>();
            var previous = run.CurrentMapPoint;
            foreach (var step in route)
            {
                if (coord != null && step.Row <= coord.Value.row) continue;
                var point = points[step].FirstOrDefault();
                if (point == null || previous != null && !previous.Children.Contains(point.Point)
                    && !(path.Count == 0 && map.IsTravelEnabled && point.State == MapPointState.Travelable)) return null;
                path.Add(point);
                previous = point.Point;
            }
            return path;
        }
        var path = matches ? Resolve(plan!.Route) : null;
        // An older save or a manual detour can land in combat without a connected preview.
        if (path is not { Count: > 0 } && canProject && MapPreference(run) is { } score)
        {
            var graph = points.Select(group => group.First().Point)
                .Select(p => (At(p), p.PointType.ToString(), p.Children.Select(At).ToArray()));
            path = Resolve(RoutePlanner.Forecast(graph, run.CurrentMapPoint!.Children.Select(At), score));
        }
        if (path is { Count: > 0 }) DrawMapRoute(path);
    }

    private void ClearMapRoute()
    {
        routeAreas.Clear();
        projectedCanvas = null;
        visibleAreas = null;
        RetireMarker(routeTrace);
        routeTrace = null;
        routeScreen = null;
        shownPlan = null;
    }

    private void DrawMapRoute(List<NMapPoint> path)
    {
        var parent = path[0].GetParent();
        var trace = new Node2D { Name = "SpireAdviceRoute", ZIndex = 3, Material = RouteMask };
        routeTrace = trace;
        trace.Draw += () =>
        {
            if (trace != routeTrace) return;
            routeAreas.Clear();
            projectedCanvas = null;
            if (path.Any(point => !LiveVisible(point))) return;
            Vector2 last = default;
            float previousRadius = 0;
            for (int index = 0; index < path.Count; ++index)
            {
                var point = path[index];
                var center = trace.ToLocal(point.GetGlobalTransform() * point.PivotOffset);
                float radius = Mathf.Clamp(point.PivotOffset.X * point.Scale.X * .75f, 38f, 138f);
                var extent = Vector2.One * (radius + 8);
                routeAreas.Add(new Rect2(center - extent, extent * 2));
                var color = index == 0 ? AdviceMarker.Gold : AdviceMarker.Jade;
                if (index > 0 && center.DistanceTo(last) > previousRadius + radius)
                {
                    var direction = last.DirectionTo(center);
                    var start = last + direction * previousRadius;
                    var end = center - direction * radius;
                    routeAreas.Add(new Rect2(start, end - start).Abs().Grow(6));
                    trace.DrawLine(start, end, AdviceMarker.Ink, 12f, true);
                    trace.DrawLine(start, end, color, 6f, true);
                }
                trace.DrawArc(center, radius, 0, Mathf.Tau, 72, AdviceMarker.Ink, index == 0 ? 14f : 10f, true);
                trace.DrawArc(center, radius, 0, Mathf.Tau, 72, color, index == 0 ? 8f : 5f, true);
                last = center;
                previousRadius = radius;
            }
        };
        parent.AddChild(trace, false, Node.InternalMode.Back);
        RouteViewport(trace);
    }
}
