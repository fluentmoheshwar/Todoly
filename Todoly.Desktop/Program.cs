using System;
using Avalonia;
using Avalonia.Dialogs;
using Avalonia.Media;
using ReactiveUI.Avalonia;
using Todoly;

namespace Todoly.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        App.StartWithSystemChanged = DesktopStartupService.SetEnabled;
        LinuxDesktopIntegration.EnsureInstalled();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .UseReactiveUI(_ => { })
            .LogToTrace();

        if (OperatingSystem.IsLinux())
        {
            // GNOME on Wayland matches the dock/top-bar icon by the desktop file id.
            builder = builder.With(new X11PlatformOptions
            {
                WmClass = LinuxDesktopIntegration.WindowClass
            });
        }

        if (OperatingSystem.IsWindows())
        {
            // WinUI 3 uses Segoe UI Variable on Windows 11; keep Inter as the cross-platform fallback.
            builder = builder.With(new FontManagerOptions
            {
                DefaultFamilyName = "Segoe UI Variable Text, Segoe UI, Inter"
            });
        }

        return builder;
    }
}
