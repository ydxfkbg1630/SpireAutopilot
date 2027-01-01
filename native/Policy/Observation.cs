using System;
using System.IO;

namespace SpireAutopilot.Native;

/// <summary>Read a complete public SpireAdvisor 1.9 OBS frame, including all acting and allied seats.</summary>
internal sealed class Observation
{
    internal const int ResetFlags = 134216475;
    private const int BaseTableCount = 16, TableCount = 32, GlobalCount = 64;
    private const int HeaderWords = 16, DirectoryWords = 5;
    private const int GlobalEnd = HeaderWords + GlobalCount;
    private const int DataStart = GlobalEnd + DirectoryWords * BaseTableCount;
    private const int Ahead = 20;
    private readonly int[] words;
    private readonly int[] start = new int[TableCount + 1];
    private readonly int[] rows = new int[TableCount + 1];

    internal string Character { get; }
    internal int Actions => rows[15];
    internal int Episode => words[5];
    internal int Step => words[6];
    internal int Global(int column) => words[HeaderWords + column];
    internal int Count(int table) => rows[table];

    internal int Get(int table, int row, int column)
    {
        if ((uint)table >= (uint)rows.Length || (uint)row >= (uint)rows[table] ||
            (uint)column >= (uint)Layout.Widths[table])
            throw new InvalidDataException($"Invalid OBS reference {table}/{row}/{column}");
        return words[start[table] + row * Layout.Widths[table] + column];
    }

    internal Observation(byte[] bytes)
    {
        if (!BitConverter.IsLittleEndian || bytes.Length is < DataStart * 4 or > 16 * 1024 * 1024 ||
            bytes.Length % 4 != 0) throw new InvalidDataException("Invalid OBS length");
        int length = bytes.Length / 4;
        words = new int[length + Layout.Widths[Ahead]];
        Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length);
        // OBS v1, public Calc6r4 vocabulary and catalog. A terminal, overflow or elided frame
        // has no complete action set. The unrelated TEAM_VIEW flag is valid for co-op.
        if (words[0] != 1112494163 || words[1] != 1 || words[2] != 1 ||
            !(((uint)words[3] == 0x82D83FD5u && (uint)words[4] == 0x94BE17D6u) ||
              ((uint)words[3] == 0xD47C2735u && (uint)words[4] is 0x19EDFBF9u or 0x94BE17D6u)) ||
            words[7] != bytes.Length || words[8] != TableCount || words[9] != GlobalCount || (words[10] & 7) != 0)
            throw new InvalidDataException("Expected a complete public Calc6r4 OBS frame");

        int cursor = DataStart;
        for (int wire = 0; wire < TableCount; ++wire)
        {
            int entry = wire < BaseTableCount ? GlobalEnd + wire * DirectoryWords : cursor;
            if (wire >= BaseTableCount) cursor += DirectoryWords;
            // The tokenizer inserts a synthesized AHEAD row between ROUTE and STRUCT_REF.
            int table = wire < Ahead ? wire : wire + 1;
            int width = Layout.Widths[table];
            if (cursor > length || words[entry] != wire || words[entry + 2] != width ||
                words[entry + 3] != cursor * 4 || (uint)words[entry + 1] > (uint)((length - cursor) / width))
                throw new InvalidDataException($"Invalid OBS table {wire}");
            start[table] = cursor;
            rows[table] = words[entry + 1];
            cursor += rows[table] * width;
        }
        if (cursor != length || Actions < 1 || Actions != words[12])
            throw new InvalidDataException("Invalid OBS action count or trailing data");

        int seats = Global(2), acting = Global(5);
        if (seats is < 1 or > 4 || seats != rows[0] || acting < -1 || acting >= seats)
            throw new InvalidDataException("Invalid OBS party size or acting seat");
        for (int i = 0; i < seats; ++i)
            if (Get(0, i, 0) != i) throw new InvalidDataException("Invalid OBS seat order");
        // Upstream uses the acting seat for policy selection, defaulting to seat 0 on shared prompts.
        Character = Get(0, Math.Max(acting, 0), 1) switch
        {
            2 => "DEFECT", 4 => "FOOL", 5 => "IRONCLAD", 6 => "NECROBINDER", 8 => "REGENT", 10 => "SILENT",
            _ => throw new InvalidDataException("Unsupported acting character")
        };

        start[Ahead] = length;
        rows[Ahead] = 1;
        SummarizeRoute(words.AsSpan(length));
    }

    internal bool MapAhead { get; private set; }

    internal void PrepareMap(bool ahead)
    {
        MapAhead = ahead;
        if (ahead) return;
        if ((uint)words[3] != 0x82D83FD5u)
            throw new InvalidDataException("This role requires the SpireAdvisor 1.9 OBS vocabulary");
        if (Global(19) == 1 && Global(0) != 1)
            rows[10] = rows[11] = rows[19] = rows[26] = 0;
    }

    private void SummarizeRoute(Span<int> ahead)
    {
        ahead[0] = rows[19];
        ahead.Slice(8, 21).Fill(-1);
        for (int row = 0; row < rows[19]; ++row)
        {
            int node = Get(19, row, 0);
            int type = Array.IndexOf(Layout.PointIds, Get(10, node, 2));
            int flags = Get(10, node, 5);
            if (type >= 0) ++ahead[1 + type];
            if ((flags & 6) != 0) ++ahead[7];
            if ((flags & 1) != 0) ++ahead[29];
            for (int column = 1; column < Layout.Widths[19]; ++column)
            {
                int value = Get(19, row, column);
                int min = column == 1 ? 8 : 9 + 2 * (column - 2);
                if (value >= 0 && (ahead[min] < 0 || ahead[min] > value)) ahead[min] = value;
                if (column == 1) continue;
                // A path with an unreachable room makes the maximum undefined for the whole branch.
                int max = min + 1;
                ahead[max] = row == 0 ? value : value < 0 || ahead[max] < 0 ? -1 : Math.Max(ahead[max], value);
            }
        }
    }
}
