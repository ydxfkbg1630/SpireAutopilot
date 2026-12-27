"""Build the ARM64 helper payload from the accepted 0.5.42 Android runtime and current model manifest."""
import argparse, hashlib, io, json, zipfile
from pathlib import Path

HERE=Path(__file__).resolve().parent
PREVIOUS='eb563d70809f6786dbd23859c373a240aeaabc21d4bf239c8f023a2a8c42c561'
ROLES={'IRONCLAD','DEFECT','REGENT','SILENT','NECROBINDER','FOOL'}

def ensure(test,message):
    if not test: raise ValueError(message)

def sha(file):
    with file.open('rb') as src: return hashlib.file_digest(src,'sha256').hexdigest()

def main():
    p=argparse.ArgumentParser()
    p.add_argument('--base',type=Path,default=HERE/'inputs/previous-payload.zip')
    p.add_argument('--weights',type=Path,default=HERE.parent/'tools/AdvisorWeights.json')
    p.add_argument('--models',type=Path,default=HERE/'inputs/models')
    args=p.parse_args()
    ensure(sha(args.base)==PREVIOUS,'Expected the signed 0.5.42 payload')
    source=json.loads(args.weights.read_bytes())
    models=source['models']
    ensure(len(models)==len(ROLES) and {e['file'].split('-')[0] for e in models}==ROLES,'Expected one checkpoint for each original character')
    out=HERE/'out'
    out.mkdir(exist_ok=True)
    payload=out/'payload.zip'
    old={}
    current={}
    with zipfile.ZipFile(args.base) as src, zipfile.ZipFile(payload,'w',allowZip64=False) as dest:
        def write(name,stream,expected=None):
            info=zipfile.ZipInfo(name)
            info.compress_type=zipfile.ZIP_DEFLATED
            info._compresslevel=1 if name.endswith('.pt') else 5
            info.create_system=3
            info.external_attr=(0o100755 if name.startswith('runtime/bin/') else 0o100644)<<16
            h=hashlib.sha256()
            with dest.open(info,'w') as dst:
                while data:=stream.read(1024*1024):
                    h.update(data)
                    dst.write(data)
            value=(info.file_size,h.hexdigest())
            if expected: ensure(value==expected,name)
            current[name]=value
        for item in src.infolist():
            name=item.filename
            with src.open(item) as data:
                if name.startswith('models/') or name=='licenses/NOTICE.txt':
                    old[name]=(item.file_size,hashlib.file_digest(data,'sha256').hexdigest())
                else:
                    write(name,data)
                    old[name]=current[name]
        for entry in models:
            file=entry['file']
            ensure(Path(file).name==file and file.endswith('.pt'),file)
            print('Packing',file,flush=True)
            with (args.models/file).open('rb') as data:
                write('models/'+file,data,(entry['bytes'],entry['sha256']))
        notice='SpireAdvisor v1.9.0, SpireNet v2.2 and Dread checkpoints. Copyright (c) 2026 YuuLuo. MIT license, see LICENSE.\n'
        notice+='Ironclad D2 fine-tuning by xjdxx123. See IRONCLAD-Dread-LICENSE.txt.\n'
        notice+=source['advisor']+'\n'+'\n'.join(entry['url'] for entry in models)+'\n'
        write('licenses/NOTICE.txt',io.BytesIO(notice.encode('utf-8')))
    for file,table in [('previous.tsv',old),('current.tsv',current)]:
        content=''.join(f'{size}\t{digest}\t{path}\n' for path,(size,digest) in table.items())
        (out/file).write_bytes((content+'0\t'+hashlib.sha256(b'').hexdigest()+'\t.ready\n').encode('utf-8'))
    rec={'sha256':sha(payload),'previous':PREVIOUS,'files':len(current),'expanded':sum(x[0] for x in current.values()),'compressed':payload.stat().st_size,'models':[e['file'] for e in models],'sizes':[e['bytes'] for e in models]}
    (out/'payload.json').write_text(json.dumps(rec,indent=2)+'\n',encoding='utf-8')
    print(rec)

if __name__=='__main__':main()
