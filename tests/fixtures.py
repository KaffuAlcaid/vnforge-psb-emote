"""Generate all art, a real PSB via FreeMote, and a Unity serialized file in a UnityFS bundle."""
from pathlib import Path
import json, struct, subprocess
from PIL import Image


def compile_psb(tool, root, name, obj, resources=None):
    src = root / (name + ".json")
    src.write_text(json.dumps(obj, ensure_ascii=False), encoding="utf-8")
    if resources:
        (root / (name + ".resx.json")).write_text(json.dumps({
            "PsbVersion": 3, "PsbType": "Pimg", "Platform": "common",
            "Resources": resources}), encoding="utf-8")
    path = root / (name + ".psb")
    proc = subprocess.run([tool, "-v", "3", "-ns", "-o", path, src], cwd=root, capture_output=True)
    if not path.exists():
        generated=[q for q in root.glob(name+".*") if q.suffix in (".pimg",".mmo",".psb")]
        if len(generated)==1:generated[0].rename(path)
    if not path.exists() or proc.returncode:
        raise AssertionError(proc.stdout + proc.stderr)
    assert path.read_bytes()[:4] == b"PSB\0"
    return path


def fixture(root, tool):
    atlas = Image.new("RGBA", (12, 7))
    atlas.paste((29, 69, 109, 255), (1, 1, 7, 6))
    atlas.putpixel((8, 1), (240, 64, 24, 255))
    atlas.putpixel((9, 1), (0, 100, 255, 128))
    atlas.putpixel((9, 3), (30, 200, 50, 255))
    atlas.save(root / "合成样本_tex000.png")
    def icon(x, y, w, h, ox=0, oy=0):
        return dict(left=x, top=y, width=w, height=h, originX=ox, originY=oy, attr=0)
    def frame(t, **content):
        return dict(time=t, type=2, content=content)
    face = {"label":"face","frameList":[frame(0,src="tex",icon="A"),frame(1,src="tex",icon="B")]}
    body = {"label":"body","frameList":[frame(0,src="src/tex/body",coord=[2,3,0])]}
    # Nested transform: parent (2,1) + child (2,0) - the icon pivot (1,0) = (3,1).
    head = {"label":"head","frameList":[frame(0,coord=[2,1,1])],
            "children":[{"label":"anchor","frameList":[frame(0,coord=[2,0,0],src="motion/parts/eyes")]}]}
    pose = {"bounds":dict(left=0,top=0,right=10,bottom=9),"lastTime":3,"layer":[body,head,{"label":"glass","frameList":[frame(0,src="src/tex/glass",coord=[2,3,2])]}]}
    obj={"id":"motion","spec":"common","metadata":{"base":{"chara":"actor","motion":"正面"}},
         "source":{"tex":{"texture":{"width":12,"height":7,"type":"RGBA8","pixel":None},
                          "icon":{"glass":icon(9,1,1,1),"body":icon(1,1,6,5),"A":icon(8,1,2,1,1),"B":icon(8,3,2,1,1)}}},
         "object":{"actor":{"motion":{"正面":pose}},"parts":{"motion":{"eyes":{"lastTime":3,"layer":[face]}}}}}
    psb=compile_psb(tool,root,"合成样本",obj)
    expected=[]
    for eye in (atlas.crop((8,1,10,2)),atlas.crop((8,3,10,4))):
        f=Image.new("RGBA",(10,9));f.alpha_composite(atlas.crop((1,1,7,6)),(2,3));f.alpha_composite(eye,(3,1));f.alpha_composite(atlas.crop((9,1,10,2)),(2,3));expected.append(f)
    return psb,expected,atlas,obj


def containers(root, raw, atlas):
    from UnityPy.helpers.Tpk import get_typetree_node
    from UnityPy.helpers.UnityVersion import UnityVersion
    from UnityPy.helpers.TypeTreeHelper import write_typetree
    from UnityPy.streams import EndianBinaryWriter
    version="2019.4.40f1"; uv=UnityVersion.from_str(version)
    def default(n):
        if n.m_Type=="string":return ""
        if n.m_Type=="TypelessData": return b""
        if n.m_Children and n.m_Children[0].m_Type=="Array":return []
        if n.m_Children:return {c.m_Name:default(c) for c in n.m_Children}
        return 0
    def asset(script):
        meta=bytearray(version.encode()+b"\0"+struct.pack("<i?i",19,True,2));objects=[]
        for cls in (49,28):
            node=get_typetree_node(cls,uv);tw=EndianBinaryWriter(endian="<")
            for fld in node.traverse():
                if fld.m_TypeFlags is None:fld.m_TypeFlags=int(fld.m_Type in ('Array','TypelessData'))
            node.dump_blob(tw,17)
            meta.extend(struct.pack("<i?h",cls,False,-1)+bytes(16)+tw.bytes)
            data=default(node)
            data.update(m_Name="合成样本" if cls==49 else "合成样本_tex000")
            if cls==49:
                name=data["m_Name"].encode();obj=struct.pack("<I",len(name))+name;obj+=bytes(-len(obj)%4)+struct.pack("<I",len(script))+script
            else:
                px=atlas.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes()
                data.update(m_Width=atlas.width,m_Height=atlas.height,m_CompleteImageSize=len(px),
                            m_TextureFormat=4,m_MipCount=1,m_ImageCount=1,m_TextureDimension=2)
                data["image data"]=px
                dw=EndianBinaryWriter(endian="<");write_typetree(data,node,dw);obj=dw.bytes
            objects.append(obj)
        meta.extend(struct.pack("<i",2));blob=bytearray()
        for i,obj in enumerate(objects):
            meta.extend(bytes(-(20+len(meta))%4));meta.extend(struct.pack("<qIIi",i+1,len(blob),len(obj),i))
            blob.extend(obj);blob.extend(bytes(-len(blob)%8))
        meta.extend(struct.pack("<ii",0,0)+b"\0");offset=(20+len(meta)+15)//16*16
        return struct.pack(">IIII",len(meta),offset+len(blob),17,offset)+bytes(4)+meta+bytes(offset-20-len(meta))+blob
    def bundle(data):
        import lz4.block
        block=lz4.block.compress(data,store_size=False)
        info=bytes(16)+struct.pack(">IIIH",1,len(data),len(block),3)+struct.pack(">IqqI",1,0,len(data),4)+b"CAB-test\0"
        head=b"UnityFS\0"+struct.pack(">I",6)+b"5.x.x\0"+version.encode()+b"\0"
        return head+struct.pack(">QIII",len(head)+20+len(info)+len(block),len(info),len(info),0x40)+info+block
    p=root/"resources.assets";p.write_bytes(asset(raw))
    b=root/"fixture.bundle";b.write_bytes(bundle(p.read_bytes()))
    neg=root/"empty.bundle";neg.write_bytes(bundle(asset(b"plain text without a PSB")))
    return p,b,neg
