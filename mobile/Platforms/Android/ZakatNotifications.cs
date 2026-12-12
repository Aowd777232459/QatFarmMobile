using Android.App;
using Android.Content;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using SQLite;
using Application=Android.App.Application;

namespace QatFarm.Mobile.Services;

public sealed class PostNotificationsPermission : Permissions.BasePlatformPermission
{
    public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
        [("android.permission.POST_NOTIFICATIONS",true)];
}

// Inexact alarms need no special exact-alarm permission and are rescheduled after reboot.
public static class ZakatNotifications
{
    private const string Key="Awad.Zakat.Days", Channel="awad-zakat";
    private const int Id=4201;
    public static int Days=>Preferences.Default.Get(Key,0);
    public static async Task ConfigureAsync(int days)
    {
        if(days is not (0 or 1 or 7 or 30))throw new ArgumentOutOfRangeException(nameof(days));
        if(days!=0 && OperatingSystem.IsAndroidVersionAtLeast(33) &&
            await Permissions.RequestAsync<PostNotificationsPermission>()!=PermissionStatus.Granted)
            throw new InvalidOperationException("فعّل إشعارات عواد سوفت من إعدادات الجهاز.");
        Schedule(days);
        Preferences.Default.Set(Key,days);
        if(days!=0)await NotifyAsync();
    }

    public static void Schedule(int days)
    {
        var context=Application.Context;
        var alarms=(AlarmManager)context.GetSystemService(Context.AlarmService)!;
        var action=PendingIntent.GetBroadcast(context,Id,new Intent(context,typeof(ZakatReceiver)),
            PendingIntentFlags.UpdateCurrent|PendingIntentFlags.Immutable)!;
        alarms.Cancel(action);
        if(days==0){Clear();return;}
        var next=new DateTimeOffset(DateTime.Today.AddDays(days).AddHours(9));
        alarms.SetInexactRepeating(AlarmType.RtcWakeup,next.ToUnixTimeMilliseconds(),days*86_400_000L,action);
    }
    public static void Clear()=>((NotificationManager)Application.Context.GetSystemService(Context.NotificationService)!).Cancel(Id);

    public static async Task NotifyAsync()
    {
        if(Days==0)return;
        if(OperatingSystem.IsAndroidVersionAtLeast(33) &&
           await Permissions.CheckStatusAsync<PostNotificationsPermission>()!=PermissionStatus.Granted)return;
        // Do not initialize or migrate a closed app's database from a broadcast.
        var path=Path.Combine(FileSystem.AppDataDirectory,"QatFarmMobile.db3");
        if(!File.Exists(path))return;
        var count=await Task.Run(()=>{
            using var db=new SQLiteConnection(path,SQLiteOpenFlags.ReadOnly|SQLiteOpenFlags.FullMutex);
            return db.ExecuteScalar<int>("SELECT COUNT(*) FROM SalesInvoices WHERE IsDeleted=0 AND Status=1 AND ZakatStatus=0 AND ZakatAmount>0");
        });
        if(count==0){Clear();return;}
        var context=Application.Context;
        var manager=(NotificationManager)context.GetSystemService(Context.NotificationService)!;
        if(OperatingSystem.IsAndroidVersionAtLeast(26))
            manager.CreateNotificationChannel(new NotificationChannel(Channel,"تذكير الزكاة",NotificationImportance.Default));
        var open=PendingIntent.GetActivity(context,Id,new Intent(context,typeof(MainActivity)),PendingIntentFlags.Immutable|PendingIntentFlags.UpdateCurrent);
        var builder=OperatingSystem.IsAndroidVersionAtLeast(26)?new Notification.Builder(context,Channel):new Notification.Builder(context);
        builder.SetContentTitle("عواد سوفت · زكاة معلّقة");
        builder.SetContentText("راجع فواتير الزكاة في التطبيق · "+count);
        builder.SetSmallIcon(Android.Resource.Drawable.IcDialogAlert);
        builder.SetAutoCancel(true);
        builder.SetContentIntent(open);
        manager.Notify(Id,builder.Build());
    }
}

[BroadcastReceiver(Enabled=true,Exported=false)]
[IntentFilter(new[]{Intent.ActionBootCompleted,Intent.ActionMyPackageReplaced})]
public sealed class ZakatReceiver : BroadcastReceiver
{
    public override async void OnReceive(Context? context,Intent? intent)
    {
        var pending=GoAsync();
        try
        {
            if(intent?.Action is Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced)
                ZakatNotifications.Schedule(ZakatNotifications.Days);
            else await ZakatNotifications.NotifyAsync();
        }
        catch(Exception ex){Android.Util.Log.Warn("AwadSoft",ex.GetType().Name);}
        finally{pending?.Finish();}
    }
}
