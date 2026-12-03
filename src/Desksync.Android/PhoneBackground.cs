using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using OperationCanceledException = System.OperationCanceledException;

namespace Desksync.AndroidApp;

internal static class PhoneRuntime
{
    static readonly SemaphoreSlim Gate = new(1);
    static readonly HashSet<object> Owners = [];
    static PhoneSync? current;
    public static string? LinkError { get; private set; }
    static CancellationTokenSource? stop;
    static Task? mirror;

    public static async Task<PhoneSync> Acquire(Context context, object owner)
    {
        await Gate.WaitAsync();
        try
        {
            if (current == null)
            {
                var app = context.ApplicationContext!;
                var next = new PhoneSync(app);
                try { await next.StartAsync(); } catch { next.Dispose(); throw; }
                current = next;
                stop = new CancellationTokenSource();
                var token = stop.Token;
                mirror = Task.Run(async () =>
                {
                    while (!token.IsCancellationRequested)
                    {
                        try { LinkError = await PhoneLinks.Run(app, next.Folder, token); }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                        catch (Exception e) { LinkError = e.Message; }
                        await Task.Delay(TimeSpan.FromSeconds(15), token);
                    }
                },token);
            }
            Owners.Add(owner);
            return current;
        }
        finally { Gate.Release(); }
    }
    public static async Task Release(object owner)
    {
        await Gate.WaitAsync();
        try
        {
            if (!Owners.Remove(owner) || Owners.Count != 0) return;
            stop?.Cancel();
            if (mirror != null) try { await mirror; } catch(OperationCanceledException) {}
            current?.Dispose(); current = null;
            stop?.Dispose(); stop = null; mirror = null;
        }
        finally { Gate.Release(); }
    }
    public static bool Enabled(Context c) => c.GetSharedPreferences("sync",FileCreationMode.Private)!.GetBoolean("background",false);
    public static void SetBackground(Context c,bool enabled)
    {
        c.GetSharedPreferences("sync",FileCreationMode.Private)!.Edit()!.PutBoolean("background",enabled)!.Commit();
        var scheduler = (JobScheduler)c.GetSystemService(Context.JobSchedulerService)!;
        var intent = new Intent(c,typeof(SyncService));
        if (!enabled) { scheduler.Cancel(7231); c.StopService(intent); return; }
        var component = new ComponentName(c,Java.Lang.Class.FromType(typeof(SyncJob)));
        var job = new JobInfo.Builder(7231,component).SetRequiredNetworkType(NetworkType.Any)!.SetPersisted(true)!.SetPeriodic(15*60_000L)!.Build();
        scheduler.Schedule(job!);
        c.StartForegroundService(intent);
    }
}

[Service(Exported=false, ForegroundServiceType=ForegroundService.TypeDataSync)]
public sealed class SyncService : Service
{
    bool destroyed;
    public override IBinder? OnBind(Intent? intent) => null;
    public override StartCommandResult OnStartCommand(Intent? intent,StartCommandFlags flags,int startId)
    {
        var manager=(NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel("sync","Background sync",NotificationImportance.Low));
        var open=PendingIntent.GetActivity(this,1,new Intent(this,typeof(MainActivity)),PendingIntentFlags.Immutable|PendingIntentFlags.UpdateCurrent);
        var note=new Notification.Builder(this,"sync").SetContentTitle("DeskSync is running").SetContentText("Selected files sync both ways. Tap to manage.")
            .SetSmallIcon(ApplicationInfo!.Icon).SetContentIntent(open).SetOngoing(true).Build();
        StartForeground(7230,note!);
        if(!PhoneRuntime.Enabled(this)) StopSelf(); else _=Run();
        return StartCommandResult.NotSticky;
    }
    async Task Run()
    {
        try { await PhoneRuntime.Acquire(this,this); if(destroyed) await PhoneRuntime.Release(this); }
        catch (Exception) { StopSelf(); }
    }
    public override void OnTimeout(int startId, ForegroundService fgsType) { StopSelf(); }
    public override void OnDestroy() { destroyed=true; _=PhoneRuntime.Release(this); base.OnDestroy(); }
}

[Service(Permission="android.permission.BIND_JOB_SERVICE",Exported=true)]
public sealed class SyncJob : JobService
{
    CancellationTokenSource? cancellation;
    public override bool OnStartJob(JobParameters? args)
    {
        if(args==null || !PhoneRuntime.Enabled(this))return false;
        cancellation=new CancellationTokenSource(); _=Run(args,cancellation); return true;
    }
    async Task Run(JobParameters args,CancellationTokenSource source)
    {
        var owner=new object();
        try { await PhoneRuntime.Acquire(this,owner); await Task.Delay(TimeSpan.FromMinutes(2),source.Token); }
        catch(OperationCanceledException){} catch(Exception){}
        finally { await PhoneRuntime.Release(owner); if(!source.IsCancellationRequested)JobFinished(args,false); source.Dispose(); if(cancellation==source)cancellation=null; }
    }
    public override bool OnStopJob(JobParameters? args) { cancellation?.Cancel(); return PhoneRuntime.Enabled(this); }
}
