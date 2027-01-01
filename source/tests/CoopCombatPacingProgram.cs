using SpireAutopilot;

int checks = 0;
void Check(bool valid, string description)
{
    if (!valid) throw new Exception(description);
    ++checks;
}

string path = Path.Combine(Path.GetTempPath(), $"spire-coop-pace-{Guid.NewGuid():N}.json");
AutopilotConfig prefs;
try
{
    prefs = AutopilotConfig.Load(path);
    Check(prefs.CoopPlayIntervalSeconds == 1 && prefs.CoopDecisionCooldownSeconds == 5, "fresh install defaults");
    File.WriteAllText(path, """{"ReleaseDefaultsVersion":3,"SolverPlayIntervalSeconds":1.7,"ApiKeyProtected":""}""");
    prefs = AutopilotConfig.Load(path);
    Check(prefs.CoopPlayIntervalSeconds == 1 && prefs.CoopDecisionCooldownSeconds == 5, "existing install defaults");
    prefs.CoopPlayIntervalSeconds = 1.25;
    prefs.CoopDecisionCooldownSeconds = .5;
    prefs.Save(path);
    prefs = AutopilotConfig.Load(path);
    Check(prefs.CoopPlayIntervalSeconds == 1.25 && prefs.CoopDecisionCooldownSeconds == .5 &&
        prefs.SolverPlayIntervalSeconds == 1.7, "independent intervals survive restart");
}
finally { File.Delete(path); }

var pace = new CoopCombatPacing();
long At(long ms, int stamp = 1, bool active = true, bool urgent = false)
{
    pace.Observe(ms, stamp);
    return pace.BeforeSearch(ms, prefs, active, urgent);
}

Check(At(0) == 500 && At(499) == 1 && At(500) == 0, "opening window before search");
Check(pace.BeforePlay(500) == 750 && pace.BeforePlay(1250) == 0, "play interval overlaps search");
Check(pace.Current(1) && !pace.Current(2), "stale target at dispatch");
Check(At(1350, 2) == 0 && pace.Current(2), "late move invalidates the plan without restarting the opening wait");
pace.Reset();
Check(At(2000) == 500, "fresh turn starts a new window");
pace.PeerActed();
Check(!pace.Current(1), "queued teammate play invalidates ready move");
Check(At(2200) == 300, "enqueue alone cannot release the team wait");
pace.PeerActed(settled: true);
Check(At(2300, 2) == 0 && At(2400, 3) == 0 && pace.Current(3) &&
    pace.BeforePlay(2400) == 850, "peer combo releases the team clock and preserves the play interval");
pace.Reset();
Check(At(4000) == 500 && At(4100, 2, active:false) == 0 &&
    pace.BeforePlay(4100) == 1150, "peers finished, keep presentation interval");
Check(At(4150, 3, urgent:true) == 0 && pace.BeforePlay(4150) == 0, "rescue bypass");
pace.Reset(afterGift:true);
Check(At(5000) == 0 && pace.BeforePlay(5000) == 0, "resume after gift");
pace.PeerActed();
Check(At(5050, 2) == 0 && pace.BeforePlay(5050) == 1200, "after a gift a peer move restores only the play interval");
pace.Reset();
Check(!pace.Current(1) && At(5100) == 500 && pace.BeforePlay(5100) == 1250, "new turn drops gift and old state");
pace.OwnAction(5200);
Check(!pace.Observe(5250, 2) && pace.Current(2), "following advice retains the matching plan");
pace.PeerActed();
pace.OwnAction(5270);
Check(pace.Observe(5300, 3) && !pace.Observe(5301, 3), "own receipt cannot mask a simultaneous teammate move");
pace.PeerActed();
pace.Reset();
Check(!pace.Observe(5350, 3) && pace.BeforeSearch(5350, prefs, true, false) == 500, "pause clears stale notices and restarts timing");
prefs.CoopDecisionCooldownSeconds = prefs.CoopPlayIntervalSeconds = 0;
pace.Reset();
Check(At(6000) == 0 && At(6050, 2) == 0 && pace.BeforePlay(6050) == 0, "disabled");
prefs.CoopPlayIntervalSeconds = double.NaN;
prefs.CoopDecisionCooldownSeconds = double.PositiveInfinity;
Check(prefs.CoopPlayIntervalSeconds == 1 && prefs.CoopDecisionCooldownSeconds == 5, "non-finite inputs");
pace.Reset();
Check(At(7000) == 5000 && At(11999) == 1 && At(12000) == 0 &&
    pace.BeforePlay(12000) == 0, "default wait overlaps play interval");
pace.OwnAction(12000);
Check(At(12300,2) == 0 && pace.BeforePlay(12300) == 700 && pace.BeforePlay(13000) == 0,
    "animation and host echo consume the play interval without repeating the team wait");
pace.OwnAction(13000);
Check(At(14800,3) == 0 && pace.BeforePlay(14800) == 0, "long animation consumes the full interval");
pace.Reset();
Check(At(15000, active:false) == 0 && pace.BeforePlay(15999) == 1 &&
    pace.BeforePlay(16000) == 0, "default play interval when peers have finished");
prefs.CoopPlayIntervalSeconds = -1;
prefs.CoopDecisionCooldownSeconds = 300;
Check(prefs.CoopPlayIntervalSeconds == 0 && prefs.CoopDecisionCooldownSeconds == 10, "range guard");
Console.WriteLine($"PASS {checks} co-op pacing and config checks");
