#if !SPIRE_AUTOPILOT_WORKSHOP
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    // The bundled route features and the inference process both have fixed tensor sizes.
    // Limit only the encoder's temporary lists, before action references are resolved.
    // Never edit the act, its connections, or the planner's snapshot.
    private const int AdvisorNodeLimit = 96;
    private const int AdvisorEdgeLimit = 512;

    private static void InstallMapProjection(Assembly assembly)
    {
        try
        {
            var encoder = RequireType(assembly, "SpireHost.Obs.Encoding.ObsEncoder");
            Patcher.Patch(Method(encoder, "EncodeMap"), transpiler: Hook(nameof(ProjectAdvisorMap)));
            var rooms = RequireType(assembly, "SpireAdvisor.Decisions.RoomDecisions");
            Patcher.Patch(Method(rooms, "Map"), transpiler: Hook(nameof(ProjectMapChoices)));
        }
        catch (Exception ex)
        {
            Godot.GD.PushWarning("[SpireAutopilot] Advisor map projection: " + ex.GetBaseException().Message);
        }
    }

    // The scanner normally treats the last grid row as a direct exit to the boss.
    // SnakeMapMod's movement patch also enables the next camp on that same row.
    // Merge it before the scanner sorts and assigns action IDs, keeping its native
    // travel guard, free-travel options, and the original boss shortcut.
    private static IEnumerable<CodeInstruction> ProjectMapChoices(IEnumerable<CodeInstruction> instructions)
    {
        var count = Property(typeof(List<MapPoint>), nameof(List<MapPoint>.Count)).GetMethod!;
        bool inserted = false;
        foreach (var op in instructions)
        {
            if (!inserted && op.Calls(count))
            {
                inserted = true;
                yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, Method(typeof(SpireAdvisorBridge), nameof(AddHorizontalExit)));
            }
            yield return op;
        }
        if (!inserted) throw new InvalidOperationException("Unknown map scanner layout");
    }

    private static void AddHorizontalExit(ICollection<MapPoint> options, RunState run)
    {
        if (run.CurrentMapPoint is not { Children.Count: 1 } current) return;
        var next = current.Children.First();
        if (next.coord.row != current.coord.row || options.Contains(next) || run.VisitedMapCoords.Contains(next.coord)) return;
        // Free travel can offer the following row instead. Restrict this extra
        // option to a linked single path, including the restored SavedActMap.
        if (run.Map.GetAllMapPoints().All(p => p.Children.Count <= 1)) options.Add(next);
    }

    private static bool MapVisit(IReadOnlyList<MapCoord> visits, MapCoord point, out int index)
    {
        for (index = 0; index < visits.Count; index++)
            if (visits[index] == point) return true;
        index = -1;
        return false;
    }

    private static IEnumerable<CodeInstruction> ProjectAdvisorMap(IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod, ILGenerator generator)
    {
        var encoder = __originalMethod.DeclaringType!;
        var reachable = Method(encoder, "Reachable");
        var sort = typeof(List<long>).GetMethod(nameof(List<long>.Sort), Type.EmptyTypes)!;
        var contains = encoder.GetMethod("Contains", Members, [typeof(IReadOnlyList<MapCoord>), typeof(MapCoord)]);
        var row = Field(typeof(MapCoord), nameof(MapCoord.row));
        var body = instructions.ToList();
        if (body.Count(i => i.Calls(reachable)) != 1 || body.Count(i => i.Calls(sort)) != 1)
            throw new InvalidOperationException("Unknown map encoder layout");
        // The map history is appended once per visit. Keep the original (row, col)
        // features but use visit order for both bounds checks and the '?' lookup.
        int visited = contains == null ? -1 : body.FindIndex(i => i.Calls(contains));
        bool useIndex = visited >= 0 && body.Skip(visited).Count(i => i.LoadsField(row)) == 3;
        var visitIndex = generator.DeclareLocal(typeof(int));
        bool inHistory = false;
        foreach (var op in body)
        {
            if (useIndex && ReferenceEquals(op, body[visited]))
            {
                inHistory = true;
                yield return new CodeInstruction(OpCodes.Ldloca, visitIndex).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Call, Method(typeof(SpireAdvisorBridge), nameof(MapVisit)));
                continue;
            }
            if (inHistory && op.LoadsField(row))
            {
                yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldloc, visitIndex);
                continue;
            }
            if (op.Calls(sort))
            {
                // The edge list is already on the evaluation stack.
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Ldfld, Field(encoder, "_nodes"));
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, Field(encoder, "_run"));
                yield return new CodeInstruction(OpCodes.Call, Method(typeof(SpireAdvisorBridge), nameof(SortAdvisorEdges)));
                continue;
            }
            yield return op;
            if (!op.Calls(reachable)) continue;
            foreach (var name in new[] { "_nodes", "_reachable", "_run" })
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, Field(encoder, name));
            }
            yield return new CodeInstruction(OpCodes.Call, Method(typeof(SpireAdvisorBridge), nameof(SelectAdvisorNodes)));
        }
    }

    private static void SelectAdvisorNodes(List<MapPoint> nodes, HashSet<MapPoint> reachable, RunState run)
    {
        AddHorizontalExit(reachable, run);
        var map = run.Map;
        var boss = map.BossMapPoint;
        var second = map.SecondBossMapPoint;
        if (nodes.Count <= AdvisorNodeLimit && boss != null && nodes.All(p => p != null) &&
            nodes.Distinct(ReferenceEqualityComparer.Instance).Count() == nodes.Count && reachable.All(nodes.Contains)) return;
        var keep = new HashSet<MapPoint>(ReferenceEqualityComparer.Instance);
        var frontier = new Queue<MapPoint>();
        void Include(MapPoint? p)
        {
            if (p != null && keep.Count < AdvisorNodeLimit && keep.Add(p)) frontier.Enqueue(p);
        }
        Include(boss);
        Include(second);
        Include(run.CurrentMapPoint);
        foreach (var p in reachable.OrderBy(p => p.coord.row).ThenBy(p => p.coord.col)) Include(p);
        if (run.CurrentMapCoord == null) Include(map.StartingMapPoint);
        // Breadth-first across real links also works when a map zigzags or changes row direction.
        while (keep.Count < AdvisorNodeLimit && frontier.TryDequeue(out var next))
            foreach (var child in next.Children.OrderBy(p => p.coord.row).ThenBy(p => p.coord.col)) Include(child);
        for (int i = nodes.Count - 1; i >= 0 && keep.Count < AdvisorNodeLimit; i--) Include(nodes[i]);
        nodes.Clear();
        nodes.AddRange(keep.Where(p => p != boss && p != second).OrderBy(p => p.coord.row).ThenBy(p => p.coord.col));
        if (boss != null) nodes.Add(boss);
        if (second != null && second != boss) nodes.Add(second);
    }

    private static void SortAdvisorEdges(List<long> edges, List<MapPoint> nodes, RunState run)
    {
        edges.Sort();
        int count = nodes.Count;
        var map = run.Map;
        int boss = nodes.IndexOf(map.BossMapPoint);
        int second = map.SecondBossMapPoint == null ? -1 : nodes.IndexOf(map.SecondBossMapPoint);
        // CalcRoute adds a virtual boss edge to every leaf, and links the two bosses.
        // The ordinary forward-only graph passes through byte-for-byte.
        if (edges.Count + count <= AdvisorEdgeLimit && edges.All(e => (int)(e >> 32) < (int)e)) return;
        var children = new List<int>[count];
        foreach (long edge in edges)
        {
            int from = (int)(edge >> 32), to = (int)edge;
            if (from == to || from == second || (from == boss && to != second)) continue;
            var list = children[from] ??= [];
            if (list.Count == 0 || list[^1] != to) list.Add(to);
        }
        // Drop back edges only in this observation. The original graph remains available
        // for validating every actual travel action, including horizontal and reversed links.
        var color = new byte[count];
        void Visit(int i)
        {
            color[i] = 1;
            if (children[i] is { } list)
            {
                for (int j = 0; j < list.Count; j++)
                {
                    int to = list[j];
                    if (color[to] == 1) list[j] = -1;
                    else if (color[to] == 0) Visit(to);
                }
            }
            color[i] = 2;
        }
        int current = nodes.IndexOf(run.CurrentMapPoint!);
        if (current >= 0) Visit(current);
        for (int i = 0; i < count; i++) if (color[i] == 0) Visit(i);
        edges.Clear();
        int remaining = AdvisorEdgeLimit - count;
        // Reserve one (real or implicit) edge per node before spending the extra slots.
        for (int i = 0; i < count; i++)
        {
            if (children[i] is not { } list) continue;
            bool first = true;
            foreach (int to in list)
            {
                if (to < 0) continue;
                if (!first && remaining == 0) break;
                if (!first) remaining--;
                edges.Add(((long)i << 32) | (uint)to);
                first = false;
            }
        }
    }
}
#endif
