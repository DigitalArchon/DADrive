// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;
using DADrive.Ipc;
using Tmds.DBus.Protocol;

namespace DADrive.App.Tests;

/// <summary>
/// What is said on the desktop when something is shared with the user (review of 10 December): once each, across starts
/// of the app too; not again after one empty answer; not of what the app shows already; not at all with it turned off;
/// and the notice opens Shared with me when it is clicked.
/// </summary>
public sealed class DesktopNoticesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dadrive-notices-").FullName;
    private readonly List<(string Summary, string Body)> _said = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private Task Notify(string summary, string body)
    {
        lock (_said)
        {
            _said.Add((summary, body));
        }

        return Task.CompletedTask;
    }

    private static ServiceState Looked(int look, params InvitationNoticeInfo[] invitations) =>
        FakeService.SignedOut() with { Invitations = invitations, InvitationsLooked = look };

    private static InvitationNoticeInfo Invitation(string id, bool readable = true) => new(id, "friend@proton.me", IsFolder: true, Verified: true, readable);

    [Fact]
    public async Task An_invitation_said_is_not_said_again_when_the_app_starts_again()
    {
        var file = Path.Combine(_folder, "state", "dadrive", "invitations-said");
        var first = new DesktopNotices(file);
        first.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        Assert.Single(_said);

        // Kept off the caller's thread: waited for here.
        var waited = Stopwatch.StartNew();
        while (!File.Exists(file) || File.ReadAllLines(file).Length != 1)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "the invitation said was not kept");
            await Task.Delay(10, Ct);
        }

        Assert.DoesNotContain("inv-1", await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        // The app started again: the invitation still waiting is not said again; a new one is.
        var again = new DesktopNotices(file);
        again.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        Assert.Single(_said);
        again.Update(Looked(2, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Equal(2, _said.Count);
    }

    [Fact]
    public void One_empty_answer_does_not_have_every_invitation_said_again_and_one_gone_for_a_few_looks_is_forgotten()
    {
        var notices = new DesktopNotices();
        notices.Update(Looked(1, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Equal(2, _said.Count);

        // One look finds none (a server that did not answer properly), the next finds them again: nothing is said.
        notices.Update(Looked(2), Notify, Notify);
        notices.Update(Looked(3, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Equal(2, _said.Count);

        // The same state again and again is not a look: not counted as one.
        for (var i = 0; i < 5; i++)
        {
            notices.Update(Looked(3, Invitation("inv-1")), Notify, Notify);
        }

        // Missing from two looks in a row, it is forgotten, and said again if it comes back.
        notices.Update(Looked(4, Invitation("inv-1")), Notify, Notify);
        notices.Update(Looked(5, Invitation("inv-1")), Notify, Notify);
        notices.Update(Looked(6, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Equal(3, _said.Count);
    }

    [Fact]
    public void A_list_cut_at_its_length_forgets_nothing_and_says_there_may_be_more()
    {
        var notices = new DesktopNotices();
        var first = Enumerable.Range(0, ServiceState.ListedAtMost).Select(i => Invitation($"inv-{i}")).ToArray();
        notices.Update(Looked(1, first), Notify, Notify);
        Assert.StartsWith("100 or more items were shared with you.", Assert.Single(_said).Body, StringComparison.Ordinal);

        // More than the list holds, in another order: those it shows now are not all said again, nor are the first
        // ones when they come back into it.
        var other = Enumerable.Range(50, ServiceState.ListedAtMost).Select(i => Invitation($"inv-{i}")).ToArray();
        notices.Update(Looked(2, other), Notify, Notify);
        notices.Update(Looked(3, other), Notify, Notify);
        Assert.StartsWith("50 or more items were shared with you.", _said[1].Body, StringComparison.Ordinal);
        notices.Update(Looked(4, first), Notify, Notify);
        Assert.Equal(2, _said.Count);

        // A list not cut says how many there are.
        notices.Update(Looked(5, [.. Enumerable.Range(200, 5).Select(i => Invitation($"inv-{i}"))]), Notify, Notify);
        Assert.StartsWith("5 items were shared with you.", _said[2].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invitation_that_cannot_be_read_is_said_to_be_one_that_can_only_be_declined()
    {
        var notices = new DesktopNotices();
        notices.Update(Looked(1, new InvitationNoticeInfo("inv-1", string.Empty, false, false, Readable: false)), Notify, Notify);
        var said = Assert.Single(_said).Body;
        Assert.StartsWith("Someone shared something with you that cannot be read here", said, StringComparison.Ordinal);
        Assert.Contains("can only be declined", said, StringComparison.Ordinal);
        Assert.DoesNotContain("shared a f", said, StringComparison.Ordinal);
        Assert.DoesNotContain("Accept", said, StringComparison.Ordinal);
    }

    [Fact]
    public void With_the_notice_turned_off_nothing_is_said_and_what_waited_meanwhile_is_not_said_when_it_is_turned_on()
    {
        var notices = new DesktopNotices();
        var off = Looked(1, Invitation("inv-1"));
        off = off with { Settings = off.Settings with { InvitationNotices = false } };
        notices.Update(off, Notify, Notify);
        Assert.Empty(_said);

        notices.Update(Looked(2, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Equal("friend@proton.me shared a folder with you. Accept or decline it in DA Drive, on the Drive page, under Shared with me.", Assert.Single(_said).Body);
    }

    [Fact]
    public void An_invitation_shown_in_the_app_is_not_said_on_the_desktop()
    {
        var notices = new DesktopNotices();
        notices.Seen(["inv-1"]);
        notices.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        Assert.Empty(_said);
    }

    [Fact]
    public Task An_invitation_listed_on_the_Drive_page_is_not_said_on_the_desktop() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Invitations.Add(new InvitationInfo("invitation-1", "friend@proton.me", "Holiday 2026", true, false, FakeService.Now, Verified: true, Token: "token-1"));
        var (_, model) = Headless.Open(service, notify: Notify);
        model.SelectedPage = model.Drive;
        await model.Drive.ShownAsync();
        await model.Drive.ShowSharedCommand.ExecuteAsync(null);
        Assert.Single(model.Drive.Invitations);

        // The service's look finds it, and another that is not listed in the app yet: only that one is said.
        service.Set(FakeService.Busy() with { Invitations = [new("invitation-1", "friend@proton.me", true, true), new("invitation-2", "friend@proton.me", false, true)], InvitationsLooked = 1 });
        Assert.Equal("friend@proton.me shared a file with you. Accept or decline it in DA Drive, on the Drive page, under Shared with me.", Assert.Single(_said).Body);
    });

    [Fact]
    public Task A_click_on_the_notice_opens_the_Drive_page_at_Shared_with_me() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (_, model) = Headless.Open(service);
        Assert.NotSame(model.Drive, model.SelectedPage);

        await model.ShowSharedWithMeAsync();
        Assert.Same(model.Drive, model.SelectedPage);
        Assert.True(model.Drive.InSharedTop);
    });

    [Fact]
    public async Task A_notice_that_something_was_shared_names_the_app_and_calls_back_when_it_is_clicked()
    {
        using var daemon = Process.Start(new ProcessStartInfo("dbus-daemon", ["--session", "--nofork", "--nopidfile", "--print-address=1"])
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        try
        {
            var address = await daemon.StandardOutput.ReadLineAsync(Ct);
            using var desktop = new Connection(address!);
            await desktop.ConnectAsync();
            var server = new NotificationServer();
            desktop.AddMethodHandler(server);
            await desktop.CallMethodAsync(RequestName(desktop));

            var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clicks = 0;
            var notices = new ClickableNotices(() => address);
            await notices.NotifyAsync("DA Drive: shared with you", "friend@proton.me shared a folder with you.", () =>
            {
                Interlocked.Increment(ref clicks);
                clicked.TrySetResult();
            });
            var (id, actions, entry) = await server.Notified.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal("default", actions[0]);
            Assert.Equal("dadrive", entry);

            // Another application's notification clicked is not this one: the signal goes to everyone. Signals from one
            // sender come in the order sent, so the other's has been seen once this one's is.
            desktop.TrySendMessage(Invoked(desktop, id + 1, "default"));
            desktop.TrySendMessage(Invoked(desktop, id, "default"));
            await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal(1, Volatile.Read(ref clicks));
        }
        finally
        {
            daemon.Kill();
            await daemon.WaitForExitAsync(Ct);
        }
    }

    /// <summary>The desktop's notification server, as far as a notice needs it: it says what it was asked to show.</summary>
    private sealed class NotificationServer : IMethodHandler
    {
        public string Path => "/org/freedesktop/Notifications";

        public TaskCompletionSource<(uint Id, string[] Actions, string? DesktopEntry)> Notified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RunMethodHandlerSynchronously(Message message) => true;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.MemberAsString == "GetCapabilities")
            {
                using var capabilities = context.CreateReplyWriter("as");
                var array = capabilities.WriteArrayStart(DBusType.String);
                capabilities.WriteString("body");
                capabilities.WriteString("actions");
                capabilities.WriteArrayEnd(array);
                context.Reply(capabilities.CreateMessage());

                return ValueTask.CompletedTask;
            }

            var reader = context.Request.GetBodyReader();
            reader.ReadString();
            reader.ReadUInt32();
            reader.ReadString();
            reader.ReadString();
            reader.ReadString();
            var actions = reader.ReadArrayOfString();
            string? entry = null;
            var hints = reader.ReadDictionaryStart();
            while (reader.HasNext(hints))
            {
                var key = reader.ReadString();
                var value = reader.ReadVariantValue();
                if (key == "desktop-entry")
                {
                    entry = value.GetString();
                }
            }

            Notified.TrySetResult((41, actions, entry));
            using var reply = context.CreateReplyWriter("u");
            reply.WriteUInt32(41);
            context.Reply(reply.CreateMessage());

            return ValueTask.CompletedTask;
        }
    }

    private static MessageBuffer RequestName(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", "su");
        writer.WriteString("org.freedesktop.Notifications");
        writer.WriteUInt32(0);

        return writer.CreateMessage();
    }

    private static MessageBuffer Invoked(Connection connection, uint id, string action)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteSignalHeader(null, "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "ActionInvoked", "us");
        writer.WriteUInt32(id);
        writer.WriteString(action);

        return writer.CreateMessage();
    }
}
