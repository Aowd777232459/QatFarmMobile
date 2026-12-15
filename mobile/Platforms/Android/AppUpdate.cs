using Android.Content;
using Android.Content.PM;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using System.Security.Cryptography;
using QatFarm.Mobile.Data;
using Application = Android.App.Application;
using FileProvider = AndroidX.Core.Content.FileProvider;

namespace QatFarm.Mobile.Services;

public sealed class AppUpdate(UpdateFeed feed, MobileDb db, AppSession session)
{
    public static string Version => AppInfo.Current.VersionString;
    public static long Build => long.Parse(AppInfo.Current.BuildString, System.Globalization.CultureInfo.InvariantCulture);
    private static string Folder => Path.Combine(FileSystem.CacheDirectory, "awad-update");
    private static PackageManager Manager => Application.Context.PackageManager!;
    public static bool CanInstall => !OperatingSystem.IsAndroidVersionAtLeast(26) || Manager.CanRequestPackageInstalls();

    public async Task<AppRelease?> CheckAsync(CancellationToken token)
    {
        if (!session.IsAdmin) throw new UnauthorizedAccessException();
        return await feed.CheckAsync(Build, token);
    }

    public static void OpenPermission()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var activity = Platform.CurrentActivity ?? throw new InvalidOperationException();
        var settings = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources,
            Android.Net.Uri.Parse("package:" + AppRelease.Package));
        activity.StartActivity(settings);
    }

    private static void VerifyArchive(string path, AppRelease release)
    {
        // Android parses and verifies the APK signatures. Compare the current signer,
        // not just a certificate in the signing history or the name shown by the APK.
#pragma warning disable CS0618, CA1422
        var flags = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures;
        using var info = Manager.GetPackageArchiveInfo(path, flags) ?? throw new InvalidDataException();
        var signers = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? info.SigningInfo?.GetApkContentsSigners() : info.Signatures;
        var code = OperatingSystem.IsAndroidVersionAtLeast(28) ? info.LongVersionCode : info.VersionCode;
#pragma warning restore CS0618, CA1422
        if (signers is not { Count: 1 } || signers[0].ToByteArray() is not byte[] certificate)
            throw new InvalidDataException();
        release.CheckIdentity(info.PackageName, code, info.VersionName,
            Convert.ToHexString(SHA256.HashData(certificate)), Build);
    }

    public async Task<bool> InstallAsync(AppRelease release, IProgress<int> progress, CancellationToken token)
    {
        if (!session.IsAdmin) throw new UnauthorizedAccessException();
        var path = await feed.DownloadAsync(release, Build, Folder, progress, token);
        await Task.Run(() => VerifyArchive(path, release), token);
        token.ThrowIfCancellationRequested();
        if (!CanInstall) return false;
        try { await db.SaveBeforeUpdateAsync(session); }
        catch (Exception e) { throw new InvalidOperationException("تعذّر حفظ نقطة الاستعادة. افحص سلامة البيانات والمساحة المتاحة ثم أعد المحاولة.", e); }
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!session.IsAdmin) throw new UnauthorizedAccessException();
            var activity = Platform.CurrentActivity ?? throw new InvalidOperationException();
            using var file = new Java.IO.File(path);
            var uri = FileProvider.GetUriForFile(activity, AppRelease.Package + ".fileProvider", file);
            using var installer = new Intent(Intent.ActionView);
            installer.SetDataAndType(uri, "application/vnd.android.package-archive");
            installer.AddFlags(ActivityFlags.GrantReadUriPermission);
            activity.StartActivity(installer);
        });
        return true;
    }
}
