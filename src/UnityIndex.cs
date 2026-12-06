using AssetsTools.NET;
using AssetsTools.NET.Extra;

// Path IDs are local to a serialized file. A ResourceManager can live in a different file
// from every TextAsset and Texture2D listed in its container.
sealed class UnityIndex(AssetsManager manager, IReadOnlyList<AssetsFileInstance> files)
{
    public sealed record Asset(AssetsFileInstance? File,long Id,string[] Paths);
    readonly Dictionary<(AssetsFileInstance,long),List<string>> paths=[];
    string? version;
    public AssetTypeValueField Read(AssetsFileInstance file,AssetFileInfo info){
        var meta=file.file.Metadata;
        if(!meta.TypeTreeEnabled && version!=meta.UnityVersion){
            if(manager.ClassPackage==null){
                using var db=typeof(UnityIndex).Assembly.GetManifestResourceStream("unity-classes.tpk")
                    ??throw new InvalidDataException("缺少 Unity 类型数据库");
                manager.LoadClassPackage(db);
            }
            manager.LoadClassDatabaseFromPackage(meta.UnityVersion);
            version=meta.UnityVersion;
        }
        return manager.GetBaseField(file,info);
    }
    public void Index(){
        foreach(var owner in files)foreach(int type in new[]{142,147})
        foreach(var info in owner.file.GetAssetsOfType(type)){
            var entries=Read(owner,info)["m_Container"]["Array"];
            foreach(var pair in entries.Children){
                var ptr=type==142?pair["second"]["asset"]:pair["second"];
                int fileId=ptr["m_FileID"].AsInt;long id=ptr["m_PathID"].AsLong;
                if(id==0)continue;
                var target=owner;
                if(fileId!=0){
                    var ext=owner.file.Metadata.Externals;
                    if(fileId<1||fileId>ext.Count)continue;
                    var targetName=Path.GetFileName(ext[fileId-1].PathName.Replace('\\','/'));
                    var matches=files.Where(f=>f.name.Equals(targetName,StringComparison.OrdinalIgnoreCase)).ToList();
                    if(matches.Count!=1)continue;
                    target=matches[0];
                }
                string path=pair["first"].AsString.Replace('\\','/').Trim('/');
                if(path.Length==0)continue;
                if(!paths.TryGetValue((target,id),out var aliases))paths[(target,id)]=aliases=[];
                if(!aliases.Contains(path,StringComparer.OrdinalIgnoreCase))aliases.Add(path);
            }
        }
    }
    public Asset Find(AssetsFileInstance f,long id)=>new(f,id,paths.TryGetValue((f,id),out var p)?p.ToArray():[]);
    static string[] Dirs(string path)=>path.Split('/',StringSplitOptions.RemoveEmptyEntries).SkipLast(1).ToArray();
    public static string? ContainerPath(Asset model,string stem)=>model.Paths.OrderByDescending(p=>
        Path.GetFileNameWithoutExtension(p).Equals(stem,StringComparison.OrdinalIgnoreCase)).ThenByDescending(p=>Dirs(p).Length)
        .ThenBy(p=>p,StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    public static T Choose<T>(Asset owner,IReadOnlyList<T> candidates,Func<T,Asset> asset,string key){
        if(candidates.Count==1)return candidates[0];
        (bool exact,int common,bool sameFile) Rank(Asset tex){
            bool exact=false;int common=0;
            foreach(var p in owner.Paths)foreach(var q in tex.Paths){
                var a=Dirs(p);var b=Dirs(q);int i=0;
                while(i<a.Length&&i<b.Length&&a[i].Equals(b[i],StringComparison.OrdinalIgnoreCase))i++;
                exact|=i>0&&i==a.Length&&i==b.Length;common=Math.Max(common,i);
            }
            return(exact,common,tex.File!=null&&tex.File==owner.File);
        }
        var ranked=candidates.Select(t=>(item:t,rank:Rank(asset(t)))).OrderByDescending(v=>v.rank).ToList();
        if(ranked[0].rank!=ranked[1].rank)return ranked[0].item;
        throw new InvalidDataException($"Unity 图集仍有多个同级候选: {key}，模型 {string.Join(", ",owner.Paths)} ({owner.File?.name}:{owner.Id})");
    }
    public static (string? character,string? costume) Identity(string? path,string model){
        if(path==null)return(null,null);
        var dirs=Dirs(path).ToList();
        if(dirs.Count>0&&dirs[0].Equals("assets",StringComparison.OrdinalIgnoreCase))dirs.RemoveAt(0);
        var anchors=new[]{"anim","animation","emote","characters","character","models","sprites"};
        int anchor=dirs.FindLastIndex(d=>anchors.Contains(d,StringComparer.OrdinalIgnoreCase));
        if(anchor>=0)dirs.RemoveRange(0,anchor+1);
        else if(dirs.Count>0&&dirs[0].Equals("resources",StringComparison.OrdinalIgnoreCase))dirs.RemoveAt(0);
        if(dirs.Count==0)return(null,null);
        // A flat collective folder has no evidence of character identity.
        if(new[]{"cg","adult","textures","sprites","models","resources"}.Contains(dirs[^1],StringComparer.OrdinalIgnoreCase))return(null,null);
        if(anchor>=0&&dirs.Count>1){
            // e.g. anim/actor/pose/outfit or assets/models/actor/costume/model.bytes.
            var parts=dirs.Skip(1).ToList();
            if(!parts[^1].Equals(model,StringComparison.OrdinalIgnoreCase))parts.Add(model);
            return(dirs[0],string.Join(" / ",parts));
        }
        var leaf=dirs[^1];bool category=leaf.Equals(model,StringComparison.OrdinalIgnoreCase)
            ||new[]{"基本","特殊","通常","差分","立绘","立絵","制服","私服","normal","special","costume","outfit"}.Contains(leaf,StringComparer.OrdinalIgnoreCase);
        string who=category&&dirs.Count>1?dirs[^2]:leaf;
        string outfit=category&&dirs.Count>1&&!leaf.Equals(model,StringComparison.OrdinalIgnoreCase)?leaf+" / "+model:model;
        return(who,outfit);
    }
}
