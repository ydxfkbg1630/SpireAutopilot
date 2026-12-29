using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    private sealed record GravityMark(NMapPoint Ball, Node2D Ring, float Radius);
    private bool gravityPreviewWarned;
    private readonly List<GravityMark> gravityMarks = [];
    private Node2D? gravityPath;
    private NMapPoint? gravityStart;
    private bool gravityTravelEnabled;
    private Vector2[] gravityCenters = [];

    // A forecast is for display only. A travel decision still has exactly one legal target.
    // Reading the map over combat must never capture a new frame or clear the action queue.
    private void DrawGravityRoute(NMapScreen map, IRunState run, RouteStep? chosen)
    {
        if (GravityMap.Read(run) is not { Available.Count: > 0 } progress || CoopRun.Local(run) is not { } me) return;
        var balls = Walk(map).OfType<NMapPoint>().Where(p => p.Point != null && LiveVisible(p) &&
            p.Size.X > 0 && p.Size.Y > 0).DistinctBy(p => p.Point.coord).ToDictionary(p => At(p.Point));
        var choices = balls.Values.Where(p => progress.Available.Contains(p.Point.coord))
            .Select(p => new LegalAction($"travel:{p.GetInstanceId()}", "", "travel",
                new GravityDestination(p.Point.coord.row, p.Point.coord.col, p.Point.PointType.ToString(), []))).ToArray();
        if (choices.Length != progress.Available.Count) return;
        LegalAction? first = null;
        if (chosen != null)
        {
            if (!balls.TryGetValue(chosen, out var ball) || !progress.Available.Contains(ball.Point.coord) ||
                map.IsTravelEnabled && (!ball.IsEnabled || ball.State != MapPointState.Travelable)) return;
            first = choices.First(a => a.Id == $"travel:{ball.GetInstanceId()}");
        }
        // Gravity orders its displayed bosses by row and column, even before they unlock.
        var bosses = balls.Values.Where(p => p.Point.PointType == MapPointType.Boss &&
                !run.VisitedMapCoords.Contains(p.Point.coord))
            .OrderBy(p => p.Point.coord.row).ThenBy(p => p.Point.coord.col)
            .Select(p => new { p.Point.coord.row, column = p.Point.coord.col, type = "Boss" }).ToArray();
        var gravity = progress.Offer(choices.Any(a => a.Details is GravityDestination { type: "Boss" }), bosses);
        var state = new
        {
            context = new { gravity }, run.CurrentActIndex, room = run.CurrentRoom?.GetType().Name,
            player = new
            {
                hp = me.Creature.CurrentHp, maxHp = me.Creature.MaxHp, me.Gold,
                deck = me.Deck.Cards.Select(c => new { type = c.Type.ToString(), rarity = c.Rarity.ToString(),
                    canUpgrade = c.IsUpgradable, c.IsUpgraded }).ToArray(),
                relics = me.Relics.Select(r => new { isMelted = r.IsMelted, isUsedUp = r.IsUsedUp }).ToArray(),
                potions = me.PotionSlots.Select(p => p?.Id.Entry).ToArray()
            },
            team = CoopRun.Team(run), votes = CoopRun.IsMultiplayer(run) ? PartyVotes(map, me) : null
        };
        var steps = AdvisorLocalChoices.GravityForecast(new("preview", "NMapScreen", state, choices), first);
        if (steps.Length == 0 || chosen != null && steps[0] != chosen ||
            !balls.TryGetValue(steps[0], out var start) || !progress.Available.Contains(start.Point.coord)) return;
        gravityTravelEnabled = map.IsTravelEnabled;
        gravityStart = run.CurrentMapPoint is { } here ? balls.GetValueOrDefault(At(here)) : null;
        var path = new Node2D { Name = "SpireGravityPath", Material = RouteMask };
        gravityPath = path;
        path.Draw += () => { if (path == gravityPath) DrawGravityLinks(path); };
        start.GetParent().AddChild(path, false, Node.InternalMode.Front);
        foreach (var step in steps) AddGravityMark(balls[step], gravityMarks.Count + 1, steps.Length);
        gravityCenters = new Vector2[gravityMarks.Count + 1];
        RefreshGravityPath(map);
        RouteViewport(routeTrace!);
    }

    private void AddGravityMark(NMapPoint ball, int number, int total)
    {
        bool next = number == 1;
        bool boss = ball.Point.PointType == MapPointType.Boss;
        bool distant = total > 20 && number > 6 && !boss;
        var ring = new Node2D { Name = next ? "SpireAdviceRoute" : "SpireGravityStop", ZIndex = 3,
            Material = RouteMask, Position = ball.Size * .5f };
        float radius = Math.Max(8, Math.Max(ball.Size.X, ball.Size.Y) * .5f + (boss ? -10 : 2));
        gravityMarks.Add(new(ball, ring, radius));
        if (next)
        {
            routeTrace = ring;
            var extent = Vector2.One * (radius + 12);
            routeAreas.Add(new Rect2(-extent, extent * 2));
        }
        ring.Draw += () =>
        {
            var accent = next ? AdviceMarker.Gold : AdviceMarker.Jade;
            ring.DrawArc(Vector2.Zero, radius, 0, Mathf.Tau, 64, distant ? new Color(AdviceMarker.Ink, .55f) : AdviceMarker.Ink, next ? 14 : distant ? 5 : 8, true);
            ring.DrawArc(Vector2.Zero, radius, 0, Mathf.Tau, 64, distant ? new Color(accent, .6f) : accent, next ? 8 : distant ? 2 : 4, true);
            var badge = new Vector2(.7071f, -.7071f) * radius;
            float size = boss ? 28 : distant ? 16 : 18;
            ring.DrawCircle(badge, size + 3, AdviceMarker.Ink, true, -1, true);
            ring.DrawCircle(badge, size, distant ? accent.Lerp(new Color("#ebdfc5"), .55f) : accent, true, -1, true);
            var font = ThemeDB.FallbackFont;
            int pixels = (int)(size * (number > 99 ? .86f : 1.25f));
            var origin = badge + new Vector2(-size, (font.GetAscent(pixels) - font.GetDescent(pixels)) * .5f);
            ring.DrawString(font, origin, number.ToString(), HorizontalAlignment.Center, size * 2, pixels, new Color("#17172a"));
        };
        ball.AddChild(ring, false, Node.InternalMode.Back);
    }

    // Each ring inherits its ball's motion. Only redraw the connecting lines while balls move.
    private bool RefreshGravityPath(NMapScreen map)
    {
        if (gravityPath == null || !LiveVisible(gravityPath) || map.IsTraveling ||
            gravityTravelEnabled != map.IsTravelEnabled || gravityMarks.Count == 0) return false;
        bool changed = false;
        var inverse = gravityPath.GlobalTransform.AffineInverse();
        for (int i = 0; i < gravityCenters.Length; i++)
        {
            var point = i == 0 ? gravityStart : gravityMarks[i - 1].Ball;
            if (point == null) continue;
            if (!LiveVisible(point) || i == 1 && gravityTravelEnabled &&
                (!point.IsEnabled || point.State != MapPointState.Travelable)) return false;
            var center = inverse * (point.GetGlobalTransform() * (point.Size * .5f));
            if (gravityCenters[i].IsEqualApprox(center)) continue;
            gravityCenters[i] = center;
            changed = true;
        }
        if (changed) gravityPath.QueueRedraw();
        return true;
    }

    private void DrawGravityLinks(Node2D path)
    {
        for (int i = gravityMarks.Count - 1; i >= (gravityStart == null ? 1 : 0); --i)
        {
            var a = gravityCenters[i];
            var b = gravityCenters[i + 1];
            var direction = a.DirectionTo(b);
            float from = i == 0 ? gravityStart!.Size.X * .5f * gravityStart.Scale.X :
                gravityMarks[i - 1].Radius * gravityMarks[i - 1].Ball.Scale.X;
            float to = gravityMarks[i].Radius * gravityMarks[i].Ball.Scale.X;
            if (a.DistanceTo(b) <= from + to) continue;
            var start = a + direction * from;
            var end = b - direction * to;
            // Show direction even where the layout folds back across an earlier stop.
            // Fade the distant forecast so it stays behind the immediate recommendation.
            bool distant = gravityMarks.Count > 20 && i >= 6;
            var color = i == 0 ? AdviceMarker.Gold : new Color(AdviceMarker.Jade, i < 3 ? 1f : distant ? .36f : .72f);
            var ink = i < 3 ? AdviceMarker.Ink : new Color(AdviceMarker.Ink, distant ? .24f : .64f);
            float width = i == 0 ? 7 : i < 3 ? 4.5f : distant ? 1.75f : 3;
            path.DrawLine(start, end, ink, width + (i == 0 ? 6 : 3), true);
            path.DrawLine(start, end, color, width, true);
            if (i < 3 && start.DistanceTo(end) > 58)
            {
                var tip = end - direction * 9;
                var side = direction.Orthogonal() * 8;
                var tail = tip - direction * 11;
                Vector2[] arrow = [tail + side, tip, tail - side];
                path.DrawPolyline(arrow, ink, width + 5, true);
                path.DrawPolyline(arrow, color, width, true);
            }
        }
    }

    private void ClearGravityPath()
    {
        RetireMarker(gravityPath);
        gravityPath = null;
        gravityStart = null;
        foreach (var mark in gravityMarks) RetireMarker(mark.Ring);
        gravityMarks.Clear();
        gravityCenters = [];
    }
}
