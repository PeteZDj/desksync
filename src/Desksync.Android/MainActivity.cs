using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Path = System.IO.Path;
using Android.OS;
using Android.Widget;
using Android.Provider;


namespace Desksync.AndroidApp;

[Activity(Label = "DeskSync", MainLauncher = true, Exported = true, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity
{
    private readonly Afrosoftware.Updates.ApkUpdater updates = new("https://raw.githubusercontent.com/PeteZDj/desksync/main/releases/android.json","https://github.com/PeteZDj/desksync/releases/download/",3);
    private readonly Color ink = Color.ParseColor("#13233C"), blue = Color.ParseColor("#224FC3"), paper = Color.ParseColor("#F1F5FC");
    private PhoneSync? engine;
    private TextView status = null!;
    private LinearLayout body = null!;
    private EditText code = null!;
    private Button join = null!, copy = null!;
    private bool ready;
    private CancellationTokenSource? session;
    private object? owner;
    private Button background = null!;
    private TextView summary = null!;
    private TextView accountStatus = null!;
    private Button signInButton = null!;
    private Desksync.Account account = null!;
    private CancellationTokenSource? accountFlow;
    private bool approvalOpen;
    private string Share => Path.Combine(FilesDir!.AbsolutePath,"DeskSync");
    private ISharedPreferences Preferences => GetSharedPreferences("sync",FileCreationMode.Private)!;
    private bool Configured => Preferences.GetBoolean("configured",false);

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        account = new Desksync.Account(FilesDir!.AbsolutePath);
        if (!OperatingSystem.IsAndroidVersionAtLeast(35)) Window!.SetStatusBarColor(Color.ParseColor("#142A56"));
        var scroll = new ScrollView(this);
        scroll.SetBackgroundColor(paper);
        if (OperatingSystem.IsAndroidVersionAtLeast(35)) scroll.SetOnApplyWindowInsetsListener(new InsetsPadding());
        body = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int pad = Dp(18);
        body.SetPadding(pad, pad, pad, pad);
        scroll.AddView(body); SetContentView(scroll);
        var hero = new TextView(this) { Text = "DeskSync\nYour files across devices", TextSize = 24, Gravity = global::Android.Views.GravityFlags.CenterVertical };
        hero.SetTextColor(Color.White);
        hero.SetPadding(Dp(18), Dp(18), Dp(18), Dp(18));
        hero.Background = Surface("#142A56", 18);
        body.AddView(hero);
        Section("Account");
        accountStatus = Label("", 15);
        signInButton = Action("Continue with Google", AccountAction);
        Section("Files and sync");
        summary=Label("Android folder only is the default. Choose what to keep on this phone.",15);
        status = Label("Ready to set up", 16);
        status.AccessibilityLiveRegion = global::Android.Views.AccessibilityLiveRegion.Polite;
        Action("View synced files", () => { if (ready) Browse(Share); else status.Text = "Connect this phone or choose your sync folders first."; return Task.CompletedTask; });
        Action("Choose what syncs", () => { ChooseScope(); return Task.CompletedTask; });
        Action("Link a phone folder", () => Pick(true));
        Action("Link a phone file", () => Pick(false));
        Action("Manage phone links", () => { ManageLinks(); return Task.CompletedTask; });
        Section("Manual pairing");
        code = new EditText(this) { Hint = "Paste desktop pairing code", InputType = global::Android.Text.InputTypes.ClassText };
        body.AddView(code);
        join = Action("Join shared folder", async () => { await engine!.JoinAsync(code.Text ?? ""); code.Text = ""; status.Text = "Copy this phone’s code and approve it on the desktop."; SetActions(); });
        copy = Action("Copy phone pairing code", () => { var clipboard = (ClipboardManager)GetSystemService(ClipboardService)!; clipboard.PrimaryClip = ClipData.NewPlainText("DeskSync pairing", engine!.Code); return Task.CompletedTask; });
        Section("Settings");
        background=Action("Enable background sync", () => {
            if(!Configured) {ChooseScope();return Task.CompletedTask;}
            Background(!PhoneRuntime.Enabled(this)); return Task.CompletedTask;
        });
        Action("View recovery copies", () => {
            var recovery=Path.Combine(FilesDir!.AbsolutePath,"Recovery");Directory.CreateDirectory(recovery);Browse(recovery);return Task.CompletedTask;
        });
        Action("Check for updates", () => updates.CheckAsync(this,true));
        Action("Open AfroSoftware Android app store", () => { OpenBrowser("https://afrosoftware.com/software"); return Task.CompletedTask; });
        Label("DeskSync for Android 0.3.0",13);
        SetActions();
        if(Configured) {
            if(PhoneRuntime.Enabled(this)) PhoneRuntime.SetBackground(this,true);
            _=Start();
        }
    }
    private sealed class InsetsPadding : Java.Lang.Object, global::Android.Views.View.IOnApplyWindowInsetsListener
    {
        public global::Android.Views.WindowInsets? OnApplyWindowInsets(global::Android.Views.View? view, global::Android.Views.WindowInsets? insets)
        {
            if (view != null && insets != null && OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var edges = insets.GetInsets(global::Android.Views.WindowInsets.Type.SystemBars() |
                    global::Android.Views.WindowInsets.Type.DisplayCutout());
                view.SetPadding(edges.Left, edges.Top, edges.Right, edges.Bottom);
            }
            return insets;
        }
    }
    private int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density + 0.5f);
    private GradientDrawable Surface(string color, int radius)
    {
        var surface = new GradientDrawable();
        surface.SetColor(Color.ParseColor(color));
        surface.SetCornerRadius(Dp(radius));
        return surface;
    }
    private void Section(string text) => Label(text, 20).SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
    private void OpenBrowser(string url) => StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url)));
    private Task AccountAction()
    {
        if (accountFlow != null) { accountFlow.Cancel(); return Task.CompletedTask; }
        if (account.Session?.Expires <= DateTimeOffset.UtcNow || account.Session == null)
            return SignIn();
        new AlertDialog.Builder(this).SetTitle("Disconnect AfroSoftware account?")!
            .SetMessage("This removes server access for this phone. Your local files stay on the phone.")!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .SetPositiveButton("Disconnect", async (_, _) =>
            {
                try { await account.Disconnect(); SetActions(); }
                catch { accountStatus.Text = "Could not disconnect. Check your connection and try again."; }
            })!.Show();
        return Task.CompletedTask;
    }
    private async Task SignIn()
    {
        using var flow = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        accountFlow = flow;
        var lease = new object();
        try
        {
            if (!Configured) await ApplyScope(false, []);
            if (!Configured) throw new IOException("Choose what to sync and try again.");
            accountStatus.Text = "Preparing secure sign-in…";
            var sync = await PhoneRuntime.Acquire(this, lease);
            var name = string.IsNullOrWhiteSpace(Build.Model) ? "DeskSync Android" : "DeskSync Android · " + Build.Model;
            var grant = await account.Begin(sync.Device, name[..Math.Min(80, name.Length)], flow.Token);
            string userCode = grant["user_code"]!.GetValue<string>();
            string deviceCode = grant["device_code"]!.GetValue<string>();
            if (!System.Text.RegularExpressions.Regex.IsMatch(userCode, "^[A-Z2-9]{4}-[A-Z2-9]{4}$"))
                throw new IOException("The sign-in service returned an invalid approval code.");
            accountStatus.Text = "Approve this phone in your browser. Code " + userCode;
            approvalOpen = true;
            SetActions();
            OpenBrowser("https://afrosoftware.com/desksync/authorize?user_code=" + Uri.EscapeDataString(userCode));
            int interval = Math.Clamp(grant["interval"]?.GetValue<int>() ?? 5, 5, 30);
            do { await Task.Delay(TimeSpan.FromSeconds(interval), flow.Token); }
            while (!await account.Poll(deviceCode, flow.Token));
            await sync.JoinAsync(account.Session!.Server["connectionCode"]!.GetValue<string>());
            accountStatus.Text = "Signed in and connected.";
        }
        catch (System.OperationCanceledException) { if (!IsDestroyed) accountStatus.Text = "Sign-in ended. Continue with Google to try again."; }
        catch (Exception error) { if (!IsDestroyed) accountStatus.Text = "Could not connect. " + (error is IOException ? error.Message : "Check your browser and connection."); }
        finally
        {
            accountFlow = null;
            approvalOpen = false;
            await PhoneRuntime.Release(lease);
            if (!IsDestroyed) SetActions();
        }
    }
    private Task Pick(bool tree)
    {
        if(!Configured) { ChooseScope(); return Task.CompletedTask; }
        var intent=new Intent(tree?Intent.ActionOpenDocumentTree:Intent.ActionOpenDocument);
        if(!tree)intent.SetType("*/*")!.AddCategory(Intent.CategoryOpenable);
        intent.PutExtra(DocumentsContract.ExtraInitialUri,DocumentsContract.BuildDocumentUri("com.android.externalstorage.documents","primary:Documents"));
        intent.AddFlags(ActivityFlags.GrantReadUriPermission|ActivityFlags.GrantWriteUriPermission|ActivityFlags.GrantPersistableUriPermission);
        StartActivityForResult(intent,tree?12:10);return Task.CompletedTask;
    }
    private void Background(bool enable)
    {
        PhoneRuntime.SetBackground(this,enable);
        if(enable && OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications)!=Permission.Granted)
            RequestPermissions(new[]{global::Android.Manifest.Permission.PostNotifications},42);
        SetActions();
    }
    private void ChooseScope()
    {
        var dialog=new AlertDialog.Builder(this).SetTitle("Choose what to sync");
        dialog!.SetItems(new[]{"Android folder only","Android plus selected files or folders","Entire DeskSync shared folder"},(_,e)=>{
            if(e.Which==1)PathsDialog();
            else _=ApplyScope(e.Which==2,[]);
        });
        if(Configured) dialog!.SetNegativeButton("Cancel",(_,_)=>{});
        dialog!.Show();
    }
    private void PathsDialog()
    {
        var edit=new EditText(this){Hint="Projects/Artwork\nNotes.txt",Text=string.Join("\n",PhoneSync.Choice(Share).Paths.Where(x=>x!="Android")),Gravity=global::Android.Views.GravityFlags.Top};
        edit.SetMinLines(3);
        new AlertDialog.Builder(this).SetTitle("Shared files and folders")!.SetMessage("Enter one DeskSync path per line. The Android folder is included automatically. Link files from phone storage on the next screen.")!
            .SetView(edit)!.SetNeutralButton("Browse share",async (_,_)=>{
                try{await BrowseChoices("",(edit.Text??"").Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).ToHashSet());}
                catch(Exception ex){status.Text=ex.Message;}
            })!.SetPositiveButton("Save",(_,_)=>_=ApplyScope(false,(edit.Text??"").Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)))!.SetNegativeButton("Back",(_,_)=>ChooseScope())!.Show();
    }
    private async Task BrowseChoices(string prefix,HashSet<string> choices)
    {
        var items=engine==null?new System.Text.Json.Nodes.JsonArray():await engine.Children(prefix);
        var labels=items.Select(n=>n!["name"]!.ToString()+(n["directory"]!.GetValue<bool>()?"/":"")).ToArray();
        var dialog=new AlertDialog.Builder(this).SetTitle(prefix==""?"DeskSync":prefix);
        if(labels.Length>0) dialog!.SetMultiChoiceItems(labels,items.Select(n=>choices.Contains(n!["path"]!.ToString())).ToArray(),(_,e)=>{
            string path=items[e.Which]!["path"]!.ToString();
            if(e.IsChecked)choices.Add(path);else choices.Remove(path);
        });
        else dialog!.SetMessage("Pair with a desktop to browse its shared files, or enter paths manually.");
        var dirs=items.Where(n=>n!["directory"]!.GetValue<bool>()).Select(n=>n!["path"]!.ToString()).ToList();
        if(prefix!="")dirs.Insert(0,prefix.Contains('/')?prefix[..prefix.LastIndexOf('/')]:"");
        if(dirs.Count!=0)dialog!.SetNeutralButton("Open folder",(_,_)=>new AlertDialog.Builder(this).SetTitle("Browse folder")!
            .SetItems(dirs.Select(s=>s==""?"/":s).ToArray(),async (_,e)=>{try{await BrowseChoices(dirs[e.Which],choices);}catch(Exception ex){status.Text=ex.Message;}})!.Show());
        dialog!.SetPositiveButton("Save",(_,_)=>_=ApplyScope(false,choices.ToArray()))!.SetNegativeButton("Cancel",(_,_)=>{})!.Show();
    }
    private async Task ApplyScope(bool all,string[] paths)
    {
        try
        {
            var scope=SyncSelection.Create(all,paths.Append("Android"));
            bool first=!Configured;
            if(engine!=null)await engine.SetSelection(scope); else PhoneSync.SaveOffline(Share,scope);
            Directory.CreateDirectory(Path.Combine(Share,"Android"));
            Preferences.Edit()!.PutBoolean("configured",true)!.Commit();
            if(first)Background(true);
            SetActions(); _ = Start();
        }
        catch(Exception e){status.Text=e.Message;}
    }
    private void ManageLinks()
    {
        var links=PhoneLinks.List(this);
        var dialog=new AlertDialog.Builder(this).SetTitle("Linked phone items");
        if(links.Length==0)dialog!.SetMessage("Link a file or folder to mirror it under DeskSync/Android.");
        else dialog!.SetItems(links.Select(x=>"Android/"+x.Name).ToArray(),(_,e)=>{
            var link=links[e.Which];
            new AlertDialog.Builder(this).SetTitle("Unlink "+link.Name+"?")!.SetMessage("Both copies stay in place.")!
                .SetPositiveButton("Unlink",async (_,_)=>{try{await PhoneLinks.Remove(this,link);SetActions();}catch(Exception ex){status.Text=ex.Message;}})!.SetNegativeButton("Cancel",(_,_)=>{})!.Show();
        });
        dialog!.SetNegativeButton("Close",(_,_)=>{})!.Show();
    }
    private TextView Label(string text, float size)
    {
        var view = new TextView(this) { Text = text, TextSize = size };
        view.SetTextColor(ink);
        view.SetPadding(0,8,0,12); body.AddView(view); return view;
    }
    private Button Action(string text, Func<Task> action)
    {
        var btn = new Button(this) { Text = text };
        btn.SetAllCaps(false);
        btn.SetTextColor(blue);
        body.AddView(btn);
        btn.Click += async (_, _) => { btn.Enabled=false; try { await action(); } catch(Exception e) { status.Text=e.Message; } finally { if (!IsDestroyed) { btn.Enabled=true; SetActions(); } } };
        return btn;
    }
    private void SetActions()
    {
        join.Enabled=ready;copy.Enabled=ready && engine?.FolderId!=null;
        var signedIn = account.Session != null && account.Session.Expires > DateTimeOffset.UtcNow;
        signInButton.Enabled = accountFlow == null || approvalOpen;
        signInButton.Text = approvalOpen ? "Cancel sign-in" : signedIn ? "Disconnect account" : "Continue with Google";
        if (signedIn && accountFlow == null && !accountStatus.Text!.StartsWith("Could not", StringComparison.Ordinal))
            accountStatus.Text = (account.Session!.Profile["email"]?.ToString() ?? "AfroSoftware account") + " · Signed in";
        else if (string.IsNullOrEmpty(accountStatus.Text))
            accountStatus.Text = "Connect this phone to your approved DeskSync server.";
        background.Text=PhoneRuntime.Enabled(this)?"Pause background sync":"Enable background sync";
        if(Configured) {
            var scope=PhoneSync.Choice(Share);
            summary.Text=(scope.All?"Entire DeskSync share":"Syncing "+string.Join(", ",scope.Paths))+" · "+PhoneLinks.List(this).Length+" linked phone items";
        }
    }
    private async Task Start()
    {
        if(session!=null || !Configured)return;
        var active=session=new CancellationTokenSource();
        var key=owner=new object();
        try {
            var started=await PhoneRuntime.Acquire(this,key);
            if(active.IsCancellationRequested){await PhoneRuntime.Release(key);return;}
            engine=started;
            ready=true;SetActions();
            while(!active.IsCancellationRequested){
                try { status.Text=await engine.StatusAsync()+(PhoneRuntime.LinkError is string error?"\n"+error:""); } catch(Exception e){status.Text=e.Message;}
                await Task.Delay(6000,active.Token);
            }
        }catch(Exception e){if(!active.IsCancellationRequested)status.Text="Sync needs attention · "+e.Message;}finally{if(session==active)session=null;active.Dispose();}
    }
    protected override void OnResume() { base.OnResume(); SetActions(); _ = updates.CheckAsync(this); }
    protected override void OnStart() { base.OnStart(); if(Configured)_=Start(); }
    protected override void OnStop()
    {
        session?.Cancel(); session=null;
        if(owner is object key) _=PhoneRuntime.Release(key);
        owner=null;ready=false;engine=null;base.OnStop();
    }
    protected override void OnDestroy()
    {
        accountFlow?.Cancel();
        account.Dispose();
        base.OnDestroy();
    }
    private string? export;
    private void Browse(string directory)
    {
        var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().Where(p => !p.Name.StartsWith('.') && !p.Attributes.HasFlag(FileAttributes.ReparsePoint)).OrderBy(p=>p is not DirectoryInfo).ThenBy(p=>p.Name).ToArray();
        var dialog = new AlertDialog.Builder(this)!.SetTitle(Path.GetFileName(directory));
        if(entries.Length==0) dialog!.SetMessage("This folder is empty.");
        else dialog!.SetItems(entries.Select(f => f is DirectoryInfo ? f.Name + "/" : f.Name).ToArray(), (_,e) =>
        {
            var item=entries[e.Which];
            if(item is DirectoryInfo) Browse(item.FullName);
            else { export=item.FullName; StartActivityForResult(new Intent(Intent.ActionCreateDocument).SetType("application/octet-stream")!.AddCategory(Intent.CategoryOpenable).PutExtra(Intent.ExtraTitle,item.Name),11); }
        });
        dialog!.SetNegativeButton("Close",(_,_)=>{})!.Show();
    }
    protected override async void OnActivityResult(int request, Result result, Intent? data)
    {
        base.OnActivityResult(request,result,data);
        if(result!=Result.Ok || data?.Data==null) return;

        try
        {
            if(request==11 && export!=null) { using var input=File.OpenRead(export); using var output=ContentResolver!.OpenOutputStream(data.Data,"wt")!; await input.CopyToAsync(output); return; }
            if(request is not (10 or 12) || !Configured)return;
            await PhoneLinks.Add(this,data.Data,request==12,data.Flags);
            status.Text="Phone item linked under Android."; SetActions();
        }
        catch(Exception e){status.Text=e.Message;}

    }
}
