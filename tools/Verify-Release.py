"""Verify desktop archives, Android ONNX packages and the Android migration notice."""
import argparse
from hashlib import file_digest
import json
from pathlib import Path
import subprocess

DESKTOP = ("Windows", "Workshop", "macOS", "macOS-Light")
ROOT = Path(__file__).resolve().parents[1]


def release_files(version, assets, notes, folder):
    prefix = f"SpireAutopilot-{version}-"
    required = {f"{prefix}{edition}.zip" for edition in DESKTOP}
    android = {name for name in assets if name.startswith(prefix + "Android-")}
    full = android & {prefix + "Android-ONNX-Preview.zip", prefix + "Android-ONNX.zip"}
    if len(full) != 1:
        raise SystemExit("Expected one Android ONNX full package")
    updates = {path.name for path in folder.glob(prefix + "Android-ONNX-Update-from-*.zip")}
    updates.update(name for name in android if name.startswith(prefix + "Android-ONNX-Update-from-"))
    required.update(full | updates)
    # 0.5.56 also carries the final helper and light releases for existing users.
    if version == "0.5.56":
        required.update(prefix + item for item in (
            "Android-Workshop.zip", "Android-PlayerPower.zip", "Android-Update-from-0.5.55.zip"))
    if android - required:
        raise SystemExit("Unexpected Android packages: " + ", ".join(sorted(android - required)))
    if "APK" not in notes.upper() or "ONNX" not in notes.upper() or next(iter(full)) not in notes:
        raise SystemExit("Include the Android APK to ONNX migration notice and full download link")
    if updates and ("完整更新" not in notes or any(name not in notes for name in updates)):
        raise SystemExit("Include ONNX update links and explain the launcher's 完整更新 option")
    return required


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("folder", type=Path)
    cli.add_argument("--draft", action="store_true", help="Check a draft before publishing")
    args = cli.parse_args()
    version = json.loads((ROOT / "SpireAutopilot.json").read_bytes())["version"]
    tag = "v" + version
    info = json.loads(subprocess.check_output(
        ["gh", "release", "view", tag, "--json", "assets,body,tagName,isDraft,isPrerelease,url"], cwd=ROOT))
    if info["tagName"] != tag or info["isDraft"] != args.draft or info["isPrerelease"]:
        raise SystemExit(f"Unexpected release status for {tag}")
    assets = {entry["name"]: entry for entry in info["assets"]}
    required = release_files(version, assets, info["body"], args.folder)
    missing = required - assets.keys()
    if missing:
        raise SystemExit("Missing packages: " + ", ".join(sorted(missing)))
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
