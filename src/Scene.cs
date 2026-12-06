using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using FreeMote;
using FreeMote.Psb;

static class Fields
{
    static readonly PsbList EmptyItems=[];
    public static PsbDictionary? D(this PsbDictionary d,string k)=>d[k] as PsbDictionary;
    public static PsbList L(this PsbDictionary d,string k)=>d[k] as PsbList??EmptyItems;
    public static string S(this PsbDictionary d,string k,string def="")=>d[k] is PsbString s?s.Value:d[k] is PsbNumber n?n.ToString():def;
    public static float N(this PsbDictionary d,string k,float def=0)=>d[k] is PsbNumber n?n.AsFloat:d[k] is PsbBool b?(b.Value?1:0):def;
    public static float N(this PsbList l,int i,float def=0)=>i>=0&&i<l.Count&&l[i] is PsbNumber n?n.AsFloat:def;
    public static IEnumerable<PsbDictionary> Rows(this PsbDictionary d,string k)=>d.L(k).OfType<PsbDictionary>();
}
sealed partial class Scene(PSB psb,Model model,Output output,string mode):IDisposable
{
    PsbDictionary Root=>psb.Objects;
    readonly Dictionary<(string,string),Icon> icons=[];
    readonly Dictionary<string,Bitmap> atlases=[];
    readonly Dictionary<(string,string),PsbDictionary> motions=[];
    readonly Dictionary<string,PsbDictionary> sources=[];
    readonly List<Bitmap> owned=[];
    bool mmo;
    record Icon(Bitmap Image,float W,float H,float Ox,float Oy);
    Bitmap Own(Bitmap b){owned.Add(b);return b;}
    public void Dispose(){foreach(var b in owned)b.Dispose();}
    Bitmap Decode(PsbDictionary d) {
        if(d["pixel"] is not PsbResource r||r.Data==null)throw new InvalidDataException("PSB 位图没有像素资源");
        Output.Check((int)d.N("width"),(int)d.N("height"));
        if(r.Data.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}))return Encoded(r.Data);
        var md=PsbResHelper.GenerateImageMetadata(d,r);md.Spec=mmo?PsbSpec.win:psb.Platform;
        if(mmo&&d.S("type")=="")md.TypeString=new PsbString("RGBA8");
        return Own(md.ToImage());
    }
    Bitmap Encoded(byte[] bytes) {
        using var ms=new MemoryStream(bytes);using var temp=new Bitmap(ms);
        Output.Check(temp.Width,temp.Height);
        return Own(temp.Clone(new Rectangle(Point.Empty,temp.Size),PixelFormat.Format32bppArgb));
    }
    Icon Get(string part,string name) {
        if(icons.TryGetValue((part,name),out var found))return found;
        var src=sources[part];
        var d=src.D("icon")?.D(name)??src.Rows("iconList").FirstOrDefault(v=>v.S("label")==name)
            ??throw new InvalidDataException($"找不到纹理部件 {part}/{name}");
        int w=(int)d.N("width"),h=(int)d.N("height");Output.Check(w,h);
        Bitmap b;
        if(d["pixel"] is PsbResource)b=Decode(d);
        else if(d.D("image")?.D("data") is {} local)b=Decode(local);
        else {
            if(!atlases.TryGetValue(part,out var atlas)) {
                var tex=src.D("texture")??src.D("image")?.D("data");
                if(tex?["pixel"] is PsbResource)atlas=Decode(tex);
                else {
                    string digits=new(part.Reverse().TakeWhile(char.IsAsciiDigit).Reverse().ToArray());
                    var index=digits.Length==0?sources.Keys.ToList().IndexOf(part):int.Parse(digits);
                    var file=model.Name+"_tex"+index.ToString("D3");
                    atlas=model.Atlas(file)??throw new FileNotFoundException($"缺少图集 {file}.png 或同名 Unity Texture2D");
                    Own(atlas);
                }
                atlases[part]=atlas;
            }
            float res=d.N("resolution",1);
            var crop=new Rectangle((int)d.N("left"),(int)d.N("top"),checked((int)Math.Ceiling(w*res)),checked((int)Math.Ceiling(h*res)));
            if(crop.Width<1||crop.Height<1||!new Rectangle(Point.Empty,atlas.Size).Contains(crop))throw new InvalidDataException($"图集裁剪越界: {part}/{name} {crop}");
            b=Own(atlas.Clone(crop,PixelFormat.Format32bppArgb));
        }
        return icons[(part,name)]=new(b,w,h,d.N("originX"),d.N("originY"));
    }
    public void Export() {
        if(Root["layers"] is PsbList){Pimg();return;}
        if(Root.D("object") is {} os && Root.D("source") is {} ss) {
            foreach(var (k,v) in ss)if(v is PsbDictionary s)sources.Add(k,s);
            foreach(var (ch,v) in os)if(v is PsbDictionary c&&c.D("motion") is {} ms)
                foreach(var (m,mv) in ms)if(mv is PsbDictionary md)motions.Add((ch,m),md);
        }else if(Root["objectChildren"] is PsbList && Root["sourceChildren"] is PsbList){
            mmo=true;
            foreach(var s in Root.Rows("sourceChildren"))sources.Add(s.S("label"),s);
            foreach(var c in Root.Rows("objectChildren"))foreach(var m in c.Rows("children"))motions.Add((c.S("label"),m.S("label")),m);
        }else throw new InvalidDataException($"{model.Name}: PSB 不含 Motion、MMO 或 PIMG 图层树");
        if(motions.Count==0)throw new InvalidDataException("角色没有动作");
        ExportMotions();
    }
    void Pimg() {
        int w=(int)Root.N("width"),h=(int)Root.N("height");Output.Check(w,h);
        List<object> layers=[];var rows=Root.Rows("layers").ToList();
        var byId=rows.ToDictionary(v=>v.S("layer_id"));
        foreach(var d in rows){
            var id=d.S("layer_id");string name=d.S("name",id);
            var res=Root.FirstOrDefault(p=>p.Value is PsbResource&&Path.GetFileNameWithoutExtension(p.Key)==id);
            if(res.Value is not PsbResource r) {
                if(d.N("layer_type")!=0 || rows.Any(ch=>ch.S("group_layer_id")==id))continue;
                throw new InvalidDataException("缺少 PIMG 图层资源: "+id);
            }
            if(d.N("type")!=0||d.N("blend_type")!=0)throw new InvalidDataException("PIMG 图层使用未支持的混合模式: "+name);
            Bitmap image;
            if(res.Key.EndsWith(".tlg",StringComparison.OrdinalIgnoreCase)){
                var md=new ImageMetadata{Resource=r,Compress=PsbCompressType.Tlg,Spec=psb.Platform};
                image=Own(md.ToImage());
            }else image=Encoded(r.Data);
            var groups=new List<string>{name+" ["+id+"]"};var parent=d.S("group_layer_id");
            var seen=new HashSet<string>{id}; bool visible=d.N("visible",1)!=0;
            while(byId.TryGetValue(parent,out var p)){
                if(!seen.Add(parent))throw new InvalidDataException("PIMG 分组循环引用");
                if(p.N("opacity",255)!=255)throw new InvalidDataException("不支持隔离分组的不透明度");
                visible&=p.N("visible",1)!=0;groups.Insert(0,p.S("name",parent));parent=p.S("group_layer_id");
            }
            layers.Add(output.Layer(image,name,groups.ToArray(),layers.Count,(int)d.N("left"),(int)d.N("top"),(int)d.N("opacity",255),visible));
        }
        output.Sheet(model.Character,model.Pose(model.Name),new(w,h),layers);
    }
}
