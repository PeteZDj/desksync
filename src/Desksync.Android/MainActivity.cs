using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Path = System.IO.Path;
using Android.OS;
using Android.Widget;
using Android.Provider;

namespace Desksync.AndroidApp;

[Activity(Label = "DeskSync", MainLauncher = true, Exported = true, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity
{
    private readonly Afrosoftware.Updates.ApkUpdater updates = new("https://raw.githubusercontent.com/PeteZDj/desksync/main/releases/android.json","https://github.com/PeteZDj/desksync/releases/download/",1);
    private PhoneSync? engine;
    private TextView status = null!;
    private LinearLayout body = null!;
    private EditText code = null!;
    private Button join = null!, copy = null!, import = null!;
    private bool ready;
    private readonly CancellationTokenSource lifetime = new();
    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        var scroll = new ScrollView(this);
        body = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int pad = (int)(20 * Resources!.DisplayMetrics!.Density);
        body.SetPadding(pad, pad, pad, pad);
        scroll.AddView(body); SetContentView(scroll);
        Label("DeskSync", 30).SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        Label("Sync a private folder with your desktop while this app is open.", 16);
        status = Label("Starting sync engine…", 18);
        code = new EditText(this) { Hint = "Paste desktop pairing code", InputType = global::Android.Text.InputTypes.ClassText };
        body.AddView(code);
        join = Action("Join shared folder", async () => { await engine!.JoinAsync(code.Text ?? ""); code.Text = ""; status.Text = "Copy this phone’s code and approve it on the desktop."; SetActions(); });
        copy = Action("Copy phone pairing code", () => { var clipboard = (ClipboardManager)GetSystemService(ClipboardService)!; clipboard.PrimaryClip = ClipData.NewPlainText("DeskSync pairing", engine!.Code); return Task.CompletedTask; });
        import = Action("Add a file to sync", () => { StartActivityForResult(new Intent(Intent.ActionOpenDocument).SetType("*/*")!.AddCategory(Intent.CategoryOpenable), 10); return Task.CompletedTask; });
        Action("View synced files", () => { if (engine != null) Browse(engine.Folder); return Task.CompletedTask; });
        Action("Check for updates", () => updates.CheckAsync(this,true));
        SetActions();
        _ = Start();
    }
    private TextView Label(string text, float size)
    {
        var view = new TextView(this) { Text = text, TextSize = size };
        view.SetPadding(0,8,0,12); body.AddView(view); return view;
    }
    private Button Action(string text, Func<Task> action)
    {
        var btn = new Button(this) { Text = text }; body.AddView(btn);
        btn.Click += async (_, _) => { btn.Enabled=false; try { await action(); } catch(Exception e) { status.Text=e.Message; } finally { btn.Enabled=true; SetActions(); } };
        return btn;
    }
    private void SetActions() { join.Enabled=ready; import.Enabled=copy.Enabled=ready && engine?.FolderId != null; }
    private async Task Start()
    {
        try
        {
            engine = new PhoneSync(this);
            await engine.StartAsync();
            if (lifetime.IsCancellationRequested) return;
            ready=true; SetActions();
            while (!lifetime.IsCancellationRequested) { status.Text=await engine.StatusAsync(); await Task.Delay(6000,lifetime.Token); }
        }
        catch (Exception e) { if(!lifetime.IsCancellationRequested) status.Text="Sync needs attention · "+e.Message; }
    }
    protected override void OnResume() { base.OnResume(); _ = updates.CheckAsync(this); }
    protected override void OnDestroy() { lifetime.Cancel(); engine?.Dispose(); base.OnDestroy(); }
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
        if(result!=Result.Ok || data?.Data==null || engine==null) return;
        string? partial=null;
        try
        {
            if(request==11 && export!=null) { using var input=File.OpenRead(export); using var output=ContentResolver!.OpenOutputStream(data.Data,"wt")!; await input.CopyToAsync(output); return; }
            if(request!=10 || engine.FolderId==null) return;
            using var cursor=ContentResolver!.Query(data.Data,new[]{OpenableColumns.DisplayName},null,null,null);
            var name=cursor?.MoveToFirst()==true?cursor.GetString(0):null;
            if(string.IsNullOrWhiteSpace(name)||name.StartsWith('.')||name.Contains('/')||name.Contains('\\')) throw new IOException("Choose a named file.");
            string target=Path.Combine(engine.Folder,name);
            partial=Path.Combine(Path.GetDirectoryName(engine.Folder)!,Guid.NewGuid()+".partial");
            using(var input=ContentResolver.OpenInputStream(data.Data)!)
            using(var output=File.Create(partial)) await input.CopyToAsync(output);
            File.Move(partial,target,false); status.Text="Added "+name;
        }
        catch(Exception e){status.Text=e.Message;}
        finally{if(partial!=null)File.Delete(partial);}
    }
}
