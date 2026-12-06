using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;

static class Sources
{
    const int MaxBytes=256*1024*1024;
    static bool Psb(ReadOnlySpan<byte> h,long length) {
        if(h.Length<40||!h[..4].SequenceEqual("PSB\0"u8))return false;
        int ver=BinaryPrimitives.ReadUInt16LittleEndian(h[4..]);
        if(ver is <2 or >4)return false;
        int min=ver==2?40:ver==3?44:56;
        var flag=BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);if(flag==1)return h.Length>min && h[min] is >=0x0d and <=0x14;
        if(flag!=0)return false;
        foreach(var i in new[]{12,16,20,24,28,32,36}) {var off=BinaryPrimitives.ReadUInt32LittleEndian(h[i..]);if(off<min||off>length)return false;}
        return true;
    }
    static bool Match(byte[] head,long len) {
        if(Psb(head,len))return true;
        if(head.Length<12||!head.AsSpan(0,4).SequenceEqual("mdf\0"u8))return false;
        int size=BitConverter.ToInt32(head,4);if(size is <40 or >MaxBytes)return false;
        try{using var z=new ZLibStream(new MemoryStream(head,8,head.Length-8),CompressionMode.Decompress);
            byte[] h=new byte[56];int n=z.ReadAtLeast(h,40,false);return Psb(h.AsSpan(0,n),size);
        }catch(InvalidDataException){return false;}
    }
    static Stream Unwrap(byte[] data) {
        if(data.AsSpan().StartsWith("PSB\0"u8))return new MemoryStream(data,false);
        int size=BitConverter.ToInt32(data,4);if(size is <40 or >MaxBytes)throw new InvalidDataException("MDF 大小超限");
        using var z=new ZLibStream(new MemoryStream(data,8,data.Length-8),CompressionMode.Decompress);
        byte[] raw=new byte[size];z.ReadExactly(raw);
        if(z.ReadByte()!=-1||!Psb(raw,size))throw new InvalidDataException("MDF 中的 PSB 无效");
        return new MemoryStream(raw,false);
    }
    public static IEnumerable<Model> Models(string input,string mode,bool probe,CancellationToken token) {
        bool any=false,hit=false;
        foreach(var source in Candidates(input,probe,token)){
            any=true;var model=source.Named();string? kind=model.PathMode();
            if(kind==null){using var raw=model.Read();kind=model.StructuralMode(new FreeMote.Psb.PSB(raw,true));}
            if(kind!=mode)continue;
            hit=true;yield return model;
        }
        if(!any||hit)yield break;
        if(!probe)Bridge.Note("输入中没有所选类别，已使用其中可识别的模型");
        foreach(var model in Candidates(input,probe,token))yield return model.Named();
    }
    static IEnumerable<Model> Candidates(string input,bool probe,CancellationToken token) {
        var enumOpts=new EnumerationOptions{RecurseSubdirectories=true,MaxRecursionDepth=8,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.Hidden};
        bool directory=Directory.Exists(input);
        var processed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths=directory?Directory.EnumerateFiles(input,"*",enumOpts):[input];
        foreach(var p in paths) {
            token.ThrowIfCancellationRequested();
            if(processed.Contains(p)||!File.Exists(p))continue;
            var ext=Path.GetExtension(p).ToLowerInvariant();
            if(ext is not ("" or ".dat" or ".psb" or ".pimg" or ".mmo" or ".bytes" or ".assets" or ".bundle" or ".unity3d" or ".assetbundle"))continue;
            using var fs=File.OpenRead(p);
            if(fs.Length<12)continue;
            byte[] h=new byte[(int)Math.Min(512,fs.Length)];fs.ReadExactly(h);
            string root=Path.GetDirectoryName(p)!;string name=Path.GetFileNameWithoutExtension(p);
            Bitmap? Loose(string key) {
                if(key!=Path.GetFileName(key))return null;
                string f=Path.Combine(root,key+".png");return File.Exists(f)?new Bitmap(f):null;
            }
            if(Match(h,fs.Length)){
                yield return new Model(name,()=>fs.Length<=MaxBytes?Unwrap(File.ReadAllBytes(p)):throw new InvalidDataException("PSB 超过 256 MiB"),Loose,Container:p);continue;
            }
            bool bun=h.AsSpan().StartsWith("UnityFS\0"u8);
            if(!bun && !(h.Length>=20 && BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(8)) is >=9 and <=30 &&
                (ext==".assets"||ext=="")))continue;
            var am=new AssetsManager();
            try {
                BundleFileInstance? b=null; List<AssetsFileInstance> files=[];
                List<(string Name,string Path,Func<Stream> Read)> rawModels=[];
                var index=new UnityIndex(am,files);
                var textures=new Dictionary<string,List<(UnityIndex.Asset Asset,Func<Bitmap> Load)>>(StringComparer.OrdinalIgnoreCase);
                Bitmap? ResolveAtlas(string key,UnityIndex.Asset owner) {
                    if(!textures.TryGetValue(key,out var candidates))return Loose(key);
                    var match=UnityIndex.Choose(owner,candidates,v=>v.Asset,key);
                    try{return match.Load();}
                    catch(Exception e) when(e is not OutOfMemoryException && key==Path.GetFileName(key) && File.Exists(Path.Combine(root,key+".png"))) {
                        Bridge.Note("部分 Unity 图集使用同名外置 PNG");return Loose(key);
                    }
                }
                if(bun) {
                    b=am.LoadBundleFile(p,false);
                    if(b.file.DataIsCompressed) {
                        if(fs.Length>96*1024*1024)throw new InvalidDataException("整包 LZMA 超过 96 MiB，请先解包");
                        am.UnloadBundleFile(b);b=am.LoadBundleFile(p,true);
                    }
                    for(int i=0;i<b.file.BlockAndDirInfo.DirectoryInfos.Count;i++) {
                        token.ThrowIfCancellationRequested();
                        if(b.file.IsAssetsFile(i))files.Add(am.LoadAssetsFileFromBundle(b,i,false));
                        else {
                            var e=b.file.BlockAndDirInfo.DirectoryInfos[i];var stream=b.file.DataReader.BaseStream;
                            if(e.DecompressedSize<40)continue;
                            var first=ReadSlice(stream,e.Offset,(int)Math.Min(512,e.DecompressedSize));
                            if(Match(first,e.DecompressedSize)){
                                Func<Stream> read=()=>Unwrap(ReadSlice(stream,e.Offset,checked((int)e.DecompressedSize)));
                                var nameInBundle=Path.GetFileNameWithoutExtension(e.Name);
                                if(probe)yield return new Model(nameInBundle,read,Loose,Container:e.Name);
                                else rawModels.Add((nameInBundle,e.Name,read));
                            }
                        }
                    }
                }else {
                    files.Add(am.LoadAssetsFile(p,false));
                    // A loose ResourceManager or AssetBundle index may reference a sibling .assets file.
                    if(!probe)foreach(var sibling in Directory.EnumerateFiles(root)){
                        string leaf=Path.GetFileName(sibling);
                        if(sibling.Equals(p,StringComparison.OrdinalIgnoreCase) ||
                           !(leaf.EndsWith(".assets",StringComparison.OrdinalIgnoreCase)||leaf.Equals("globalgamemanagers",StringComparison.OrdinalIgnoreCase))
                           ||!AssetsFile.IsAssetsFile(sibling))continue;
                        files.Add(am.LoadAssetsFile(sibling,false));processed.Add(sibling);
                    }
                }
                index.Index();
                if(!probe)foreach(var af in files)foreach(var ti in af.file.GetAssetsOfType(28)){
                    var rd=af.file.Reader;rd.Position=ti.GetAbsoluteByteOffset(af.file);
                    string key=ReadName(rd,ti.ByteSize);
                    var asset=index.Find(af,ti.PathId);
                    var aliases=asset.Paths.Select(path=>Path.GetFileNameWithoutExtension(path)).Append(key).Distinct(StringComparer.OrdinalIgnoreCase);
                    foreach(string alias in aliases){
                        if(!alias.Contains("_tex",StringComparison.OrdinalIgnoreCase))continue;
                        if(!textures.TryGetValue(alias,out var list))textures[alias]=list=[];
                        list.Add((asset,()=>Texture(index,af,ti,root)));
                    }
                }
                foreach(var raw in rawModels){
                    var id=new UnityIndex.Asset(null,0,[raw.Path]);var names=UnityIndex.Identity(raw.Path,raw.Name);
                    yield return new Model(raw.Name,raw.Read,k=>ResolveAtlas(k,id),names.character,names.costume,raw.Path);
                }
                foreach(var af in files.Where(f=>bun||directory||f==files[0]))foreach(var ai in af.file.GetAssetsOfType(49)){
                    token.ThrowIfCancellationRequested();
                    var rd=af.file.Reader;long start=ai.GetAbsoluteByteOffset(af.file);rd.Position=start;
                    string key=ReadName(rd,ai.ByteSize);if(key.Length==0)continue;
                    rd.Align();int size=rd.ReadInt32();long offset=rd.Position;
                    if(size<40||size>MaxBytes||size>start+ai.ByteSize-offset)continue;
                    if(!Match(rd.ReadBytes(Math.Min(512,size)),size))continue;
                    string stem=Path.GetFileName(key);
                    if(stem.EndsWith(".bytes",StringComparison.OrdinalIgnoreCase)||stem.EndsWith(".psb",StringComparison.OrdinalIgnoreCase))stem=Path.GetFileNameWithoutExtension(stem);
                    var owner=index.Find(af,ai.PathId);var path=UnityIndex.ContainerPath(owner,stem);var names=UnityIndex.Identity(path,stem);
                    yield return new Model(stem,()=>Unwrap(ReadSlice(rd.BaseStream,offset,size)),k=>ResolveAtlas(k,owner),names.character,names.costume,path);
                }
            }finally{am.UnloadAll();}
        }
    }
    static string ReadName(AssetsFileReader rd,long size){
        int n=rd.ReadInt32();return n is <=0 or >4096||n+4>size?"":Encoding.UTF8.GetString(rd.ReadBytes(n));
    }
    static byte[] ReadSlice(Stream s,long off,int n){
        if(n<0||n>MaxBytes||off<0||off>s.Length-n)throw new InvalidDataException("资源范围无效");
        s.Position=off;byte[] b=new byte[n];s.ReadExactly(b);return b;
    }
    static Bitmap Texture(UnityIndex index,AssetsFileInstance af,AssetFileInfo info,string root) {
        var field=index.Read(af,info)??throw new InvalidDataException("Texture2D 缺少类型树，请提供同名 PNG 图集。");
        var t=TextureFile.ReadTextureFile(field);Output.Check(t.m_Width,t.m_Height);
        var bytes=t.pictureData;
        if(bytes==null||bytes.Length==0) {
            var stream=t.m_StreamData;
            var file=Path.GetFileName(stream.path.Replace('\\','/'));
            if(file.Length==0)throw new InvalidDataException("纹理没有数据");
            var entry=af.parentBundle?.file.BlockAndDirInfo.DirectoryInfos.FirstOrDefault(e=>Path.GetFileName(e.Name)==file);
            if(entry!=null) {
                if(stream.offset>(ulong)entry.DecompressedSize||stream.size>(ulong)entry.DecompressedSize-stream.offset)throw new InvalidDataException("Unity 纹理范围越界");
                bytes=ReadSlice(af.parentBundle!.file.DataReader.BaseStream,checked(entry.Offset+(long)stream.offset),checked((int)stream.size));
            }
            else {using var fs=File.OpenRead(Path.Combine(root,file));bytes=ReadSlice(fs,checked((long)stream.offset),checked((int)stream.size));}
        }
        var raw=t.DecodeTextureRaw(bytes,true);
        if(raw==null||raw.Length!=checked(t.m_Width*t.m_Height*4))throw new InvalidDataException($"无法解码 Unity Texture2D 格式 {t.m_TextureFormat}");
        var bmp=new Bitmap(t.m_Width,t.m_Height,PixelFormat.Format32bppArgb);
        var bits=bmp.LockBits(new Rectangle(Point.Empty,bmp.Size),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
        try {for(int row=0;row<bmp.Height;row++)Marshal.Copy(raw,(bmp.Height-1-row)*bmp.Width*4,bits.Scan0+bits.Stride*row,bmp.Width*4);}
        finally{bmp.UnlockBits(bits);} return bmp;
    }
}
