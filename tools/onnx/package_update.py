"""Make a merge-only ZIP from two published Android ONNX archives (Python 3.11+)."""
import argparse
import hashlib
import json
import re
import shutil
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = "SpireAutopilot/"
MANIFEST = ROOT + "SpireAutopilot.json"
ONNX = ROOT + "advisor/onnx/"


def inventory(archive):
    files = {}
    for info in archive.infolist():
        name = info.filename
        if (not name.startswith(ROOT) or name in files or "\\" in name
                or any(p in ("", ".", "..") for p in name.split("/"))):
            raise ValueError(f"Unexpected file {name}")
        with archive.open(info) as stream:
            files[name] = hashlib.file_digest(stream, "sha256").hexdigest()
    manifest = json.loads(archive.read(MANIFEST))
    version = manifest["version"]
    if manifest["id"] != "SpireAutopilot" or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise ValueError("Unexpected mod or version")
    for name in (ROOT + "SpireAutopilot.dll", ROOT + "SpireAutopilot.CombatSolver.dll",
                 ONNX + "SpireAutopilot.Native.dll", ONNX + "runtimes/android-arm64/native/libonnxruntime.so"):
        if name not in files:
            raise ValueError(f"Expected full Android ONNX archive with {name}")
    models = [n for n in files if n.startswith(ONNX + "models/") and n.endswith(".onnx")]
    if len(models) != 6 or any(archive.read(n + ".sha256").decode().strip() != files[n] for n in models):
        raise ValueError("Expected six verified ONNX models")
    return version, files


def package(previous, current, output):
    with ZipFile(previous) as old, ZipFile(current) as new:
        base, before = inventory(old)
        version, after = inventory(new)
        if tuple(map(int, base.split("."))) >= tuple(map(int, version.split("."))):
            raise ValueError("Expected a newer target version")
        if before.keys() - after.keys():
            raise ValueError("A merge cannot remove obsolete files. Distribute the full package.")
        changes = [n for n, sha in after.items() if before.get(n) != sha]
        output.mkdir(parents=True, exist_ok=True)
        dest = output / f"SpireAutopilot-{version}-Android-ONNX-Update-from-{base}.zip"
        with ZipFile(dest, "x", ZIP_DEFLATED, compresslevel=9) as patch:
            for name in changes:
                with new.open(name) as src, patch.open(name, "w") as dst:
                    shutil.copyfileobj(src, dst, 1024 * 1024)
        with ZipFile(dest) as patch:
            merged = before.copy()
            for name in patch.namelist():
                with patch.open(name) as stream:
                    merged[name] = hashlib.file_digest(stream, "sha256").hexdigest()
            if merged != after or patch.namelist() != changes:
                raise ValueError("Merged files differ from full installation")
    with dest.open("rb") as stream:
        sha = hashlib.file_digest(stream, "sha256").hexdigest()
    print(json.dumps(dict(name=dest.name, bytes=dest.stat().st_size, sha256=sha,
                          changed=changes, reused=len(after)-len(changes)), indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("previous", "current", "output"):
        parser.add_argument(name, type=Path)
    package(**vars(parser.parse_args()))
