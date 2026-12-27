"""Build architecture-specific macOS Python trees directly in the mod ZIP."""
import concurrent.futures
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tarfile
import time
import urllib.request
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

HERE = Path(__file__).resolve().parent
LOCK = json.loads((HERE / "runtime-lock.json").read_bytes())
ARCHS = ("arm64", "x86_64")


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def fetch(cache, entry):
    target = cache / entry["file"]
    if target.exists() and sha256(target) == entry["sha256"]:
        return
    part = target.with_suffix(".part")
    for attempt in range(3):
        try:
            with part.open("wb") as out:
                if "asset" in entry:
                    subprocess.run(["gh", "api", "-H", "Accept: application/octet-stream",
                                    f"repos/astral-sh/python-build-standalone/releases/assets/{entry['asset']}"],
                                   stdout=out, check=True, timeout=240)
                else:
                    with urllib.request.urlopen(entry["url"], timeout=60) as src:
                        shutil.copyfileobj(src, out, 1024 * 1024)
            if sha256(part) != entry["sha256"]:
                raise ValueError(f"SHA-256 mismatch for {target.name}")
            part.replace(target)
            print(f"Verified {target.name}", flush=True)
            return
        except (OSError, subprocess.SubprocessError) as exc:
            print(f"{target.name}: {exc}", flush=True)
            if attempt == 2:
                raise
            time.sleep(2 + attempt * 2)
        finally:
            part.unlink(missing_ok=True)


def prepare(cache, archs=ARCHS):
    cache.mkdir(parents=True, exist_ok=True)
    entries = [e for e in LOCK if e["arch"] == "both" or e["arch"] in archs]
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(lambda e: fetch(cache, e), entries))


def member(name, executable=False):
    if "\\" in name or ":" in name or {"", "..", "."}.intersection(name.split("/")):
        raise ValueError(f"Unsafe archive member {name}")
    info = ZipInfo(name)
    info.create_system = 3  # Preserve POSIX executable bits even when built on Windows.
    info.external_attr = (0o100755 if executable else 0o100644) << 16
    info.compress_type = ZIP_DEFLATED
    return info


def add_runtime(z, cache, arch):
    root = f"SpireAutopilot/advisor/runtime-{arch}/"
    site = "lib/python3.11/site-packages/"
    def write(path, src, executable):
        if path.lower().endswith((".dll", ".exe", ".pyd", ".bat", ".cmd", ".ps1", ".pyc")):
            return
        with z.open(member(root + path, executable), "w") as dest:
            shutil.copyfileobj(src, dest, 1024 * 1024)

    for entry in LOCK:
        if entry["arch"] not in ("both", arch):
            continue
        archive = cache / entry["file"]
        if "asset" in entry:
            with tarfile.open(archive, "r|gz") as source:
                for item in source:
                    path = item.name.removeprefix("python/")
                    if not item.isfile() or not (path == "bin/python3.11" or
                            path == "lib/libpython3.11.dylib" or path.startswith("lib/python3.11/")):
                        continue
                    if path.startswith((site + "pip", "lib/python3.11/ensurepip/",
                                        "lib/python3.11/test/", "lib/python3.11/idlelib/",
                                        "lib/python3.11/tkinter/", "lib/python3.11/lib-dynload/_tkinter")):
                        continue
                    with source.extractfile(item) as src:
                        write(path, src, bool(item.mode & 0o111))
        else:
            with ZipFile(archive) as wheel:
                for item in wheel.infolist():
                    path = item.filename
                    if item.is_dir() or "/tests/" in path or path.startswith((
                            "torch/include/", "torch/share/cmake/", "torch/test/", "numpy/core/include/")):
                        continue
                    if ".data/" in path.split("/", 1)[0] + "/":
                        part = path.split("/", 2)
                        if part[1] not in {"purelib", "platlib"}:
                            continue
                        path = part[2]
                    with wheel.open(item) as src:
                        write(site + path, src, bool((item.external_attr >> 16) & 0o111))
    print(f"Packed native Python & PyTorch for {arch}", flush=True)
