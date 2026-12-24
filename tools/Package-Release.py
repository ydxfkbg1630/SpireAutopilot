"""Package the tested full and Steam Workshop builds for one GitHub release."""

import argparse
import json
import re
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile


def stage_version(content: Path, *, full: bool) -> str:
    manifest = json.loads((content / "SpireAutopilot.json").read_text("utf-8-sig"))
    version = manifest["version"]
    if manifest.get("affects_gameplay") is not False:
        raise ValueError(f"Native multiplayer would require teammates to install this build: {content}")
    if manifest["id"] != "SpireAutopilot" or not re.fullmatch(r"[0-9]+(?:\.[0-9]+){2}", version):
        raise ValueError(f"Unexpected mod ID or version in {content}")
    required = {
        "SpireAutopilot.json", "SpireAutopilot.dll", "SpireAutopilot.CombatSolver.dll",
        "CombatSolver.LICENSE", "CombatSolver.NOTICE.md", "LICENSE", "NOTICE",
        "DefaultAutopilotConfig.json", "DefaultCombatSolverConfig.json",
    }
    if full:
        required.add("advisor")
        if not (content / "advisor" / "SpireAdvisor.dll").is_file():
            raise ValueError(f"Missing bundled SpireAdvisor in {content}")
    actual = {entry.name for entry in content.iterdir()}
    if actual != required:
        raise ValueError(f"Unexpected staging layout at {content}: {sorted(actual ^ required)}")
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
    output = args.output.resolve()
    if any(output.is_relative_to(path.resolve()) for path in (args.full, args.workshop)):
        parser.error("Choose an output directory outside both content directories.")
    output.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=output) as temporary:
        for edition, content in (("Windows", args.full), ("Workshop", args.workshop)):
            archive = Path(temporary) / f"SpireAutopilot-{version}-{edition}.zip"
            with ZipFile(archive, "w", ZIP_DEFLATED) as package:
                for file in sorted(content.rglob("*")):
                    if file.is_file():
                        package.write(file, Path("SpireAutopilot") / file.relative_to(content))
        for archive in sorted(Path(temporary).glob("*.zip")):
            print(archive.replace(output / archive.name))


if __name__ == "__main__":
    main()
