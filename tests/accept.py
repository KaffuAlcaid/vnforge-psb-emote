"""Run on the distributed executable and an isolated copy of the real MDK, using Python 3.13."""
import argparse, copy, hashlib, json, os, re, shutil, struct, subprocess, sys, tempfile, time, zipfile, zlib
from pathlib import Path
from PIL import Image
from jsonschema import Draft202012Validator
from fixtures import compile_psb, containers, fixture

ROOT=Path(__file__).resolve().parents[1]
def digest(path):
    with path.open("rb") as f:return hashlib.file_digest(f,"sha256").hexdigest()

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument("--vnforge",type=Path,default=ROOT.parent/"VNForge")
    ap.add_argument("--psbuild",type=Path,default=ROOT/".build"/"toolkit"/"PsBuild.exe")
    ap.add_argument("--zip",type=Path,default=ROOT/"dist"/("psb-emote-v"+json.loads((ROOT/"plugin.json").read_text(encoding="utf-8"))["version"]+".zip"))
    a=ap.parse_args()
    assert sys.version_info[:2]==(3,13),sys.version
    schema_text=(a.vnforge/"docs"/"PLUGIN_BRIDGE_SPEC.md").read_text(encoding="utf-8")
    validator=Draft202012Validator(json.loads(re.search(r"```json\s+(\{\s*\"\$schema\".*?\})\s*```",schema_text,re.S)[1]))
    env=dict(os.environ,PYTHONUTF8="1",PYTHONDONTWRITEBYTECODE="1",PYTHONIOENCODING="utf-8")
    with tempfile.TemporaryDirectory(prefix="vnforge-psb-") as scratch:
        root=Path(scratch);plugin=root/"插件";png_dir=root/"外部 图集";png_dir.mkdir()
        with zipfile.ZipFile(a.zip) as z:
            z.extractall(plugin)
            for entry in z.infolist():
                stamp=time.mktime((*entry.date_time,0,0,-1));os.utime(plugin/entry.filename,(stamp,stamp))
        exe=plugin/"bin"/"vnforge-psb-emote.exe"
        def cli(action,source,*extra,mode="sprite",ok=True):
            proc=subprocess.run([exe,action,"--input",source,"--mode",mode,*extra],env=env,capture_output=True,encoding="utf-8",timeout=15 if action=="probe" else 240)
            messages=[json.loads(line) for line in proc.stdout.splitlines() if line.strip()]
            assert (proc.returncode==0)==ok,(proc.returncode,messages,proc.stderr)
            return messages
        p,expected,atlas,model=fixture(png_dir,a.psbuild.resolve())
        assets=root/"Unity";assets.mkdir();stand,bundle,empty=containers(assets,p.read_bytes(),atlas)
        bad=root/"plain.txt";bad.write_text("PSB!"); renamed=root/"renamed.psb";renamed.write_bytes(bad.read_bytes())
        mdf=root/"合成样本.bytes";mdf.write_bytes(b"mdf\0"+struct.pack("<I",p.stat().st_size)+zlib.compress(p.read_bytes()))
        shutil.copy(png_dir/"合成样本_tex000.png",root/"合成样本_tex000.png")
        for path in (p,png_dir,stand,bundle,assets,mdf):
            assert cli("probe",path)[-1]==dict(type="result",matched=True,score=92,label="E-mote / PSB 立绘")
        for path in (bad,renamed,empty,png_dir/"合成样本_tex000.png"):
            assert cli("probe",path,mode="cg")[-1]==dict(type="result",matched=False,score=0)
        def extract(path,out,settings=None,mode="sprite"):
            sf=root/"settings.json";sf.write_text(json.dumps(settings or {}),encoding="utf-8")
            msgs=cli("extract",path,"--out",out,"--settings",sf,mode=mode)
            assert {"log","progress"}<={m["type"] for m in msgs}
            man=json.loads((out/"manifest.json").read_text(encoding="utf-8"))
            validator.validate(man);assert man["schema"]==1
            for sheet in man["sheets"]:
                for l in sheet["layers"]:
                    assert (out/l["file"]).resolve().is_relative_to(out)
                    with Image.open(out/l["file"]) as im:assert im.size==tuple(l["size"])
            return man["sheets"]
        for i,path in enumerate((p,mdf,stand,bundle,png_dir)):
            out=root/f"result{i}";s,=extract(path,out,mode="cg" if i==2 else "sprite");layers=s["layers"]
            assert s["size"]==[10,9] and len(layers)==3
            for patch,oracle in zip(layers[1:],expected,strict=True):
                assert (patch["x"],patch["y"],patch["size"],patch["focus_box"],patch["replace"])==(3,1,[2,1],[0,0,2,1],True)
                with Image.open(out/layers[0]["file"]) as body,Image.open(out/patch["file"]) as face:
                    restored=body.convert("RGBA");restored.paste(face,(3,1))
                    assert restored.tobytes()==oracle.tobytes(),path
        for opts in ({"split_faces":False},{"max_diff_percent":1}):
            out=root/"full";s,=extract(p,out,opts)
            for layer,oracle in zip(s["layers"],expected,strict=True):
                with Image.open(out/layer["file"]) as im: assert im.convert("RGBA").tobytes()==oracle.tobytes()
        print("PASS: PSB, MDF, loose atlas, .assets, LZ4 UnityFS; negative probes; schema and byte-exact RGBA.")
        # Named variable tracks select sub-motion keys rather than using the parent clock.
        td=root/"named";td.mkdir();named=copy.deepcopy(model)
        eye=named["object"]["parts"]["motion"]["eyes"]
        eye["layer"][0]["parameterize"]=0
        eye["parameter"]=[dict(enabled=1,id="eye",rangeBegin=0,rangeEnd=1,division=1)]
        named["metadata"]["timelineControl"]=[dict(label="眨眼",diff=1,variableList=[dict(label="eye",frameList=[dict(time=0,type=2,content={"value":1})])])]
        target=compile_psb(a.psbuild.resolve(),td,"合成样本",named);atlas.save(td/"合成样本_tex000.png")
        out=root/"named-out";s,=extract(target,out,{"timeline":"眨眼"});l=s["layers"][-1]
        assert l["name"]=="眨眼" and l["x"]==3 and l["y"]==1
        with Image.open(out/l["file"]) as im:assert im.convert("RGBA").tobytes()==expected[1].crop((3,1,5,2)).tobytes()
        print("PASS: named timeline binds an expression variable to its nested motion.")
        # A PIMG resource contains image bytes; integer layer IDs bind them to offsets and group metadata.
        pic=root/"pimg";pic.mkdir()
        atlas.crop((1,1,7,6)).save(pic/"body.png")
        obj={"width":10,"height":9,"1.png":"#resource#0","layers":[dict(layer_id=1,name="身体",left=2,top=3,width=6,height=5,visible=1,opacity=255,layer_type=0)]}
        (pic/"body.bin").write_bytes((pic/"body.png").read_bytes())
        pp=compile_psb(a.psbuild.resolve(),pic,"image",obj,{"1":"body.bin"}).rename(pic/"image.pimg")
        out=root/"pimg-out";s,=extract(pp,out);l,=s["layers"]
        assert (l["x"],l["y"],l["size"])==(2,3,[6,5])
        with Image.open(out/l["file"]) as im:assert im.convert("RGBA").tobytes()==atlas.crop((1,1,7,6)).tobytes()
        # MMO editor representation: sourceChildren/iconList and objectChildren/MotionItem/layerChildren.
        mm=root/"mmo";mm.mkdir()
        src=model["source"]["tex"]
        mo={"sourceChildren":[dict(className="TextureItem",label="tex",iconList=[dict(label=k,**v) for k,v in src["icon"].items()])],
            "objectChildren":[dict(className="CharaItem",label=k,children=[dict(className="MotionItem",label=n,layerChildren=v["layer"],**{p:q for p,q in v.items() if p!="layer"}) for n,v in c["motion"].items()]) for k,c in model["object"].items()]}
        mp=compile_psb(a.psbuild.resolve(),mm,"合成样本",mo).rename(mm/"合成样本.mmo");atlas.save(mm/"合成样本_tex000.png")
        out=root/"mmo-out";s,=extract(mp,out)
        with Image.open(out/s["layers"][0]["file"]) as im:assert im.convert("RGBA").tobytes()==expected[0].tobytes()
        # Failure midway must not damage a previously published generation.
        before=(out/"manifest.json").read_bytes(); names=set(out.iterdir());(mm/"合成样本_tex000.png").unlink()
        assert cli("extract",mp,"--out",out,ok=False)[-1]["level"]=="error"
        assert (out/"manifest.json").read_bytes()==before and names==set(out.iterdir())
        print("PASS: PIMG and MMO, missing-atlas failure preserves the prior manifest and images.")
        host=root/"host";host.mkdir();shutil.copy2(a.vnforge/"VNForge.py",host)
        shutil.copytree(a.vnforge/"vnforge",host/"vnforge",ignore=shutil.ignore_patterns("__pycache__","*.pyc"))
        def mdk(*args):
            proc=subprocess.run([sys.executable,"-B",host/"VNForge.py",*args],cwd=host,env=env,encoding="utf-8",capture_output=True)
            assert proc.returncode==0,proc.stdout+proc.stderr
            print(proc.stdout.strip());return proc.stdout
        # Verify unpacked distribution, then exercise the real discovery, extractor, cache and compositor.
        mdk("--plugin-verify",plugin,"--out",root/"verified")
        assert digest(root/"verified"/a.zip.name)==digest(a.zip)
        first=mdk("--plugin-test",plugin,p,"--mode","sprite")
        second=mdk("--plugin-test",plugin,p,"--mode","sprite")
        assert "psb-emote" in first and "命中插件渲染缓存" not in first and "命中插件渲染缓存" in second
        for text in (first,second):assert "10 × 9" in text and re.search(r"图层：3\b",text)
        for i,im in enumerate(expected):im.save(root/f"expected-{i}.png")
        actual_compose="""
from pathlib import Path
from threading import Event
from PIL import Image
from vnforge.discovery import discover
from vnforge.options import Preferences
from vnforge.intake import run
from vnforge.export import compose
import sys
p=Path(sys.argv[1]);base=Path(sys.argv[2]);stop=Event()
sheet,=run(Preferences().job(discover(p,stop,"sprite")),stop,lambda *a:None,lambda *a:None)
for i in range(2):
    with compose(sheet,[0,i+1],stop) as im, Image.open(base/f"expected-{i}.png") as ref:
        assert im.tobytes()==ref.tobytes()
"""
        subprocess.run([sys.executable,"-B","-c",actual_compose,p,root],cwd=host,
                       env=dict(env,VNFORGE_EXTRA_PLUGINS=str(plugin)),check=True)
        print("PASS: cold extraction, cache hit and both actual VNForge composites match the independent RGBA oracle.")

if __name__=="__main__":main()
