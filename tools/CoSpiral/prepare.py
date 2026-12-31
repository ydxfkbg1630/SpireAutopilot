"""Build offline worker from pinned CoSpiral and the local game's v0.115.0 export."""
import argparse
import hashlib
import io
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent
WORK = HERE.parents[2]
COMMIT = 'e5d7cef1c23eac62d8a5292f6d651c4fab3119b4'
STEM = 'weights/cospiral-2-4p'
SHA = 'e27a35dc2af188f2cd6860bc3718d2a6d80b897695292002c8c7f5a6ffceccaa'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, default=WORK/'coach58/cospiral')
    parser.add_argument('--out', type=Path, default=WORK/'coach58/runtime/coop')
    parser.add_argument('--advisor', type=Path, required=True)
    parser.add_argument('--export', type=Path, default=WORK/'SpireOmni/hostprep/spirenet/host/out/vocab-export')
    args = parser.parse_args()
    src, out = args.source.resolve(), args.out.resolve()
    weights = src / (STEM + '.safetensors')
    if hashlib.sha256(weights.read_bytes()).hexdigest() != SHA:
        raise ValueError('Missing or corrupt CoSpiral LFS checkpoint')
    paths = ['src', 'configs/removal-ratings.json', 'configs/vocab.json', 'LICENSE', 'LICENSE.SpireNet',
             'NOTICE.md', 'tools/make_card_table.py', STEM + '.json', 'weights/SHA256SUMS']
    with tempfile.TemporaryDirectory() as tmp:
        stage = Path(tmp)
        archive = subprocess.check_output(['git', '-C', str(src), '-c', 'core.autocrlf=false', 'archive', '--format=zip', COMMIT, *paths])
        with ZipFile(io.BytesIO(archive)) as z:
            z.extractall(stage)
        # Use the pinned files in the Git object database, independent of autocrlf.
        cfg = stage / (STEM + '.json')
        if hashlib.sha256(cfg.read_bytes()).hexdigest() != '4297e5ea5acd73836d4d2e2c754cb4b79f4d236af0ae40ca42a25f423ef113f0':
            raise ValueError('Unexpected CoSpiral configuration')
        # The game interprets JSON with a version key as a mod manifest.
        sums = stage / 'weights/SHA256SUMS'
        sums.write_text(sums.read_text().replace('cospiral-2-4p.json', 'cospiral-2-4p.cfg'))
        interpreter = args.advisor / ('runtime/python.exe' if sys.platform == 'win32' else 'runtime/bin/python3')
        subprocess.run([str(interpreter), '-B', '-X', 'utf8', str(stage/'tools/make_card_table.py'),
                        str(args.advisor/'vocab'), str(args.export), str(stage/'configs/catalog.json')], check=True)
        for path in stage.rglob('*.json'):
            path.rename(path.with_suffix('.cfg'))
        policy = stage/'src/spiral_policy.py'
        code = policy.read_text(encoding='utf-8')
        # Different torch CPU math kernels round generated buffers differently.
        # Permit only tested fingerprints, keeping all upstream hash and layout checks.
        code = code.replace('from safetensors.torch import load_file', 'from pinned_weights import load_file')
        code = code.replace('configs/vocab.json', 'configs/vocab.cfg')
        code = code.replace('self.half = torch.device', 'c["tokenizer"]["removal_ratings"] = "{repo}/configs/removal-ratings.cfg"\n        self.half = torch.device')
        code = code.replace('self.tables != c["feature_tables"]',
                            'self.tables not in (c["feature_tables"], "09f0a09236ac1c4b")')
        policy.write_text(code, encoding='utf-8')
        # CPU eager inference uses no graph compiler. Avoid importing Dynamo/SymPy.
        model = stage / 'src/spire/model.py'
        code = model.read_text(encoding='utf-8').replace('        _configure_dynamo_no_duck()\n', '')
        model.write_text(code, encoding='utf-8')
        shutil.copytree(stage, out, dirs_exist_ok=True, ignore=shutil.ignore_patterns('tools', 'scripts'))
    shutil.copyfile(weights, out/weights.relative_to(src))
    for name in ('pinned_weights.py', 'worker.py'):
        shutil.copyfile(HERE/name, out/name)
    for name in (STEM, 'configs/catalog', 'configs/removal-ratings', 'configs/vocab'):
        legacy = out / (name + '.json')
        if legacy.is_file() and legacy.read_bytes() == legacy.with_suffix('.cfg').read_bytes():
            legacy.unlink()
    print('CoSpiral', COMMIT, 'prepared at', out)


if __name__ == '__main__':
    main()
