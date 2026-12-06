using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

sealed class Pixels
{
    public readonly int Width,Height;public readonly int[] Data;
    public Pixels(Bitmap b){
        Width=b.Width;Height=b.Height;Data=new int[checked(Width*Height)];
        var bits=b.LockBits(new Rectangle(Point.Empty,b.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try{for(int y=0;y<Height;y++)Marshal.Copy(bits.Scan0+y*bits.Stride,Data,y*Width,Width);}
        finally{b.UnlockBits(bits);}
    }
    public Rectangle Aperture(){
        if(Width<256||Height<180)return Rectangle.Empty;
        int midX=Width/2,midY=Height/2;bool Clear(int x,int y)=>(uint)Data[y*Width+x]>>24<8;
        if(!Clear(midX,midY))return Rectangle.Empty;
        int l=0,t=0,r=Width,b=Height;
        while(l<midX&&!Clear(l,midY))l++;while(r>midX&&!Clear(r-1,midY))r--;
        while(t<midY&&!Clear(midX,t))t++;while(b>midY&&!Clear(midX,b-1))b--;
        if(l<2||t<2||r>Width-2||b>Height-2||r-l<Width*.65||b-t<Height*.65)return Rectangle.Empty;
        // Require a monochrome opaque surround and a completely empty rectangular aperture.
        for(int y=0;y<Height;y++)for(int x=0;x<Width;x++){
            if(Math.Abs(x-l)<=1||Math.Abs(x-r)<=1||Math.Abs(y-t)<=1||Math.Abs(y-b)<=1)continue;
            if(x>=l&&x<r&&y>=t&&y<b){if(!Clear(x,y))return Rectangle.Empty;}
            else{uint p=(uint)Data[y*Width+x];if((p>>24)<248||((p>>16)&255)>8||((p>>8)&255)>8||(p&255)>8)return Rectangle.Empty;}
        }return Rectangle.FromLTRB(l,t,r,b);
    }
}
sealed class PaintLayer(int id,Pixels image,float width,float height,Matrix3x2 inverse,Rectangle bounds,int alpha,int blend,PaintLayer[][] masks)
{
    public readonly int Id=id;
    public readonly Rectangle Bounds=bounds;
    public readonly PaintLayer[][] Masks=masks;
    int Pixel(int x,int y){
        var v=Vector2.Transform(new Vector2(x+.5f,y+.5f),inverse);
        if(v.X<0||v.Y<0||v.X>=width||v.Y>=height)return 0;
        return image.Data[Math.Min((int)(v.Y*(image.Height/height)),image.Height-1)*image.Width+Math.Min((int)(v.X*(image.Width/width)),image.Width-1)];
    }
    public void Blit(Rectangle cell,int[]? colors,byte[]? coverage,byte[]? mask){
        var clip=Rectangle.Intersect(cell,Bounds);
        for(int y=clip.Top;y<clip.Bottom;y++){
            int k=(y-cell.Y)*cell.Width+clip.X-cell.X;
            for(int x=clip.X;x<clip.Right;x++,k++){
                uint s=(uint)Pixel(x,y);int a=((int)(s>>24)*alpha+127)/255;
                if(mask!=null)a=(a*mask[k]+127)/255;if(a==0)continue;
                if(colors==null){coverage![k]=(byte)(a+(coverage[k]*(255-a)+127)/255);continue;}
                uint d=(uint)colors[k];int da=(int)(d>>24);
                if(blend is 0 or >5 && (a==255||da==0)){colors[k]=(int)((s&0xffffff)|((uint)a<<24));continue;}
                if(blend is >=1 and <=5){
                    colors[k]=Blend(d,s,da,a,blend);continue;
                }
                int back=da*(255-a),weight=a*255+back;
                uint p=(uint)((weight+127)/255)<<24;
                for(int ch=0;ch<24;ch+=8)p|=(uint)((((int)(s>>ch)&255)*a*255+((int)(d>>ch)&255)*back+weight/2)/weight)<<ch;
                colors[k]=(int)p;
            }
        }
    }
    static int Blend(uint d,uint s,int da,int a,int mode){
        int peak=Math.Max((int)(s&255),Math.Max((int)(s>>8&255),(int)(s>>16&255)));
        // Light passes have black as their neutral color. On an empty target carry light
        // as straight RGB with coverage, so a detached upper CG remains composable.
        int light=mode is 1 or 4?peak:0;
        int outA=da+(int)(((long)(255-da)*a*light+32512)/65025);
        if(outA==0)return 0;
        uint result=(uint)outA<<24;
        for(int sh=0;sh<24;sh+=8){
            int b=(int)(d>>sh&255),f=(int)(s>>sh&255);
            int mixed=mode switch{1=>Math.Min(255,b+f),2 or 5=>Math.Max(0,b-f),3=>(b*f+127)/255,4=>255-((255-b)*(255-f)+127)/255,_=>f};
            long num=(long)da*((255-a)*b+a*mixed)+(mode is 1 or 4?(long)(255-da)*a*f:0);
            result|=(uint)Math.Clamp((num+outA*127)/(outA*255),0,255)<<sh;
        }return (int)result;
    }
}

sealed partial class Scene
{
    readonly Dictionary<Icon,Pixels> pixelCache=[];
    readonly Dictionary<Draw,Dictionary<int[],PaintLayer>> rasterCache=[];
    int nextLayer;
    Pixels ReadPixels(Icon icon)=>pixelCache.TryGetValue(icon,out var p)?p:pixelCache[icon]=new(icon.Image);
    Rectangle Viewport(List<Draw> items,Rectangle frame){
        foreach(var d in items){
            if(d.Blend!=0||d.Alpha!=255||d.Bounds.Width<frame.Width*.65||d.Bounds.Height<frame.Height*.65||
                d.M.M11<=0||d.M.M22<=0||d.M.M12!=0||d.M.M21!=0)continue;
            var px=ReadPixels(d.Icon);var hole=px.Aperture();if(hole.IsEmpty)continue;
            var a=d.Point(hole.Left*d.Icon.W/px.Width,hole.Top*d.Icon.H/px.Height);
            var b=d.Point(hole.Right*d.Icon.W/px.Width,hole.Bottom*d.Icon.H/px.Height);
            var crop=Rectangle.FromLTRB((int)MathF.Round(a.X),(int)MathF.Round(a.Y),(int)MathF.Round(b.X),(int)MathF.Round(b.Y));
            if(frame.Contains(crop)&&items.Any(o=>o!=d&&Math.Abs(o.Bounds.Left-crop.Left)<=2&&Math.Abs(o.Bounds.Right-crop.Right)<=2&&Math.Abs(o.Bounds.Top-crop.Top)<=2&&Math.Abs(o.Bounds.Bottom-crop.Bottom)<=2))return crop;
        }return frame;
    }
    List<PaintLayer> Prepare(List<Draw> plan){
        var made=new Dictionary<Draw,PaintLayer>();var visiting=new HashSet<Draw>();
        var masks=new Dictionary<ClipMask,PaintLayer[]>();
        PaintLayer Layer(Draw d){
            if(made.TryGetValue(d,out var got))return got;
            if(!visiting.Add(d))throw new InvalidDataException("循环引用的静态遮罩: "+d.Path);
            List<PaintLayer[]> groups=[];List<int> key=[];
            for(var clip=d.Mask;clip!=null;clip=clip.Parent){
                if(!masks.TryGetValue(clip,out var g)){
                    g=plan.Where(o=>!visiting.Contains(o)&&clip.Targets.Any(prefix=>o.Path==prefix||o.Path.StartsWith(prefix+"/",StringComparison.Ordinal))).Select(Layer).ToArray();
                    masks[clip]=g;
                }
                groups.Add(g);key.Add(0);key.AddRange(g.Select(o=>o.Id));
            }
            if(!rasterCache.TryGetValue(d,out var variants))rasterCache[d]=variants=new(IntKey.Instance);
            var ids=key.ToArray();
            if(!variants.TryGetValue(ids,out var painted)){
                var valid=Matrix3x2.Invert(d.M,out var inv);
                variants[ids]=painted=new(++nextLayer,ReadPixels(d.Icon),d.Icon.W,d.Icon.H,inv,valid?d.Bounds:Rectangle.Empty,d.Alpha,d.Blend,groups.ToArray());
            }
            visiting.Remove(d);return made[d]=painted;
        }
        return plan.Select(Layer).ToList();
    }
}
