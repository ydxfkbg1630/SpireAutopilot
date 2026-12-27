"""Extract the Android mod's embedded inference client from the published SpireAdvisor ZIP."""
import hashlib
import sys
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED

archive = Path(sys.argv[1])
if hashlib.sha256(archive.read_bytes()).hexdigest() != '535f0d13cb6ba81ae1c970c23f01cdf7ad34c0d748e78d99faf06423a000e9c9':
    raise ValueError('Expected SpireAdvisor-v1.9.0-STS2-v0.115.0.zip')
target = Path(__file__).resolve().parent.parent / 'source/AndroidAdvisor.zip'
with ZipFile(archive) as src, ZipFile(target, 'w', ZIP_DEFLATED) as dest:
    dest.writestr('SpireAdvisor.config.json', b'{"start_visible": false, "highlight_enabled": false, "show_topbar_winrate": false, "server_host": "127.0.0.1", "server_port": 47800, "auto_manage_server": false, "selected_model": "auto"}')
    for item in sorted(src.namelist()):
        if '/mod/SpireAdvisor/' not in item:
            continue
        name = item.split('/mod/SpireAdvisor/',1)[1]
        if name == 'SpireAdvisor.dll' or (name.startswith('vocab/') and name.endswith('.json')):
            dest.writestr(name, src.read(item))
