using System.Text.RegularExpressions;
using FreeMote.Psb;

sealed record Model(string Name,Func<Stream> Read,Func<string,System.Drawing.Bitmap?> Atlas,string? Actor=null,string? Outfit=null,string? Container=null)
{
    static readonly Regex Event=new(@"^(?<event>.+?[_-][eh]\d+)(?:[_@＠（( -]*(?<part>.*))?$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    static readonly Regex Clothes=new(@"^(?<child>幼)?(?<who>.+?)(?:(?<style>基本|通常|特殊)|[_ ＿])(?<wear>.+)$");
    static readonly Regex Wardrobe=new(@"私服|制服|体操服|寝間着|パジャマ|白衣|スーツ|メイド服|演劇衣装|エプロン|水着|ドレス|秘書服|裸");
    public Model Named(){
        if(Actor!=null)return this;
        var ev=Event.Match(Name);
        if(ev.Success)return this with{Actor=ev.Groups["event"].Value,Outfit=ev.Groups["part"].Value.Trim('_','＠','@',' ') is {Length:>0} part?part:"默认"};
        var c=Clothes.Match(Name);
        if(c.Success&&Wardrobe.IsMatch(c.Groups["wear"].Value)){
            string costume=string.Join(" / ",new[]{c.Groups["child"].Success?"幼年":"",c.Groups["style"].Value,c.Groups["wear"].Value}.Where(s=>s.Length>0));
            return this with{Actor=c.Groups["who"].Value,Outfit=costume};
        }
        return this;
    }
    public string Character=>Actor??Name;
    public string Pose(string motion,bool only=false){
        var generic=only||motion.Trim().ToLowerInvariant() is "" or "timeline" or "root" or "タイムライン構造" or "全体構造";
        return generic?Outfit??"默认":Outfit==null||motion==Outfit?motion:Outfit+" / "+motion;
    }
    public string? PathMode(){
        var dirs=(Container??"").Replace('\\','/').Split('/').SkipLast(1).Select(s=>s.ToLowerInvariant()).ToArray();
        if(dirs.Any(s=>s is "event" or "events" or "ev" or "evcg" or "hcg" or "cg")||Event.IsMatch(Name))return "cg";
        if(dirs.Any(s=>s is "stand" or "standing" or "chara" or "characters" or "tachie" or "立ち絵" or "立绘" or "立絵")
            ||Wardrobe.IsMatch(Name)||Clothes.Match(Name).Groups["style"].Success)return "sprite";
        if(Name.Contains('@')||Name.Contains('＠')||Name.Contains("背景"))return "cg";
        return null;
    }
    public string StructuralMode(PSB psb){
        var root=psb.Objects;var marker=root.D("metadata")?.D("charaProfile")?.D("pixelMarker");
        float w=marker!=null?marker.N("boundsRight")-marker.N("boundsLeft"):root.N("width");
        float h=marker!=null?marker.N("boundsBottom")-marker.N("boundsTop"):root.N("height");
        if(w>=1400&&w>h)return "cg";
        if(root.Rows("layers").Any(l=>l.S("name").Contains("背景")))return "cg";
        if(root.D("object") is {} objects)foreach(var o in objects.Values.OfType<PsbDictionary>())
            if(o.D("motion") is {} ms)foreach(var m in ms.Values.OfType<PsbDictionary>()){
                var box=m.D("bounds");if(box!=null&&box.N("right")-box.N("left") is float width&&width>=1400&&width>box.N("bottom")-box.N("top"))return "cg";
                if(m.D("layerIndexMap")?.Keys.Any(k=>k.Contains("背景"))==true)return "cg";
            }
        return "sprite";
    }
}
