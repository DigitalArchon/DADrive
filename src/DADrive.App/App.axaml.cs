// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DADrive.App.Services;
using DADrive.App.ViewModels;
using DADrive.App.Views;
using DADrive.Ipc;

namespace DADrive.App;

public sealed class App : Application
{
    /// <summary>Set before startup in tests and screenshots, to show the app with a stand-in for the service.</summary>
    internal static IServiceClient? ServiceOverride { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            IServiceClient service = ServiceOverride ?? new ServiceConnection(SocketPath(), ServiceConnection.FindDaemon());

            // Closing the window ends the app, not syncing: the service carries on in the background.
            var window = new MainWindow { DataContext = new MainWindowViewModel(service, () => desktop.Shutdown()) };
            desktop.MainWindow = window;

            _ = service.ConnectAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Where the service listens; the same rule as the service uses.</summary>
    private static string SocketPath()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtime) || !Path.IsPathRooted(runtime))
        {
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrEmpty(dataHome) || !Path.IsPathRooted(dataHome))
            {
                dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            }

            return Path.Combine(dataHome, AppFolders.Name, "run", "daemon.sock");
        }

        return Path.Combine(runtime, AppFolders.Name, "daemon.sock");
    }
}
