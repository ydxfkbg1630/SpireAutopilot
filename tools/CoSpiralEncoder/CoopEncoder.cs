using System;
using System.IO;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Vocab;

namespace SpireHost.Obs.Encoding
{
    public sealed partial class ObsEncoder
    {
        internal int CalculationOverride = -1;
        private int CalculatedSeat => CalculationOverride >= 0 ? CalculationOverride :
            _d != null && _d.ActingSeat >= 0 && _d.ActingSeat < _nSeats ? _d.ActingSeat : 0;
    }
}

namespace SpireAutopilot
{
    /// <summary>Read-only combat frame capture. Call on the game thread at a stable decision point.</summary>
    public static class CoopEncoder
    {
        private const int Flags = 134216475;
        private const int VocabHash = -2099757099;
        // The policy uses the mixed 0.114/0.115 table validated by make_card_table.py.
        // The observation encoder itself reads no catalog entries, only its wire ID.
        private const int CatalogHash = 1873713806;
        private static ObsEncoder? encoder;
        private static string? vocabPath;
        private static WeakReference<RunState>? previous;
        private static int episode;
        [ThreadStatic] private static bool capturing;

        private static ObsEncoder GetEncoder(string vocabDir)
        {
            if (encoder != null && vocabDir == vocabPath) return encoder;
            var vocab = VocabSet.FromJson(CanonicalJson.ParseFile(Path.Combine(vocabDir, "vocab.json")));
            if (vocab.Hash != VocabHash) throw new InvalidDataException("CoSpiral vocabulary mismatch");
            if (LocText.LoadEnglishBaseline(Path.Combine(vocabDir, "fair-localization-eng.json")) <= 0)
                throw new InvalidDataException("CoSpiral English templates missing");
            encoder = new ObsEncoder(vocab, new Templates())
            {
                CatalogHash = CatalogHash,
                Options = EncoderOptions.FromResetFlags(Flags, 0, -1)
            };
            vocabPath = vocabDir;
            return encoder;
        }

        public static object[]? Capture(string vocabDir, int step, int localSeat)
        {
            if (capturing) return null;
            var rm = RunManager.Instance;
            var run = rm.DebugOnlyGetState();
            if (run == null || run.Players.Count is < 2 or > 4 || (uint)localSeat >= run.Players.Count ||
                rm.IsChangingRooms || rm.HasRunEnded || rm.IsPaused || run.IsGameOver) return null;
            var me = run.Players[localSeat];
            ulong? localId = LocalContext.NetId;
            if (localId != me.NetId) return null;
            capturing = true;
            try
            {
                var combat = new CombatContext();
                var counters = new EpisodeCounters();
                var decision = new Decision(DecisionKind.Combat, null, -1, context: combat)
                {
                    Episode = new RunContext(run, counters)
                };
                if (CombatDecision.Enumerate(CombatManager.Instance, rm, me, combat, decision) != NotReady.Ready ||
                    combat.Seats[localSeat].State != NotReady.Ready) return null;
                decision.Seal(allowAbandon: false);
                if ((decision.SeatMask & (1 << localSeat)) == 0) return null;
                WinHistory.Fill(run, counters);
                if (previous == null || !previous.TryGetTarget(out var oldRun) || oldRun != run)
                {
                    previous = new WeakReference<RunState>(run);
                    episode++;
                }

                var enc = GetEncoder(vocabDir);
                byte[] Encode(int seat)
                {
                    enc.CalculationOverride = seat;
                    enc.EncodeDecision(decision, episode, step, 0);
                    if (enc.Writer.Overflowed) throw new InvalidDataException("CoSpiral combat frame overflow");
                    return enc.Payload.ToArray();
                }

                // Encode all seats, including dead players. Only calculated values depend
                // on the seat. Keep the shared decision and its action order unchanged.
                var seats = decision.ActingSeat < 0 ? new byte[run.Players.Count][] : Array.Empty<byte[]>();
                for (int s = 0; s < seats.Length; s++) seats[s] = Encode(s);
                var team = Encode(-1);
                var actions = new object[decision.Actions.Count][];
                for (int i = 0; i < actions.Length; i++)
                {
                    var action = decision.Actions[i];
                    actions[i] = new object[] { action.Seat, action.Verb.ToString(), action.Source.Object!,
                        action.Source.Index, action.Target.Object! };
                }
                return new object[] { team, seats, actions };
            }
            finally
            {
                if (encoder != null) encoder.CalculationOverride = -1;
                if (LocalContext.NetId != localId) LocalContext.NetId = localId;
                capturing = false;
            }
        }
    }
}
