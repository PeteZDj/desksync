using Android.Content;
using Android.Provider;
using System.Security.Cryptography;
using System.Text.Json;
using Doc = Android.Provider.DocumentsContract;
using Uri = Android.Net.Uri;

namespace Desksync.AndroidApp;

// Each link has a private last-common snapshot. A failed provider listing never represents deletion.
internal static class PhoneLinks
{
    internal sealed record Link(string Id,string Location,string Name,bool Tree);
    sealed record Entry(Uri Uri,string Name,bool Directory,long Size,long Modified);
    sealed record Cached(long Size,long Modified,long Checked,string Hash);
    static readonly Dictionary<string,Cached> Fingerprints=new(StringComparer.Ordinal);
    const string DirectoryMark = "<directory>";
    const string DirectoryMime = "vnd.android.document/directory";
    static readonly string[] Columns = ["document_id","_display_name","mime_type","_size","last_modified"];
    static readonly SemaphoreSlim Gate = new(1);
    static string Private(Context c) => c.FilesDir!.AbsolutePath;
    static string ListPath(Context c) => Path.Combine(Private(c),"phone-links.json");
    static T Read<T>(string path,T initial) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path))! : initial;
    static void Save<T>(string path,T value)
    {
        var tmp = path+".tmp";
        File.WriteAllText(tmp,JsonSerializer.Serialize(value));
        File.Move(tmp,path,true);
    }
    public static Link[] List(Context c) => Read<Link[]>(ListPath(c),[]);
    static string Name(string name)
    {
        if(name.Contains('/') || name==".")throw new IOException("Unsupported document name.");
        return SyncSelection.PathName(name);
    }
    static Entry Document(ContentResolver resolver,Uri uri)
    {
        using var cursor=resolver.Query(uri,Columns,null,null,null) ?? throw new IOException("The phone storage provider is unavailable.");
        if(!cursor.MoveToFirst())throw new IOException("Phone item is unavailable. Reconnect its storage or remove the link.");
        return new(uri,Name(cursor.GetString(1)!),cursor.GetString(2)==DirectoryMime,cursor.IsNull(3)?-1:cursor.GetLong(3),cursor.IsNull(4)?0:cursor.GetLong(4));
    }
    static Uri Root(Uri uri,bool tree) => tree?Doc.BuildDocumentUriUsingTree(uri,Doc.GetTreeDocumentId(uri))!:uri;
    public static async Task Add(Context c,Uri uri,bool tree,ActivityFlags flags)
    {
        var resolver=c.ContentResolver!;
        var access=ActivityFlags.GrantReadUriPermission|ActivityFlags.GrantWriteUriPermission;
        if((flags&access)!=access)throw new IOException("Choose a location that allows both reading and writing.");
        await Gate.WaitAsync();
        try
        {
            var links=List(c);
            if(links.Any(l=>l.Location==uri.ToString()))return;
            var entry=Document(resolver,Root(uri,tree));
            if(tree!=entry.Directory)throw new IOException("Choose the matching file or folder type.");
            if(links.Any(l=>string.Equals(l.Name,entry.Name,StringComparison.OrdinalIgnoreCase)))throw new IOException("Another linked item has this name. Rename one before linking.");
            resolver.TakePersistableUriPermission(uri,access);
            try { Save(ListPath(c),links.Append(new Link(Guid.NewGuid().ToString("N"),uri.ToString()!,entry.Name,tree)).ToArray()); }
            catch { resolver.ReleasePersistableUriPermission(uri,access); throw; }
        }
        finally { Gate.Release(); }
    }
    public static async Task Remove(Context c,Link link)
    {
        await Gate.WaitAsync();
        try
        {
            Save(ListPath(c),List(c).Where(x=>x.Id!=link.Id).ToArray());
            try { c.ContentResolver!.ReleasePersistableUriPermission(Uri.Parse(link.Location)!,ActivityFlags.GrantReadUriPermission|ActivityFlags.GrantWriteUriPermission); }
            catch(Java.Lang.SecurityException){}
            File.Delete(Path.Combine(Private(c),"baseline-"+link.Id+".json"));
        }
        finally { Gate.Release(); }
    }
    static void CheckPath(string path)
    {
        if (new FileInfo(path).LinkTarget!=null || (File.Exists(path)||Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("A linked path contains a symbolic link.");
    }
    static IEnumerable<Entry> Children(ContentResolver resolver,Uri parent)
    {
        var children=Doc.BuildChildDocumentsUriUsingTree(parent,Doc.GetDocumentId(parent))!;
        using var cursor=resolver.Query(children,Columns,null,null,null) ?? throw new IOException("Could not list the selected phone folder.");
        if(cursor.Extras?.GetBoolean("loading")==true || cursor.Extras?.GetString("error")!=null)throw new IOException("The selected storage is still loading.");
        while(cursor.MoveToNext())
        {
            var name=cursor.GetString(1)!;
            if(name is ".stfolder" or ".stversions" or ".stignore" || name.StartsWith(".syncthing."))continue;
            yield return new(Doc.BuildDocumentUriUsingTree(parent,cursor.GetString(0))!,Name(name),cursor.GetString(2)==DirectoryMime,cursor.IsNull(3)?-1:cursor.GetLong(3),cursor.IsNull(4)?0:cursor.GetLong(4));
        }
    }
    static string Digest(Stream stream) { using(stream)return Convert.ToHexString(SHA256.HashData(stream)); }
    static string PhoneHash(ContentResolver r,Entry e) => e.Directory?DirectoryMark:Digest(r.OpenInputStream(e.Uri) ?? throw new IOException("Unable to open "+e.Name));
    static string DiskHash(string path) => Directory.Exists(path)?DirectoryMark:Digest(File.OpenRead(path));

    static string CachedHash(string key,long size,long modified,Func<string> calculate)
    {
        long now=Environment.TickCount64;
        if(size>=0 && modified>0 && Fingerprints.TryGetValue(key,out var known) && known.Size==size && known.Modified==modified && now-known.Checked<300_000)
            return known.Hash;
        var hash=calculate();
        if(Fingerprints.Count>50_000)Fingerprints.Clear();
        Fingerprints[key]=new(size,modified,now,hash);
        return hash;
    }

    public static async Task<string?> Run(Context c,string folder,CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            var messages=new List<string>();
            foreach(var link in List(c))
                try { Mirror(c,folder,link,token); } catch(Exception e) when(e is not OperationCanceledException) { messages.Add(link.Name+": "+e.Message); }
            return messages.Count==0?null:string.Join("\n",messages);
        }
        finally { Gate.Release(); }
    }
    static void Mirror(Context c,string folder,Link link,CancellationToken token)
    {
        var resolver=c.ContentResolver!;
        var location=Uri.Parse(link.Location)!;
        var root=Document(resolver,Root(location,link.Tree));
        var phone=new Dictionary<string,Entry>(StringComparer.Ordinal){[""]=root};
        var disk=new HashSet<string>(StringComparer.Ordinal);
        string android=Path.Combine(folder,"Android"), target=Path.Combine(android,Name(link.Name));
        CheckPath(folder); CheckPath(android); CheckPath(target);
        Directory.CreateDirectory(android);
        string PathFor(string key) => key.Length==0?target:Path.Combine(target,key);
        void WalkPhone(string key,Entry node)
        {
            token.ThrowIfCancellationRequested();
            foreach(var child in Children(resolver,node.Uri))
            {
                string k=key==""?child.Name:key+"/"+child.Name;
                if(!phone.TryAdd(SyncSelection.PathName(k),child))throw new IOException("Duplicate phone item name.");
                if(child.Directory)WalkPhone(k,child);
            }
        }
        void WalkDisk(string key)
        {
            token.ThrowIfCancellationRequested();
            string path=PathFor(key);
            CheckPath(path);
            if(!Directory.Exists(path)&&!File.Exists(path))return;
            disk.Add(key);
            if(!Directory.Exists(path))return;
            foreach(var item in Directory.EnumerateFileSystemEntries(path))
            {
                string name=Path.GetFileName(item);
                if(name is ".stfolder" or ".stversions" or ".stignore" || name.StartsWith(".syncthing."))continue;
                WalkDisk(key==""?Name(name):key+"/"+Name(name));
            }
        }
        if(link.Tree)WalkPhone("",root);
        WalkDisk("");
        var baselineFile=Path.Combine(Private(c),"baseline-"+link.Id+".json");
        var baseline=Read(baselineFile,new Dictionary<string,string>());
        var keys=phone.Keys.Union(disk).Union(baseline.Keys).Order(StringComparer.Ordinal).ToArray();
        var conflicts=new List<string>();
        try
        {
            foreach(var k in keys)
            {
                token.ThrowIfCancellationRequested();
                var path=PathFor(k);
                CheckPath(path);
                phone.TryGetValue(k,out var doc);
                string? a=doc==null?null:doc.Directory?DirectoryMark:CachedHash(doc.Uri.ToString()!,doc.Size,doc.Modified,()=>PhoneHash(resolver,doc));
                var info=new FileInfo(path);
                string? b=!disk.Contains(k)?null:Directory.Exists(path)?DirectoryMark:CachedHash(path,info.Length,info.LastWriteTimeUtc.Ticks,()=>DiskHash(path));
                baseline.TryGetValue(k,out var last);
                if(a==b) { if(a==null)baseline.Remove(k);else baseline[k]=a;continue; }
                if(doc!=null && !doc.Directory && PhoneHash(resolver,doc)!=a || b!=null && b!=DirectoryMark && DiskHash(path)!=b)
                    { Fingerprints.Clear(); throw new IOException("File changed during sync. Retrying."); }
                if(a!=last && b!=last || a!=null && b!=null && (a==DirectoryMark || b==DirectoryMark))
                { conflicts.Add(k.Length==0?link.Name:k); continue; }
                // Keep the selected root available, and remove only empty directories after processing files.
                if(a==DirectoryMark && b==null)
                {
                    if(last==DirectoryMark && k!="")continue;
                    Directory.CreateDirectory(path); baseline[k]=DirectoryMark; continue;
                }
                if(b==DirectoryMark && a==null && last==DirectoryMark)continue;
                if(a!=last)
                {
                    if(a==null) {
                        if(File.Exists(path) && DiskHash(path)==last) File.Delete(path);
                        else throw new IOException("Local file changed before deletion. Retrying.");
                        baseline.Remove(k); continue;
                    }
                    var temp=Path.Combine(Private(c),"in-"+Guid.NewGuid().ToString("N"));
                    try
                    {
                        using(var output=File.Create(temp))using(var input=resolver.OpenInputStream(doc!.Uri)!)input.CopyTo(output);
                        if(DiskHash(temp)!=a || (File.Exists(path)?DiskHash(path):null)!=b)throw new IOException("File changed during sync. Retrying.");
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.Move(temp,path,true); baseline[k]=a;
                    }
                    finally { File.Delete(temp); }
                }
                else
                {
                    if(b==null)
                    {
                        if(k=="") { conflicts.Add(link.Name+" (linked file deleted on desktop)"); continue; }
                        if(!Doc.DeleteDocument(resolver,doc!.Uri))throw new IOException("Phone storage declined deletion.");
                        baseline.Remove(k); continue;
                    }
                    var parent=k.Contains('/')?k[..k.LastIndexOf('/')]:"";
                    if(doc==null)
                    {
                        if(!phone.TryGetValue(parent,out var directory))throw new IOException("A parent folder is unavailable.");
                        var name=Path.GetFileName(k);
                        var created=Doc.CreateDocument(resolver,directory.Uri,b==DirectoryMark?DirectoryMime:"application/octet-stream",name) ?? throw new IOException("Could not create "+name);
                        doc=Document(resolver,created);
                        if(doc.Name!=name)throw new IOException("The phone provider renamed "+name+". Review the link.");
                        phone[k]=doc;
                    }
                    if(b!=DirectoryMark)
                    {
                        // Keep the previous revision until the provider confirms the new bytes.
                        var backups=Path.Combine(Private(c),"Recovery");
                        Directory.CreateDirectory(backups);
                        var recovery=Path.Combine(backups,Guid.NewGuid().ToString("N")[..8]+"-"+doc.Name);
                        var staging=Path.Combine(Private(c),"backup-"+link.Id+".tmp");
                        if(a!=null)
                        {
                            try
                            {
                                using(var previous=resolver.OpenInputStream(doc.Uri)!)using(var backup=File.Create(staging))previous.CopyTo(backup);
                                if(DiskHash(staging)!=a)throw new IOException("Phone file changed before writing. Retrying.");
                                File.Move(staging,recovery);
                            }
                            finally {File.Delete(staging);}
                        }
                        try
                        {
                            using(var input=File.OpenRead(path))using(var output=resolver.OpenOutputStream(doc.Uri,"wt") ?? throw new IOException("Cannot write the phone file."))input.CopyTo(output);
                            if(PhoneHash(resolver,doc)!=b)throw new IOException("Phone storage did not confirm the complete file.");
                        }
                        catch
                        {
                            if(File.Exists(recovery))
                            {
                                using(var original=File.OpenRead(recovery))using(var output=resolver.OpenOutputStream(doc.Uri,"wt")!)original.CopyTo(output);
                                if(PhoneHash(resolver,doc)==a)File.Delete(recovery);
                            }
                            throw;
                        }
                        File.Delete(recovery);Fingerprints.Remove(doc.Uri.ToString()!);
                    }
                    baseline[k]=b;
                }
            }
            foreach(var k in keys.Reverse().Where(k=>k!="" && baseline.GetValueOrDefault(k)==DirectoryMark))
            {
                var path=PathFor(k);
                if(!phone.ContainsKey(k) && Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) { Directory.Delete(path); baseline.Remove(k); }
                else if(phone.TryGetValue(k,out var doc) && doc.Directory && !Directory.Exists(path) && !Children(resolver,doc.Uri).Any())
                { if(Doc.DeleteDocument(resolver,doc.Uri))baseline.Remove(k); }
            }
        }
        finally { Save(baselineFile,baseline); }
        if(conflicts.Count!=0)throw new IOException("Both copies retained. Resolve differing edits: "+string.Join(", ",conflicts.Take(3)));
    }
}
