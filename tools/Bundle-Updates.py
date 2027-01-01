"""Build single-download overlays from the previous and current installation archives."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from copy import copy
from hashlib import file_digest
import json
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from zipfile import ZipFile, ZIP_DEFLATED

ROOT = "SpireAutopilot/"
VOICE = ROOT + "voice/"
NATIVE = VOICE + "native/"
NOTICE = VOICE + "models/NOTICE.txt"
PLATFORMS = {"Windows": {"win-x64"}, "macOS": {"osx-arm64", "osx-x64"}, "Android": {"android-arm64"}}
EDITIONS = ("Windows-Full", "macOS-Full", "Android-ONNX-Full", "Windows-Light", "macOS-Light", "Android-Light")


def digest(archive, name):
    with archive.open(name) as stream:
        return file_digest(stream, "sha256").digest()


def inventory(archive, prefix):
    names = [i.filename for i in archive.infolist() if not i.is_dir()]
    if len({n.casefold() for n in names}) != len(names) or any(
            not n.startswith(prefix) or ".." in n.split("/") or "\\" in n for n in names):
        raise ValueError(f"Unexpected ZIP layout in {archive.filename}")
    return names


def build(args, edition):
    label = "Android-ONNX" if edition == "Android-ONNX-Full" else edition
    filename = f"SpireAutopilot-{args.version}-{label}-Update-from-{args.base}.zip"
    platforms = PLATFORMS[edition.split("-")[0]]
    with ExitStack() as stack:
        def open_zip(path):
            return stack.enter_context(ZipFile(path))

        old = open_zip(args.previous / f"SpireAutopilot-{args.base}-{edition}.zip")
        new = open_zip(args.current / f"SpireAutopilot-{args.version}-{edition}.zip")
        for archive, version in ((old, args.base), (new, args.version)):
            mod = json.loads(archive.read(ROOT + "SpireAutopilot.json"))
            if mod["id"] != "SpireAutopilot" or mod["version"] != version:
                raise ValueError(archive.filename)
        # Derive the complete delta from each edition, including renamed weights,
        # Python inference code, notices, vocabulary and Android ONNX checksums.
        parts = {}
        for name in inventory(new, ROOT):
            before = old.NameToInfo.get(name)
            after = new.getinfo(name)
            if (before is None or before.CRC != after.CRC or before.file_size != after.file_size
                    or before.external_attr != after.external_attr or digest(old, name) != digest(new, name)):
                parts[name] = new

        for preset in ("DaFeiYu", "Open"):
            voice = open_zip(args.current / f"SpireAutopilot-Voice-{preset}-ZH-2.zip")
            for name in inventory(voice, VOICE):
                if name.startswith(NATIVE):
                    runtime, sep, _ = name[len(NATIVE):].partition("/")
                    if sep and runtime not in platforms:
                        continue
                if name == NOTICE and preset == "Open":
                    parts[VOICE + "models/NOTICE-Kokoro.txt"] = voice
                elif name not in parts:
                    parts[name] = voice
                elif digest(parts[name], name) != digest(voice, name):
                    raise ValueError(f"Conflicting shared resource: {name}")

        def source_path(name):
            return NOTICE if name == VOICE + "models/NOTICE-Kokoro.txt" else name

        with TemporaryDirectory(dir=args.output) as tmp:
            dest = Path(tmp) / filename
            with ZipFile(dest, "w", compression=ZIP_DEFLATED) as out:
                for name, src in parts.items():
                    key = source_path(name)
                    info = copy(src.getinfo(key))
                    info.filename = name
                    with src.open(key) as inp, out.open(info, "w") as target:
                        shutil.copyfileobj(inp, target, 1024 * 1024)
            with ZipFile(dest) as patch:
                if inventory(patch, ROOT) != list(parts):
                    raise ValueError(filename)
                for name, src in parts.items():
                    key = source_path(name)
                    if (digest(patch, name) != digest(src, key) or
                            patch.getinfo(name).external_attr != src.getinfo(key).external_attr):
                        raise ValueError(f"{filename}: {name}")
            dest.replace(args.output / filename)
        print(filename, (args.output / filename).stat().st_size, flush=True)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("previous", type=Path, help="Directory containing the six older installation ZIPs")
    cli.add_argument("current", type=Path, help="Directory with current installation ZIPs and both voice packs")
    cli.add_argument("output", type=Path)
    cli.add_argument("--base", required=True)
    cli.add_argument("--version", required=True)
    args = cli.parse_args()
    args.output.mkdir(exist_ok=True, parents=True)
    with ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(lambda target: build(args, target), EDITIONS))
