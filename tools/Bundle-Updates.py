"""Prepare complete installations first, then derive updates from those exact files."""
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


def voice_files(stack, current, edition):
    platforms = PLATFORMS[edition.split("-")[0]]
    files = {}
    for preset in ("DaFeiYu", "Open"):
        pack = stack.enter_context(ZipFile(current / f"SpireAutopilot-Voice-{preset}-ZH-2.zip"))
        for key in inventory(pack, VOICE):
            if key.startswith(NATIVE):
                runtime, sep, _ = key[len(NATIVE):].partition("/")
                if sep and runtime not in platforms:
                    continue
            name = VOICE + "models/NOTICE-Kokoro.txt" if key == NOTICE and preset == "Open" else key
            if name in files:
                source, original = files[name]
                if digest(source, original) != digest(pack, key):
                    raise ValueError(f"Conflicting shared resource: {name}")
            else:
                files[name] = (pack, key)
    return files


def write_entries(out, entries):
    for name, (src, key) in entries.items():
        info = copy(src.getinfo(key))
        info.filename = name
        with src.open(key) as inp, out.open(info, "w") as target:
            shutil.copyfileobj(inp, target, 1024 * 1024)


def prepare_install(current, dest, edition):
    source = current / dest.name
    with ExitStack() as stack:
        original = stack.enter_context(ZipFile(source))
        existing = {n for n in inventory(original, ROOT) if n.startswith(VOICE)}
        wanted = voice_files(stack, current, edition) if edition.endswith("-Full") else {}
        if existing:
            if existing != wanted.keys() or any(
                    digest(original, name) != digest(src, key) for name, (src, key) in wanted.items()):
                raise ValueError(f"{source}: rebuild from clean inputs to replace stale voice files")
        shutil.copyfile(source, dest)
        if wanted and not existing:
            with ZipFile(dest, "a", compression=ZIP_DEFLATED) as out:
                write_entries(out, wanted)
            with ZipFile(dest) as result:
                for name, (src, key) in wanted.items():
                    if digest(result, name) != digest(src, key):
                        raise ValueError(f"Voice file mismatch in {dest.name}: {name}")


def build(args, edition):
    label = "Android-ONNX" if edition == "Android-ONNX-Full" else edition
    filename = f"SpireAutopilot-{args.version}-{label}-Update-from-{args.base}.zip"
    with TemporaryDirectory(dir=args.output) as tmp:
        install = Path(tmp) / f"SpireAutopilot-{args.version}-{edition}.zip"
        patch = Path(tmp) / filename
        prepare_install(args.current, install, edition)
        with ZipFile(args.previous / f"SpireAutopilot-{args.base}-{edition}.zip") as old, ZipFile(install) as new:
            for archive, version in ((old, args.base), (new, args.version)):
                mod = json.loads(archive.read(ROOT + "SpireAutopilot.json"))
                if mod["id"] != "SpireAutopilot" or mod["version"] != version:
                    raise ValueError(archive.filename)
            parts = {}
            for name in inventory(new, ROOT):
                before = old.NameToInfo.get(name)
                after = new.getinfo(name)
                if (before is None or before.CRC != after.CRC or before.file_size != after.file_size
                        or before.external_attr != after.external_attr or before.create_system != after.create_system
                        or digest(old, name) != digest(new, name)):
                    parts[name] = (new, name)
            with ZipFile(patch, "w", compression=ZIP_DEFLATED) as out:
                write_entries(out, parts)
            with ZipFile(patch) as delta:
                if inventory(delta, ROOT) != list(parts):
                    raise ValueError(filename)
                for name in parts:
                    if (digest(delta, name) != digest(new, name)
                            or delta.getinfo(name).external_attr != new.getinfo(name).external_attr):
                        raise ValueError(f"{filename}: {name}")
        install.replace(args.output / install.name)
        patch.replace(args.output / filename)
        print(edition, "installation and update verified", flush=True)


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
