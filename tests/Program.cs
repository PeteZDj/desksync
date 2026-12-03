using Desksync;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

var root = Path.Combine(Path.GetTempPath(), "desksync-qa-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Engine? a = null, b = null;
var checks = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
async Task WaitFor(Func<bool> condition, string name, int seconds = 45)
{
    var until = DateTime.UtcNow.AddSeconds(seconds);
    while (!condition() && DateTime.UtcNow < until) await Task.Delay(200);
    Check(condition(), name);
}
async Task Prepare(string data, int gui, int sync)
{
    var home = Path.Combine(data, "engine"); Directory.CreateDirectory(home);
    var start = Engine.StartInfo("generate", "--home", home, "--no-port-probing"); start.RedirectStandardOutput = true; start.RedirectStandardError = true;
    using var p = Process.Start(start)!; var output = p.StandardOutput.ReadToEndAsync(); var errors = p.StandardError.ReadToEndAsync(); await p.WaitForExitAsync(); await Task.WhenAll(output, errors);
    if (p.ExitCode != 0) throw new Exception("Test engine generation failed");
    var path = Path.Combine(home, "config.xml"); var xml = XDocument.Load(path); var options = xml.Root!.Element("options")!;
    xml.Root.Element("gui")!.Element("address")!.Value = "127.0.0.1:" + gui;
    options.Elements("listenAddress").Remove(); options.Add(new XElement("listenAddress", "tcp://127.0.0.1:" + sync));
    foreach (var field in new[] { "globalAnnounceEnabled", "localAnnounceEnabled", "relaysEnabled", "natEnabled", "startBrowser" }) options.Element(field)!.Value = "false";
    xml.Save(path);
}
async Task Direct(Engine engine, string device, int port)
{
    var xml = XDocument.Load(Path.Combine(engine.Home, "engine", "config.xml"));
    using var http = new HttpClient(); http.DefaultRequestHeaders.Add("X-API-Key", xml.Root!.Element("gui")!.Element("apikey")!.Value);
    var url = "http://" + xml.Root!.Element("gui")!.Element("address")!.Value + "/rest/config/devices/" + device;
    var settings = await http.GetFromJsonAsync<JsonNode>(url); settings!["addresses"] = new JsonArray("tcp://127.0.0.1:" + port);
    using var response = await http.PutAsJsonAsync(url, settings); response.EnsureSuccessStatusCode();
}
async Task Options(Engine engine, int rate)
{
    var xml=XDocument.Load(Path.Combine(engine.Home,"engine","config.xml"));using var http=new HttpClient();http.DefaultRequestHeaders.Add("X-API-Key",xml.Root!.Element("gui")!.Element("apikey")!.Value);
    var url="http://"+xml.Root!.Element("gui")!.Element("address")!.Value+"/rest/config/options";var value=await http.GetFromJsonAsync<JsonNode>(url);value!["maxSendKbps"]=rate;value["limitBandwidthInLan"]=true;value["progressUpdateIntervalS"]=1;value["tempIndexMinBlocks"]=1;using var result=await http.PutAsJsonAsync(url,value);result.EnsureSuccessStatusCode();
}
try
{
    var custom=new[]{"/private","// owner rule"};
    var choice=SyncSelection.Create(false,["Art/Images","notes.txt"]);
    var rules=choice.Apply(custom);
    Check(SyncSelection.Read(rules).Paths.SequenceEqual(choice.Paths),"Saved choices reopen on this device");
    Check(SyncSelection.Create(true,[]).Apply(rules).SequenceEqual(custom),"Returning to full sync preserves owner-written ignore rules");
    Check(SyncSelection.Create(false,[]).Apply([]).Contains("/*"),"An empty selection excludes all shared items");
    var refused=false;try{choice.Apply(["#include personal-rules"]);}catch(IOException){refused=true;}
    Check(refused,"Custom include rules require explicit review before selecting paths");
    foreach(var unsafeChoice in new[]{"../private","/root","Android/.stignore","C:/","Android/../sibling"})
    {
        var invalid=false;try{SyncSelection.Create(false,[unsafeChoice]);}catch(ArgumentException){invalid=true;}
        Check(invalid,"Selection rejects an invalid or reserved path");
    }
    var fileRoot = Path.Combine(root, "file-actions"); Directory.CreateDirectory(fileRoot);
    var nested = Path.Combine(fileRoot, "Nested folder"); Directory.CreateDirectory(nested);
    File.WriteAllText(Path.Combine(nested, "Hello # 世界.txt"), "File action fixture");
    Check(LocalFiles.Resolve(fileRoot, "Nested folder/Hello # 世界.txt") == Path.Combine(nested, "Hello # 世界.txt"), "File actions preserve spaces, Unicode and punctuation");
    Check(LocalFiles.Describe(fileRoot, "Nested folder").IsDirectory, "Local folders can be opened");
    Check(!LocalFiles.Describe(fileRoot, "missing.txt").Available && !File.Exists(Path.Combine(fileRoot,"missing.txt")), "Unavailable files are not created by file actions");
    foreach(var bad in new[]{"../outside.txt", @"..\outside.txt", "/etc/passwd", @"C:\Windows\win.ini", @"\\server\share\item", "file:///bad", "Nested folder/../outside.txt", "file.txt:stream", "CON", "NUL.txt", "file.txt.", "line\nbreak.txt"})
    {
        var rejected=false;try{LocalFiles.Resolve(fileRoot,bad,false);}catch(IOException){rejected=true;}Check(rejected,"File action rejects unsafe paths: "+bad.Replace("\n","\\n"));
    }
    var outside=Path.Combine(root,"outside");Directory.CreateDirectory(outside);File.WriteAllText(Path.Combine(outside,"private.txt"),"Outside the sync folder");
    var link=Path.Combine(fileRoot,"linked");Directory.CreateSymbolicLink(link,outside);
    Check(!LocalFiles.Describe(fileRoot,"linked/private.txt").Available,"File actions cannot follow a link outside the sync folder");
    var nativeIcons=new WindowsFileIcons();
    foreach(var name in new[]{"Nested folder", "archive.zip", "page.html", "document.pdf", "Nested folder/Hello # 世界.txt"})
    {
        var bytes=nativeIcons.Read(fileRoot,name);Check(bytes is {Length:>100}&&bytes.Take(8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}),"Windows shell provides a PNG icon for "+name);
    }
    Check(LocalFiles.ActivityPath(new("id","", "peer.txt", "Device connected","complete",""))==null,"Device activity is not treated as a local file");
    var inherited=JsonNode.Parse("{\"value\":1,\"unit\":\"%\"}")!;
    Check(StoragePolicy.Required(inherited,1_800_000_000_000)==18_000_000_000,"Inherited percentage reserve blocks a 1.8 TB disk with 6.3 GB free");
    Check(6_300_000_000>StoragePolicy.FolderReserve&&6_300_000_000>StoragePolicy.MetadataReserve,"Fixed reserves leave room for files on a large nearly full disk");
    Check(StoragePolicy.IsInheritedDefault(inherited)&&!StoragePolicy.IsInheritedDefault(JsonNode.Parse("{\"value\":1.5,\"unit\":\"%\"}")),"Only the inherited one-percent defaults are migrated");
    var healthSample=JsonNode.Parse("{\"paused\":false,\"presentation\":\"up-to-date\",\"errors\":0,\"issues\":[],\"devices\":[{\"id\":\"peer\",\"name\":\"Desktop\",\"connected\":true}]}")!;
    var health=new JsonObject{["peer"]=new JsonObject{["at"]=DateTimeOffset.UtcNow.ToString("o"),["issues"]=new JsonArray(new JsonObject{["code"]="metadata-space",["message"]="Free more disk space"})}};
    PeerHealth.Merge(healthSample,health);Check(healthSample["presentation"]!.ToString()=="attention"&&healthSample["issues"]!.AsArray().Count==1,"A connected peer's current disk error prevents a false up-to-date status");
    health["peer"]!["at"]=DateTimeOffset.UtcNow.AddMinutes(-5).ToString("o");healthSample["issues"]=new JsonArray();healthSample["peerHealth"]=null;PeerHealth.Merge(healthSample,health);Check(healthSample["issues"]!.AsArray().Count==0,"Stale remote health is not presented as current");
    using(var rsa=System.Security.Cryptography.RSA.Create(2048))
    {
        var metadata=System.Text.Encoding.UTF8.GetBytes("{\"version\":\"0.2.1\",\"url\":\"https://afrosoftware.com/downloads/desksync/test.zip\",\"sha256\":\""+new string('a',64)+"\",\"bytes\":100,\"channel\":\"preview\"}");
        var signature=rsa.SignData(metadata,System.Security.Cryptography.HashAlgorithmName.SHA256,System.Security.Cryptography.RSASignaturePadding.Pss);
        Check(UpdatePolicy.Verify(metadata,signature,rsa.ExportSubjectPublicKeyInfoPem()).Version=="0.2.1","Signed release metadata is accepted");metadata[12]^=1;var rejected=false;try{UpdatePolicy.Verify(metadata,signature,rsa.ExportSubjectPublicKeyInfoPem());}catch(IOException){rejected=true;}Check(rejected,"Tampered update metadata is rejected");
        var unsafePath=false;try{UpdatePolicy.SafeTarget(root,@"..\escape.exe");}catch(IOException){unsafePath=true;}Check(unsafePath,"Update path traversal is rejected");
    }
    foreach(var blocked in new[]{@"C:\",@"C:\Windows",@"\\server\share",Path.Combine(root,"private"),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Afrosoftware","DesksyncUpdateState")}){var rejected=false;try{Engine.ValidateFolder(blocked,Path.Combine(root,"private"));}catch(ArgumentException){rejected=true;}Check(rejected,"Unsafe sync folder is rejected");}
    foreach (var invalid in new[] { "https://evil.test/", "desksync://pair?v=2", "desksync://pair?v=1&device=bad&folder=..", "file:///C:/Windows" })
    {
        var rejected = false; try { Pairing.Parse(invalid); } catch (ArgumentException) { rejected = true; } Check(rejected, "Reject invalid pairing input");
    }
    var homeA = Path.Combine(root, "a"); var homeB = Path.Combine(root, "b");
    Check(Engine.ResolveGuiPort("127.0.0.1:5391", Engine.DefaultGuiPort) == Engine.DefaultGuiPort, "Default engine port is accepted");
    foreach (var (address, requiredPort) in new (string, int?)[] {
        ("0.0.0.0:55392", null), ("127.0.0.1:65536", null), ("127.0.0.1:55392/path", null),
        ("127.0.0.1:55392", Engine.DefaultGuiPort) })
    {
        var rejected = false;
        try { Engine.ResolveGuiPort(address, requiredPort); } catch (IOException) { rejected = true; }
        Check(rejected, $"Reject invalid or mismatched engine address {address} (required port {requiredPort})");
    }
    await Prepare(homeA, 55390, 55201); await Prepare(homeB, 55392, 55202);
    a = new Engine(homeA, Path.Combine(root, "files-a"), 55390); b = new Engine(homeB, Path.Combine(root, "files-b"), 55392);
    await a.Initialize(); await b.Initialize();
    Check(a.Settings.StoragePolicyVersion==1,"Storage migration is persisted for upgrades");
    Check(StoragePolicy.Required((await a.Get("config/options"))["minHomeDiskFree"],1_800_000_000_000)==StoragePolicy.MetadataReserve,"Real engine uses fixed metadata reserve");
    Check(StoragePolicy.Required((await a.Get("config/folders/"+a.Settings.FolderId))["minDiskFree"],1_800_000_000_000)==StoragePolicy.FolderReserve,"Real sync folder uses fixed free-space reserve");
    Check((await a.Get("config/folders")).AsArray().Count == 1, "Exactly one selected folder");
    Check((await a.Get("config/devices")).AsArray().Count == 1, "No remote trust by default");
    Check(Pairing.Parse(a.Code.Encode()) == a.Code, "Pairing code round trip");
    var selfRejected = false; try { await a.Pair(a.Code, false); } catch (ArgumentException) { selfRejected = true; } Check(selfRejected, "Reject self pairing");
    await b.Pair(a.Code, true); Check(b.Settings.FolderId == a.Settings.FolderId, "Client joins server folder identity");
    await a.Pair(b.Code, false); await a.Pair(b.Code, false);
    Check((await a.Get("config/devices")).AsArray().Count == 2, "Repeated pairing does not duplicate trust");
    await Direct(a, b.DeviceId, 55202); await Direct(b, a.DeviceId, 55201);
    File.WriteAllText(Path.Combine(a.Settings.Folder, "from-server.txt"), "server version");
    await WaitFor(() => File.Exists(Path.Combine(b.Settings.Folder, "from-server.txt")), "Server to desktop transfer");
    File.WriteAllText(Path.Combine(b.Settings.Folder, "from-desktop.txt"), "desktop version");
    await WaitFor(() => File.Exists(Path.Combine(a.Settings.Folder, "from-desktop.txt")), "Desktop to server transfer");
    Check(File.ReadAllText(Path.Combine(a.Settings.Folder, "from-desktop.txt")) == "desktop version", "Transferred content matches");
    await b.Pause(true);File.WriteAllBytes(Path.Combine(a.Settings.Folder,"empty-file.txt"),[]);await a.Rescan();await Task.Delay(1200);
    var pending=System.Text.Json.JsonSerializer.SerializeToNode(await a.Snapshot())!;
    Check(pending["uploadNeededItems"]!.GetValue<long>()>0,"Zero-byte files count as pending uploads");
    Check(pending["presentation"]!.ToString()!="up-to-date","A paused receiving folder cannot appear up to date");
    Check(pending["transfers"]!.AsArray().Any(t=>t!["Name"]!.ToString()=="empty-file.txt"),"Pending files are named in the upload queue");
    await b.Pause(false);await WaitFor(()=>File.Exists(Path.Combine(b.Settings.Folder,"empty-file.txt")),"Zero-byte file transfers after resume");
    await Options(a,256);await Options(b,0);var transferBytes=System.Security.Cryptography.RandomNumberGenerator.GetBytes(4*1024*1024);File.WriteAllBytes(Path.Combine(a.Settings.Folder,"progress-check.bin"),transferBytes);await a.Rescan();
    bool downloadProgress=false,uploadProgress=false;var progressUntil=DateTime.UtcNow.AddSeconds(40);
    while(DateTime.UtcNow<progressUntil&&(!downloadProgress||!uploadProgress))
    {
        var source=System.Text.Json.JsonSerializer.SerializeToNode(await a.Snapshot())!;var target=System.Text.Json.JsonSerializer.SerializeToNode(await b.Snapshot())!;
        uploadProgress|=source["transfers"]!.AsArray().Any(t=>t!["Name"]!.ToString()=="progress-check.bin"&&t["State"]!.ToString()=="active"&&t["BytesDone"]!.GetValue<long>()>0);
        downloadProgress|=target["transfers"]!.AsArray().Any(t=>t!["Name"]!.ToString()=="progress-check.bin"&&t["State"]!.ToString()=="active"&&t["BytesDone"]!.GetValue<long>()>0);
        await Task.Delay(300);
    }
    await Options(a,0);Check(downloadProgress,"Real download events expose file byte progress");Check(uploadProgress,"Real receiver progress exposes upload progress on the sending device");
    await WaitFor(()=>File.Exists(Path.Combine(b.Settings.Folder,"progress-check.bin")),"Progress test transfer completes");
    Check(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(b.Settings.Folder,"progress-check.bin"))).SequenceEqual(System.Security.Cryptography.SHA256.HashData(transferBytes)),"Progress-tracked file content matches its source");
    await a.Pause(true); Check((await a.Get("config/folders/" + a.Settings.FolderId))["paused"]!.GetValue<bool>(), "Pause persists in engine"); await a.Pause(false);
    await b.Shutdown(); b.Dispose(); b = null; await Task.Delay(1000);
    File.WriteAllText(Path.Combine(root, "files-b", "offline.txt"), "offline edit");
    b = new Engine(homeB, guiPort: null); await b.Initialize();
    Check((await b.Get("system/ping"))["ping"]?.GetValue<string>() == "pong", "Restart discovers the configured non-default loopback port");
    await WaitFor(() => File.Exists(Path.Combine(a.Settings.Folder, "offline.txt")), "Offline desktop edit transfers after restart");
    File.Delete(Path.Combine(a.Settings.Folder, "from-server.txt"));
    await WaitFor(() => !File.Exists(Path.Combine(b.Settings.Folder, "from-server.txt")), "Deletion synchronizes");
    Check(Directory.Exists(Path.Combine(b.Settings.Folder, ".stversions")) && Directory.EnumerateFiles(Path.Combine(b.Settings.Folder, ".stversions"), "*", SearchOption.AllDirectories).Any(), "Remote deletion retains a version");
    var snapshot=System.Text.Json.JsonSerializer.SerializeToNode(await a.Snapshot())!;Check(snapshot["files"]!.GetValue<long>()>0,"Dashboard reports real file counts");Check(snapshot["diskTotal"]!.GetValue<long>()>0,"Dashboard reports real disk capacity");
    async Task<JsonNode> PickPage(string prefix="") => System.Text.Json.JsonSerializer.SerializeToNode(await b.SelectionPage(prefix))!;
    var firstPage=await PickPage();
    Check(firstPage["all"]!.GetValue<bool>() && firstPage["tree"]!["items"]!.AsArray().Any(x=>x?["name"]?.ToString()=="from-desktop.txt"),"Picker lists real peer files");
    await b.SaveSelection(false,["Nested/keep[1].txt","Android"],firstPage["revision"]!.ToString());
    bool stale=false;try{await b.SaveSelection(true,[],firstPage["revision"]!.ToString());}catch(IOException){stale=true;}
    Check(stale,"Concurrent selection changes reject stale saves");
    Directory.CreateDirectory(Path.Combine(a.Settings.Folder,"Nested"));
    Directory.CreateDirectory(Path.Combine(a.Settings.Folder,"Android","Sub"));
    foreach(var name in new[]{"Nested/keep[1].txt","Nested/keep1.txt","Nested/private.txt","private.txt","Android/Sub/hello.txt"})File.WriteAllText(Path.Combine(a.Settings.Folder,name),name);
    await a.Rescan();
    await WaitFor(()=>File.Exists(Path.Combine(b.Settings.Folder,"Android/Sub/hello.txt")) && File.Exists(Path.Combine(b.Settings.Folder,"Nested/keep[1].txt")),"Nested file with literal brackets and whole subtree are selected");
    var subPage=await PickPage("Nested");
    Check(subPage["tree"]!["items"]!.AsArray().Any(x=>x?["path"]?.ToString()=="Nested/keep[1].txt"),"Subfolder browser uses correct relative paths");
    foreach(var name in new[]{"Nested/keep1.txt","Nested/private.txt","private.txt"})Check(!File.Exists(Path.Combine(b.Settings.Folder,name)),"Excluded path stays off device: "+name);
    File.WriteAllText(Path.Combine(b.Settings.Folder,"local-only.txt"),"private");File.WriteAllText(Path.Combine(b.Settings.Folder,"Android/out.txt"),"phone");await b.Rescan();
    await WaitFor(()=>File.Exists(Path.Combine(a.Settings.Folder,"Android/out.txt")),"Included edit syncs back");
    Check(!File.Exists(Path.Combine(a.Settings.Folder,"local-only.txt"))&&File.Exists(Path.Combine(b.Settings.Folder,"from-desktop.txt")),"Excluded edits stay private and existing copies are retained");
    await b.SaveSelection(true,[],subPage["revision"]!.ToString());await WaitFor(()=>File.Exists(Path.Combine(b.Settings.Folder,"private.txt")),"Restoring full sync fetches previously excluded files");
    var oldFolder=a.Settings.Folder;var newFolder=Path.Combine(root,"relocated");await a.SetFolder(newFolder);Check(File.Exists(Path.Combine(newFolder,"from-desktop.txt")),"Folder relocation copies existing files");Check(File.Exists(Path.Combine(oldFolder,"from-desktop.txt")),"Folder relocation keeps original files");
    await a.Forget(b.DeviceId);
    Check((await a.Get("config/devices")).AsArray().Count == 1, "Device revocation removes trust");
    Check((await a.Get("config/folders")).AsArray().All(f => f!["devices"]!.AsArray().All(d => d!["deviceID"]!.GetValue<string>() != b.DeviceId)), "Revocation removes folder grants");
    Console.WriteLine($"{checks} checks passed, including real bidirectional transfers between two isolated loopback engines.");
}
finally
{
    foreach (var engine in new[] { a, b }) if (engine != null) { try { await engine.Shutdown(); } catch { } engine.Dispose(); }
    // Preserve the isolated temporary directory on failure for diagnosis. It never contains production files.
    Console.WriteLine("Isolated test directory: " + root);
}
