// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;
using Tmds.DBus.Protocol;

namespace DADrive.App.Tests;

public sealed class BackgroundTrayTests
{
    [Fact]
    public async Task Menu_requests_reach_the_window_after_tray_startup_and_while_it_is_open()
    {
        var runtime = Directory.CreateTempSubdirectory("dad-tray-");
        try
        {
            await using var tray = await DesktopInstance.StartAsync(runtime.FullName, true, new());
            Assert.NotNull(tray);
            Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, true, new()));
            Assert.False(tray.OpenRequested.IsCompleted);

            var copy = new WindowRequest("/files/tile.png", true, true);
            Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, false, copy));
            await tray.OpenRequested.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var requests = new List<WindowRequest>();
            tray.OnWindowReady(requests.Add);
            Assert.Equal([copy], requests);
            Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, false, new()));
            Assert.Equal([copy, new WindowRequest()], requests);
            Assert.False(tray.CloseUnlessRequested());
        }
        finally
        {
            runtime.Delete(true);
        }
    }

    [Fact]
    public void Notifications_are_remembered_across_a_window_handoff()
    {
        var state = FakeService.SignedOut() with { Reminder = "Check your sync folders." };
        var messages = new List<string>();
        Task Notify(string summary, string body) { messages.Add(body); return Task.CompletedTask; }
        var window = new DesktopNotices();
        window.Update(state, Notify, Notify);
        var tray = new DesktopNotices();
        tray.Restore(window.Export());
        tray.Update(state, Notify, Notify);
        Assert.Equal([state.Reminder], messages);
        tray.Update(state with { Reminder = null }, Notify, Notify);
        tray.Update(state, Notify, Notify);
        Assert.Equal([state.Reminder, state.Reminder], messages);
    }

    [Fact]
    public async Task A_panel_can_read_the_tray_status_open_the_window_and_request_quit_confirmation()
    {
        using var daemon = Process.Start(new ProcessStartInfo("dbus-daemon", ["--session", "--nofork", "--nopidfile", "--print-address=1"])
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        try
        {
            var address = await daemon.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
            using var panel = new Connection(address!);
            await panel.ConnectAsync();
            var watcher = new Watcher();
            panel.AddMethodHandler(watcher);
            await panel.CallMethodAsync(RequestName(panel));
            var actions = new List<bool>();
            using var tray = await StatusNotifier.RegisterAsync(quit => { lock (actions) actions.Add(quit); }, address);
            var (owner, path) = await watcher.Item.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            tray.Update("Up to date");
            var layout = await panel.CallMethodAsync(MenuLayout(panel, owner), ReadMenu);
            Assert.Equal(["Up to date", "Open DA Drive", "Quit DA Drive…"], layout);

            await panel.CallMethodAsync(Activate(panel, owner, path));
            await panel.CallMethodAsync(ClickQuit(panel, owner));
            // A second round trip runs after both callbacks on the D-Bus receiver.
            await panel.CallMethodAsync(MenuLayout(panel, owner));
            lock (actions) Assert.Equal([false, true], actions);
        }
        finally
        {
            daemon.Kill();
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    private sealed class Watcher : IMethodHandler
    {
        public string Path => "/StatusNotifierWatcher";
        public TaskCompletionSource<(string, string)> Item { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RunMethodHandlerSynchronously(Message message) => true;
        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var reader = context.Request.GetBodyReader();
            Item.TrySetResult((context.Request.SenderAsString!, reader.ReadString()));
            using var reply = context.CreateReplyWriter("");
            context.Reply(reply.CreateMessage());
            return ValueTask.CompletedTask;
        }
    }

    private static MessageBuffer RequestName(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", "su");
        writer.WriteString(StatusNotifier.Watcher);
        writer.WriteUInt32(0);
        return writer.CreateMessage();
    }

    private static MessageBuffer MenuLayout(Connection connection, string owner)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(owner, "/Menu", StatusNotifier.Menu, "GetLayout", "iias");
        writer.WriteInt32(0);
        writer.WriteInt32(-1);
        writer.WriteArray(Array.Empty<string>());
        return writer.CreateMessage();
    }

    private static string[] ReadMenu(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.ReadUInt32();
        reader.AlignStruct();
        reader.ReadInt32();
        reader.ReadDictionaryOfStringToVariantValue();
        return reader.ReadArrayOfVariantValue().Select(node => node.GetItem(1).GetDictionary<string, VariantValue>()["label"].GetString()).ToArray();
    }

    private static MessageBuffer Activate(Connection connection, string owner, string path)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(owner, path, StatusNotifier.Item, "Activate", "ii");
        writer.WriteInt32(0);
        writer.WriteInt32(0);
        return writer.CreateMessage();
    }

    private static MessageBuffer ClickQuit(Connection connection, string owner)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(owner, "/Menu", StatusNotifier.Menu, "Event", "isvu");
        writer.WriteInt32(3);
        writer.WriteString("clicked");
        writer.WriteVariantInt32(0);
        writer.WriteUInt32(0);
        return writer.CreateMessage();
    }
}
