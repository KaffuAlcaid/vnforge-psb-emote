using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using FreeMote.Psb;

sealed partial class Scene
{
    sealed record State(string Name,float Time,Dictionary<string,float> Vars,string? Track=null,bool Diff=false);
    sealed record Draw(string Path,Icon Icon,Matrix3x2 M,float Z,int Alpha,int Blend,ClipMask? Mask) {
        public Vector2 Point(float x,float y)=>Vector2.Transform(new Vector2(x,y),M);
        public Rectangle Bounds {
            get {var a=Point(0,0);var b=Point(Icon.W,0);var c=Point(0,Icon.H);var d=Point(Icon.W,Icon.H);
                var lo=Vector2.Min(Vector2.Min(a,b),Vector2.Min(c,d));var hi=Vector2.Max(Vector2.Max(a,b),Vector2.Max(c,d));
                return Rectangle.FromLTRB(checked((int)MathF.Floor(lo.X)),checked((int)MathF.Floor(lo.Y)),
                    checked((int)MathF.Ceiling(hi.X)),checked((int)MathF.Ceiling(hi.Y)));}
        }
    }
    sealed record ClipMask(string[] Targets,ClipMask? Parent);
    readonly Dictionary<(string,ClipMask?),ClipMask> clipMasks=[];
    readonly record struct Parts(bool Fx,bool Fy,float Angle,float X,float Y,float Sx,float Sy){
        public static Parts Neutral=>new(false,false,0,1,1,0,0);
        public Parts Combine(Parts p,int mask)=>new(Fx^((mask&4)!=0&&p.Fx),Fy^((mask&8)!=0&&p.Fy),
            Angle+((mask&16)!=0?p.Angle:0),X*((mask&32)!=0?p.X:1),Y*((mask&64)!=0?p.Y:1),
            Sx+((mask&128)!=0?p.Sx:0),Sy+((mask&256)!=0?p.Sy:0));
        public Matrix3x2 Matrix(int[] order){
            var m=Matrix3x2.Identity;foreach(int op in order)m*=op switch {
                0=>Matrix3x2.CreateScale(Fx?-1:1,Fy?-1:1),1=>Matrix3x2.CreateRotation(Angle*MathF.PI/180),
                2=>Matrix3x2.CreateScale(X,Y),3=>new Matrix3x2(1,Sy,Sx,1,0,0),_=>throw new InvalidDataException("未知变换顺序")};return m;
        }
    }
    readonly HashSet<string> complex=[];
    readonly Dictionary<PsbDictionary,PsbDictionary[]> children=[];
    readonly Dictionary<PsbDictionary,int[]> transforms=[];
    readonly Dictionary<(PsbDictionary Motion,PsbList? Order),Dictionary<PsbDictionary,int>> priorities=[];
    readonly Dictionary<PsbDictionary,int> inheritance=[];
    static readonly (string,int)[] InheritFlags=[("inheritFlipX",4),("inheritFlipY",8),("inheritAngle",16),("inheritZoomX",32),("inheritZoomY",64),("inheritSlantX",128),("inheritSlantY",256)];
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
            var authored=key==baseKey||roots.Count==1?meta.Rows("timelineControl").ToList():[];
            if(authored.Count==0)Times(key);
            var neutral=authored.FirstOrDefault(t=>t.S("label") is "通常表情" or "默认" or "表情01" or "normal" or "neutral")??
                authored.FirstOrDefault(t=>t.N("diff")==0);
            var defaults=new Dictionary<string,float>();
            if(neutral!=null)foreach(var v in neutral.Rows("variableList")){
                var (c,_,_)=Sample(v,0);if(c!=null)defaults[v.S("label")]=c.N("value");
            }
            foreach(var t in times)states.Add(new(t==0?"默认":$"帧 {t:g}",t,defaults));
            if(authored.Count!=0){
                foreach(var track in authored){
                    if(output.Timeline!=""&&track.S("label")!=output.Timeline)continue;
                    var tracks=track.Rows("variableList").ToList();
                    var ticks=new SortedSet<float>(tracks.SelectMany(v=>v.Rows("frameList")).Where(f=>f.D("content")!=null).Select(f=>f.N("time"))){0};
                    foreach(var t in ticks){
                        var vars=new Dictionary<string,float>(defaults);foreach(var v in tracks){
                            var (c,next,a)=Sample(v,t);if(c!=null){float x=c.N("value");vars[v.S("label")]=x+((next?.N("value",x)??x)-x)*a;}
                        }
                        states.Add(new(track.S("label")+(ticks.Count==1?"":$" [{t:g}]"),t,vars,track.S("label"),track.N("diff")!=0));
                    }
                }
            }
            if(output.Timeline!=""&&(key==baseKey||roots.Count==1)&&!states.Any(s=>s.Track==output.Timeline))throw new InvalidDataException("找不到指定时间线: "+output.Timeline);
            if(!output.RawParts&&output.DriverDirectory!=""&&!mmo&&(key==baseKey||roots.Count==1)){
                var camera=FromBox(meta.D("charaProfile")?.D("pixelMarker"),"boundsLeft","boundsTop","boundsRight","boundsBottom")??FromBox(motion.D("bounds"),"left","top","right","bottom");
                if(camera==null && Root.D("screenSize") is {} screen)camera=new Rectangle(-(int)screen.N("width")/2,-(int)screen.N("height")/2,(int)screen.N("width"),(int)screen.N("height"));
                if(camera==null)throw new InvalidDataException("驱动渲染需要模型画布尺寸或边界");
                DriverFrames(model.Pose(key.Item2,roots.Count==1),camera.Value,states);continue;
            }
            if(states.Count>12000)throw new InvalidDataException("模型超过 12000 个静态状态");
            List<List<Draw>> plans=[];List<string> labels=[];Rectangle union=Rectangle.Empty;
            foreach(var state in states){
                List<Draw> items=[];Walk(key,state.Time,state.Vars,Matrix3x2.Identity,0,255,key.Item2,[],items,Parts.Neutral,null);
                // A terminal null key often marks the end of an animation. Preserve interior blank frames.
                items=items.OrderBy(i=>i.Z).ToList();
                foreach(var item in items){var bounds=item.Bounds;if(bounds.Width>0&&bounds.Height>0)union=union.IsEmpty?bounds:Rectangle.Union(union,bounds);}
                plans.Add(items);labels.Add(state.Name);
                if(plans.Count%32==0)Bridge.Progress(plans.Count,states.Count,model.Pose(key.Item2,roots.Count==1));
            }
            if(union.IsEmpty)continue;
            var motionBounds=motion.D("bounds");
            var frame=FromBox(motionBounds,"left","top","right","bottom")??FromBox(meta.D("charaProfile")?.D("pixelMarker"),"boundsLeft","boundsTop","boundsRight","boundsBottom")??union;
            Output.Check(frame.Width,frame.Height);
            string pose=model.Pose(key.Item2,roots.Count==1);
            if(output.RawParts) {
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
                output.Sheet(model.Character,pose,frame.Size,[..layers]);
            }else{
                if(complex.Count>0)Bridge.Note("部分模型含动态变形，已采样静态关键帧");
                if(mode=="cg")frame=Viewport(plans[0],frame);
                var baked=new BakedGrid(frame,plans.Select(Prepare).ToList());
                output.Frames(model.Character,pose,labels,baked);

            }
        }
    }
    static Rectangle? FromBox(PsbDictionary? b,string l,string t,string r,string d){
        if(b==null)return null;int x=(int)Math.Floor(b.N(l)),y=(int)Math.Floor(b.N(t));
        int x2=(int)Math.Ceiling(b.N(r)),y2=(int)Math.Ceiling(b.N(d));
        return x2>x&&y2>y?Rectangle.FromLTRB(x,y,x2,y2):null;
    }
    void Walk((string,string) id,float time,Dictionary<string,float> vars,Matrix3x2 matrix,float depth,int opacity,string path,
        HashSet<(string,string)> stack,List<Draw> items,Parts startParts,ClipMask? startClip){
        if(stack.Count>=64||!stack.Add(id))throw new InvalidDataException("动作引用过深或形成循环: "+id);
        var motion=motions[id];var pars=motion.L("parameter");
        // A whole child motion (not only an individual layer) can be controlled by an eye/mouth variable.
        float BoundTime(PsbDictionary owner,float fallback){
            var bind=owner["parameterize"] is PsbNumber n&&n.AsInt>=0&&n.AsInt<pars.Count?pars[n.AsInt] as PsbDictionary:owner.D("parameterize");
            if(bind==null||bind.N("enabled",1)==0||bind.S("id")=="")return fallback;
            float lo=bind.N("rangeBegin"),hi=bind.N("rangeEnd");
            return hi>lo?(Math.Clamp(vars.GetValueOrDefault(bind.S("id")),lo,hi)-lo)*bind.N("division",hi-lo)/(hi-lo):fallback;
        }
        time=BoundTime(motion,time);
        var priority=motion.Rows("priority").LastOrDefault(f=>f.N("time")<=time)?.L("content");
        if(!priorities.TryGetValue((motion,priority),out var order)){
            priorities[(motion,priority)]=order=[];
            if(priority!=null){var seq=Tree(motion).ToArray();int rank=0;foreach(var n in priority.OfType<PsbNumber>())if((uint)n.AsInt<(uint)seq.Length)order[seq[n.AsInt]]=rank++;}
        }
        var direct=new List<(PsbDictionary Layer,Action Render)>();
        Visit(motion,matrix,depth,opacity,path,startParts,startClip);
        foreach(var item in direct.OrderBy(x=>order.GetValueOrDefault(x.Layer,int.MaxValue)))item.Render();
        stack.Remove(id);
        void Visit(PsbDictionary parent,Matrix3x2 inherited,float pz,int pa,string currentPath,Parts parentParts,ClipMask? clip){
            int ix=0;
            foreach(var l in Children(parent)){
                string label=currentPath+"/"+l.S("label","部件")+"#"+(ix++);
                if(l.N("exportSelf",1)==0)continue;
                float t=BoundTime(l,time);
                var (c,next,a)=Sample(l,t);
                if(c==null){
                    // A null key draws nothing here. Children still sample their own tracks
                    // in the inherited coordinate space, without the previous local transform.
                    if(Children(l).Length!=0)Visit(l,inherited,pz,pa,label,parentParts,clip);
                    continue;
                }
                float V(string k,float def=0){float v=c.N(k,def);return v+((next?.N(k,def)??v)-v)*a;}
                var coord=c.L("coord");var nextCoord=a!=0?next?.L("coord"):null;
                float Coord(int i){var v=coord.N(i);return v+((nextCoord?.N(i)??v)-v)*a;}
                if(!transforms.TryGetValue(l,out var ops)){
                    ops=l.L("transformOrder").OfType<PsbNumber>().Select(n=>n.AsInt).ToArray();
                    transforms[l]=ops=ops.Length==0?DefaultOrder:ops;
                }
                if(!inheritance.TryGetValue(l,out int mask)){
                    mask=(int)l.N("inheritMask",2044);
                    foreach(var (flag,bit) in InheritFlags)if(l.N(flag,1)==0)mask&=~bit;
                    inheritance[l]=mask;
                }
                var local=new Parts(c.N("fx")!=0,c.N("fy")!=0,V("angle"),V("zx",1),V("zy",1),V("sx"),V("sy"));
                var combined=local.Combine(parentParts,mask);
                var pos=Vector2.Transform(new Vector2(Coord(0),Coord(1)),inherited);
                var m=(mask&508)==508?local.Matrix(ops)*inherited:combined.Matrix(ops);
                m.Translation=pos;
                ClipMask? active=clip;
                if(((int)l.N("stencilType")&4)!=0 && l.L("stencilCompositeMaskLayerList").Count!=0){
                    if(!clipMasks.TryGetValue((label,clip),out active)){
                        var targets=l.L("stencilCompositeMaskLayerList").OfType<PsbString>().Select(v=>v.Value).ToHashSet();
                        List<string> paths=[];Find(motion,path);active=clipMasks[(label,clip)]=new(paths.ToArray(),clip);
                        void Find(PsbDictionary parent,string prefix){int k=0;foreach(var child in Children(parent)){
                            var childName=child.S("label","部件");var dest=prefix+"/"+childName+"#"+k++;
                            if(targets.Contains(childName))paths.Add(dest);Find(child,dest);
                        }}
                    }
                }
                int alpha=Math.Clamp((int)Math.Round(V("opa",255)*((mask&1024)!=0&&l.N("inheritOpacity",1)!=0?pa:255)/255),0,255);
                if(l.N("meshTransform")!=0||l.N("meshCombine")!=0||l.D("meshCombinator")!=null||c.D("mesh")!=null)complex.Add("网格变形");
                if(a>0&&c.N("easing")!=0)complex.Add("非线性补间");
                var z=pz+Coord(2);var src=c.S("src");var icon=c.S("icon");var parts=src.Split('/');
                if(Reference(c) is {} linked){
                    direct.Add((l,()=>Walk(linked,time+(c.D("motion")?.N("timeOffset")??0),vars,m,z,alpha,label,stack,items,combined,active)));
                }else {
                    if(parts.Length==3&&parts[0]=="src"){src=parts[1];icon=parts[2];}
                    if(sources.ContainsKey(src)&&icon!=""){
                        var asset=Get(src,icon);var dest=Matrix3x2.CreateTranslation(-asset.Ox-V("ox"),-asset.Oy-V("oy"))*m;
                        int blend=(int)c.N("bm")&15;
                        if(alpha>0&&blend!=6)direct.Add((l,()=>items.Add(new(label,asset,dest,z,alpha,blend,active))));
                    }else if(src!=""&&src!="blank"&&src!="layout"&&!src.StartsWith("blank/")){
                        if(src.StartsWith("shape/"))complex.Add("形状遮罩");else throw new InvalidDataException("未知部件引用: "+src+"/"+icon);
                    }
                }
                // inheritParent makes this layer transparent to its children's transforms and opacity.
                if(l.N("inheritParent",(mask&0x00400000)!=0?1:0)!=0)
                    Visit(l,inherited,pz,pa,label,parentParts,active);
                else Visit(l,m,z,alpha,label,combined,active);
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
