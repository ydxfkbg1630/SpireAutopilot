"""Build Android Light with the solver from the matching Android ONNX release.

python tools/Package-AndroidLight.py --game /path/to/data_sts2_windows_x86_64 \
  --full SpireAutopilot-0.5.57-Android-ONNX-Full.zip --output artifacts/release
"""
import argparse
import hashlib
import json
import subprocess
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


def package(game, full, output):
    root = Path(__file__).resolve().parents[1]
    folder = root / "artifacts" / "android-light"
    prefix = "SpireAutopilot/"
    files = {name: (root / name).read_bytes() for name in (
        "SpireAutopilot.json", "DefaultAutopilotConfig.json", "DefaultCombatSolverConfig.json",
        "LICENSE", "NOTICE")}
    manifest = json.loads(files["SpireAutopilot.json"])
    version = manifest["version"]
    solver = "SpireAutopilot.CombatSolver.dll"
    if manifest["extra_dlls"] != [solver] or manifest["affects_gameplay"] or manifest.get("dependencies"):
        raise ValueError("Expected the client-only light manifest with the bundled solver.")
    defaults = json.loads(files["DefaultAutopilotConfig.json"])
    if defaults.get("ApiKey") or defaults.get("ApiKeyProtected") or defaults["Navigation"] or defaults["BattleMethod"]:
        raise ValueError("Expected public light defaults with API navigation and local combat.")
    with ZipFile(full) as archive:
        base = json.loads(archive.read(prefix + "SpireAutopilot.json"))
        if base["version"] != version or base["id"] != manifest["id"]:
            raise ValueError("Full and light versions must match.")
        for name in (solver, "CombatSolver.LICENSE", "CombatSolver.NOTICE.md"):
            files[name] = archive.read(prefix + name)
    subprocess.run(["dotnet", "build", str(root / "source/SpireAutopilot.csproj"), "-c", "Release",
                    "-m:2", "-o", str(folder), f"-p:GameData={game.resolve()}", "-p:SpireAndroidBuild=true",
                    "-p:SpireWorkshopBuild=true", "-p:EnableDiagnostics=false", "-p:DebugType=None",
                    "-p:NuGetAudit=false", "--nologo", "-v:q"], check=True, cwd=root)
    dll = files["SpireAutopilot.dll"] = (folder / "SpireAutopilot.dll").read_bytes()
    for token in (b"AndroidCredential", b"InputEventScreenTouch", b"TickIncomingPotion",
                  b"CoopTurnSearch", b"CaptureHex", version.encode()):
        if token not in dll:
            raise ValueError(f"Missing Android light feature {token}")
    for token in (b"RunNative", b"SpireAutopilot.Advisor.zip", b"Microsoft.ML.OnnxRuntime"):
        if token in dll:
            raise ValueError(f"Unexpected full-edition reference {token}")
    for name in ("SpireAutopilot.dll", solver):
        if b".pdb" in files[name] or b"RSDS" in files[name]:
            raise ValueError(f"Unexpected debug symbols in {name}")
    output.mkdir(parents=True, exist_ok=True)
    dest = output / f"SpireAutopilot-{version}-Android-Light.zip"
    with ZipFile(dest, "w", ZIP_DEFLATED, compresslevel=9) as archive:
        for name, data in files.items():
            archive.writestr(prefix + name, data)
    with ZipFile(dest) as archive:
        if archive.namelist() != [prefix + name for name in files] or any(
            archive.read(prefix + name) != data for name, data in files.items()
        ):
            raise ValueError("Archive verification failed.")
    print(json.dumps({"name": dest.name, "bytes": dest.stat().st_size,
                      "sha256": hashlib.sha256(dest.read_bytes()).hexdigest(),
                      "files": {k: hashlib.sha256(v).hexdigest() for k, v in files.items()}}, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for opt in ("game", "full", "output"):
        parser.add_argument("--" + opt, type=Path, required=True)
    package(**vars(parser.parse_args()))
