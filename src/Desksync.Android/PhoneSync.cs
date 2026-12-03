using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Android.Content;

namespace Desksync.AndroidApp;

internal sealed class PhoneSync : IDisposable
{
    private readonly string root, folder, binary;
    private readonly HttpClient api = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
    private Java.Lang.Process? child;
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public PhoneSync(Context context)
    {
        root = Path.Combine(context.FilesDir!.AbsolutePath, "engine");
        folder = Path.Combine(context.FilesDir.AbsolutePath, "DeskSync");
        binary = Path.Combine(context.ApplicationInfo!.NativeLibraryDir!, "libsyncthing.so");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(folder);
    }
    public string Folder => folder;
    public async Task<System.Text.Json.Nodes.JsonArray> Children(string prefix)
    {
        if(FolderId==null)return new();
        var result=await SyncSelection.Browse(Get,FolderId,prefix);
        return System.Text.Json.JsonSerializer.SerializeToNode(result)!["items"]!.AsArray();
    }
    public async Task SetSelection(SyncSelection choice)
    {
        if (FolderId == null) { SaveOffline(folder, choice); return; }
        string route = "db/ignores?folder=" + Uri.EscapeDataString(FolderId);
        var current = (await Get(route))["ignore"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
        using var response = await api.PostAsJsonAsync(route, new { ignore = choice.Apply(current) });
        response.EnsureSuccessStatusCode();
    }
    public static void SaveOffline(string folder, SyncSelection choice)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, ".stignore");
        var lines = File.Exists(path) ? File.ReadAllLines(path) : [];
        var temporary = Path.Combine(Path.GetDirectoryName(folder)!, "pending-ignores");
        File.WriteAllLines(temporary, choice.Apply(lines));
        File.Move(temporary, path, true);
    }
    public static SyncSelection Choice(string folder)
    {
        var path = Path.Combine(folder, ".stignore");
        return SyncSelection.Read(File.Exists(path) ? File.ReadAllLines(path) : []);
    }
    public string Device { get; private set; } = "";
    public string? FolderId { get; private set; }
    private Java.Lang.Process Start(params string[] args)
    {
        var command = new Java.Lang.ProcessBuilder(new[] { binary }.Concat(args).ToArray());
        command.Directory(new Java.IO.File(root));
        command.RedirectErrorStream(true);
        command.RedirectOutput(Java.Lang.ProcessBuilder.Redirect.To(new Java.IO.File(root, "engine-output.log")));
        return command.Start()!;
    }
    public async Task StartAsync()
    {
        var file = Path.Combine(root, "config.xml");
        if (!File.Exists(file))
        {
            using var generate = Start("generate", "--home", root, "--no-port-probing", "--gui-user", "desksync", "--gui-password", "-");
            using (var writer = new StreamWriter(generate.OutputStream!)) await writer.WriteLineAsync(Secret());
            if (await Task.Run(generate.WaitFor) != 0) throw new IOException("The sync engine could not initialize.");
        }
        var config = XDocument.Load(file);
        // Keep all settings under the app sandbox, including the only shared folder.
        config.Root!.Elements("folder").Where(f => (string?)f.Attribute("id") == "default" && (string?)f.Attribute("path") != folder).Remove();
        var options = config.Root.Element("options")!;
        options.SetElementValue("startBrowser", "false");
        options.SetElementValue("natEnabled", "false");
        options.SetElementValue("urAccepted", "-1");
        int port;
        using (var listener = new TcpListener(System.Net.IPAddress.Loopback, 0))
        { listener.Start(); port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; }
        var gui = config.Root.Element("gui")!;
        gui.SetElementValue("address", "127.0.0.1:" + port);
        var key = Secret();
        gui.SetElementValue("apikey", key);
        config.Save(file + ".new");
        File.Move(file + ".new", file, true);
        api.BaseAddress = new Uri($"http://127.0.0.1:{port}/rest/");
        api.DefaultRequestHeaders.Add("X-API-Key", key);
        child = Start("serve", "--home", root, "--no-browser", "--no-restart", "--no-upgrade");
        for (int attempt = 0; attempt < 60; attempt++)
        {
            await Task.Delay(250);
            try
            {
                Device = (await Get("system/status"))["myID"]!.ToString();
                var folders = (await Get("config/folders")).AsArray();
                FolderId = folders.FirstOrDefault(f => f?["path"]?.ToString() == folder)?["id"]?.ToString();
                return;
            }
            catch (HttpRequestException) when (attempt < 59) { }
        }
        throw new IOException("The local sync engine could not start.");
    }
    private async Task<JsonNode> Get(string path) => await api.GetFromJsonAsync<JsonNode>(path) ?? throw new IOException("Empty engine response.");
    private async Task Put(string path, JsonNode value)
    {
        using var response = await api.PutAsJsonAsync(path, value);
        response.EnsureSuccessStatusCode();
    }
    public async Task JoinAsync(string code)
    {
        var uri = global::Android.Net.Uri.Parse(code.Trim());
        if (code.Length > 1500 || uri?.Scheme != "desksync" || uri.Host != "pair" || uri.GetQueryParameter("v") != "1")
            throw new ArgumentException("Paste the pairing code from your desktop.");
        var peer = uri.GetQueryParameter("device") ?? "";
        var id = uri.GetQueryParameter("folder") ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(peer, @"^[A-Z2-7]{7}(-[A-Z2-7]{7}){7}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-zA-Z0-9_-]{1,80}$") || peer == Device)
            throw new ArgumentException("Invalid device or folder code.");
        if (FolderId != null && FolderId != id) throw new IOException("This phone is already paired with another folder.");
        var devices = (await Get("config/devices")).AsArray();
        if (!devices.Any(d => d?["deviceID"]?.ToString() == peer))
        {
            var device = await Get("config/defaults/device");
            device["deviceID"] = peer;
            device["name"] = uri.GetQueryParameter("name") ?? "DeskSync desktop";
            device["introducer"] = false;
            device["autoAcceptFolders"] = false;
            devices.Add(device);
            await Put("config/devices", devices);
        }
        var folders = (await Get("config/folders")).AsArray();
        var existing = folders.FirstOrDefault(f => f?["id"]?.ToString() == id);
        if (existing != null && existing["path"]?.ToString() != folder) throw new IOException("Folder ID is already in use.");
        var share = existing ?? await Get("config/defaults/folder");
        share["id"] = id; share["path"] = folder; share["label"] = "DeskSync"; share["type"] = "sendreceive";
        var members = share["devices"]!.AsArray();
        foreach (var device in new[] { Device, peer })
            if (!members.Any(d => d?["deviceID"]?.ToString() == device)) members.Add(new JsonObject { ["deviceID"] = device });
        if (existing == null) folders.Add(share);
        await Put("config/folders", folders);
        FolderId = id;
    }
    public string Code => $"desksync://pair?v=1&device={Device}&folder={FolderId}&name=Android";
    public async Task<string> StatusAsync()
    {
        if (FolderId == null) return "Ready to pair";
        var status = await Get("db/status?folder=" + Uri.EscapeDataString(FolderId));
        var connections = (await Get("system/connections"))["connections"]!.AsObject();
        int online = connections.Count(d => d.Value?["connected"]?.GetValue<bool>() == true);
        return $"{online} peers connected · {status["localFiles"]} local files · {status["needFiles"]} pending";
    }
    public void Dispose() { child?.Destroy(); child?.Dispose(); api.Dispose(); }
}
