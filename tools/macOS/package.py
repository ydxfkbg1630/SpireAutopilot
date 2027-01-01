"""Create the two macOS editions from Mac-specific DLLs and matching release inputs.

Requires Python 3.11+, gh, and the matching Windows and Workshop archives.
The Windows archives supply only managed assemblies, shared data and licenses.
"""
import argparse
from hashlib import file_digest, sha256 as digest_bytes
import json
from pathlib import Path
import re
import shutil
from tempfile import TemporaryDirectory
from zipfile import ZipFile

from runtime import ARCHS, HERE, add_runtime, member, prepare, sha256

ROOT = "SpireAutopilot/"
ADVISOR = ROOT + "advisor/"
CORE = ("SpireAutopilot.json", "SpireAutopilot.CombatSolver.dll", "DefaultAutopilotConfig.json",
        "DefaultCombatSolverConfig.json", "LICENSE", "NOTICE", "CombatSolver.LICENSE",
        "CombatSolver.NOTICE.md")
WEIGHTS = {m["file"]: m["sha256"] for m in
           json.loads((HERE.parent / "AdvisorWeights.json").read_bytes())["models"]}


def require(ok, text):
    if not ok:
        raise ValueError(text)


def write_advisor(z, src):
    for info in src.infolist():
        if not info.filename.startswith(ADVISOR):
            continue
        name = info.filename.removeprefix(ADVISOR)
        if name in ("SpireAdvisor.config.json", "SpireAdvisor.dll", "LICENSE", "NOTICE.txt", "homespire-LICENSE.txt", "homespire-NOTICE.txt") or (
                name.startswith("vocab/") and name.endswith(".json")) or (
                name.startswith("server/") and name.endswith(".py") and name != "server/mirror_probe.py"):
            z.writestr(member(info.filename), src.read(info))
        elif name.startswith("models/") and name.removeprefix("models/") in WEIGHTS:
            with src.open(info) as inp, z.open(member(info.filename), "w") as dest:
                shutil.copyfileobj(inp, dest, 1024 * 1024)
    script = (HERE / "start_server.sh").read_bytes().replace(b"\r\n", b"\n")
    z.writestr(member(ADVISOR + "server/start_server.sh", True), script)
    z.writestr(member(ADVISOR + "runtime-lock.json"), (HERE / "runtime-lock.json").read_bytes())


def verify(path, version, full, dll):
    with ZipFile(path) as z:
        names = z.namelist()
        require(len(names) == len(set(n.casefold() for n in names)), "Case-insensitive path collision")
        require(all(n.startswith(ROOT) and not n.lower().endswith((".exe", ".pyd", ".ps1")) and
                    (not n.lower().endswith(".dll") or n in [ROOT + "SpireAutopilot.dll",
                     ROOT + "SpireAutopilot.CombatSolver.dll", ADVISOR + "SpireAdvisor.dll"])
                    for n in names), "Unexpected binary or path")
        manifest = json.loads(z.read(ROOT + "SpireAutopilot.json"))
        require(manifest["id"] == "SpireAutopilot" and manifest["version"] == version and
                manifest["affects_gameplay"] is False and manifest["extra_dlls"] ==
                ["SpireAutopilot.CombatSolver.dll"], "Unexpected manifest")
        data = z.read(ROOT + "SpireAutopilot.dll")
        require(data == dll.read_bytes() and b"MacKeychain\0" in data and
                (version + ".0\0").encode("utf-16-le") in data and
                (b"SpireAdvisorBridge\0" in data) == full, "Wrong Mac assembly")
        require(not re.search(rb"(?:sk-[\w-]{22,}|gh[pousr]_[a-z0-9]{32,})", data.replace(b"\x00", b"")),
                "Credential found in assembly")
        if full:
            require(len({n.split("-")[0] for n in WEIGHTS}) == len(WEIGHTS) == 6, "Six roles expected")
            for name in ("SpireAdvisor.dll", "server/advisor_server.py", "server/start_server.sh",
                         "vocab/catalog.json", "vocab/vocab.json"):
                require(ADVISOR + name in names, name)
            spirit = json.loads((HERE.parent / "spirit/v0115.json").read_bytes())
            for name, spec in spirit.items():
                require(digest_bytes(z.read(ADVISOR + name)).hexdigest() == spec["sha256"],
                        f"Spire Spirit v5 support missing or outdated in {name}")
            for arch in ARCHS:
                runtime = ADVISOR + f"runtime-{arch}/"
                header = {"arm64": "cffaedfe0c000001", "x86_64": "cffaedfe07000001"}[arch]
                require(z.getinfo(runtime + "bin/python3.11").external_attr >> 16 & 0o111, arch)
                for name in ("bin/python3.11", "lib/libpython3.11.dylib",
                             "lib/python3.11/site-packages/torch/lib/libtorch_cpu.dylib"):
                    with z.open(runtime + name) as f:
                        require(f.read(8).hex() == header, f"Wrong CPU for {arch} {name}")
        else:
            require(len(names) == len(CORE) + 1, "Unexpected files in light package")
        found = {}
        for name in names:
            with z.open(name) as stream:
                if name.endswith(".pt"):
                    found[name.removeprefix(ADVISOR + "models/")] = file_digest(stream, "sha256").hexdigest()
                else:
                    while stream.read(1024 * 1024):
                        pass
        require(found == (WEIGHTS if full else {}), "Checkpoint digest mismatch")
    print(path.name, path.stat().st_size, sha256(path), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", required=True, type=Path)
    parser.add_argument("--light", required=True, type=Path)
    parser.add_argument("--windows", required=True, type=Path)
    parser.add_argument("--workshop", type=Path, help="Defaults to the sibling Windows-Light ZIP")
    parser.add_argument("--cache", required=True, type=Path, help="Directory for pinned wheels and Python")
    args = parser.parse_args()
    output = args.windows.parent
    workshop = args.workshop or output / args.windows.name.replace("-Windows-Full.zip", "-Windows-Light.zip")
    require(workshop.resolve() != args.windows.resolve(), "Supply separate Windows-Full and Windows-Light archives")
    with ZipFile(args.windows) as src:
        version = json.loads(src.read(ROOT + "SpireAutopilot.json"))["version"]
    require(re.fullmatch(r"\d+\.\d+\.\d+", version), "Version format")
    require(args.full.is_file() and args.light.is_file() and workshop.is_file(), "Missing release input")
    prepare(args.cache)
    with TemporaryDirectory(dir=output) as tmp:
        targets = []
        for edition, dll, source in [("macOS-Light", args.light, workshop), ("macOS-Full", args.full, args.windows)]:
            full = edition == "macOS-Full"
            path = Path(tmp) / f"SpireAutopilot-{version}-{edition}.zip"
            with ZipFile(source) as src, ZipFile(path, "w") as z:
                for name in CORE:
                    z.writestr(member(ROOT + name), src.read(ROOT + name))
                z.writestr(member(ROOT + "SpireAutopilot.dll"), dll.read_bytes())
                if full:
                    write_advisor(z, src)
                    for arch in ARCHS:
                        add_runtime(z, args.cache, arch)
            verify(path, version, full, dll)
            targets.append(path)
        for path in targets:
            path.replace(output / path.name)


if __name__ == "__main__":
    main()
