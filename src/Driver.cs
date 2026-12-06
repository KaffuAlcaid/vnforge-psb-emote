using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FreeMote;
using FreeMote.Psb;

sealed partial class Scene
{
    void DriverFrames(string pose,Rectangle frame,List<State> states){
        Output.Check(frame.Width,frame.Height);
        string dir=output.DriverDirectory;
        if(!Path.IsPathFullyQualified(dir)||!File.Exists(Path.Combine(dir,"FreeMote.NET.dll"))||!File.Exists(Path.Combine(dir,"emotedriver.dll")))
            throw new InvalidDataException("外置驱动目录需要 x64 FreeMote.NET.dll 和 emotedriver.dll");
        foreach(var (part,src) in sources){
            var tex=src.D("texture");if(tex==null||tex["pixel"] is PsbResource)continue;
            var suffix=new string(part.Reverse().TakeWhile(char.IsAsciiDigit).Reverse().ToArray());
            int i=suffix.Length==0?sources.Keys.ToList().IndexOf(part):int.Parse(suffix);
            string key=model.Name+"_tex"+i.ToString("D3");
            using var atlas=model.Atlas(key)??throw new InvalidDataException("缺少图集 "+key);
            if(atlas.Width!=(int)tex.N("width")||atlas.Height!=(int)tex.N("height"))throw new InvalidDataException("外置图集尺寸和 PSB 不一致");
            tex["type"]=new PsbString("RGBA8");tex.Remove("compress");
            tex["pixel"]=new PsbResource(){Data=RL.GetPixelBytesFromImage(atlas,"RGBA8".ToPsbPixelFormat(psb.Platform))};
        }
        psb.Merge();
        string normalized=Path.Combine(output.Scratch,"driver-model.psb");
        File.WriteAllBytes(normalized,psb.Build());
        var worker=Path.Combine(AppContext.BaseDirectory,"driver-worker.exe");
        var pinfo=new ProcessStartInfo(worker){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=dir,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false),StandardErrorEncoding=Encoding.UTF8};
        foreach(var a in new[]{dir,normalized,frame.Width.ToString(),frame.Height.ToString(),(-frame.X-frame.Width/2f).ToString(CultureInfo.InvariantCulture),(-frame.Y-frame.Height/2f).ToString(CultureInfo.InvariantCulture)})pinfo.ArgumentList.Add(a);
        using var p=Process.Start(pinfo)!;var err=p.StandardError.ReadToEndAsync();
        try {
            Bridge.Log("使用外置 x64 FreeMote.NET / Direct3D 9 渲染命名时间线");
            output.Frames(model.Character,model.Pose(pose),states.Select(s=>s.Name).ToList(),i=>{
                var s=states[i];p.StandardInput.WriteLine(JsonSerializer.Serialize(new{track=s.Track??"",diff=s.Diff,time=s.Time}));p.StandardInput.Flush();
                byte[] pixels=new byte[checked(frame.Width*frame.Height*4)];
                try{p.StandardOutput.BaseStream.ReadExactly(pixels);}catch(EndOfStreamException){throw new InvalidDataException("驱动未返回完整画面: "+err.GetAwaiter().GetResult());}
                // D3D blends onto transparent black; convert its premultiplied BGRA to straight alpha.
                for(int k=0;k<pixels.Length;k+=4){int a=pixels[k+3];if(a is >0 and <255)for(int c=k;c<k+3;c++)pixels[c]=(byte)Math.Min(255,(pixels[c]*255+a/2)/a);}
                var bmp=new Bitmap(frame.Width,frame.Height,PixelFormat.Format32bppArgb);
                var data=bmp.LockBits(new Rectangle(Point.Empty,bmp.Size),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
                try{Marshal.Copy(pixels,0,data.Scan0,pixels.Length);}finally{bmp.UnlockBits(data);}return bmp;
            });
            p.StandardInput.Close();p.WaitForExit();if(p.ExitCode!=0)throw new InvalidDataException("驱动退出失败: "+err.Result);
        }finally{if(!p.HasExited)p.Kill(true);File.Delete(normalized);}
    }
}
