"""Verify desktop and Android release packages and the Android migration notice."""
import argparse
from hashlib import file_digest
import json
from pathlib import Path
import re
import subprocess

EDITIONS = ("Windows-Full", "Windows-Light", "macOS-Full", "macOS-Light", "Android-ONNX-Full")
ROOT = Path(__file__).resolve().parents[1]


def release_files(version, assets, notes, folder):
    prefix = f"SpireAutopilot-{version}-"
    required = {f"{prefix}{edition}.zip" for edition in EDITIONS}
    local = {p.name for p in folder.glob(prefix + "*.zip")}
    light = prefix + "Android-Light.zip"
    if light in local or light in notes:
        required.add(light)
    pattern = re.compile(re.escape(prefix) + r"Android-ONNX-Update-from-(\d+\.\d+\.\d+)\.zip")
    updates = {name for name in local if pattern.fullmatch(name)}
    for name in updates:
        base = pattern.fullmatch(name).group(1)
        if tuple(map(int, base.split("."))) >= tuple(map(int, version.split("."))):
            raise SystemExit(f"Invalid upgrade path: {name}")
    required.update(updates)
    for location, names in (("local", local), ("GitHub", set(assets))):
        if names != required:
            raise SystemExit(f"Unexpected or missing {location} files: " + ", ".join(sorted(names ^ required)))
    link = f"https://github.com/ydxfkbg1630/SpireAutopilot/releases/download/v{version}/"
    for name in sorted(required):
        if link + name not in notes:
            raise SystemExit(f"Missing download link in release notes: {name}")
    if "APK" not in notes.upper() or "ONNX" not in notes.upper():
        raise SystemExit("Include the Android APK to ONNX migration notice")
    if updates and "完整更新" not in notes:
        raise SystemExit("Explain the launcher's 完整更新 option")
    return required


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
    for name in sorted(required):
        asset = assets[name]
        path = args.folder / name
        if asset["state"] != "uploaded" or asset["size"] != path.stat().st_size:
            raise SystemExit(f"Size or upload status mismatch: {name}")
        with path.open("rb") as stream:
            digest = "sha256:" + file_digest(stream, "sha256").hexdigest()
        if asset.get("digest") != digest:
            raise SystemExit(f"SHA-256 mismatch: {name}")
        print(f"{name}  {asset['size']}  {digest}")
    print(info["url"])


if __name__ == "__main__":
    main()
