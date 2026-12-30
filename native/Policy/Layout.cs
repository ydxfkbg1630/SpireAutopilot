namespace SpireAutopilot.Native;

// Numeric schema for SpireAdvisor 1.9 / SpireNet v2.2 Calc6r4.
// Source feature slots are indexed by entity ID. A zero in a derived slot is replaced during encoding.
internal static class Layout
{
    internal static readonly int[] Widths =
        [32, 25, 8, 16, 10, 10, 9, 7, 5, 3, 6, 2, 14, 6, 6, 7, 17, 11, 5, 12, 30, 7, 12, 13, 5, 6, 7, 8, 17, 8, 11, 14, 20];
    internal static readonly int[] Segments =
        [0, 1, 3, 6, 7, 8, 9, 10, 12, 14, 4, 5, 13, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 2, 15];
    internal static readonly int[] Entities =
        [3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 16, 19];
    internal static readonly int[] Buckets = [20, 28, 40, 64, 80, 96, 128, 160, 192, 224, 256, 320, 384];
    internal static readonly int[] PointIds = [7, 8, 6, 4, 5, 3];
    internal static readonly int[] CreatureOffsets = [0, 2996, 9176, 9176];
    internal static readonly int[] CreatureRows = [0, 192, 256, 256];
    internal static readonly int[] RefOffsets = [0, 3231, 5687, 6327, 7589, 4511, 4895, 6583, 9176, 1132];
    internal static readonly int[] RefRows = [0, 896, 448, 256, 448, 192, 192, 192, 256, 256];
    internal static readonly int[] OptionOffsets = [0, 9432, 9816, 10008, 10200, 10392, 0, 0, 2604];
    internal static readonly int[] OptionRows = [0, 384, 192, 192, 192, 192, 0, 0, 192];

    internal static readonly int[][] Columns =
    [
        [], // 0 unused
        [0, 2, 3, 6, 7, 8, 9, 15, 16, 17, 18, 47, 10, 11, 12, 13, 14, 19, 20, 43, 44, 45, 46, 48, 0, 0, 0, 0, 0], // 1 global
        [0, 21, 22, 24, 31, 32, 40, 42, 5, 37, 27, 28, 29, 30, 33, 34, 35, 36, 38, 39, 41, 0], // 2 decision
        [0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 0], // 3 seat
        [0, 1, 2, 4, 8, 10, 12, 14, 15, 3, 5, 6, 7, 9, 11, 13, 16, 17, 18, 19, 24, 0, 0, 0], // 4 card
        [0, 1, 2, 6, 10, 4, 5, 7, 8, 9, 15, 12, 14, 0, 0, 0], // 5 creature
        [0, 1, 3, 5, 2, 4, 6, 0], // 6 relic
        [0, 1, 2, 3, 4, 0], // 7 potion
        [0, 1, 2, 3, 4], // 8 orb
        [0, 1, 2], // 9 arrow
        [1, 2, 3, 4, 0, 5, 0], // 10 map node
        [0, 1, 2, 9, 4, 5, 6, 7, 0, 0], // 11 option
        [0, 1, 3, 5, 2, 4], // 12 pile
        [1, 3, 4, 2, 6, 9, 5, 0, 0], // 13 power
        [2, 1, 3, 4, 5, 6, 7, 8, 9], // 14 intent
        [2, 4, 0], // 15 reference
        [3, 0, 4, 6, 5, 7, 2], // 16 variable
        [], // 17 unused
        [], // 18 unused
        [0, 1, 5, 3, 4], // 19 action
        [2, 1, 3, 4, 5, 6, 7, 8, 9, 10, 13, 14, 12, 11, 15, 16], // 20 forecast
        [7, 9, 3, 2, 8, 4, 5, 6, 1, 10], // 21 turn
        [1, 2, 3, 4], // 22 foe
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], // 23 route
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29], // 24 ahead
        [2, 3, 4, 5, 6], // 25 structured reference
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], // 26 public run
        [2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], // 27 card metadata
        [1, 2, 3, 4], // 28 foe passive
        [1, 2, 3, 4, 5], // 29 card row extra
        [1, 2, 3, 4, 5, 6], // 30 map odds
        [0, 1, 2, 3, 4, 5, 6, 7], // 31 parent menu
        [2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 0], // 32 potion calculation
        [1, 2, 3, 4, 6, 7], // 33 X cost
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], // 34 Calc5 foe
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0, 0], // 35 Calc6 foe
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19], // 36 Calc6 turn
    ];
}
