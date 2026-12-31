"""Build from YuuLuo/spire-advisor e4e55d5 (mod), using a publicized v0.115.0 reference only at compile time."""
import argparse
from pathlib import Path
import shutil
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
for name in ("mod", "game", "publicized", "out"):
    parser.add_argument("--" + name, type=Path, required=True)
args = parser.parse_args()
src = Path(__file__).parent.resolve()
out = args.out.resolve()
build = out / "build"
mod = args.mod.resolve()
build.mkdir(exist_ok=True, parents=True)
for folder in ("HostSrc", "Shim"):
    shutil.copytree(mod / folder, build / folder, dirs_exist_ok=True)
for file in ("CoopEncoder.cs", "CoSpiralEncoder.csproj"):
    shutil.copy2(src / file, build / file)
shutil.copy2(mod / "src/Game/WinHistory.cs", build)

def replace(file, edits):
    data = file.read_text(encoding="utf8")
    for old, new in edits:
        if data.count(old) != 1:
            raise ValueError(f"Expected exactly one occurrence of {old} in {file}")
        data = data.replace(old, new)
    file.write_text(data, encoding="utf8")

# Only per-seat derived values change. In particular, Encoded ACTING_SEAT, Cards and
# EncodePubFoePassive refer to the same decision across all of its frames.
enc = build / "HostSrc/SpireHost.Obs/Encoding"
replace(enc / "ObsEncoder.Calc.cs", [
    ("int actingSeat = g[Gl.ActingSeat];", "int actingSeat = CalculatedSeat;"),
    ("s == (_d.ActingSeat >= 0 ? _d.ActingSeat : 0)", "s == CalculatedSeat"),
])
for suffix in ("Calc5", "Calc6"):
    replace(enc / f"ObsEncoder.{suffix}.cs", [
        ("int seat = _d != null && _d.ActingSeat >= 0 && _d.ActingSeat < _nSeats ? _d.ActingSeat : 0;",
         "int seat = CalculatedSeat;")
    ])
replace(enc / "ObsEncoder.PublicV2.cs", [
    ("int seat = _d != null && _d.ActingSeat >= 0 ? _d.ActingSeat : 0;", "int seat = CalculatedSeat;"),
    ("int seat = _d.ActingSeat >= 0 ? _d.ActingSeat : 0;", "int seat = CalculatedSeat;"),
])

# Capture only runs at rest in the player play phase. Thus no enemy is
# performing an intent and no player has opened the next room's menu.
replace(build / "Shim/RunContext.cs", [
    ("SpireAdvisor.Game.IntentTracker.IntentPerformed(enemy)", "false"),
    ('DecisionKind SeatScreen(int seat) => throw new NotSupportedException("SpireAdvisor encodes single-seat runs only")',
     'DecisionKind SeatScreen(int seat) => DecisionKind.Combat'),
    ('int SeatStatusBits(int seat) => throw new NotSupportedException("SpireAdvisor encodes single-seat runs only")',
     'int SeatStatusBits(int seat) => 0'),
])

# The upstream scanner includes UI, event capture and action execution that this
# assembly never needs. Reuse only the read-only combat enumerator.
rooms = (mod / "src/Decisions/Rooms.cs").read_text(encoding="utf8")
combat = rooms[:rooms.index("public static class RoomDecisions")]
first = combat.index("            CombatSeatInfo seat = info.SeatSlot(0, player);")
end = combat.index("        }\n        finally", first)
combat = combat[:first] + """            var players = d.Episode.Run.Players;
            int active = 0;
            for (int s = 0; s < players.Count; s++)
            {
                var actor = players[s];
                CombatSeatInfo seat = info.SeatSlot(s, actor);
                seat.State = CombatReadiness.Seat(cm, rm, actor, ReferenceEquals(actor, player));
                seat.ReadyToEndTurn = seat.State == NotReady.ReadyToEndTurn;
                if (seat.State != NotReady.Ready) continue;
                EnumerateSeat(rm, info, seat, d);
                d.ActingSeat = ++active == 1 ? s : -1;
            }
""" + combat[end:]
(build / "CombatDecision.cs").write_text(combat, encoding="utf8")
subprocess.run(["dotnet", "build", "CoSpiralEncoder.csproj", "-c", "Release",
                "-p:GameData=" + str(args.game.resolve()),
                "-p:Publicized=" + str(args.publicized.resolve())], cwd=build, check=True)
shutil.copy2(build / "bin/Release/net9.0/CoSpiralEncoder.dll", out)
