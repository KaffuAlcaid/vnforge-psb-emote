using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Drawing;
using System.IO.Compression;
using System.Runtime.InteropServices;

sealed class IntKey:IEqualityComparer<int[]>{
    public static readonly IntKey Instance=new();
    public bool Equals(int[]? a,int[]? b)=>ReferenceEquals(a,b)||a!=null&&b!=null&&a.AsSpan().SequenceEqual(b);
    public int GetHashCode(int[] v){var hash=new HashCode();hash.AddBytes(MemoryMarshal.AsBytes(v.AsSpan()));return hash.ToHashCode();}
}

// A pixel tile is rendered once for a given ordered stack and resolved masks.
// Unchanged body tiles are shared across named expressions, including during PNG compression.
sealed class BakedGrid
{
    const int Side=128;
    sealed record Tile(int Id,int[] Pixels,Rectangle Change);
    readonly Tile[][] frames;
    readonly int columns;
    public Size Size {get;}
    public readonly Rectangle[] Changes;
    public readonly List<int> Unique=[];
    public readonly int[] Canonical;
    readonly ConcurrentDictionary<int[],Lazy<Band>> bands=new(IntKey.Instance);
    public BakedGrid(Rectangle frame,IReadOnlyList<List<PaintLayer>> plans){
        Size=frame.Size;columns=(frame.Width+Side-1)/Side;int cells=columns*((frame.Height+Side-1)/Side);
        frames=plans.Select(_=>new Tile[cells]).ToArray();Changes=new Rectangle[plans.Count];
        Parallel.For(0,cells,new ParallelOptions{MaxDegreeOfParallelism=Math.Min(8,Environment.ProcessorCount)},k=>{
            int x=k%columns*Side,y=k/columns*Side;
            var cell=new Rectangle(frame.X+x,frame.Y+y,Math.Min(Side,frame.Width-x),Math.Min(Side,frame.Height-y));
            Dictionary<int[],Tile> stacks=new(IntKey.Instance),pixels=new(IntKey.Instance);
            Dictionary<PaintLayer,byte[]> coverage=[];Dictionary<PaintLayer[],byte[]> maskGroup=[];
            byte[]? Mask(PaintLayer layer){
                byte[]? combined=null;
                foreach(var group in layer.Masks){
                    if(!maskGroup.TryGetValue(group,out var g)){
                        g=new byte[cell.Width*cell.Height];
                        foreach(var shape in group){
                            if(!shape.Bounds.IntersectsWith(cell))continue;
                            if(!coverage.TryGetValue(shape,out var plane)){
                                plane=new byte[g.Length];shape.Blit(cell,null,plane,Mask(shape));coverage[shape]=plane;
                            }
                            for(int i=0;i<g.Length;i++)g[i]=(byte)(plane[i]+(g[i]*(255-plane[i])+127)/255);
                        }
                        maskGroup[group]=g;
                    }
                    if(combined==null){combined=g;continue;}
                    var product=new byte[g.Length];for(int i=0;i<g.Length;i++)product[i]=(byte)((combined[i]*g[i]+127)/255);combined=product;
                }
                return combined;
            }
            for(int f=0;f<plans.Count;f++){
                var stack=plans[f].Where(l=>l.Bounds.IntersectsWith(cell)).ToArray();
                var ids=Array.ConvertAll(stack,l=>l.Id);
                if(!stacks.TryGetValue(ids,out var tile)){
                    var buf=new int[cell.Width*cell.Height];foreach(var l in stack)l.Blit(cell,buf,null,Mask(l));
                    if(!pixels.TryGetValue(buf,out tile)){
                        Rectangle change=Rectangle.Empty;
                        if(f!=0){
                            var other=frames[0][k].Pixels;int left=cell.Width,top=cell.Height,right=-1,bottom=-1;
                            for(int row=0;row<cell.Height;row++)for(int col=0;col<cell.Width;col++){
                                int i=row*cell.Width+col;if(buf[i]==other[i])continue;
                                left=Math.Min(left,col);right=Math.Max(right,col);top=Math.Min(top,row);bottom=row;
                            }
                            if(right>=0)change=Rectangle.FromLTRB(x+left,y+top,x+right+1,y+bottom+1);
                        }
                        pixels[buf]=tile=new Tile(pixels.Count,buf,change);
                    }
                    stacks[ids]=tile;
                }
                frames[f][k]=tile;
            }
        });
        for(int i=0;i<plans.Count;i++)foreach(var tile in frames[i])if(!tile.Change.IsEmpty)Changes[i]=Changes[i].IsEmpty?tile.Change:Rectangle.Union(Changes[i],tile.Change);
        Canonical=new int[plans.Count];var keys=new Dictionary<int[],int>(IntKey.Instance);
        for(int i=0;i<frames.Length;i++){var ids=Array.ConvertAll(frames[i],t=>t.Id);if(!keys.TryGetValue(ids,out var index)){keys[ids]=index=i;Unique.Add(i);}Canonical[i]=index;}
    }

    // Each band is a byte-aligned, sync-flushed DEFLATE fragment. A PNG contains one zlib
    // stream with one final block and a combined Adler checksum, independent of IDAT boundaries.
    sealed record Band(byte[] Chunk,uint Adler,int Length);
    static readonly uint[] CrcTable=Enumerable.Range(0,256).Select(i=>{uint n=(uint)i;for(int j=0;j<8;j++)n=(n&1)!=0?0xedb88320u^(n>>1):n>>1;return n;}).ToArray();
    static byte[] Chunk(ReadOnlySpan<byte> type,ReadOnlySpan<byte> data){
        var bytes=new byte[data.Length+12];BinaryPrimitives.WriteInt32BigEndian(bytes,data.Length);type.CopyTo(bytes.AsSpan(4));data.CopyTo(bytes.AsSpan(8));
        uint crc=uint.MaxValue;foreach(byte n in bytes.AsSpan(4,data.Length+4))crc=CrcTable[(crc^n)&255]^(crc>>8);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(data.Length+8),~crc);return bytes;
    }
    Band Encode(int f,Rectangle crop,int y,int h){
        int tx0=crop.X/Side,tx1=(crop.Right-1)/Side,ty=y/Side;
        int[] key=new int[5+tx1-tx0+1];key[0]=crop.X;key[1]=crop.Width;key[2]=y;key[3]=h;key[4]=ty;
        for(int x=tx0;x<=tx1;x++)key[5+x-tx0]=frames[f][ty*columns+x].Id;
        if(bands.TryGetValue(key,out var match))return match.Value;
        return bands.GetOrAdd(key,_=>new Lazy<Band>(()=>Compress(f,crop,y,h,tx0,tx1,ty))).Value;
    }
    Band Compress(int f,Rectangle crop,int y,int h,int tx0,int tx1,int ty){
        byte[] raw=new byte[checked(h*(1+crop.Width*4))];int dst=0;
        for(int row=0;row<h;row++){
            raw[dst++]=1;int prev=0;
            for(int tx=tx0;tx<=tx1;tx++){
                var tile=frames[f][ty*columns+tx];int bx=tx*Side,stride=Math.Min(Side,Size.Width-bx);
                int start=Math.Max(crop.X-bx,0),stop=Math.Min(crop.Right-bx,stride);
                for(int off=(y+row-ty*Side)*stride+start,end=off+stop-start;off<end;off++){
                    int p=tile.Pixels[off];raw[dst++]=(byte)((p>>16)-(prev>>16));raw[dst++]=(byte)((p>>8)-(prev>>8));
                    raw[dst++]=(byte)(p-prev);raw[dst++]=(byte)((p>>24)-(prev>>24));prev=p;
                }
            }
        }
        uint a=1,b=0;for(int i=0;i<raw.Length;){int end=Math.Min(raw.Length,i+5552);while(i<end){a+=raw[i++];b+=a;}a%=65521;b%=65521;}
        using var mem=new MemoryStream();using var z=new DeflateStream(mem,CompressionLevel.Fastest,true);z.Write(raw);z.Flush();
        return new Band(Chunk("IDAT"u8,mem.GetBuffer().AsSpan(0,(int)mem.Length)),b<<16|a,raw.Length);
    }
    public void Save(string file,int f,Rectangle crop){
        using var output=File.Create(file);output.Write(new byte[]{137,80,78,71,13,10,26,10});
        Span<byte> header=stackalloc byte[13];header.Clear();BinaryPrimitives.WriteInt32BigEndian(header,crop.Width);BinaryPrimitives.WriteInt32BigEndian(header[4..],crop.Height);header[8]=8;header[9]=6;
        output.Write(Chunk("IHDR"u8,header));output.Write(Chunk("IDAT"u8,[0x78,0x01]));
        uint a=1,b=0;
        for(int y=crop.Y;y<crop.Bottom;){
            int h=Math.Min(Side-y%Side,crop.Bottom-y);var band=Encode(f,crop,y,h);output.Write(band.Chunk);
            b=(uint)((b+(band.Adler>>16)+(long)band.Length*(a+65520))%65521);a=(a+(band.Adler&65535)+65520)%65521;y+=h;
        }
        Span<byte> end=stackalloc byte[6];end[0]=3;end[1]=0;BinaryPrimitives.WriteUInt32BigEndian(end[2..],b<<16|a);
        output.Write(Chunk("IDAT"u8,end));output.Write(Chunk("IEND"u8,[]));
    }
}
