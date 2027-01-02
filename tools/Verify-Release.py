"""Verify release assets, download links, checksums and the Android migration notice."""
import argparse
from hashlib import file_digest
import json
from pathlib import Path
import re
import subprocess
from zipfile import ZipFile

EDITIONS = ("Windows-Full", "Windows-Light", "macOS-Full", "macOS-Light", "Android-ONNX-Full")
CHECKSUMS = "SHA256SUMS.txt"
VOICE_PACKS = {"SpireAutopilot-Voice-DaFeiYu-ZH-2.zip", "SpireAutopilot-Voice-Open-ZH-2.zip"}
ROOT = Path(__file__).resolve().parents[1]


def release_files(version, assets, notes, folder):
    prefix = f"SpireAutopilot-{version}-"
    current = tuple(map(int, version.split(".")))
    required = {f"{prefix}{edition}.zip" for edition in EDITIONS}
    local = {p.name for p in folder.glob(prefix + "*.zip") if p.is_file()}
    light = prefix + "Android-Light.zip"
    if current >= (0, 5, 59) or light in local or light in notes:
        required.add(light)
    if current == (0, 5, 59):
        required.update(f"{prefix}{edition}-Hotfix.zip" for edition in
                        ("Windows-Full", "Android-ONNX-Full", "Android-Light"))
    pattern = re.compile(re.escape(prefix) + r"Android-ONNX-Update-from-(\d+\.\d+\.\d+)\.zip")
    bases = {match[1] for name in local if (match := pattern.fullmatch(name))}
    labels = {"Android-ONNX"}
    if current >= (0, 5, 59):
        if not bases or (current == (0, 5, 59) and bases != {"0.5.58"}):
            raise SystemExit(f"Missing or invalid update base for {version}")
        labels.update(set(EDITIONS) - {"Android-ONNX-Full"}, {"Android-Light"})
        required.update(VOICE_PACKS | {CHECKSUMS})
        local.update(p.name for p in folder.glob("SpireAutopilot-Voice-*.zip") if p.is_file())
        if (folder / CHECKSUMS).is_file():
            local.add(CHECKSUMS)
    for base in bases:
        if tuple(map(int, base.split("."))) >= current:
            raise SystemExit(f"Invalid upgrade path from {base} to {version}")
        required.update(f"{prefix}{label}-Update-from-{base}.zip" for label in labels)
    for location, names in (("local", local), ("GitHub", set(assets))):
        if names != required:
            raise SystemExit(f"Unexpected or missing {location} files: " + ", ".join(sorted(names ^ required)))
    link = f"https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v{version}/"
    for name in sorted(required - {CHECKSUMS}):
        if link + name not in notes:
            raise SystemExit(f"Missing download link in release notes: {name}")
    if "APK" not in notes.upper() or "ONNX" not in notes.upper():
        raise SystemExit("Include the Android APK to ONNX migration notice")
    if bases and "完整更新" not in notes:
        raise SystemExit("Explain the launcher's 完整更新 option")
    return required


def verify_package(path):
    with ZipFile(path) as archive:
        names = archive.namelist()
        if len(set(names)) != len(names):
            raise SystemExit(f"Duplicate files in {path.name}")
        platform = path.name.split("-")[2]
        targets = {"Windows": {"win-x64"}, "Android": {"android-arm64"},
                   "macOS": {"osx-x64", "osx-arm64"}}[platform]
        root = "SpireAutopilot/"
        if path.name.endswith("-Hotfix.zip"):
            install = path.with_name(path.name.removesuffix("-Hotfix.zip") + ".zip")
            if set(names) != {root + "SpireAutopilot.dll", root + "SpireAutopilot.json"}:
                raise SystemExit(f"Unexpected hotfix contents: {path.name}")
            with ZipFile(install) as full:
                for name in names:
                    if archive.read(name) != full.read(name):
                        raise SystemExit(f"Hotfix differs from installation: {path.name} {name}")
            return
        voice = root + "voice/"
        native = voice + "native/"
        actual = {n[len(native):].split("/")[0] for n in names
                  if n.startswith(native) and "/" in n[len(native):]}
        if "-Light-" in path.name or path.name.endswith("-Light.zip"):
            if any(n.startswith((voice, root + "advisor/")) for n in names):
                raise SystemExit(f"Unexpected bundled models in {path.name}")
            return
        if actual != targets:
            raise SystemExit(f"Wrong voice runtimes in {path.name}")
        libraries = {"Windows": ("onnxruntime.dll", "sherpa-onnx-c-api.dll"),
                     "Android": ("libonnxruntime.so", "libsherpa-onnx-c-api.so"),
                     "macOS": ("libonnxruntime.dylib", "libsherpa-onnx-c-api.dylib")}
        required = {native + target + "/" + lib for target in targets for lib in libraries[platform]}
        required.update(voice + "models/" + model for model in (
            "asr/model.int8.onnx", "asr/tokens.txt", "dafeiyu/model.onnx", "dafeiyu/MODEL_CARD.txt",
            "dafeiyu/lexicon.txt", "dafeiyu/date.fst", "dafeiyu/phone.fst", "dafeiyu/number.fst",
            "dafeiyu/tokens.txt", "tts/model.int8.onnx", "tts/voices.bin", "tts/lexicon-zh.txt",
            "tts/tokens.txt", "NOTICE.txt", "NOTICE-Kokoro.txt"))
        if "-Update-from-" not in path.name:
            models = [n for n in names if n.startswith(root + "advisor/") and n.endswith((".pt", ".onnx"))]
            if len(models) != 6:
                raise SystemExit(f"Expected six character models in {path.name}")
        if path.name.startswith("SpireAutopilot-0.5.59-"):
            if platform == "Android":
                required.update(root + "advisor/onnx/models/" + card + ".onnx"
                                for card in ("SILENT", "IRONCLAD"))
            else:
                required.update(root + "advisor/models/" + weight for weight in
                                ("IRONCLAD-dread-v20261228.pt", "SILENT-dread-u4484-ema.pt"))
        missing = required - {i.filename for i in archive.infolist() if i.file_size}
        if missing:
            raise SystemExit(f"Incomplete package {path.name}: {sorted(missing)}")


def compare_update(path):
    stem = path.name.split("-Update-from-")[0]
    if stem.endswith("-Android-ONNX"):
        stem += "-Full"
    with ZipFile(path) as update, ZipFile(path.with_name(stem + ".zip")) as install:
        for item in update.infolist():
            full = install.getinfo(item.filename)
            if (item.file_size, item.CRC, item.external_attr) != (full.file_size, full.CRC, full.external_attr):
                raise SystemExit(f"Update differs from installation: {path.name} {item.filename}")
        if path.name.startswith("SpireAutopilot-0.5.59-"):
            def voices(archive):
                return {n for n in archive.namelist() if n.startswith("SpireAutopilot/voice/")}
            if voices(update) != voices(install):
                raise SystemExit(f"Voice inventory mismatch: {path.name}")


def read_checksums(folder, required):
    if CHECKSUMS not in required:
        return {}
    entries = {}
    for number, line in enumerate((folder / CHECKSUMS).read_text("utf-8-sig").splitlines(), 1):
        match = re.fullmatch(r"([0-9a-fA-F]{64})\s+\*?([^\s/\\]+\.zip)", line)
        if not match or match[2] in entries:
            raise SystemExit(f"Invalid or duplicate entry in {CHECKSUMS} at line {number}")
        entries[match[2]] = match[1].lower()
    missing_or_extra = entries.keys() ^ (required - {CHECKSUMS})
    if missing_or_extra:
        raise SystemExit(f"Unexpected or missing {CHECKSUMS} entries: " + ", ".join(sorted(missing_or_extra)))
    return entries


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("folder", type=Path)
    cli.add_argument("--draft", action="store_true", help="Check a draft before publishing")
    args = cli.parse_args()
    version = json.loads((ROOT / "SpireAutopilot.json").read_bytes())["version"]
    tag = "v" + version
    info = json.loads(subprocess.check_output(
        ["gh", "release", "view", tag, "--json", "assets,body,name,tagName,isDraft,isPrerelease,url"], cwd=ROOT))
    if info["tagName"] != tag or info["isDraft"] != args.draft or info["isPrerelease"]:
        raise SystemExit(f"Unexpected release status for {tag}")
    title = f"尖塔全程领航 {tag} · "
    if not info["name"].startswith(title) or not info["name"][len(title):].strip():
        raise SystemExit(f"Expected release title: {title}<topic>")
    assets = {entry["name"]: entry for entry in info["assets"]}
    required = release_files(version, assets, info["body"], args.folder)
    checksums = read_checksums(args.folder, required)
    for name in sorted(required):
        asset = assets[name]
        path = args.folder / name
        if name.startswith(f"SpireAutopilot-{version}-") and tuple(map(int, version.split("."))) >= (0, 5, 59):
            if version == "0.5.59" or "-Update-from-" not in name:
                verify_package(path)
            if "-Update-from-" in name:
                compare_update(path)
        if asset["state"] != "uploaded" or asset["size"] != path.stat().st_size:
            raise SystemExit(f"Size or upload status mismatch: {name}")
        with path.open("rb") as stream:
            digest = file_digest(stream, "sha256").hexdigest()
        if name in checksums and checksums[name] != digest:
            raise SystemExit(f"SHA-256 mismatch in {CHECKSUMS}: {name}")
        if asset.get("digest") != "sha256:" + digest:
            raise SystemExit(f"SHA-256 mismatch: {name}")
        print(f"{name}  {asset['size']}  sha256:{digest}")
    print(info["url"])


if __name__ == "__main__":
    main()
