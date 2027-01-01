using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OnnxLib;

namespace SpireAutopilot.Native;

// This assembly is loaded in a private context beside the runtime. Only BCL values
// cross the boundary. All inference (including HP peeks) shares one CPU session.
public sealed class LocalPolicy(string root, Func<byte[], ulong> contentHash, Action<string> report) : IDisposable
{
    public const int Flags = 134216475;
    private static readonly string[] Roles = ["DEFECT", "FOOL", "IRONCLAD", "NECROBINDER", "REGENT", "SILENT"];
    private readonly object gate = new();
    private Model? session;
    private string? role;
    private bool ironAhead;
    private bool disposed;
    private readonly MenuMemory menus = new();
    private readonly HashSet<string> checkedWeights = new();

    private void Select(string character)
    {
        if (session != null && role == character) return;
        if (!Roles.Contains(character)) throw new InvalidDataException("不支持的角色");
        var timer = Stopwatch.StartNew();
        string path = Path.Combine(root, "models", character + ".onnx");
        if (!checkedWeights.Contains(character))
        {
            string expected = File.ReadAllText(path + ".sha256").Trim();
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(character + " 权重校验失败，请重新导入完整版");
            // Only this checkpoint was trained with the MAP_AHEAD encoder.
            if (character == "IRONCLAD")
                ironAhead = expected.Equals("3be75b6d0ad1530263857aefedea91b38888bc112f74b501dce735ba125bab30", StringComparison.OrdinalIgnoreCase);
            checkedWeights.Add(character);
        }
        session?.Dispose();
        session = null;
        role = null;
        menus.Clear();
        var loaded = Model.Open(path, new ModelOptions
        {
            Threads = 2, MaxQueuedRuns = 1, CpuArena = false, MemoryPattern = false
        });
        if (loaded.Inputs.Count != 11 || loaded.Outputs.Count != 5)
        {
            loaded.Dispose();
            throw new InvalidDataException("SpireNet 模型格式不匹配");
        }
        role = character;
        session = loaded;
        report($"ONNX loaded {character} in {timer.ElapsedMilliseconds} ms");
    }

    private JsonObject Metadata(string op)
    {
        string? filename = role == null ? null : role + ".onnx";
        var reply = new JsonObject
        {
            ["op"] = op, ["ok"] = true, ["server"] = "advisor/1", ["reset_flags"] = Flags,
            ["selection_mode"] = "auto", ["selected_model"] = "auto", ["model_file"] = filename,
            ["model_character"] = role, ["character_mismatch"] = false, ["auto_switch_error"] = ""
        };
        if (op != "infer")
        {
            reply["model"] = new JsonObject
            {
                ["name"] = "SpireNet ONNX", ["file"] = filename, ["character"] = role,
                ["tokenizer"] = new JsonObject { ["reset_flags"] = Flags }
            };
            var available = new JsonObject();
            foreach (string ch in Roles) available[ch] = ch + ".onnx";
            reply["available_character_models"] = available;
            reply["available_dread_character_models"] = available.DeepClone();
        }
        return reply;
    }

    public JsonObject Exchange(JsonObject header, byte[] frame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            string op = header["op"]!.GetValue<string>();
            if (op is "hello" or "list_models") return Metadata(op);
            if (op == "select_model")
            {
                if (header["character"]?.GetValue<string>() is { Length: > 0 } name) Select(name);
                return Metadata(op);
            }
            if (op != "infer" || header["reset_flags"]?.GetValue<int>() != Flags)
                throw new InvalidDataException("SpireAdvisor 观测格式不匹配");

            var observation = new Observation(frame);
            bool probe = header["game"]?.GetValue<string>() == "spireautopilot-hp-preview";
            if (probe && role != observation.Character) throw new OperationCanceledException();
            Select(observation.Character);
            observation.PrepareMap(ironAhead && observation.Character == "IRONCLAD");
            var timer = Stopwatch.StartNew();
            var bans = probe ? [] : menus.Read(header, observation, contentHash(frame));
            var result = session!.Run(new Tokenizer(observation, bans).Inputs());
            double Scalar(string name)
            {
                float x = result[name].Data<float>()[0];
                if (!float.IsFinite(x)) throw new InvalidDataException("无效的 " + name);
                return x;
            }
            var reply = Metadata("infer");
            reply["frame_character"] = observation.Character;
            reply["id"] = header["id"]?.DeepClone();
            reply["pwin"] = 1d / (1 + Math.Exp(-Scalar("pwin_logit")));
            if (probe) return reply;

            int count = observation.Actions;
            var scores = result["logits"].Data<float>();
            if (scores.Length < count || count < 1) throw new InvalidDataException("候选动作数量不匹配");
            var order = Enumerable.Range(0, count).OrderByDescending(i => scores[i]).ToArray();
            double best = scores[order[0]];
            if (!double.IsFinite(best)) throw new InvalidDataException("当前没有可用动作");
            double sum = order.Sum(i => Math.Exp(scores[i] - best));
            if (!double.IsFinite(sum)) throw new InvalidDataException("无效的动作分数");
            var actions = new JsonArray();
            foreach (int row in order)
            {
                bool banned = float.IsNegativeInfinity(scores[row]);
                actions.Add(new JsonObject
                {
                    ["row"] = row, ["prob"] = Math.Exp(scores[row] - best) / sum,
                    ["banned"] = banned, ["delta_logit"] = banned ? -100d : scores[row] - best
                });
            }
            reply["actions"] = actions;
            reply["n_actions"] = count;
            reply["value"] = Scalar("value");
            reply["floors_pred"] = Scalar("floors_pred") * 50;
            if (observation.Global(19) == 1) reply["hp_pred"] = Scalar("hp_pred");
            reply["infer_ms"] = timer.Elapsed.TotalMilliseconds;
            report($"ONNX {role} seats={observation.Global(2)} scene={observation.Global(0)} step={observation.Step} actions={count} top={order[0]} win={(double)reply["pwin"]!:F3} ms={timer.ElapsedMilliseconds}");
            return reply;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            session?.Dispose();
            session = null;
        }
    }

    // Re-entering a menu after a confirmed action bans just that branch. A map
    // peek or a speculative HP sample must never advance the player's history.
    private sealed class MenuMemory
    {
        private readonly List<(ulong Hash, int Row)> path = [];
        private readonly Dictionary<ulong, List<int>> bans = [];
        private (string? Game, int Episode, int Floor, int Row, int Col) room;
        private (ulong Hash, int Step, int Count)? prior;
        internal void Clear() { path.Clear(); bans.Clear(); prior = null; }

        internal IReadOnlyList<int> Read(JsonObject h, Observation f, ulong hash)
        {
            var here = (h["game"]?.GetValue<string>(), f.Episode, f.Global(11), f.Global(13), f.Global(14));
            bool combat = f.Global(19) != 0;
            if (h["peek"]?.GetValue<bool>() == true)
                return !combat && room == here && bans.TryGetValue(hash, out var saved) ? saved : [];
            if (room != here || combat || path.Count >= 128 || bans.Count >= 128) Clear();
            room = here;
            if (combat) return [];
            if (prior is { } p)
            {
                int row = h["prev_action"]?.GetValue<int>() ?? -1;
                int step = h["prev_step_id"]?.GetValue<int>() ?? -1;
                if ((uint)row < (uint)p.Count && (step < 0 || step == p.Step)) path.Add((p.Hash, row));
                else if (p.Hash != hash) Clear();
            }
            int first = path.FindIndex(x => x.Hash == hash);
            if (first >= 0)
            {
                if (!bans.TryGetValue(hash, out var skip)) bans[hash] = skip = [];
                int row = path[first].Row;
                if (skip.Count < Math.Min(6, f.Actions - 1) && !skip.Contains(row)) skip.Add(row);
                path.RemoveRange(first, path.Count - first);
            }
            prior = (hash, f.Step, f.Actions);
            return bans.TryGetValue(hash, out var known) ? known : [];
        }
    }
}
