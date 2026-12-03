using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Desksync;

// Each device owns its own .stignore. Syncthing never transfers this file to peers.
public sealed record SyncSelection(bool All, string[] Paths)
{
    const string Begin = "// DeskSync selection v1 ";
    const string End = "// End DeskSync selection";
    public static string PathName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value != value.Trim() ||
            value.Any(char.IsControl) || value.Contains('\\') || value.Contains(':') ||
            value.Split('/').Any(x=>x.Length==0 || x is "." or ".." || x.Trim()!=x ||
                x.StartsWith(".syncthing.",StringComparison.OrdinalIgnoreCase) ||
                new[]{".stfolder",".stversions",".stignore"}.Contains(x,StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose an ordinary file or folder inside your DeskSync share.");
        return value;
    }
    public static SyncSelection Create(bool all,IEnumerable<string> paths)
    {
        var clean=paths.Select(PathName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if(clean.Length>256 || clean.Sum(x=>x.Length)>12000)throw new ArgumentException("Choose fewer paths or select their parent folder.");
        return new(all,all?[]:clean);
    }
    public static string Revision(string[] lines)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(lines)));
    private static (int start,int end) Block(string[] lines)
    {
        int start=Array.FindIndex(lines,x=>x.StartsWith(Begin,StringComparison.Ordinal)),end=Array.IndexOf(lines,End);
        if(start==-1&&end==-1)return(-1,-1);
        if(start<0||end<=start||lines.Count(x=>x.StartsWith(Begin,StringComparison.Ordinal))!=1||lines.Count(x=>x==End)!=1)
            throw new IOException("The DeskSync section of .stignore has been edited. Restore that section before changing the selection.");
        return(start,end);
    }
    public static SyncSelection Read(string[] lines)
    {
        var (start,_)=Block(lines);
        if(start<0)return new(true,[]);
        try{return Create(false,JsonSerializer.Deserialize<string[]>(Convert.FromBase64String(lines[start][Begin.Length..]))!);}
        catch(Exception ex){throw new IOException("Invalid saved sync selection.",ex);}
    }
    public string[] Apply(string[] lines)
    {
        var (start,end)=Block(lines);
        var external=start<0?lines:lines.Take(start).Concat(lines.Skip(end+1)).ToArray();
        if(All)return external;
        // A custom include/unignore could override the user's allowlist. Keep those rules intact.
        if(external.Any(x=>x.TrimStart().StartsWith("#include") || x.TrimStart().TrimStart('(',')','?','d','i').StartsWith('!')))
            throw new IOException("The existing .stignore has custom include rules. Review those rules before choosing individual items.");
        char escape=external.Any(x=>x.Trim()=="#escape=\\")?'\\':OperatingSystem.IsWindows()?'|':'\\';
        string Literal(string path)=>string.Concat(path.Select(ch=>"*?[]{},".Contains(ch)||ch==escape?escape.ToString()+ch:ch.ToString()));
        var rules=new List<string>(external){Begin+Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(Paths))};
        // Include leaves first. For each ancestor permit the directory itself, but exclude
        // its unselected children before including the ancestor (directory rules recurse).
        rules.AddRange(Paths.Select(path=>"!/"+Literal(path)));
        var parents=new HashSet<string>(StringComparer.Ordinal);
        foreach(var path in Paths){
            string parent=path;
            while(parent.LastIndexOf('/') is int i && i>=0){parent=parent[..i];parents.Add(parent);}
        }
        foreach(var parent in parents.OrderByDescending(x=>x.Count(ch=>ch=='/')).ThenBy(x=>x,StringComparer.Ordinal)){
            rules.Add("/"+Literal(parent)+"/*");rules.Add("!/"+Literal(parent));
        }
        rules.Add("/*");rules.Add(End);
        return rules.ToArray();
    }
    public static async Task<object> Browse(Func<string,Task<JsonNode>> get,string folderId,string prefix)
    {
        if(prefix.Length!=0)PathName(prefix);
        var tree=await get("db/browse?folder="+Uri.EscapeDataString(folderId)+"&levels=0&prefix="+Uri.EscapeDataString(prefix));
        var items=new List<object>();
        foreach(var node in tree.AsArray()){
            var name=node?["name"]?.ToString();var type=node?["type"]?.ToString();
            if(name==null || name.Contains('/') || type is not ("FILE_INFO_TYPE_FILE" or "FILE_INFO_TYPE_DIRECTORY"))continue;
            var path=prefix.Length==0?name:prefix+"/"+name;
            try{PathName(path);}catch(ArgumentException){continue;}
            items.Add(new {name,path,directory=type=="FILE_INFO_TYPE_DIRECTORY"});
        }
        return new {prefix,items};
    }
}
