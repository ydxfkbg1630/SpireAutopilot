"""Split a universal macOS Full ZIP into directly installable architecture ZIPs.

Python 3.11+. Example:
  python tools/Compact-Mac.py SpireAutopilot-0.5.58-macOS-Full.zip --out dist
  python tools/Compact-Mac.py universal.zip --verify-only --report mac-compact.json
"""
import argparse
import hashlib
import json
from pathlib import Path
import re
import struct
from tempfile import TemporaryDirectory
from zipfile import ZipFile


ROOT = "SpireAutopilot/"
ADVISOR = ROOT + "advisor/"
CPU = {"arm64": "cffaedfe0c000001", "x86_64": "cffaedfe07000001"}
RUNTIMES = {arch: ADVISOR + "runtime-" + arch + "/" for arch in CPU}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def check_source(z):
    names = z.namelist()
    require(len(set(n.casefold() for n in names)) == len(names), "Duplicate paths")
    require(all(n.startswith(ROOT) and "\\" not in n and ".." not in n.split("/")
                for n in names), "Unexpected installation path")
    manifest = json.loads(z.read(ROOT + "SpireAutopilot.json"))
    version = manifest["version"]
    require(manifest["id"] == "SpireAutopilot" and re.fullmatch(r"\d+\.\d+\.\d+", version),
            "Unexpected mod or version")
    for name in ("SpireAutopilot.dll", "SpireAutopilot.CombatSolver.dll", "advisor/SpireAdvisor.dll",
                 "advisor/server/advisor_server.py"):
        z.getinfo(ROOT + name)
    require(z.getinfo(ADVISOR + "server/start_server.sh").external_attr >> 16 & 0o111,
            "Launcher needs execute permission")
    for arch, root in RUNTIMES.items():
        require(z.getinfo(root + "bin/python3.11").external_attr >> 16 & 0o111,
                f"Missing Python executable for {arch}")
        for suffix in ("bin/python3.11", "lib/libpython3.11.dylib",
                       "lib/python3.11/site-packages/torch/lib/libtorch_cpu.dylib"):
            with z.open(root + suffix) as f:
                require(f.read(8).hex() == CPU[arch], f"Wrong CPU in {root + suffix}")
    return version


def copy_records(z, source, dest, keep):
    # Retain local headers, compressed streams, descriptors and Unix modes verbatim.
    # The only per-entry change is the local header offset in the central directory.
    entries = z.infolist()
    require(len(entries) < 65535 and z.start_dir < 0xffffffff,
            "Expected a single-disk, classic ZIP from the release packager")
    ends = [info.header_offset for info in entries[1:]] + [z.start_dir]
    directory = bytearray()
    digest = hashlib.sha256()
    with source.open("rb") as data, source.open("rb") as index, dest.open("xb") as out:
        index.seek(z.start_dir)
        for info, end in zip(entries, ends):
            pos = info.header_offset
            head = bytearray(index.read(46))
            require(head[:4] == b"PK\x01\x02" and struct.unpack_from("<I", head, 42)[0] == pos
                    and end > pos and info.file_size < 0xffffffff,
                    f"Unexpected ZIP layout at {info.filename}")
            tail = index.read(sum(struct.unpack_from("<HHH", head, 28)))
            if info.filename not in keep:
                continue
            struct.pack_into("<I", head, 42, out.tell())
            directory.extend(head)
            directory.extend(tail)
            data.seek(pos)
            while data.tell() < end:
                block = data.read(min(1024 * 1024, end - data.tell()))
                require(block, "Truncated source archive")
                digest.update(block)
                out.write(block)
        start = out.tell()
        out.write(directory)
        out.write(struct.pack("<4s4H2IH", b"PK\x05\x06", 0, 0, len(keep), len(keep),
                              len(directory), start, len(z.comment)))
        out.write(z.comment)
    return digest.digest()


def split(z, source, dest, arch):
    omitted = tuple(root for cpu, root in RUNTIMES.items() if cpu != arch)
    keep = {entry.filename: entry for entry in z.infolist() if not entry.filename.startswith(omitted)}
    expected = copy_records(z, source, dest, keep)
    with ZipFile(dest) as result:
        require(result.namelist() == list(keep) and result.comment == z.comment, "Path mismatch")
        for entry in result.infolist():
            original = keep[entry.filename]
            require(entry.external_attr == original.external_attr and entry.CRC == original.CRC
                    and entry.compress_size == original.compress_size, entry.filename)
        bad = result.testzip()
        require(bad is None, f"CRC failure at {bad}")
        with dest.open("rb") as f:
            sha = hashlib.sha256()
            while f.tell() < result.start_dir:
                sha.update(f.read(min(1024 * 1024, result.start_dir - f.tell())))
            require(sha.digest() == expected, "Raw local records changed")
            sha.update(f.read())
    size = dest.stat().st_size
    before = source.stat().st_size
    return dict(arch=arch, file=dest.name, bytes=size, saved_bytes=before-size,
                saved_percent=round(100*(before-size)/before, 2), sha256=sha.hexdigest(),
                entries=len(keep), runtime_entries=sum(n.startswith(RUNTIMES[arch]) for n in keep),
                verified=["paths", "permissions", "raw_records", "CRC", "Mach-O CPU"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--out", type=Path, help="Defaults to the source folder")
    parser.add_argument("--arch", choices=[*CPU, "both"], default="both")
    parser.add_argument("--verify-only", action="store_true", help="Discard the test ZIPs")
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    output = args.out or args.source.parent
    output.mkdir(parents=True, exist_ok=True)
    results = []
    with ZipFile(args.source) as z, TemporaryDirectory(dir=output) as folder:
        version = check_source(z)
        for arch in CPU if args.arch == "both" else (args.arch,):
            path = Path(folder) / f"SpireAutopilot-{version}-macOS-{arch}-Full.zip"
            require((output / path.name).resolve() != args.source.resolve(), "Source is also output")
            results.append(split(z, args.source, path, arch))
            if args.verify_only:
                path.unlink()
        if not args.verify_only:
            for entry in results:
                (Path(folder) / entry["file"]).replace(output / entry["file"])
    report = json.dumps(dict(source=args.source.name, source_bytes=args.source.stat().st_size,
                             verify_only=args.verify_only, variants=results), indent=2)
    if args.report:
        require(args.report.suffix.lower() == ".json" and args.report.resolve() != args.source.resolve(),
                "Choose a dedicated JSON report")
        args.report.write_text(report + "\n", encoding="utf-8")
    print(report)


if __name__ == "__main__":
    main()
