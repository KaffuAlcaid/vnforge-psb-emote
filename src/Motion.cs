using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using FreeMote.Psb;

sealed partial class Scene
{
    sealed record State(string Name,float Time,Dictionary<string,float> Vars,string? Track=null,bool Diff=false);
    sealed record Draw(string Path,Icon Icon,Matrix3x2 M,float Z,int Alpha) {
        public Vector2 Point(float x,float y)=>Vector2.Transform(new Vector2(x,y),M);
        public Rectangle Bounds {
            get {var a=Point(0,0);var b=Point(Icon.W,0);var c=Point(0,Icon.H);var d=Point(Icon.W,Icon.H);
                var lo=Vector2.Min(Vector2.Min(a,b),Vector2.Min(c,d));var hi=Vector2.Max(Vector2.Max(a,b),Vector2.Max(c,d));
                return Rectangle.FromLTRB(checked((int)MathF.Floor(lo.X)),checked((int)MathF.Floor(lo.Y)),
                    checked((int)MathF.Ceiling(hi.X)),checked((int)MathF.Ceiling(hi.Y)));}
        }
    }
    readonly HashSet<string> complex=[];
    readonly Dictionary<PsbDictionary,PsbDictionary[]> children=[];
    readonly Dictionary<PsbDictionary,int[]> transforms=[];
    readonly Dictionary<(PsbDictionary Motion,PsbList? Order),Dictionary<PsbDictionary,int>> priorities=[];
    static readonly int[] DefaultOrder=[0,3,2,1];
    PsbDictionary[] Children(PsbDictionary d)=>children.TryGetValue(d,out var cached)?cached:
        children[d]=d.Rows("children").Concat(d.Rows("layer")).Concat(d.Rows("layerChildren")).ToArray();
    IEnumerable<PsbDictionary> Tree(PsbDictionary d) {
        foreach(var l in Children(d)){yield return l;foreach(var c in Tree(l))yield return c;}
    }
    static (PsbDictionary? Frame,PsbDictionary? Next,float Ratio) Sample(PsbDictionary row,float time) {
        var fs=row.L("frameList");PsbDictionary? f=null,next=null;
        foreach(var v in fs.OfType<PsbDictionary>()){if(v.N("time")<=time)f=v;else{next=v;break;}}
        if(f==null||f.N("type")==0||(f.N("type")==1&&f.N("time")!=time))return (null,null,0);
        var c=f.D("content");var second=next?.D("content");
        float ratio=f.N("type")==3&&second!=null?(time-f.N("time"))/(next!.N("time")-f.N("time")):0;
        return (c,second,ratio);
    }
    (string,string)? Reference(PsbDictionary c) {
        var src=c.S("src");var parts=src.Split('/');
        var key=parts.Length==3&&parts[0]=="motion"?(parts[1],parts[2]):(src,c.S("icon"));
        return motions.ContainsKey(key)?key:null;
    }
    void ExportMotions(){
        var referenced=new HashSet<(string,string)>();
        foreach(var m in motions.Values)foreach(var l in Tree(m))foreach(var f in l.Rows("frameList"))
            if(f.D("content") is {} c && Reference(c) is {} r)referenced.Add(r);
        var roots=motions.Keys.Where(k=>!referenced.Contains(k)&&Children(motions[k]).Any()).ToList();
        var meta=Root.D("metadata")??Root.D("metaformat")??new();
        var b=meta.D("base");var baseKey=(b?.S("chara")??"",b?.S("motion")??"");
        if(motions.ContainsKey(baseKey)){roots.Remove(baseKey);roots.Insert(0,baseKey);}
        if(roots.Count==0)throw new InvalidDataException("无可绘制的根动作或存在动作引用循环");
        foreach(var key in roots) {
            complex.Clear();var motion=motions[key];
            var states=new List<State>();var times=new SortedSet<float>{0};
            var reachable=new HashSet<(string,string)>();
            void Times((string,string) id) {
                if(!reachable.Add(id))return;
                foreach(var l in Tree(motions[id]))foreach(var f in l.Rows("frameList")){
                    if(l["parameterize"] is not (PsbNumber or PsbDictionary) && f.N("time")<motions[id].N("lastTime",float.MaxValue))times.Add(f.N("time"));
                    if(f.D("content") is {} c&&Reference(c) is {} r)Times(r);
                }
            }
            Times(key);
            foreach(var t in times)states.Add(new(t==0?"默认":$"帧 {t:g}",t,[]));
            if(key==baseKey||roots.Count==1){
                foreach(var track in meta.Rows("timelineControl")){
                    if(output.Timeline!=""&&track.S("label")!=output.Timeline)continue;
                    var tracks=track.Rows("variableList").ToList();
                    var ticks=new SortedSet<float>(tracks.SelectMany(v=>v.Rows("frameList")).Where(f=>f.D("content")!=null).Select(f=>f.N("time"))){0};
                    foreach(var t in ticks){
                        var vars=new Dictionary<string,float>();foreach(var v in tracks){
                            var (c,next,a)=Sample(v,t);if(c!=null){float x=c.N("value");vars[v.S("label")]=x+((next?.N("value",x)??x)-x)*a;}
                        }
                        states.Add(new(track.S("label")+(ticks.Count==1?"":$" [{t:g}]"),t,vars,track.S("label"),track.N("diff")!=0));
                    }
                }
            }
            if(output.Timeline!=""&&(key==baseKey||roots.Count==1)&&!states.Any(s=>s.Track==output.Timeline))throw new InvalidDataException("找不到指定时间线: "+output.Timeline);
            if(output.DriverDirectory!=""&&!mmo&&(key==baseKey||roots.Count==1)){
                var camera=FromBox(meta.D("charaProfile")?.D("pixelMarker"),"boundsLeft","boundsTop","boundsRight","boundsBottom")??FromBox(motion.D("bounds"),"left","top","right","bottom");
                if(camera==null && Root.D("screenSize") is {} screen)camera=new Rectangle(-(int)screen.N("width")/2,-(int)screen.N("height")/2,(int)screen.N("width"),(int)screen.N("height"));
                if(camera==null)throw new InvalidDataException("驱动渲染需要模型画布尺寸或边界");
                DriverFrames(key.Item2,camera.Value,states);continue;
            }
            if(states.Count>12000)throw new InvalidDataException("模型超过 12000 个静态状态");
            List<List<Draw>> plans=[];List<string> labels=[];Rectangle union=Rectangle.Empty;
            foreach(var state in states){
                List<Draw> items=[];Walk(key,state.Time,state.Vars,Matrix3x2.Identity,0,255,key.Item2,[],items);
                // A terminal null key often marks the end of an animation. Preserve interior blank frames.
                items=items.OrderBy(i=>i.Z).ToList();
                foreach(var item in items){var bounds=item.Bounds;if(bounds.Width>0&&bounds.Height>0)union=union.IsEmpty?bounds:Rectangle.Union(union,bounds);}
                plans.Add(items);labels.Add(state.Name);
                if(plans.Count%32==0)Bridge.Progress(plans.Count,states.Count,key.Item2);
            }
            if(union.IsEmpty){Bridge.Log("跳过无位图的动作: "+key.Item2,"warn");continue;}
            var motionBounds=motion.D("bounds");
            var frame=FromBox(motionBounds,"left","top","right","bottom")??FromBox(meta.D("charaProfile")?.D("pixelMarker"),"boundsLeft","boundsTop","boundsRight","boundsBottom")??union;
            Output.Check(frame.Width,frame.Height);
            if(complex.Count!=0) {
                Bridge.Log($"{key.Item2}: {string.Join("、",complex.Order())} 需要运行时，导出带关键帧位置的可编辑部件，不烘焙为最终表情。","warn");
                HashSet<Draw> known=[];
                
                var variants=plans.SelectMany((plan,j)=>plan.Select(draw=>(draw,j))).Where(v=>known.Add(v.draw))
                    .GroupBy(v=>v.draw.Path).SelectMany(group=>group).OrderBy(v=>v.draw.Z)
                    .Select(v=>(v.draw,v.j,clip:Rectangle.Intersect(v.draw.Bounds,frame)))
                    .Where(v=>v.clip.Width>0&&v.clip.Height>0).ToArray();
                var layers=new object[variants.Length];int first=output.ReserveLayers(layers.Length);
                Parallel.For(0,layers.Length,new ParallelOptions{MaxDegreeOfParallelism=Math.Min(6,Environment.ProcessorCount)},i=>{
                    var (draw,j,clip)=variants[i];
                    Bitmap part;
                    // GDI+ allows only one LockBits on an atlas region at a time. Each output PNG is independent.
                    lock(draw.Icon.Image)part=Paint([draw],clip);
                    using(part)layers[i]=output.Layer(part,labels[j]+" / "+draw.Path.Split('/')[^1],["部件",draw.Path],i,clip.X-frame.X,clip.Y-frame.Y,visible:j==0,fileId:first+i);
                });
                output.Sheet(model.Character,model.Pose(key.Item2)+" (部件)",frame.Size,[..layers]);
            }else output.Frames(model.Character,model.Pose(key.Item2),labels,i=>Paint(plans[i],frame));
        }
    }
    static Rectangle? FromBox(PsbDictionary? b,string l,string t,string r,string d){
        if(b==null)return null;int x=(int)Math.Floor(b.N(l)),y=(int)Math.Floor(b.N(t));
        int x2=(int)Math.Ceiling(b.N(r)),y2=(int)Math.Ceiling(b.N(d));
        return x2>x&&y2>y?Rectangle.FromLTRB(x,y,x2,y2):null;
    }
    void Walk((string,string) id,float time,Dictionary<string,float> vars,Matrix3x2 matrix,float depth,int opacity,string path,
        HashSet<(string,string)> stack,List<Draw> items){
        if(stack.Count>=64||!stack.Add(id))throw new InvalidDataException("动作引用过深或形成循环: "+id);
        var motion=motions[id];var pars=motion.L("parameter");
        var priority=motion.Rows("priority").LastOrDefault(f=>f.N("time")<=time)?.L("content");
        if(!priorities.TryGetValue((motion,priority),out var order)){
            priorities[(motion,priority)]=order=[];
            if(priority!=null){var seq=Tree(motion).ToArray();int rank=0;foreach(var n in priority.OfType<PsbNumber>())if((uint)n.AsInt<(uint)seq.Length)order[seq[n.AsInt]]=rank++;}
        }
        var direct=new List<(PsbDictionary Layer,Action Render)>();
        Visit(motion,matrix,depth,opacity,path);
        foreach(var item in direct.OrderBy(x=>order.GetValueOrDefault(x.Layer,int.MaxValue)))item.Render();
        stack.Remove(id);
        void Visit(PsbDictionary parent,Matrix3x2 inherited,float pz,int pa,string currentPath){
            int ix=0;
            foreach(var l in Children(parent)){
                string label=currentPath+"/"+l.S("label","部件")+"#"+(ix++);
                if(l.N("exportSelf",1)==0)continue;
                var bind=l["parameterize"] is PsbNumber n&&n.AsInt>=0&&n.AsInt<pars.Count?pars[n.AsInt] as PsbDictionary:l.D("parameterize");
                float t=time;
                if(bind!=null&&bind.N("enabled",1)!=0&&bind.S("id")!=""){
                    float lo=bind.N("rangeBegin"),hi=bind.N("rangeEnd"),val=vars.GetValueOrDefault(bind.S("id"));
                    if(hi>lo)t=(Math.Clamp(val,lo,hi)-lo)*bind.N("division",hi-lo)/(hi-lo);
                }
                var (c,next,a)=Sample(l,t);
                if(c==null){if(l.L("frameList").Count==0)Visit(l,inherited,pz,pa,label);continue;}
                float V(string k,float def=0){float v=c.N(k,def);return v+((next?.N(k,def)??v)-v)*a;}
                float Coord(int i){var v=c.L("coord").N(i);return v+((next?.L("coord").N(i)??v)-v)*a;}
                var aff=Matrix3x2.Identity;
                if(!transforms.TryGetValue(l,out var ops)){
                    ops=l.L("transformOrder").OfType<PsbNumber>().Select(n=>n.AsInt).ToArray();
                    transforms[l]=ops=ops.Length==0?DefaultOrder:ops;
                }
                foreach(int op in ops)aff*=op switch {
                    0=>Matrix3x2.CreateScale(c.N("fx")==0?1:-1,c.N("fy")==0?1:-1),
                    1=>Matrix3x2.CreateRotation(V("angle")*MathF.PI/180),
                    2=>Matrix3x2.CreateScale(V("zx",1),V("zy",1)),
                    3=>new Matrix3x2(1,V("sy"),V("sx"),1,0,0),_=>throw new InvalidDataException("未知变换顺序")
                };
                var m=aff*Matrix3x2.CreateTranslation(Coord(0),Coord(1))*inherited;
                int mask=(int)l.N("inheritMask",2044);
                int alpha=Math.Clamp((int)Math.Round(V("opa",255)*((mask&1024)!=0&&l.N("inheritOpacity",1)!=0?pa:255)/255),0,255);
                if((mask&508)!=508 && inherited!=Matrix3x2.Identity)complex.Add("选择性仿射继承");
                if(l.N("meshTransform")!=0||l.N("meshCombine")!=0||l.D("meshCombinator")!=null||c.D("mesh")!=null)complex.Add("网格变形");
                if(l.N("stencilType")!=0||c.N("bm")!=0)complex.Add("遮罩或特殊混合");
                if(a>0&&c.N("easing")!=0)complex.Add("非线性补间");
                var z=pz+Coord(2);var src=c.S("src");var icon=c.S("icon");var parts=src.Split('/');
                if(Reference(c) is {} linked){
                    direct.Add((l,()=>Walk(linked,time+(c.D("motion")?.N("timeOffset")??0),vars,m,z,alpha,label,stack,items)));
                }else {
                    if(parts.Length==3&&parts[0]=="src"){src=parts[1];icon=parts[2];}
                    if(sources.ContainsKey(src)&&icon!=""){
                        var asset=Get(src,icon);var dest=Matrix3x2.CreateTranslation(-asset.Ox-V("ox"),-asset.Oy-V("oy"))*m;
                        if(alpha>0)direct.Add((l,()=>items.Add(new(label,asset,dest,z,alpha))));
                    }else if(src!=""&&src!="blank"&&src!="layout"&&!src.StartsWith("blank/")){
                        if(src.StartsWith("shape/"))complex.Add("形状遮罩");else throw new InvalidDataException("未知部件引用: "+src+"/"+icon);
                    }
                }
                Visit(l,m,z,alpha,label);
            }
        }
    }
    static unsafe Bitmap Paint(IEnumerable<Draw> items,Rectangle bounds){
        Output.Check(bounds.Width,bounds.Height);
        var bmp=new Bitmap(bounds.Width,bounds.Height,PixelFormat.Format32bppArgb);
        var dst=bmp.LockBits(new Rectangle(Point.Empty,bmp.Size),ImageLockMode.ReadWrite,PixelFormat.Format32bppArgb);
        try {
            foreach(var d in items){
                if(!Matrix3x2.Invert(d.M,out var inv))continue;
                var clip=Rectangle.Intersect(d.Bounds,bounds);
                var im=d.Icon.Image;int iw=im.Width,ih=im.Height;var src=im.LockBits(new Rectangle(Point.Empty,im.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                try {
                    for(int y=clip.Top;y<clip.Bottom;y++){
                        byte* p=(byte*)dst.Scan0+(y-bounds.Y)*dst.Stride+(clip.X-bounds.X)*4;
                        for(int x=clip.Left;x<clip.Right;x++,p+=4){
                            var v=Vector2.Transform(new Vector2(x+.5f,y+.5f),inv);
                            if(v.X<0||v.Y<0||v.X>=d.Icon.W||v.Y>=d.Icon.H)continue;
                            int sx=(int)(v.X*iw/d.Icon.W),sy=(int)(v.Y*ih/d.Icon.H);
                            var s=(byte*)src.Scan0+sy*src.Stride+sx*4;int a=(s[3]*d.Alpha+127)/255;
                            if(a==0)continue;
                            if(a==255||p[3]==0){p[0]=s[0];p[1]=s[1];p[2]=s[2];p[3]=(byte)a;continue;}
                            int back=p[3]*(255-a),weight=a*255+back;
                            for(int ch=0;ch<3;ch++)p[ch]=(byte)((s[ch]*a*255+p[ch]*back+weight/2)/weight);
                            p[3]=(byte)((weight+127)/255);
                        }
                    }
                }finally{im.UnlockBits(src);}
            }
        }finally{bmp.UnlockBits(dst);}return bmp;
    }
}
