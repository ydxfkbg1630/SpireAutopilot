using Godot;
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

    // Read only the map. Capturing a decision frame here would disturb the combat dispatcher.
    internal void UpdateMapRoute(RoutePlanner planner, string strategy)
    {
        if (planner.DisplayPlan is not { } plan || NRun.Instance?.GlobalUi?.MapScreen is not { IsOpen: true } map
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
        if (!planner.MatchesDisplayPlan(NativeRunIdentity(run), run.CurrentActIndex, strategy)) return;
        var path = new List<NMapPoint>();
        var points = Walk(map).OfType<NMapPoint>().Where(point => point.Point != null && LiveVisible(point))
            .ToLookup(point => new RouteStep(point.Point.coord.row, point.Point.coord.col));
        var previous = run.CurrentMapPoint;
        foreach (var step in plan.Route)
        {
            if (coord != null && step.Row <= coord.Value.row) continue;
            var point = points[step].FirstOrDefault();
            if (point == null || previous != null && !previous.Children.Contains(point.Point)) return;
            if (path.Count > 0 && point.GetParent() != path[0].GetParent()) return;
            path.Add(point);
            previous = point.Point;
        }
        if (path.Count > 0) DrawMapRoute(path);
    }

    private void ClearMapRoute()
    {
        RetireMarker(routeTrace);
        routeTrace = null;
        routeScreen = null;
        shownPlan = null;
    }

    private void DrawMapRoute(List<NMapPoint> path)
    {
        var parent = path[0].GetParent();
        var trace = new Node2D { Name = "SpireAdviceRoute", ZIndex = 3 };
        routeTrace = trace;
        trace.Draw += () =>
        {
            if (path.Any(point => !LiveVisible(point))) return;
            Vector2 last = default;
            float previousRadius = 0;
            for (int index = 0; index < path.Count; ++index)
            {
                var point = path[index];
                var center = point.Position + point.PivotOffset;
                float radius = Mathf.Clamp(point.PivotOffset.X * point.Scale.X * .75f, 38f, 138f);
                var color = index == 0 ? AdviceMarker.Gold : AdviceMarker.Jade;
                if (index > 0 && center.DistanceTo(last) > previousRadius + radius)
                {
                    var direction = last.DirectionTo(center);
                    var start = last + direction * previousRadius;
                    var end = center - direction * radius;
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
    }
}
