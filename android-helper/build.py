import subprocess,os,json,zipfile,sys,hashlib
from pathlib import Path
os.chdir(Path(__file__).resolve().parent)
sdk=Path(os.environ['ANDROID_SDK_ROOT'])
bt=sdk/'build-tools/37.0.0'
jar=sdk/'platforms/android-37.2/android.jar'
payload=Path('out/payload.zip')
meta=json.loads(Path('out/payload.json').read_bytes())
c=Path('out');c.mkdir(exist_ok=True)
(c/'gen').mkdir(exist_ok=True);(c/'classes').mkdir(exist_ok=True)
assert len(meta['models'])==6 and len({n.split('-')[0] for n in meta['models']})==6
(c/'Payload.java').write_text('package io.github.ydxfkbg1630.spirepilot; final class Payload {static final String HASH="%s", PREVIOUS="%s";static final int FILES=%s;static final long BYTES=%sL;static final String[] MODELS={%s};static final long[] SIZES={%s};}'%(meta['sha256'],meta['previous'],meta['files'],meta['expanded'],','.join(map(json.dumps,meta['models'])),','.join(map(str,meta['sizes']))))
def run(*args):
 subprocess.run(list(map(str,args)),check=True)
run(bt/'aapt2.exe','compile','--dir','res','-o','out/res.zip')
run(bt/'aapt2.exe','link','--manifest','AndroidManifest.xml','-I',jar,'--java','out/gen','-o','out/base.apk','out/res.zip')
run('javac','--release','8','-encoding','UTF-8','-classpath',jar,'-d',c/'classes','Home.java','Engine.java','InstallFiles.java',c/'Payload.java',*list((c/'gen').rglob('R.java')))
run('java','-Xmx768m','-cp',bt/'lib/d8.jar','com.android.tools.r8.D8','--min-api','26','--release','--lib',jar,'--output',c,*list((c/'classes').rglob('*.class')))
with zipfile.ZipFile('out/base.apk','a') as z:
 z.write(c/'classes.dex','classes.dex')
 for item in ('previous.tsv','current.tsv'):
  z.write(c/item,'assets/'+item,compress_type=zipfile.ZIP_DEFLATED)
 z.write(payload,'assets/payload.zip',compress_type=zipfile.ZIP_STORED)
run(bt/'zipalign.exe','-f','4','out/base.apk','out/ready.apk')
