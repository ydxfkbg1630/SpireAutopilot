"""Compare a candidate mobile graph against its exact pinned PyTorch weights on varied decision inputs."""
from export_models import (here,samples_dir,manifest,adv,weights,sha,ins,outs,load_model,ExportNet,proto,
                           _pack_obs_frame,ort,torch,S,np,json,gc)

checks=[]
for entry in sorted(json.loads(manifest.read_bytes())['models'],key=lambda e:e['file'].startswith('FOOL')):
    role=entry["file"].split("-")[0]
    onnx=here/'models'/(role+'.onnx')
    metadata=json.loads((here/(role+'.json')).read_bytes())
    assert sha(onnx)==metadata['sha256']
    orig=weights/entry['file']
    assert sha(orig)==entry['sha256']
    m=load_model(orig,device=torch.device("cpu"),weights="ema",vocab_dir=adv/"vocab")
    assert m.reset_flags==134216475 and not m.tok.layout.public_history
    net=ExportNet(m.net).eval()
    opts=ort.SessionOptions()
    opts.intra_op_num_threads=opts.inter_op_num_threads=1
    opts.log_severity_level=2
    opts.graph_optimization_level=ort.GraphOptimizationLevel.ORT_DISABLE_ALL
    session=ort.InferenceSession(str(onnx),sess_options=opts,providers=['CPUExecutionProvider'])
    assert [x.name for x in session.get_inputs()]==ins
    assert [x.name for x in session.get_outputs()]==outs
    samples={p.stem:p.read_bytes() for p in samples_dir.glob(role+"-*.obs")}
    for kind,verb in [(S.Kind.MAP,S.Verb.TRAVEL),(S.Kind.EVENT,S.Verb.CHOOSE_OPTION),(S.Kind.COMBAT,S.Verb.PLAY_CARD)]:
        combat=kind==S.Kind.COMBAT
        n=4 if combat else 1
        v=m.vocab
        samples[kind.name]=_pack_obs_frame(vocab_hash=v.hash,catalog_hash=m.catalog.hash,episode_id=100,
            seats=[(i,v.id("character",role),5+i) for i in range(n)],kind=int(kind),in_combat=combat,
            cards=[(int(S.Zone.HAND),0,1,v.id("card","STRIKE_"+role),0)] if combat else [],
            creatures=[(i,1,60-i*3,1) for i in range(n)]+([(-1,1,22,4)] if combat else []),
            map_nodes=45,actions=[(int(verb),0),(1,-1) if combat else (int(verb),1)],
            include_forecast=True,include_calc=True,include_struct_ref=True,include_public_v2=True,include_calc5=True,include_calc6=True,
            game_mode=v.id("enum:GameMode","Dread" if combat else "Standard"))
    for k,raw in samples.items():
        f=proto.parse_frame(raw)
        batch=m.tok.collate_encoded(m.tok.encode_batch([f],sort=True),0,1)
        with torch.inference_mode():
            baseline=net(*(batch[name] for name in ins))
        actual=session.run(outs,{key:t.numpy() for key,t in batch.items()})
        err={}
        for key,a,b in zip(outs,actual,baseline):
            b=b.numpy()
            assert a.shape==b.shape and np.array_equal(np.isneginf(a),np.isneginf(b))
            assert not np.isnan(a).any() and not np.isposinf(a).any()
            keep=np.isfinite(b)
            err[key]=float(np.max(np.abs(a[keep]-b[keep])))
        action=int(np.argmax(actual[0]))
        target=int(np.argmax(baseline[0].numpy()))
        p=lambda x:float(1/(1+np.exp(-float(x[1][0]))))
        checks.append(dict(role=role,scenario=k,errors=err,pwinError=abs(p(actual)-p(baseline)),onnxTop=action,torchTop=target))
        print(role,k,action,target,max(err.values()),flush=True)
        assert max(err.values())<0.0001 and target==action
    del session,m,net
    gc.collect()
(here/"mode-comparison.json").write_text(json.dumps(checks,indent=2))
