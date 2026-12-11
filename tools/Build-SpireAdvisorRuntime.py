"""Stage the Windows x64 inference runtime from pinned upstream distributions."""
import hashlib
import pathlib
import shutil
import sys
import zipfile


CPYTHON = "python-3.11.9-embed-amd64.zip"
PYTHON_SHA256 = "009d6bf7e3b2ddca3d784fa09f90fe54336d5b60f0e0f305c37f400bf83cfd3b"
WHEELS = {
    "filelock-4.5.0-py3-none-any.whl": "a8ddb01559ffd4c9c946fca85ab44e6f02510d6274b95a6a6c465644b953fa36",
    "fsspec-2026.9.0-py3-none-any.whl": "8dd6e646e99ea382bd85f97a45e6b526a442d79423a7dc673f1e2756d05fcb5f",
    "jinja2-3.1.6-py3-none-any.whl": "85ece4451f492d0c13c5dd7c13a64681a86afae63a5f347908daf103ce6d2f67",
    "markupsafe-3.0.4-cp311-cp311-win_amd64.whl": "fdb4ca07ab75ffadab4a8b135ad59cdbb3156b99310f3d565370da74a15d6bd3",
    "mpmath-1.3.0-py3-none-any.whl": "a0b2b9fe80bbcd81a6647ff13108738cfb482d481d826cc0e02f5b35e5c88d2c",
    "networkx-3.6.1-py3-none-any.whl": "d47fbf302e7d9cbbb9e2555a0d267983d2aa476bac30e90dfbe5669bd57f3762",
    "numpy-2.2.6-cp311-cp311-win_amd64.whl": "e8213002e427c69c45a52bbd94163084025f533a55a59d6f9c5b820774ef3303",
    "setuptools-84.2.1-py3-none-any.whl": "ca140b45d5325a9478f880e351484f62fef15f336462e449ca0c03c873d589c2",
    "sympy-1.14.0-py3-none-any.whl": "e091cc3e99d2141a0ba2847328f5479b05d94a6635cb96148ccb3f34671bd8f5",
    "torch-2.8.0+cpu-cp311-cp311-win_amd64.whl": "7631ef49fbd38d382909525b83696dc12a55d68492ade4ace3883c62b9fc140f",
    "typing_extensions-4.16.0-py3-none-any.whl": "481caa481374e813c1b176ada14e97f1f67a4539ce9cfeb3f350d78d6370c2e8",
}


def verify(path, expected):
    with path.open("rb") as stream:
        actual = hashlib.file_digest(stream, "sha256").hexdigest()
    if actual != expected:
        raise ValueError(f"SHA-256 mismatch for {path.name}: {actual}")


def stage(source, output):
    python_archive = source / CPYTHON
    verify(python_archive, PYTHON_SHA256)
    for name, digest in WHEELS.items():
        verify(source / "wheels" / name, digest)

    output.mkdir(parents=True, exist_ok=False)
    with zipfile.ZipFile(python_archive) as archive:
        archive.extractall(output)
    pth = output / "python311._pth"
    pth.write_text("python311.zip\n.\nsite-packages\n../server\n", encoding="ascii")
    for name in WHEELS:
        with zipfile.ZipFile(source / "wheels" / name) as archive:
            for row in archive.infolist():
                if row.is_dir() or row.filename.lower().endswith((".lib", ".pyc")):
                    continue
                parts = pathlib.PurePosixPath(row.filename).parts
                if parts[:2] in (("torch", "include"), ("torch", "share"), ("torch", "bin")):
                    continue
                if ".data" in parts[0]:
                    continue
                archive.extract(row, output / "site-packages")
    # Keep attribution and license files from CPython and every wheel in place.
    (output / "COMPONENTS.txt").write_text(
        "Official Python and PyTorch CPU distributions. Third-party terms are in "
        "LICENSE.txt and site-packages/*dist-info. Development libraries and headers "
        "are omitted from this inference runtime.\n\n"
        + "\n".join(f"{digest}  {name}" for name, digest in {CPYTHON: PYTHON_SHA256, **WHEELS}.items())
        + "\n",
        encoding="utf-8",
    )


if __name__ == "__main__":
    stage(*(pathlib.Path(value) for value in sys.argv[1:]))
