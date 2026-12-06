// Optional .NET Framework process: mixed-mode FreeMote.NET does not load in CoreCLR.
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Globalization;
class DriverWorker {
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool SetDllDirectory(string path);
    [STAThread] static int Main(string[] a) {
        try {
            Console.InputEncoding=System.Text.Encoding.UTF8;Console.OutputEncoding=new System.Text.UTF8Encoding(false);
            string dir=Path.GetFullPath(a[0]);if(!SetDllDirectory(dir))throw new IOException("SetDllDirectory failed");
            var lib=Assembly.LoadFrom(Path.Combine(dir,"FreeMote.NET.dll"));
            var flags=lib.GetType("FreeMote.TimelinePlayFlags",true);
            int w=int.Parse(a[2]),h=int.Parse(a[3]);float x=float.Parse(a[4],CultureInfo.InvariantCulture),y=float.Parse(a[5],CultureInfo.InvariantCulture);
            using(var form=new Form()){
                form.ClientSize=new System.Drawing.Size(w,h);
                Console.Error.WriteLine("Initializing Direct3D 9");
                dynamic engine=Activator.CreateInstance(lib.GetType("FreeMote.Emote",true),form.Handle,w,h,false);
                try{
                    if((IntPtr)engine.D3Device==IntPtr.Zero)throw new InvalidOperationException("未能创建 Direct3D 9 HAL 设备。请在有桌面和兼容显卡的会话使用外部驱动。");
                    Console.Error.WriteLine("Initializing E-mote"); engine.EmoteInit();var ser=new JavaScriptSerializer();
                    string line;var stdout=Console.OpenStandardOutput();
                    while((line=Console.ReadLine())!=null) {
                        var req=ser.Deserialize<Dictionary<string,object>>(line);
                        Console.Error.WriteLine("Creating player"); dynamic p=engine.CreatePlayer("model",a[1]);
                        p.Show();p.SetScale(1f,0f,0f);p.SetCoord(x,y,0f,0f);
                        string name=(string)req["track"];bool diff=(bool)req["diff"];float t=Convert.ToSingle(req["time"]);
                        if(!String.IsNullOrEmpty(name))p.PlayTimeline(name,(dynamic)Enum.Parse(flags,diff?"TIMELINE_PLAY_DIFFERENCE":"NONE"));
                        Console.Error.WriteLine("Updating timeline"); engine.Update(t*1000f/60f);
                        Console.Error.WriteLine("Rendering frame"); byte[] pixels=(byte[])engine.RenderToBuffer(w,h);if(pixels.Length!=checked(w*h*4))throw new IOException("Driver returned an invalid frame size");
                        stdout.Write(pixels,0,pixels.Length);stdout.Flush();engine.DeletePlayer("model");
                    }
                } finally {if((IntPtr)engine.D3Device!=IntPtr.Zero)engine.Dispose();}
            }return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex.GetBaseException().Message);return 1;}
    }
}
