"""Package the tested full and Steam Workshop builds for one GitHub release."""

import argparse
import hashlib
import json
import re
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile


SOLVER = "SpireAutopilot.CombatSolver.dll"


def check_components(content: Path, version: str, *, full: bool) -> None:
    # The two 0.5.39 builds share assembly versions. Check the actual bridge
    # and solver metadata names as well, before compressing the model weights.
    pilot = (content / "SpireAutopilot.dll").read_bytes()
    solver = (content / SOLVER).read_bytes()
    if (version + ".0\0").encode("utf-16-le") not in pilot:
        raise ValueError(f"Assembly and manifest versions differ in {content}")
    if (b"SpireAdvisorBridge\0" in pilot) != full:
        raise ValueError(f"Wrong edition of SpireAutopilot.dll in {content}")
    for image, names in (
        (pilot, (b"CoopRun", b"CoopTeam", b"CoopHexRoute")),
        (solver, (b"HexSimulation", b"HexRouteStamp", b"LiveChoicePolicy", b"ResolveAlly")),
    ):
        for name in names:
            if name + b"\0" not in image:
                raise ValueError(f"Missing multiplayer/Hextech component {name.decode()} in {content}")


def stage_version(content: Path, *, full: bool) -> str:
    manifest = json.loads((content / "SpireAutopilot.json").read_text("utf-8-sig"))
    version = manifest["version"]
    if manifest.get("affects_gameplay") is not False:
        raise ValueError(f"Native multiplayer would require teammates to install this build: {content}")
    if manifest.get("dependencies") or manifest.get("extra_dlls") != [SOLVER]:
        raise ValueError(f"Expected a standalone client with only its embedded solver: {content}")
    if manifest["id"] != "SpireAutopilot" or not re.fullmatch(r"[0-9]+(?:\.[0-9]+){2}", version):
        raise ValueError(f"Unexpected mod ID or version in {content}")
    required = {
        "SpireAutopilot.json", "SpireAutopilot.dll", SOLVER,
        "CombatSolver.LICENSE", "CombatSolver.NOTICE.md", "LICENSE", "NOTICE",
        "DefaultAutopilotConfig.json", "DefaultCombatSolverConfig.json",
    }
    if full:
        required.add("advisor")
        if (content / "coop").is_dir():
            required.add("coop")
            coop = content / "coop"
            for asset in ("CoSpiralEncoder.dll", "worker.py", "pinned_weights.py", "src/spiral_policy.py",
                          "configs/catalog.cfg", "configs/vocab.cfg", "configs/removal-ratings.cfg",
                          "weights/cospiral-2-4p.cfg", "LICENSE", "LICENSE.SpireNet", "NOTICE.md"):
                if not (coop / asset).is_file():
                    raise ValueError(f"Missing CoSpiral asset {asset}")
            with (coop / "weights/cospiral-2-4p.safetensors").open("rb") as checkpoint:
                if hashlib.file_digest(checkpoint, "sha256").hexdigest() != "e27a35dc2af188f2cd6860bc3718d2a6d80b897695292002c8c7f5a6ffceccaa":
                    raise ValueError("Unexpected CoSpiral checkpoint")
            if len(list(coop.rglob("*.safetensors"))) != 1 or any(coop.rglob("*.json")):
                raise ValueError("Use one CoSpiral checkpoint and scanner-safe .cfg files")
        if not (content / "advisor" / "SpireAdvisor.dll").is_file():
            raise ValueError(f"Missing bundled SpireAdvisor in {content}")
        records = json.loads(Path(__file__).with_name("AdvisorWeights.json").read_bytes())["models"]
        expected = {entry["file"]: entry["sha256"] for entry in records}
        roles = {name.split("-", 1)[0] for name in expected}
        if len(records) != 6 or roles != {"DEFECT", "FOOL", "IRONCLAD", "NECROBINDER", "REGENT", "SILENT"}:
            raise ValueError("Expected one SpireAdvisor weight per character")
        models = content / "advisor" / "models"
        actual = {}
        for file in content.rglob("*.pt"):
            with file.open("rb") as src:
                actual[file.relative_to(models).as_posix()] = hashlib.file_digest(src, "sha256").hexdigest()
        if actual != expected:
            raise ValueError("Bundled weights differ from AdvisorWeights.json")
    actual = {entry.name for entry in content.iterdir()}
    if actual != required:
        raise ValueError(f"Unexpected staging layout at {content}: {sorted(actual ^ required)}")
    check_components(content, version, full=full)
    return version


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", required=True, type=Path, help="Full build content directory")
    parser.add_argument("--workshop", required=True, type=Path, help="Steam upload content directory")
    parser.add_argument("--output", required=True, type=Path, help="Release ZIP directory")
    args = parser.parse_args()
    version = stage_version(args.full, full=True)
    if stage_version(args.workshop, full=False) != version:
        parser.error("Use full and Workshop builds with matching versions.")
    if len({hashlib.sha256((root / SOLVER).read_bytes()).digest() for root in (args.full, args.workshop)}) != 1:
        parser.error("Both editions must ship the same tested CombatSolver binary.")
    output = args.output.resolve()
    if any(output.is_relative_to(path.resolve()) for path in (args.full, args.workshop)):
        parser.error("Choose an output directory outside both content directories.")
    output.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=output) as temporary:
        for edition, content in (("Windows-Full", args.full), ("Windows-Light", args.workshop)):
            archive = Path(temporary) / f"SpireAutopilot-{version}-{edition}.zip"
            with ZipFile(archive, "w", ZIP_DEFLATED) as package:
                for file in sorted(content.rglob("*")):
                    if file.is_file():
                        package.write(file, Path("SpireAutopilot") / file.relative_to(content))
        for archive in sorted(Path(temporary).glob("*.zip")):
            print(archive.replace(output / archive.name))


if __name__ == "__main__":
    main()
