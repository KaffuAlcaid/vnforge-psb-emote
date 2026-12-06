using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json.Nodes;

sealed class Output(string dir,string prefix,JsonObject settings)
{
    public List<object> Sheets {get;}=[];
    int serial;
    bool Split => settings["split_faces"]?.GetValue<bool>()??true;
    int Threshold => Math.Clamp(settings["max_diff_percent"]?.GetValue<int>()??50,1,100);
    static readonly PixelFormat F=PixelFormat.Format32bppArgb;
    public static void Check(int w,int h) {
        if(w<1||h<1||w>30000||h>30000||(long)w*h>48000000)throw new InvalidDataException($"画布尺寸超限: {w} x {h}");
    }
    public int ReserveLayers(int count){int first=serial+1;serial+=count;return first;}
    public object Layer(Bitmap im,string name,string[] group,int rank,int x=0,int y=0,int opacity=255,bool visible=true,bool replace=false,int? fileId=null) {
        string f=$"layer-{fileId??++serial:D6}.png";
        im.Save(Path.Combine(dir,f),ImageFormat.Png);
        return new {file=prefix+"/"+f,name,group,size=new[]{im.Width,im.Height},x,y,opacity,visible,replace,rank,focus_box=new[]{0,0,im.Width,im.Height}};
    }
    public void Sheet(string character,string name,Size size,List<object> layers) {
        if(layers.Count==0)throw new InvalidDataException("画布没有可用图层: "+name);
        Sheets.Add(new {character,name,size=new[]{size.Width,size.Height},layers});
    }
    public static unsafe Rectangle Difference(Bitmap a,Bitmap b) {
        var all=new Rectangle(Point.Empty,a.Size);
        var ad=a.LockBits(all,ImageLockMode.ReadOnly,F);
        try {var bd=b.LockBits(all,ImageLockMode.ReadOnly,F);
            try {int l=a.Width,t=a.Height,r=-1,d=-1;
                for(int y=0;y<a.Height;y++){var ap=(uint*)((byte*)ad.Scan0+y*ad.Stride);var bp=(uint*)((byte*)bd.Scan0+y*bd.Stride);
                    for(int x=0;x<a.Width;x++)if(ap[x]!=bp[x]){l=Math.Min(l,x);r=Math.Max(r,x);t=Math.Min(t,y);d=y;}}
                return r<0?Rectangle.Empty:Rectangle.FromLTRB(l,t,r+1,d+1);
            }finally{b.UnlockBits(bd);}
        }finally{a.UnlockBits(ad);}
    }
    public void Frames(string character,string pose,IReadOnlyList<string> names,Func<int,Bitmap> render) {
        using var first=render(0);var size=first.Size; List<object> layers=[];
        Rectangle box=Rectangle.Empty;
        // Spool full frames one at a time so memory does not grow with the timeline.
        var spool=Path.Combine(dir,"frames");Directory.CreateDirectory(spool);
        for(int i=1;i<names.Count;i++) {
            using var f=render(i);var diff=Difference(first,f);
            if(!diff.IsEmpty)box=box.IsEmpty?diff:Rectangle.Union(box,diff);
            f.Save(Path.Combine(spool,i+".png"),ImageFormat.Png);
            if(i%10==0)Bridge.Progress(i,names.Count,pose);
        }
        bool patches=Split&&!box.IsEmpty&&(long)box.Width*box.Height*100<=(long)size.Width*size.Height*Threshold;
        if(patches) {
            layers.Add(Layer(first,"身体",["身体"],0));
            for(int i=0;i<names.Count;i++) {
                using var disk=i==0?null:new Bitmap(Path.Combine(spool,i+".png"));
                using var part=(disk??first).Clone(box,F);
                layers.Add(Layer(part,names[i],["表情"],i+1,box.X,box.Y,visible:i==0,replace:true));
            }
        }else{
            for(int i=0;i<names.Count;i++) {
                using var disk=i==0?null:new Bitmap(Path.Combine(spool,i+".png"));
                layers.Add(Layer(disk??first,names[i],["状态"],i,visible:i==0));
            }
        }
        Sheet(character,pose,size,layers);Directory.Delete(spool,true);
    }
    public void Frames(string character,string pose,IReadOnlyList<string> names,BakedGrid grid){
        var full=new Rectangle(Point.Empty,grid.Size);
        // Assign by visible changes, not variable names: a costume switch may be encoded as a "fade" track.
        bool Local(Rectangle rect)=>(long)rect.Width*rect.Height*100<=(long)full.Width*full.Height*Threshold;
        var local=grid.Unique.Where(i=>i==0||Local(grid.Changes[i])).ToArray();
        var large=grid.Unique.Where(i=>i!=0&&!Local(grid.Changes[i])).ToArray();
        var files=new Dictionary<(int,Rectangle),string>();
        List<(string File,int State,Rectangle Crop)> pending=[];
        if(Split&&local.Length>1&&large.Length>0){Write(local,pose);Write([0,..large],pose+" / 全身状态");}
        else Write(grid.Unique.ToArray(),pose);
        Parallel.ForEach(pending,new ParallelOptions{MaxDegreeOfParallelism=Math.Min(6,Environment.ProcessorCount)},job=>grid.Save(job.File,job.State,job.Crop));
        void Write(int[] indexes,string title){
            List<object> layers=[];Rectangle diff=Rectangle.Empty;
            foreach(var i in indexes)if(!grid.Changes[i].IsEmpty)diff=diff.IsEmpty?grid.Changes[i]:Rectangle.Union(diff,grid.Changes[i]);
            bool patches=Split&&!diff.IsEmpty&&Local(diff);
            void Add(int i,string name,string group,Rectangle rect,bool visible,bool replace){
                if(!files.TryGetValue((i,rect),out var f)){
                    f=$"layer-{++serial:D6}.png";pending.Add((Path.Combine(dir,f),i,rect));files[(i,rect)]=f;
                }
                layers.Add(new{file=prefix+"/"+f,name,group=new[]{group},size=new[]{rect.Width,rect.Height},x=rect.X,y=rect.Y,rank=layers.Count,visible,replace,focus_box=new[]{0,0,rect.Width,rect.Height}});
            }
            if(indexes.Length==1)Add(0,"默认","原图",full,true,false);
            else{
                if(patches)Add(0,"身体","身体",full,true,false);
                foreach(int i in indexes)Add(i,names[i],patches?"表情":"状态",patches?diff:full,i==0,patches);
            }
            Sheet(character,title,grid.Size,layers);
        }
    }
    public bool RawParts => settings["export_raw_parts"]?.GetValue<bool>()??false;
    public string DriverDirectory => settings["driver_directory"]?.GetValue<string>()??"";
    public string Timeline => settings["timeline"]?.GetValue<string>()??"";
    public string Scratch => dir;
}
