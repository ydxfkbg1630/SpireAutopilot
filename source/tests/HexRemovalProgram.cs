#!/usr/bin/env dotnet
#:property PublishAot=false
#:property NuGetAudit=false
#:include ../HexRemovalBudget.cs
#:include ../AutopilotConfig.cs
#:include ../CoSpiralWorker.cs
using System.Text.Json;
using SpireAutopilot;

// dotnet run --file source/tests/HexRemovalProgram.cs
var root = Directory.CreateTempSubdirectory("hex-removal-");
try
{
    int checks = 0;
    void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        checks++;
    }
    var config = JsonSerializer.Deserialize<AutopilotConfig>("{}")!;
    Check(config.EnemyHexRemovalLimit == -1, "old settings must keep unlimited removals");
    foreach (int limit in new[] { 0, 1, 18, -1 })
    {
        config.EnemyHexRemovalLimit = limit;
        Check(JsonSerializer.Deserialize<AutopilotConfig>(JsonSerializer.Serialize(config))!
            .EnemyHexRemovalLimit == limit, "setting roundtrip");
    }

    const string run = "run-v2:123:seed:A:10:coop-1";
    const string bot = "run-v2:123:seed:A:10:coop-2";
    const string restart = "run-v2:124:seed:A:10:coop-1";
    var errors = new List<string>();
    HexRemovalBudget Load() => new(root.FullName, errors.Add);
    var budget = Load();
    bool removed = false;
    bool Remove(string id, int limit) => budget.TryRemove(id, limit, () => removed, () => removed = true);
    Check(!Remove(run, 0) && !removed, "setting zero must skip the native action");
    Check(!budget.TryRemove(run, 1, () => null, () => throw new Exception()), "stale slot");
    Check(!budget.TryRemove(run, 1, () => removed, () => { }), "no-op signal");
    Check(budget.Remaining(run, 1) == 1 && !root.EnumerateFiles().Any(), "failed removal consumes nothing");
    Check(budget.TryRemove(run, 1, () => removed, () =>
    {
        Check(!Remove(run, 1), "recursive signal must not dispatch twice");
        removed = true;
    }), "button or presenter succeeded");
    Check(!Remove(run, -1), "already removed, never toggle back");
    removed = false;
    Check(!Remove(run, 1) && !removed, "stale submitted choice after limit");
    Check(Remove(bot, 1), "another seat has a separate count");
    removed = false;
    Check(Remove(restart, 1), "same seed restarted with new timestamp");
    removed = false;
    budget = Load();
    Check(!Remove(run, 1) && !Remove(bot, 1) && !Remove(restart, 1), "retained all ledgers after reload");
    Check(Remove(run, -1), "unlimited preserves usage");
    removed = false;
    Check(!Remove(run, 2) && budget.Remaining(run, 3) == 1, "mid-run cap change");
    try
    {
        budget.TryRemove(run, 3, () => removed, () =>
        {
            removed = true;
            throw new IOException("UI broke after applying");
        });
    }
    catch (IOException) { }
    Check(Load().Remaining(run, 3) == 0, "committed despite UI exception");
    Check(errors.Count == 0, "expected normal persistence");
    foreach (var file in root.GetFiles("*.count")) File.WriteAllText(file.FullName, "corrupt");
    Check(Load().Remaining(run, 2) == 0 && errors.Count > 0, "unreadable save should not reset allowance");
    Console.WriteLine($"PASS {checks} enemy hex removal checks");
}
finally { root.Delete(recursive: true); }
