using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;
using AndroidX.Core.Content;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Afrosoftware.Updates;

internal sealed record ApkRelease(
    [property: JsonPropertyName("versionCode")] int Code,
    [property: JsonPropertyName("versionName")] string Version,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("sha256")] string Hash,
    [property: JsonPropertyName("bytes")] long Bytes);

[JsonSerializable(typeof(ApkRelease))]
internal partial class ReleaseJson : System.Text.Json.Serialization.JsonSerializerContext { }

internal sealed class ApkUpdater(string feed, string assetPrefix, int installed)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private int busy;
    private DateTime nextCheck;
    private string? pending;

    public async Task CheckAsync(Activity activity, bool manual = false)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0) return;
        try
        {
            if (pending != null && CanInstall(activity))
            {
                Install(activity, pending);
                pending = null;
                return;
            }
            if (!manual && DateTime.UtcNow < nextCheck) return;
            nextCheck = DateTime.UtcNow.AddMinutes(15);
            var release = await Http.GetFromJsonAsync(feed, ReleaseJson.Default.ApkRelease) ?? throw new IOException("Empty update feed.");
            if (release.Code <= installed)
            {
                nextCheck = DateTime.UtcNow.AddHours(4);
                if (manual) Say(activity, "You have the latest version.");
                return;
            }
            if (!Uri.TryCreate(release.Url, UriKind.Absolute, out var uri) || !uri.AbsoluteUri.StartsWith(assetPrefix, StringComparison.Ordinal)
                || !string.IsNullOrEmpty(uri.UserInfo) || release.Bytes is <= 0 or > 350_000_000 || release.Hash.Length != 64)
                throw new IOException("Invalid update information.");
            string directory = Path.Combine(activity.CacheDir!.AbsolutePath, "apk-updates");
            Directory.CreateDirectory(directory);
            string apk = Path.Combine(directory, "update.apk");
            using (var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var output = File.Create(apk);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer)) != 0)
                {
                    total += count;
                    if (total > release.Bytes) throw new IOException("Update exceeded its expected size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count));
                }
                if (total != release.Bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The update checksum did not match.");
            }
            var info = activity.PackageManager!.GetPackageArchiveInfo(apk, 0);
            if (info?.PackageName != activity.PackageName || info.VersionCode != release.Code)
                throw new IOException("Unexpected application or version.");
            nextCheck = DateTime.UtcNow.AddHours(4);
            if (activity.IsFinishing || activity.IsDestroyed) return;
            new AlertDialog.Builder(activity)!.SetTitle("Update to " + release.Version + "?")!
                .SetMessage("The download is ready. Android will verify the app signature and ask you to confirm installation.")!
                .SetNegativeButton("Later", (_, _) => { })!
                .SetPositiveButton("Install", (_, _) =>
                {
                    try
                    {
                        if (CanInstall(activity)) Install(activity, apk);
                        else
                        {
                            pending = apk;
                            activity.StartActivity(new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
                                Android.Net.Uri.Parse("package:" + activity.PackageName)));
                        }
                    }
                    catch (Exception) { Say(activity, "Android could not open the installer."); }
                })!.Show();
        }
        catch (Exception) { if (manual) Say(activity, "Could not verify an update. Check your connection and try again."); }
        finally { Volatile.Write(ref busy, 0); }
    }

    private static bool CanInstall(Activity a) => Build.VERSION.SdkInt < BuildVersionCodes.O || a.PackageManager!.CanRequestPackageInstalls();
    private static void Say(Activity a, string text) => Toast.MakeText(a, text, ToastLength.Long)?.Show();
    private static void Install(Activity a, string path)
    {
        var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(a, a.PackageName + ".updates", new Java.IO.File(path));
        a.StartActivity(new Intent(Intent.ActionView).SetDataAndType(uri, "application/vnd.android.package-archive")!
            .AddFlags(ActivityFlags.GrantReadUriPermission));
    }
}
