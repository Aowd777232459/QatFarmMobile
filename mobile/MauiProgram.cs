using Microsoft.Extensions.Logging;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Services;

namespace QatFarm.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        builder.Services.AddMauiBlazorWebView();
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif
        builder.Services.AddSingleton<MobileDb>();
        builder.Services.AddSingleton<Appearance>();
        builder.Services.AddSingleton<AppSession>();
        builder.Services.AddSingleton<QatFarmService>();
        builder.Services.AddSingleton<MobilePdfService>();
        builder.Services.AddSingleton<BackupService>();
        builder.Services.AddSingleton(_ => new UpdateFeed(new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false
        })));
        builder.Services.AddSingleton<AppUpdate>();
        return builder.Build();
    }
}
