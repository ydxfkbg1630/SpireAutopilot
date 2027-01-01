"""Build and verify a single importable Android full mod. Python 3.11+, .NET 9."""
import argparse
import hashlib
import io
import json
import re
import shutil
import subprocess
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED

repo = Path(__file__).resolve().parents[1]
build = repo / "artifacts"
mod = "SpireAutopilot/"
onnx = mod + "advisor/onnx/"
lib = "OnnxLib/OnnxLib/"
arm = "runtimes/android-arm64/native/libonnxruntime.so"
version = json.loads((repo / "SpireAutopilot.json").read_bytes())["version"]
dependencies = {
    arm: "e19f4de4db144f316b5dd49b1ee9547132941afe2d9278a15ecdf4d68dcc640d",
    "Microsoft.ML.OnnxRuntime.dll": "e05bc3af19364b5cb8da143a3e0f295e1a277f035db52df6aa3fda3ce4202158",
    "System.Numerics.Tensors.dll": "9d96dc759fdb54cbc3c26ee65cfd78ff32e3745f418119cc0811e63d3f29ecb9",
    "OnnxLib.dll": "dc2a6b96aa4818520cbb7ae68f251cdf1f372207fdbec34e0fed88aabb994089",
}


models = {
    "DEFECT": "3cd81bfec438f0bdded9f25dbe6ff1268945db3362bad6a77d5dea38428f90bc",
    "FOOL": "ed8985f119d39d439395f066f4bcb474c9f6c8b12e75c58512129679ddb33df6",
    "IRONCLAD": "3be75b6d0ad1530263857aefedea91b38888bc112f74b501dce735ba125bab30",
    "NECROBINDER": "24d8383d1aac7ac99d796f544f45f985728bd186a86a95df0b3d4c20b1ab2149",
    "REGENT": "0be8ee02422c1422a95445e9fbb276720728fe84a982c64ce1526c7a524a6ab8",
    "SILENT": "ef9daa06dbde917d653e51680f70bb4da7f9aab657baa4ad635c84375d74c414"
}


def require(ok, name):
    if not ok:
        raise ValueError(name)


def digest(p):
    with p.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read_pinned(z, name, expected):
    data = z.read(name)
    require(hashlib.sha256(data).hexdigest() == expected, name)
    return data


def prepare(args):
    payload = {}
    reuse = not args.library
    if reuse:
        with ZipFile(args.base) as archive:
            base_version = json.loads(archive.read(mod + "SpireAutopilot.json"))["version"]
        if base_version != version:
            previous = {"0.5.57": "741df6e0d433c1592e60c1caaef92ba65d7e9fd9f2cb9a9d4f7355aee950a569",
                        "0.5.58": "023184d06133ca0b4e8a6b2f853cd3be4485239f6b65a04006c7b1e2b5ab1e5a"}
            require(base_version in previous and digest(args.base) == previous[base_version],
                    "expected 0.5.57, 0.5.58 or current Android ONNX archive")
            require(args.models, "older base requires updated IRONCLAD and SILENT exports via --models")
    prefix = onnx if reuse else lib
    with ZipFile(args.base) as z:
        # The 0.5.55 full mod is also distributed alone as an upgrade archive.
        if mod + "SpireAutopilot.dll" not in z.namelist():
            with ZipFile(io.BytesIO(z.read("SpireAutopilot-0.5.55-Android-Full.zip"))) as inner:
                base_files(inner, payload)
        else:
            base_files(z, payload)
    payload[mod + "SpireAutopilot.CombatSolver.dll"] = args.solver.read_bytes()
    require(hashlib.sha256(payload[mod + "SpireAutopilot.CombatSolver.dll"]).hexdigest()
            == "c6ed05cbe87b2eced976e67d1c3be97b36d38530ed10a8f9cca33a76c3be049d", "Hex Arena solver")
    with ZipFile(args.library or args.base) as z:
        for name, sha in dependencies.items():
            data = read_pinned(z, prefix + name, sha)
            payload[onnx + name] = data
            if name.endswith(".dll"):
                dest = build / "onnx" / name
                dest.parent.mkdir(parents=True, exist_ok=True)
                dest.write_bytes(data)
            else:
                require(data[:6] == b"\x7fELF\x02\x01" and data[18:20] == b"\xb7\x00", "ARM64 ELF")
        for name in ("Managed", "ONNX-Runtime", "Tensors"):
            for kind in ("LICENSE", "NOTICES"):
                f = f"licenses/{name}-{kind}.txt"
                payload[onnx + f] = z.read(prefix + f)
    ref = onnx + "licenses/SpireAdvisorONNX-LICENSE.txt"
    with ZipFile(args.reference or args.base) as z:
        payload[ref] = z.read(ref if reuse else "SpireAdvisorONNX/LICENSE.txt")
    for project, out in (("source/SpireAutopilot.csproj", "mod"), ("native/SpireAutopilot.Native.csproj", "onnx")):
        subprocess.run(["dotnet", "build", project, "-c", "Release", "-o", str(build / out),
                        "-p:GameData=" + str(args.game.resolve()), "-p:NuGetAudit=false",
                        "-p:DebugType=None", "--nologo", "-v:q"], cwd=repo, check=True)
    payload[mod + "SpireAutopilot.dll"] = (build / "mod/SpireAutopilot.dll").read_bytes()
    payload[onnx + "SpireAutopilot.Native.dll"] = (build / "onnx/SpireAutopilot.Native.dll").read_bytes()
    for item in ("SpireAutopilot.json", "DefaultAutopilotConfig.json", "DefaultCombatSolverConfig.json", "LICENSE", "NOTICE"):
        payload[mod + item] = (repo / item).read_bytes()
    meta = json.loads(payload[mod + "SpireAutopilot.json"])
    require(meta["id"] == "SpireAutopilot" and meta["has_dll"] and meta["affects_gameplay"] is False and
            meta["extra_dlls"] == ["SpireAutopilot.CombatSolver.dll"], "manifest")
    defaults = json.loads(payload[mod + "DefaultAutopilotConfig.json"])
    require(not defaults.get("ApiKey") and not defaults.get("ApiKeyProtected") and
            defaults["BattleMethod"] == 0 and defaults["Navigation"] == 1 and
            defaults["CoopPlayIntervalSeconds"] == 1 and defaults["CoopDecisionCooldownSeconds"] == 5, "defaults")
    for key in (b"RunNative", b"SpireAutopilot.Advisor.zip", b"InstallMapProjection", b"AndroidCredential",
                b"CoopTurnSearch", b"CoopPotionSupport", b"CaptureHex", b"TryContinueAdvice",
                b"CoopCardOrder", b"CoopEndTurn", b"CoopCombatPacing", b"TickIncomingPotion", version.encode()):
        require(key in payload[mod + "SpireAutopilot.dll"], key)
    private = re.compile(rb"sk-[a-zA-Z0-9_-]{24,}|gh[pousr]_[a-zA-Z0-9]{32,}|[A-Za-z]:[\\/]+Users[\\/]+17868|BEGIN [A-Z ]*PRIVATE KEY")
    for name, data in payload.items():
        if not name.endswith(".so"):
            require(not private.search(data) and not private.search(data.replace(b"\0", b"")), name)
    return payload


def base_files(z, payload):
    previous = json.loads(z.read(mod + "SpireAutopilot.json"))["version"]
    require(previous in ("0.5.55", "0.5.57", "0.5.58", version), "base")
    for name in ("CombatSolver.LICENSE", "CombatSolver.NOTICE.md", "advisor/LICENSE", "advisor/NOTICE.txt"):
        payload[mod + name] = z.read(mod + name)
    for name in ("NOTICE.txt", "homespire-LICENSE.txt", "homespire-NOTICE.txt"):
        payload[mod + "advisor/" + name] = (repo / "tools/onnx" / name).read_bytes()
    # The previous Android release embeds the scanner and vocabulary as a complete ZIP resource.
    scanner = repo / "source/AndroidAdvisor.zip"
    if not scanner.exists():
        prev = z.read(mod + "SpireAutopilot.dll")
        pos = prev.find(b"PK\x03\x04")
        while pos >= 0:
            end = prev.find(b"PK\x05\x06", pos)
            if end < 0:
                break
            blob = prev[pos:end + 22]
            if hashlib.sha256(blob).hexdigest() == "7257deb30876a14d57c4fe24900bb8724e66f6695f5c7f33bb5ce9d578811fea":
                scanner.write_bytes(blob)
                break
            pos = prev.find(b"PK\x03\x04", pos + 1)
    require(digest(scanner) == "7257deb30876a14d57c4fe24900bb8724e66f6695f5c7f33bb5ce9d578811fea", "embedded scanner")


def package(args):
    payload = prepare(args)
    weights = json.loads((repo / "tools/AdvisorWeights.json").read_bytes())["models"]
    reports = {}
    for source in weights:
        role = source["file"].split("-")[0]
        if not args.models or not (args.models / (role + ".onnx")).is_file():
            name = onnx + "models/" + role + ".onnx"
            with ZipFile(args.base) as base:
                reports[role] = base.read(name + ".sha256").decode("ascii").strip()
            require(reports[role] == models[role], f"Update {role} via --models")
            payload[name] = None
            payload[name + ".sha256"] = (reports[role] + "\n").encode("ascii")
            continue
        f = args.models / (role + ".onnx")
        report = json.loads((args.models.parent / (role + ".json")).read_bytes())
        sha = digest(f)
        require(report["source"] == source and sha == report["sha256"] and
                sha == f.with_suffix(".onnx.sha256").read_text().strip(), role)
        require(len(report["tests"]) >= 3 and all(max(t["errors"].values()) < 0.0001 for t in report["tests"]), role)
        if role == "IRONCLAD":
            require(sha in (repo / "native/LocalPolicy.cs").read_text(encoding="utf-8"),
                    "Check the MAP_AHEAD model hash in native/LocalPolicy.cs before rebuilding")
        reports[role] = sha
        payload[onnx + "models/" + f.name] = f
        payload[onnx + "models/" + f.name + ".sha256"] = (sha + "\n").encode("ascii")
    require(len(reports) == 6, "six character models")
    args.output.mkdir(exist_ok=True, parents=True)
    dest = args.output / f"SpireAutopilot-{version}-Android-ONNX-Full.zip"
    require(args.base.resolve() != dest.resolve(), "Use a separate output directory")
    tmp = dest.with_suffix(".tmp")
    try:
        with ZipFile(tmp, "w", ZIP_DEFLATED, compresslevel=2) as z:
            for name, data in payload.items():
                if data is None:
                    with ZipFile(args.base) as base, base.open(name) as src, z.open(name, "w") as dst:
                        shutil.copyfileobj(src, dst, 1024 * 1024)
                elif isinstance(data, Path):
                    z.write(data, name, compresslevel=2)
                else:
                    z.writestr(name, data, compresslevel=5)
        with ZipFile(tmp) as z:
            require(z.namelist() == list(payload), "archive layout")
            for name, data in payload.items():
                with z.open(name) as stream:
                    expected = reports[Path(name).stem] if name.endswith(".onnx") else hashlib.sha256(data).hexdigest()
                    require(hashlib.file_digest(stream, "sha256").hexdigest() == expected, name)
        tmp.replace(dest)
    finally:
        tmp.unlink(missing_ok=True)
    evidence = {"name": dest.name, "sha256": digest(dest), "bytes": dest.stat().st_size, "files": len(payload),
                "models": reports, "binaries": {n: hashlib.sha256(b).hexdigest()
                for n, b in payload.items() if n.endswith((".dll", ".so"))}}
    (build / "package.json").write_text(json.dumps(evidence, indent=2), encoding="utf8")
    print(dest, evidence["bytes"], evidence["sha256"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("base", "solver", "game", "output"):
        parser.add_argument("--" + option, type=Path, required=True)
    for option in ("library", "reference", "models"):
        parser.add_argument("--" + option, type=Path)
    args = parser.parse_args()
    if bool(args.library) != bool(args.reference) or (args.library and not args.models):
        parser.error("Supply --library, --reference and --models together when using the legacy 0.5.55 build.")
    package(args)
