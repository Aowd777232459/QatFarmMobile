using Android.App;
using Android.Content;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using SQLite;
using System.Globalization;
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
    private const string Key="Awad.Zakat.Days", NextKey="Awad.Zakat.NextDate", Channel="awad-zakat";
    private const int Id=4201;
    public static int Days
    {
        get
        {
            var days=Preferences.Default.Get(Key,0);
            return ZakatSchedule.IsInterval(days)?days:0;
        }
    }
    public static async Task ConfigureAsync(int days)
    {
        if(days is not (0 or 1 or 7 or 30))throw new ArgumentOutOfRangeException(nameof(days));
        if(days!=0 && OperatingSystem.IsAndroidVersionAtLeast(33) &&
            await Permissions.RequestAsync<PostNotificationsPermission>()!=PermissionStatus.Granted)
            throw new InvalidOperationException("فعّل إشعارات عواد سوفت من إعدادات الجهاز.");
        if(days!=0)
        {
            var manager=(NotificationManager)Application.Context.GetSystemService(Context.NotificationService)!;
            if(!manager.AreNotificationsEnabled())
                throw new InvalidOperationException("فعّل إشعارات عواد سوفت من إعدادات الجهاز.");
            if(OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                manager.CreateNotificationChannel(new NotificationChannel(Channel,"تذكير الزكاة",NotificationImportance.Default));
                if(manager.GetNotificationChannel(Channel)?.Importance==NotificationImportance.None)
                    throw new InvalidOperationException("فعّل قناة تذكير الزكاة من إعدادات إشعارات الجهاز.");
            }
        }
        Schedule(days,true);
        Preferences.Default.Set(Key,days);
        if(days!=0)await NotifyAsync();
    }

    public static void Schedule(int days,bool reset=false)
    {
        if(days!=0 && !ZakatSchedule.IsInterval(days))throw new ArgumentOutOfRangeException(nameof(days));
        var context=Application.Context;
        var alarms=(AlarmManager)context.GetSystemService(Context.AlarmService)!;
        var action=PendingIntent.GetBroadcast(context,Id,new Intent(context,typeof(ZakatReceiver)),
            PendingIntentFlags.UpdateCurrent|PendingIntentFlags.Immutable)!;
        alarms.Cancel(action);
        if(days==0){Preferences.Default.Remove(NextKey);Clear();return;}
        var next=ReadDue(days,reset);
        Preferences.Default.Set(NextKey,next.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
        // An overdue alarm is delivered shortly after boot, then returns to its
        // original calendar cadence. Inexact alarms need no exact-alarm grant.
        var when=new DateTimeOffset(next).ToUnixTimeMilliseconds();
        when=Math.Max(when,DateTimeOffset.Now.AddMinutes(1).ToUnixTimeMilliseconds());
        alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup,when,action);
    }

    private static DateTime ReadDue(int days,bool reset=false)
    {
        if(!reset && DateTime.TryParseExact(Preferences.Default.Get(NextKey,""),"yyyy-MM-dd",
            CultureInfo.InvariantCulture,DateTimeStyles.None,out var date) && date>=new DateTime(2000,1,1) && date<=DateTime.Today.AddYears(1))
            return date.AddHours(9);
        return ZakatSchedule.First(DateTime.Now,days);
    }

    public static void ScheduleFollowing()
    {
        var days=Days;
        if(days==0){Schedule(0);return;}
        var next=ZakatSchedule.Following(ReadDue(days),DateTime.Now,days);
        Preferences.Default.Set(NextKey,next.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
        Schedule(days);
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
[IntentFilter(new[]{Intent.ActionBootCompleted,Intent.ActionMyPackageReplaced,Intent.ActionTimezoneChanged,Intent.ActionTimeChanged})]
public sealed class ZakatReceiver : BroadcastReceiver
{
    public override async void OnReceive(Context? context,Intent? intent)
    {
        var pending=GoAsync();
        try
        {
            if(intent?.Action is Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced or Intent.ActionTimezoneChanged or Intent.ActionTimeChanged)
                ZakatNotifications.Schedule(ZakatNotifications.Days);
            else
            {
                try {await ZakatNotifications.NotifyAsync();}
                finally {ZakatNotifications.ScheduleFollowing();}
            }
        }
        catch(Exception ex){Android.Util.Log.Warn("AwadSoft",ex.GetType().Name);}
        finally{pending?.Finish();}
    }
}
