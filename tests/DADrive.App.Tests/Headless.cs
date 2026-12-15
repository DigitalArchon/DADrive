// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using DADrive.App.ViewModels;
using DADrive.App.Views;

namespace DADrive.App.Tests;

/// <summary>Runs the app's real windows without a display, drawn by Skia as on screen, so they can be checked and photographed.</summary>
public static class Headless
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(StartSession);

    /// <summary>Where the screenshots go: DADRIVE_SCREENSHOTS, or a folder beside the tests.</summary>
    public static string ScreenshotDirectory { get; } =
        Environment.GetEnvironmentVariable("DADRIVE_SCREENSHOTS") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "screenshots");

    /// <summary>
    /// Starts the session and waits until its font list is ready: the first window made straight after startup
    /// otherwise finds no system fonts registered yet.
    /// </summary>
    private static HeadlessUnitTestSession StartSession()
    {
        // One application for all the tests, as in the real app. (Recreated for each test, Avalonia keeps its font
        // manager from the first one, whose system font list is gone with that application.)
        var session = HeadlessUnitTestSession.StartNew(typeof(Headless), AvaloniaTestIsolationLevel.PerAssembly);
        var ready = session.Dispatch(
            async () =>
            {
                for (var attempt = 0; attempt < 200; attempt++)
                {
                    try
                    {
                        _ = Avalonia.Media.FontManager.Current.SystemFonts;

                        return true;
                    }
                    catch (KeyNotFoundException)
                    {
                        await Task.Delay(50);
                    }
                }

                return false;
            },
            CancellationToken.None);

        if (!ready.Result)
        {
            throw new InvalidOperationException("The headless session's fonts never became ready");
        }

        return session;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>
    /// Runs a test body on the app's UI thread and waits for all of it. (The session hands back a task for the
    /// task the body returns; awaiting only the outer one would end the test at the body's first await, unchecked.)
    /// </summary>
    public static async Task RunAsync(Func<Task> action)
    {
        var body = await Session.Value.Dispatch(action, TestContext.Current.CancellationToken);

        // The body goes on, after an await of work done elsewhere, only when the UI thread next runs what was posted
        // to it; the session does that only when asked. Without this, a test that waited for such work ran on only
        // while other tests happened to ask, and alone it never ended (the settings switches' tests).
        while (!body.IsCompleted)
        {
            await Session.Value.Dispatch(() => Dispatcher.UIThread.RunJobs(), TestContext.Current.CancellationToken);
            await Task.WhenAny(body, Task.Delay(5, TestContext.Current.CancellationToken));
        }

        await body;
    }

    internal static (MainWindow Window, MainWindowViewModel Model) Open(DADrive.App.Services.IServiceClient service, ThemeVariant? theme = null, Func<string, string, Task>? notify = null)
    {
        Application.Current!.RequestedThemeVariant = theme ?? ThemeVariant.Light;
        var model = new MainWindowViewModel(service, () => { }, notify);
        var window = new MainWindow { DataContext = model, Width = 1040, Height = 700 };
        window.Show();
        Settle();

        return (window, model);
    }

    /// <summary>Lets layout, bindings and pending work catch up.</summary>
    public static void Settle()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    public static string Screenshot(Avalonia.Controls.Window window, string name)
    {
        Settle();
        Directory.CreateDirectory(ScreenshotDirectory);
        var path = Path.Combine(ScreenshotDirectory, name + ".png");
        using WriteableBitmap? frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(path);

        return path;
    }
}
