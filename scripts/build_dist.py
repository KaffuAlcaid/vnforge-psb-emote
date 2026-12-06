"""Build the self-contained x64 bridge and package it with the real VNForge MDK."""
import argparse, hashlib, json, os, shutil, subprocess, sys, tempfile, urllib.request, uuid, zipfile
from pathlib import Path

ROOT=Path(__file__).resolve().parents[1]
BUILD=ROOT/".build"
DIST=ROOT/"dist"
FM_URL="https://github.com/UlyssesWu/FreeMote/releases/download/v4.9.0/Ulysses-FreeMoteToolkit-v4.9.0.zip"
FM_SHA="831fe10f2afe0b630dcd16b55078a79a8990b22470bf5dc4fc1a13b96ff915eb"
TPK_URL="https://media.githubusercontent.com/media/K0lb3/UnityPy/43a8d0e014969a8b152590cd152a0e1badc3d35a/UnityPy/resources/lzma.tpk"
TPK_SHA="16f1f8b809d1cd3bc3aeebf0cd43ecd3690b326a7a88b2273e57bcd83f5df608"
FM_DLLS=("FreeMote","FreeMote.Psb","Microsoft.IO.RecyclableMemoryStream","ICSharpCode.SharpZipLib")

def hashfile(p):
    with p.open("rb") as f:return hashlib.file_digest(f,"sha256").hexdigest()

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument("--vnforge",type=Path,default=ROOT.parent/"VNForge")
    ap.add_argument("--nuget-source",help="可选的本地 NuGet 源，供离线构建")
    a=ap.parse_args()
    if os.name!="nt" or sys.version_info[:2]!=(3,13):ap.error("请使用 Windows x64 Python 3.13")
    host=a.vnforge.resolve();assert (host/"vnforge/mdk.py").is_file()
    BUILD.mkdir(exist_ok=True);DIST.mkdir(exist_ok=True)
    env=dict(os.environ,PYTHONUTF8="1",PYTHONDONTWRITEBYTECODE="1",PYTHONIOENCODING="utf-8",
             DOTNET_CLI_TELEMETRY_OPTOUT="1",DOTNET_GENERATE_ASPNET_CERTIFICATE="false",DOTNET_NOLOGO="1")
    for k,path in {"DOTNET_CLI_HOME":"dotnet","NUGET_PACKAGES":"packages","APPDATA":"roaming",
        "LOCALAPPDATA":"local","NUGET_HTTP_CACHE_PATH":"http","NUGET_SCRATCH":"scratch",
        "NUGET_PLUGINS_CACHE_PATH":"plugins","NUGET_USER_SETTINGS_DIR":"nuget-settings"}.items():env[k]=str(BUILD/path)
    fm=BUILD/"freemote.zip"
    if not fm.exists():
        with tempfile.NamedTemporaryFile(delete=False,dir=BUILD) as f:temp=Path(f.name)
        try:
            urllib.request.urlretrieve(FM_URL,temp)
            if hashfile(temp)!=FM_SHA:raise ValueError("下载的 FreeMote ZIP 摘要不符")
            temp.replace(fm)
        finally:temp.unlink(missing_ok=True)
    if hashfile(fm)!=FM_SHA:raise ValueError("FreeMote ZIP 与 4.9.0 锁定文件不符")
    (BUILD/"fm").mkdir(exist_ok=True)
    with zipfile.ZipFile(fm) as z:
        for name in FM_DLLS:(BUILD/"fm"/(name+".dll")).write_bytes(z.read("lib/"+name+".dll"))
        # Test fixture compiler only. Never install it or its optional driver in the distribution.
        for n in z.namelist():
            if n in ("PsBuild.exe","PsBuild.exe.config") or (n.startswith("lib/") and n.endswith(".dll") and n.count("/")==1 and Path(n).name not in ("FreeMote.NET.dll","emotedriver.dll")):
                p=BUILD/"toolkit"/n;p.parent.mkdir(exist_ok=True,parents=True);p.write_bytes(z.read(n))
    tpk=BUILD/"unity-classes.tpk"
    if not tpk.exists() or hashfile(tpk)!=TPK_SHA:
        with tempfile.NamedTemporaryFile(delete=False,dir=BUILD) as f:temp=Path(f.name)
        try:
            urllib.request.urlretrieve(TPK_URL,temp)
            if hashfile(temp)!=TPK_SHA:raise ValueError("Unity 类型数据库摘要不符")
            temp.replace(tpk)
        finally:temp.unlink(missing_ok=True)
    proj=ROOT/"src"/"Bridge.csproj"
    config=BUILD/"NuGet.Config";config.write_text('<configuration><packageSources><clear/><add key="nuget" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>',encoding="utf-8")
    cmd=["dotnet","restore",proj,"--configfile",config]
    if a.nuget_source:cmd+=["--source",str(Path(a.nuget_source).resolve()),"-p:NuGetAudit=false"]
    subprocess.run(cmd,env=env,check=True,cwd=ROOT)
    with tempfile.TemporaryDirectory(dir=BUILD,prefix="package-") as work:
        work=Path(work);stage=work/"psb-emote";bins=stage/"bin";bins.mkdir(parents=True)
        subprocess.run(["dotnet","publish",proj,"-c","Release","-r","win-x64","--self-contained","true","--no-restore","-o",work/"publish"],env=env,check=True,cwd=ROOT)
        shutil.copyfile(work/"publish"/"vnforge-psb-emote.exe",bins/"vnforge-psb-emote.exe")
        csc=Path(env["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([csc,"/nologo","/utf8output","/codepage:65001","/platform:x64","/optimize+","/target:exe",
            "/r:Microsoft.CSharp.dll","/r:System.Windows.Forms.dll","/r:System.Drawing.dll","/r:System.Web.Extensions.dll",
            "/out:"+str(bins/"driver-worker.exe"),ROOT/"driver/DriverWorker.cs"],check=True)
        for n in ("plugin.json","README.md","LICENSE"):shutil.copyfile(ROOT/n,stage/n)
        shutil.copytree(ROOT/"licenses",stage/"licenses")
        packages=BUILD/"packages"
        assets=json.loads((ROOT/"src/obj/project.assets.json").read_text(encoding="utf-8-sig"))
        for lib in assets["libraries"].values():
            if lib.get("type")!="package":continue
            path=packages/lib["path"]
            if not path.name or not path.parent.name.startswith(("microsoft.netcore.app.runtime.","system.drawing.common","microsoft.win32.systemevents")):continue
            for n in ("LICENSE.TXT","THIRD-PARTY-NOTICES.TXT"):
                if (path/n).is_file():shutil.copyfile(path/n,stage/"licenses"/(path.parent.name+"-"+n))
        runtime=json.loads((ROOT/"src/bin/Release/net10.0/win-x64/vnforge-psb-emote.runtimeconfig.json").read_text(encoding="utf-8"))
        for fw in runtime["runtimeOptions"]["includedFrameworks"]:
            package=packages/(fw["name"].lower()+".runtime.win-x64")/fw["version"]
            for n in ("LICENSE.TXT","THIRD-PARTY-NOTICES.TXT"):
                shutil.copyfile(package/n,stage/"licenses"/(fw["name"]+"-"+n))
        # Stable ZIP entry dates for MDK packaging, independent of the staging time.
        for f in stage.rglob("*"):
            if f.is_file():os.utime(f,(946684800,946684800))
        target=DIST/"psb-emote"
        if target.is_dir():
            try:
                with os.scandir(target) as entries:next(entries,None)
            except PermissionError:
                version=json.loads((stage/"plugin.json").read_text(encoding="utf-8"))["version"]
                target=DIST/("psb-emote-v"+version)
                print("原分发目录不可访问，保留原目录，本次插件目录:",target)
        # tempfile directories on Windows have a private DACL. Copy the verified file set
        # into a normal sibling first so the installed folder inherits the dist ACL.
        public_stage=DIST/(".stage-"+uuid.uuid4().hex)
        try:
            shutil.copytree(stage,public_stage)
            if target.exists():
                if target.is_symlink() or target.is_junction() or target.resolve().parent!=DIST.resolve():raise ValueError("无效的分发目录")
                target.rename(work/"previous")
            try:public_stage.rename(target)
            except OSError:
                if (work/"previous").exists():(work/"previous").rename(target)
                raise
        finally:
            if public_stage.exists():shutil.rmtree(public_stage)
        iso=work/"host";iso.mkdir();shutil.copy2(host/"VNForge.py",iso)
        shutil.copytree(host/"vnforge",iso/"vnforge",ignore=shutil.ignore_patterns("__pycache__","*.pyc"))
        proc=subprocess.run([sys.executable,"-B",iso/"VNForge.py","--plugin-verify",target,"--out",DIST],
            env=env,cwd=iso,capture_output=True,encoding="utf-8")
        print(proc.stdout,end="");print(proc.stderr,end="",file=sys.stderr);proc.check_returncode()
        record=json.loads(proc.stdout[proc.stdout.index("{"):]);record["tags"]=["立绘","PSB","E-mote","Unity"]
        record["homepage"]="https://github.com/KaffuAlcaid/vnforge-psb-emote";v=record["versions"][0]
        v["download_url"]=record["homepage"]+"/releases/download/v"+v["version"]+"/psb-emote-v"+v["version"]+".zip"
        v["changelog"]="分开提取立绘与事件 CG，默认烘焙表情和状态，支持选择性仿射继承、引用遮罩与滤色等混合，保留可选原始部件导出。"
        registry=DIST/"manifests"/"psb-emote.json";registry.parent.mkdir(exist_ok=True)
        prior=ROOT/"manifests"/"psb-emote.json"
        if prior.is_file():
            old=json.loads(prior.read_text(encoding="utf-8"))
            if old["id"]!=record["id"]:raise ValueError("注册表示例的插件 ID 不一致")
            record["versions"].extend(item for item in old["versions"] if item["version"]!=v["version"])
        registry.write_text(json.dumps(record,ensure_ascii=False,indent=2)+"\n",encoding="utf-8")
        print("注册表示例:",registry)

if __name__=="__main__":main()
