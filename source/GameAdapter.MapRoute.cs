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
    private bool routeIncomplete;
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

    internal bool PreviewMapRoute(RoutePlanner planner, DecisionFrame frame, LegalAction choice)
    {
        if (planner.IsGravity) return planner.PreviewTravel(frame, choice, static _ => 0);
        return RunManager.Instance.DebugOnlyGetState() is { } run && MapPreference(run) is { } score &&
            planner.PreviewTravel(frame, choice, score, run.GameMode == GameMode.Dread && run.Players.Count > 1
                ? AdvisorLocalChoices.PartyPreview(frame, choice) : null);
    }

    private static RouteStep At(MapPoint point) => new(point.coord.row, point.coord.col);

    // Read only the map. Capturing a decision frame here would disturb the combat dispatcher.
    internal void UpdateMapRoute(RoutePlanner planner, string strategy, bool localPreview = false, bool gravityPreview = true)
    {
        var plan = planner.DisplayPlan;
        if (NRun.Instance?.GlobalUi?.MapScreen is not { IsOpen: true } map
            || !LiveVisible(map) || !RunActive || RunFinished || RunManager.Instance.DebugOnlyGetState() is not { } run)
        {
            if (routeScreen != null) ClearMapRoute();
            return;
        }
        var coord = run.CurrentMapCoord;
        var location = (run.CurrentActIndex, coord?.row, coord?.col, strategy);
        if (routeScreen == map && ReferenceEquals(shownPlan, plan) && shownLocation == location)
        {
            if (gravityPath != null)
            {
                if (gravityPreview && RefreshGravityPath(map)) return;
            }
            else if (routeTrace != null && LiveVisible(routeTrace) && !routeIncomplete || Time.GetTicksMsec() < routeRetryAt) return;
        }
        ClearMapRoute();
        routeScreen = map;
        shownPlan = plan;
        shownLocation = location;
        routeRetryAt = Time.GetTicksMsec() + 500;
        bool matches = planner.MatchesDisplayPlan(NativeRunIdentity(run), run.CurrentActIndex, strategy);
        if (GravityMap.Active(run))
        {
            var chosen = matches && planner.IsGravity && plan?.Route is [var target] &&
                planner.GravityOrigin?.Row == coord?.row && planner.GravityOrigin?.Column == coord?.col ? target : null;
            if (!gravityPreview || map.IsTraveling || chosen == null && (map.IsTravelEnabled || coord == null)) return;
            try { DrawGravityRoute(map, run, chosen); }
            catch (Exception ex)
            {
                // A modded resource may be unavailable while the room is changing.
                // A failed preview must never interrupt combat or a native map vote.
                ClearGravityPath();
                routeTrace = null;
                routeAreas.Clear();
                if (!gravityPreviewWarned) GD.PrintErr("[SpireAutopilot] Gravity route preview: " + ex.GetType().Name);
                gravityPreviewWarned = true;
            }
            return;
        }
        bool canProject = localPreview && !map.IsTravelEnabled && run.CurrentMapPoint is { PointType: not MapPointType.Ancient };
        bool canRecover = run.CurrentMapPoint is { PointType: not MapPointType.Ancient };
        if (!matches && !canRecover) return;
        var points = Walk(map).OfType<NMapPoint>().Where(point => point.Point != null && LiveVisible(point))
            .OrderByDescending(p => p.State == MapPointState.Travelable).DistinctBy(p => p.Point.coord)
            .ToDictionary(p => At(p.Point));
        var native = ActPoints(run, points.Values.Select(p => p.Point)).Values.ToDictionary(At);
        var here = coord == null ? null : new RouteStep(coord.Value.row, coord.Value.col);
        List<(int Index, NMapPoint Point)>? Resolve(RouteStep[] route)
        {
            var path = new List<(int, NMapPoint)>();
            var previous = here == null ? null : native.GetValueOrDefault(here);
            int start = here == null ? 0 : Array.IndexOf(route, here) + 1;
            for (int i = start; i < route.Length; ++i)
            {
                var step = route[i];
                points.TryGetValue(step, out var point);
                if (!native.TryGetValue(step, out var room) ||
                    previous != null && !previous.Children.Any(child => child.coord == room.coord) &&
                    !(i == start && map.IsTravelEnabled && point?.State == MapPointState.Travelable))
                {
                    if (i == start) return null;
                    routeIncomplete = true;
                    break;
                }
                if (point != null) path.Add((i - start, point));
                else routeIncomplete = true;
                previous = room;
            }
            return path;
        }
        var path = matches ? Resolve(plan!.Route) : null;
        // An older save or a manual detour can land in combat without a connected preview.
        if (path is not { Count: > 0 } && canRecover)
        {
            var graph = native.Select(n => (n.Key, n.Value.PointType.ToString(), n.Value.Children.Select(At).ToArray()));
            if (RoutePlanner.SnakePath(graph) is { } snake) path = Resolve(snake);
            else if (canProject && MapPreference(run) is { } score)
                path = Resolve(RoutePlanner.Forecast(graph, run.CurrentMapPoint!.Children.Select(At), score));
        }
        if (path is { Count: > 0 }) DrawMapRoute(path);
    }

    private void ClearMapRoute()
    {
        routeAreas.Clear();
        projectedCanvas = null;
        visibleAreas = null;
        if (gravityPath == null) RetireMarker(routeTrace);
        routeTrace = null;
        ClearGravityPath();
        routeIncomplete = false;
        routeScreen = null;
        shownPlan = null;
    }

    private void DrawMapRoute(List<(int Index, NMapPoint Point)> path)
    {
        var parent = path[0].Point.GetParent();
        var trace = new Node2D { Name = "SpireAdviceRoute", ZIndex = 3, Material = RouteMask };
        routeTrace = trace;
        trace.Draw += () =>
        {
            if (trace != routeTrace) return;
            routeAreas.Clear();
            projectedCanvas = null;
            Vector2 last = default;
            float previousRadius = 0;
            int previousIndex = -2;
            foreach (var (index, point) in path)
            {
                if (!LiveVisible(point)) { routeIncomplete = true; continue; }
                var center = trace.ToLocal(point.GetGlobalTransform() * point.PivotOffset);
                float radius = Mathf.Clamp(point.PivotOffset.X * point.Scale.X * .75f, 38f, 138f);
                var extent = Vector2.One * (radius + 8);
                routeAreas.Add(new Rect2(center - extent, extent * 2));
                var color = index == 0 ? AdviceMarker.Gold : AdviceMarker.Jade;
                if (index == previousIndex + 1 && center.DistanceTo(last) > previousRadius + radius)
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
                previousIndex = index;
                previousRadius = radius;
            }
        };
        parent.AddChild(trace, false, Node.InternalMode.Back);
        RouteViewport(trace);
    }
}
