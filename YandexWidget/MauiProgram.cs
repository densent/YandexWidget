using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;
using YandexWidget.Platforms.Windows;
using YandexWidget.Services;
using YandexWidget.ViewModels;

namespace YandexWidget;

public static class MauiProgram
{
    /// <summary>Resolved after the MauiApp is built; used by the Windows taskbar host.</summary>
    internal static IServiceProvider? Services { get; private set; }

    public static MauiApp CreateMauiApp()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WidgetLog.Error("AppDomain.UnhandledException", e.ExceptionObject as Exception ?? new Exception("Unknown unhandled exception"));
        TaskScheduler.UnobservedTaskException += (_, e) =>
            WidgetLog.Error("TaskScheduler.UnobservedTaskException", e.Exception);

        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

#if DEBUG
        builder.Logging.AddDebug();
#endif

        builder.Services.AddSingleton<YandexMusicService>();
        builder.Services.AddSingleton<WidgetViewModel>();
        builder.Services.AddSingleton<MainPage>();

        builder.ConfigureLifecycleEvents(events =>
        {
            events.AddWindows(windows =>
            {
                windows.OnWindowCreated(window => TaskbarWindowController.Initialize(window));
            });
        });

        var app = builder.Build();
        Services = app.Services;
        return app;
    }
}
