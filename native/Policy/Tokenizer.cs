using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using OnnxLib;

namespace SpireAutopilot.Native;

/// <summary>Single-frame equivalent of the Calc6r4 pooled SpireNet encoder and collator.</summary>
internal sealed class Tokenizer
{
    private readonly Observation frame;
    private readonly int[] first = new int[Layout.Widths.Length];
    private readonly long[] types, dest, rel, edges;
    private readonly long[] cond = new long[6];
    private readonly short[] raw;
    private readonly short[] history = new short[197];
    private readonly bool[] tokens, children, variables, actions;
    private readonly Dictionary<(int Table, int Source, int Target), int> targetActions = new();
    private readonly int sentinel;
    private readonly int activeSeats;

    private static int Align(int count, int size) => Math.Max(1, (count + size - 1) / size) * size;
    private static bool[] Mask(int count, int alignment, int bucket = 0)
    {
        var result = new bool[bucket > 0 ? bucket : Align(count, alignment)];
        Array.Fill(result, true, 0, count);
        return result;
    }

    internal Tokenizer(Observation f, IReadOnlyList<int> bans)
    {
        frame = f;
        Array.Fill(first, -1);
        int total = 2; // global and decision
        foreach (int table in Layout.Segments)
        {
            first[table] = total;
            total += f.Count(table);
        }
        int childStart = first[4], varsStart = first[2], actionStart = first[15];
        if (total > short.MaxValue || childStart > 2048 || f.Actions > 2048 || f.Count(11) > 8192)
            throw new InvalidDataException("Observation exceeds supported capacity");

        tokens = Mask(childStart, 64, Array.Find(Layout.Buckets, b => b >= childStart));
        children = Mask(varsStart - childStart, 64);
        variables = Mask(f.Count(2), 64);
        actions = Mask(f.Actions, 8);
        sentinel = tokens.Length + children.Length + variables.Length + actions.Length;
        types = new long[total];
        dest = new long[total];
        rel = new long[total * 3];
        raw = new short[total * 32];
        Array.Fill(rel, sentinel);
        for (int row = 0; row < total; ++row)
        {
            dest[row] = row < childStart ? row :
                row < varsStart ? tokens.Length + row - childStart :
                row < actionStart ? tokens.Length + children.Length + row - varsStart :
                sentinel - actions.Length + row - actionStart;
        }

        cond[0] = f.Global(6);
        cond[1] = f.Global(2);
        for (int seat = 0; seat < f.Count(0); ++seat) cond[2 + seat] = f.Get(0, seat, 1);
        for (int row = 0; row < f.Actions; ++row)
        {
            int seat = f.Get(15, row, 1), source = f.Get(15, row, 2), target = f.Get(15, row, 4);
            if ((uint)seat < (uint)f.Count(0)) activeSeats |= 1 << seat;
            if (source >= 0 && target >= 0) targetActions.TryAdd((source, f.Get(15, row, 3), target), row);
        }
        EncodeGlobals();
        for (int i = 0; i < Layout.Segments.Length; ++i)
        {
            int table = Layout.Segments[i];
            for (int row = 0; row < f.Count(table); ++row) EncodeRow(table, Layout.Entities[i], row);
        }
        edges = MapEdges();
        // These checkpoints disable public action history. The final six entries carry
        // one-based local action indices excluded by the menu cycle guard.
        for (int i = 0; i < Math.Min(6, bans.Count); ++i)
        {
            if ((uint)bans[i] >= (uint)f.Actions) throw new InvalidDataException("Invalid excluded action");
            history[191 + i] = (short)(bans[i] + 1);
        }
    }

    private long[] MapEdges()
    {
        int count = frame.Count(11);
        var result = new long[3 * Align(2 * count, 64)];
        for (int i = 0; i < result.Length / 3; ++i)
        {
            int from = 3 * i;
            if (i >= 2 * count)
            {
                result[from] = result[from + 1] = sentinel;
                continue;
            }
            int reverse = i < count ? 0 : 1;
            result[from] = Link(10, frame.Get(11, i % count, reverse));
            result[from + 1] = Link(10, frame.Get(11, i % count, 1 - reverse));
            result[from + 2] = reverse;
        }
        return result;
    }

    private void Put(int row, int slot, int value) =>
        raw[row * 32 + slot] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);

    private long Link(int table, int row) =>
        (uint)table < (uint)first.Length && first[table] >= 0 && (uint)row < (uint)frame.Count(table)
            ? dest[first[table] + row] : sentinel;

    private static int Resolve(int[] offsets, int[] sizes, int kind, int id) =>
        (uint)kind < (uint)sizes.Length && id > 0 && id < sizes[kind] ? offsets[kind] + id : 0;

    private void EncodeGlobals()
    {
        int G(int col) => frame.Global(col);
        for (int row = 0; row < 2; ++row)
        {
            int[] cols = Layout.Columns[row + 1];
            types[row] = row + 1;
            for (int slot = 0; slot < cols.Length; ++slot) Put(row, slot, G(cols[slot]));
        }
        Put(0, 24, G(0) * 16 + Math.Clamp(G(1), 0, 15));
        Put(0, 25, G(62));
        Put(0, 26, G(63));
        Put(0, 27, G(60));
        Put(0, 28, G(61));
        int category = G(25), id = G(26);
        if (category > 0 && category < Layout.RefRows.Length && Layout.RefRows[category] > 0 && id > 0)
            Put(1, 21, Layout.RefOffsets[category] + id);
        else Put(1, 21, 0);
    }

    private void EncodeRow(int table, int entity, int index)
    {
        int row = first[table] + index;
        int C(int col) => frame.Get(table, index, col);
        void Set(int slot, int v) => Put(row, slot, v);
        void Ref(int slot, int t, int r) => rel[row * 3 + slot] = Link(t, r);
        types[row] = entity;
        int[] cols = Layout.Columns[entity];
        for (int slot = 0; slot < cols.Length; ++slot) Set(slot, C(cols[slot]));

        switch (table)
        {
            case 0: // seat, including remote player screens and readiness
                int seat = C(0);
                Set(31, ((activeSeats >> seat) & 1) | (frame.Global(52 + seat) << 1) | (frame.Global(56 + seat) << 5));
                Ref(1, 3, C(2));
                break;
            case 1: // card
                Set(21, (uint)C(4) < 896 ? 10840 + 4 * C(4) + Math.Clamp(C(5), 0, 3) : 0);
                Set(22, C(0) == 7 ? C(23) : 0);
                Set(23, C(0) == 8 ? C(23) : -1);
                Ref(1, 1, C(22));
                break;
            case 2: // per-target values attach to their action, area effects to the card
                if (targetActions.TryGetValue((C(0), C(1), C(2)), out int action)) Ref(0, 15, action);
                else
                {
                    Ref(0, C(0), C(1));
                    if (C(0) == 1) Ref(1, 3, C(2));
                }
                break;
            case 3:
                Set(13, Resolve(Layout.CreatureOffsets, Layout.CreatureRows, C(0), C(3)));
                Set(14, C(0) != 1 && (uint)C(3) < 256 ? 15576 + C(3) : 0);
                Set(15, C(4) > 0 && C(15) >= C(4) ? 1 : 0);
                break;
            case 4:
                Set(7, (uint)C(1) < 448 ? 15128 + C(1) : 0);
                Set(8, (uint)C(5) < (uint)frame.Count(3) ? frame.Get(3, C(5), 0) : 0);
                Ref(0, 3, C(0));
                Ref(1, 3, C(5));
                break;
            case 5 or 16 or 17 or 18 or 24 or 30 or 32:
                Ref(0, 3, C(0));
                break;
            case 6:
                Set(7, (uint)C(3) < 448 ? 14424 + C(3) : 0);
                break;
            case 7:
                Set(5, (uint)C(3) < 256 ? 14872 + C(3) : 0);
                break;
            case 10:
                Set(6, C(0) - frame.Global(13));
                break;
            case 12:
                Set(8, Resolve(Layout.OptionOffsets, Layout.OptionRows, C(0), C(3)));
                Set(9, BitOperations.PopCount((uint)((C(4) >> 7) & 15)));
                Ref(1, C(7), C(8));
                break;
            case 13:
                Set(2, Resolve(Layout.RefOffsets, Layout.RefRows, C(2), C(3)));
                Ref(0, C(0), C(1));
                Ref(1, C(4), C(5));
                break;
            case 15: // MEND targets a party seat, other actions target creatures
                Ref(0, C(2), C(3));
                Ref(2, 0, C(1));
                if (C(2) == 12 && frame.Get(12, C(3), 0) == 2 && frame.Get(12, C(3), 3) == 10)
                    Ref(1, 0, C(5));
                else Ref(1, 3, C(4));
                break;
            case 19 or 26:
                Ref(0, 10, C(0));
                break;
            case 20 or 22 or 27:
                rel[3 * row] = 0;
                break;
            case 21 or 23:
                if ((uint)C(0) < 16) Ref(0, C(0), C(1));
                break;
            case 25:
                Ref(0, 1, C(0));
                break;
            case 28:
                Set(14, C(16) & 0x7fff);
                Set(15, (C(16) >> 15) & 0x7fff);
                Ref(0, 7, C(0));
                Ref(1, 3, C(1));
                break;
            case 29:
                Ref(0, 1, C(0));
                Ref(1, 3, C(5));
                break;
            case 31:
                Set(12, C(13) & 0x7fff);
                Set(13, (C(13) >> 15) & 0x7fff);
                Ref(0, 3, C(0));
                break;
        }
    }

    internal IReadOnlyDictionary<string, Tensor> Inputs() => new Dictionary<string, Tensor>(11)
    {
        ["types"] = Tensor.From(types, types.Length),
        ["raw"] = Tensor.From(raw, types.Length, 32),
        ["rel"] = Tensor.From(rel, types.Length, 3),
        ["dest"] = Tensor.From(dest, dest.Length),
        ["edges"] = Tensor.From(edges, edges.Length / 3, 3),
        ["tok_mask"] = Tensor.From(tokens, 1, tokens.Length),
        ["act_mask"] = Tensor.From(actions, 1, actions.Length),
        ["kid_mask"] = Tensor.From(children, children.Length),
        ["var_mask"] = Tensor.From(variables, variables.Length),
        ["cond"] = Tensor.From(cond, 1, cond.Length),
        ["history"] = Tensor.From(history, 1, history.Length)
    };
}
