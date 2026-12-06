using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.Versioning;
using FreeMote.Psb;
[assembly: SupportedOSPlatform("windows")]

static class Bridge
{
    public static void Emit(object obj) { Console.WriteLine(JsonSerializer.Serialize(obj)); Console.Out.Flush(); }
    public static void Log(string message, string level="info") => Emit(new {type="log",level,message});
    static bool noted;
    public static void Note(string message){if(noted)return;noted=true;Log(message);}
    public static void Progress(int current,int total,string message) => Emit(new {type="progress",current,total,message});
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try {
            if (args.Length<1 || args.Length%2==0) throw new ArgumentException("用法: probe|extract --input 路径 --mode sprite|cg");
            var opts=Enumerable.Range(0,args.Length/2).ToDictionary(i=>args[i*2+1],i=>args[i*2+2]);
            var input=Path.GetFullPath(opts["--input"]);
            if(opts["--mode"] is not ("cg" or "sprite")) throw new ArgumentException("未知模式");
            if(args[0]=="probe") {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(11));
                // Some container decompression calls cannot be interrupted in-process.
                var check=Task.Run(()=>Sources.Models(input,opts["--mode"],true,timeout.Token).Any());
                bool match=Task.WhenAny(check,Task.Delay(11500)).GetAwaiter().GetResult()==check && check.GetAwaiter().GetResult();
                if(match) Emit(new {type="result",matched=true,score=92,label="E-mote / PSB 立绘"});
                else Emit(new {type="result",matched=false,score=0});
                return 0;
            }
            if(args[0]!="extract") throw new ArgumentException("未知命令");
            var settings=opts.TryGetValue("--settings",out var s)?JsonNode.Parse(File.ReadAllText(s))!.AsObject():new JsonObject();
            string output=Path.GetFullPath(opts["--out"]);
            Directory.CreateDirectory(output);
            string id=Guid.NewGuid().ToString("N");
            string tmp=Path.Combine(output,".work-"+id), assets="images-"+id;
            Directory.CreateDirectory(tmp);
            string manifestTmp=Path.Combine(output,".manifest-"+id+".tmp");
            try {
                var writer=new Output(tmp,assets,settings);
                Log(writer.DriverDirectory==""?"使用 FreeMote 和内置 CPU 渲染器":"使用 FreeMote，已选择外置驱动");
                int n=0;
                foreach(var model in Sources.Models(input,opts["--mode"],false,default)) {
                    Progress(n,0,model.Actor==null?model.Name:model.Actor+" / "+model.Outfit);
                    using var raw=model.Read(); var psb=new PSB(raw,true);
                    using var scene=new Scene(psb,model,writer,model.PathMode()??model.StructuralMode(psb));
                    scene.Export(); n++;
                }
                if(writer.Sheets.Count==0)throw new InvalidDataException("未找到可解码的角色或图层。");
                File.WriteAllText(manifestTmp,JsonSerializer.Serialize(new{schema=1,sheets=writer.Sheets}));
                Progress(n,n,"图层已写入");
                var published=Path.Combine(output,assets);
                Directory.Move(tmp,published);
                try { File.Move(manifestTmp,Path.Combine(output,"manifest.json"),true); }
                catch { Directory.Delete(published,true); throw; }
            } finally { if(Directory.Exists(tmp))Directory.Delete(tmp,true); File.Delete(manifestTmp); }
            return 0;
        } catch(Exception e) {
            if(args.FirstOrDefault()=="probe"){ Emit(new{type="result",matched=false,score=0});return 0; }
            Log(Environment.GetEnvironmentVariable("VNFORGE_PSB_DEBUG")=="1"?e.ToString():e.GetBaseException().Message,"error");return 1;
        }
    }
}
