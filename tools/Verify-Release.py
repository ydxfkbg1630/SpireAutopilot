"""Check the six GitHub release archives against the finished local builds."""
import argparse
from hashlib import file_digest
import json
from pathlib import Path
import subprocess

EDITIONS = ("Windows", "Workshop", "Android-PlayerPower", "Android-Workshop", "macOS", "macOS-Light")
ROOT = Path(__file__).resolve().parents[1]


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("folder", type=Path)
    cli.add_argument("--draft", action="store_true", help="Check a draft before publishing")
    args = cli.parse_args()
    version = json.loads((ROOT / "SpireAutopilot.json").read_bytes())["version"]
    tag = "v" + version
    info = json.loads(subprocess.check_output(
        ["gh", "release", "view", tag, "--json", "assets,tagName,isDraft,isPrerelease,url"], cwd=ROOT))
    if info["tagName"] != tag or info["isDraft"] != args.draft or info["isPrerelease"]:
        raise SystemExit(f"Unexpected release status for {tag}")
    assets = {entry["name"]: entry for entry in info["assets"]}
    required = {f"SpireAutopilot-{version}-{suffix}.zip" for suffix in EDITIONS}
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
