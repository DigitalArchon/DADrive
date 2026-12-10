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

    /// <summary>The notices that keep what they said in a file of this test's folder.</summary>
    private readonly List<DesktopNotices> _kept = [];

    private DesktopNotices Kept(DesktopNotices notices)
    {
        _kept.Add(notices);

        return notices;
    }

    public void Dispose()
    {
        // The file is written off the caller's thread: the folder is removed once the writes started have ended (removed
        // while one was under way, the removal failed with "Directory not empty", once in a lab run).
        foreach (var notices in _kept)
        {
            for (var writing = notices.Writing; !writing.IsCompleted || !ReferenceEquals(writing, notices.Writing); writing = notices.Writing)
            {
                Assert.True(writing.Wait(TimeSpan.FromSeconds(30)), "a write of the invitations said did not end");
            }
        }

        Directory.Delete(_folder, recursive: true);
    }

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
        var first = Kept(new DesktopNotices(file));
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
        var again = Kept(new DesktopNotices(file));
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

        // The state with it reached the app while the page was still asking for the rest of what it shows, as it does
        // with the real service: it was said then, though the user was about to see it in the window (second review of
        // 10 December; the stand-in sent no state when it listed, and this test passed all the same).
        Assert.Empty(_said);

        // The service's regular look finds it again, and another that is not listed in the app yet: only that one is said.
        service.Set(FakeService.Busy() with { Invitations = [new("invitation-1", "friend@proton.me", true, true, Listed: true), new("invitation-2", "friend@proton.me", false, true)], InvitationsLooked = 2 });
        Assert.Equal("friend@proton.me shared a file with you. Accept or decline it in DA Drive, on the Drive page, under Shared with me.", Assert.Single(_said).Body);
    });

    [Fact]
    public void An_invitation_the_Drive_pages_list_was_given_is_taken_as_said_and_kept_as_such()
    {
        // In the tray too, which has no window: what the window listed before it went there is not said from there.
        var notices = new DesktopNotices();
        notices.Update(Looked(1, Invitation("inv-1") with { Listed = true }, Invitation("inv-2")), Notify, Notify);
        Assert.Equal("friend@proton.me shared a folder with you. Accept or decline it in DA Drive, on the Drive page, under Shared with me.", Assert.Single(_said).Body);

        // Found by a later look as any other: still not said.
        notices.Update(Looked(2, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Single(_said);
    }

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

    // --- Remembered as said only once the desktop took the notice (second review of 10 December)

    /// <summary>What is kept of an invitation's ID, as <see cref="DesktopNotices"/> makes it.</summary>
    private static string Kept(string id) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)).AsSpan(0, 8));

    private async Task<string[]> KeptInAsync(string file, int lines)
    {
        // Kept off the caller's thread: waited for here.
        var waited = Stopwatch.StartNew();
        while (!File.Exists(file) || File.ReadAllLines(file).Length != lines)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), $"the file of invitations said did not come to hold {lines}");
            await Task.Delay(10, Ct);
        }

        return File.ReadAllLines(file);
    }

    [Fact]
    public async Task An_invitation_is_kept_as_said_only_once_the_desktop_has_taken_its_notice_and_is_tried_again_at_the_next_look()
    {
        // It was remembered, and kept across starts, before its notice was sent: one the desktop did not take (no
        // notification service at that moment, or none that answered in time) was never said, also not after a restart.
        var file = Path.Combine(_folder, "state", "dadrive", "invitations-said");
        var taken = false;
        var asked = 0;
        var notices = new DesktopNotices(file)
        {
            SayShared = (_, _) =>
            {
                asked++;

                return Task.FromResult(taken);
            },
        };
        _kept.Add(notices);
        notices.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(1, asked);

        // The same look comes with every state (several a second while syncing): not tried again for each.
        for (var i = 0; i < 5; i++)
        {
            notices.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        }

        Assert.Equal(1, asked);

        // Not kept: something that is kept after it shows what the file holds, and the app started again says it.
        notices.Seen(["seen-in-the-window"]);
        Assert.Equal([Kept("seen-in-the-window")], await KeptInAsync(file, 1));
        Kept(new DesktopNotices(file)).Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        Assert.Single(_said);

        // The next look tries again; the desktop takes it now, and it is kept and not said any more.
        taken = true;
        notices.Update(Looked(2, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(2, asked);
        Assert.Contains(Kept("inv-1"), await KeptInAsync(file, 2));
        notices.Update(Looked(3, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(2, asked);
        Kept(new DesktopNotices(file)).Update(Looked(3, Invitation("inv-1")), Notify, Notify);
        Assert.Single(_said);
    }

    [Fact]
    public async Task A_notice_the_desktop_has_not_answered_yet_is_not_sent_a_second_time()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var notices = new DesktopNotices
        {
            SayShared = (_, _) =>
            {
                asked++;

                return answer.Task;
            },
        };

        // Nothing waits for the desktop here: the states go on coming, and a look with them.
        notices.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        notices.Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        notices.Update(Looked(2, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(1, asked);
        Assert.DoesNotContain(Kept("inv-1"), notices.Export(), StringComparison.Ordinal);

        // Taken: remembered from then on (recorded off this thread: waited for).
        answer.SetResult(true);
        var waited = Stopwatch.StartNew();
        while (!notices.Export().Contains(Kept("inv-1"), StringComparison.Ordinal))
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "the invitation was not remembered once its notice was taken");
            await Task.Delay(10, Ct);
        }

        notices.Update(Looked(3, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void A_desktop_that_takes_no_notice_is_asked_at_most_three_times_a_look()
    {
        var asked = new List<string>();
        var notices = new DesktopNotices
        {
            SayShared = (_, body) =>
            {
                asked.Add(body);

                return Task.FromResult(false);
            },
        };

        // Two: one notice each. Five at the next look, those two among them: one notice for all.
        notices.Update(Looked(1, Invitation("inv-1"), Invitation("inv-2")), Notify, Notify);
        Assert.Equal(2, asked.Count);
        notices.Update(Looked(2, [.. Enumerable.Range(1, 5).Select(i => Invitation($"inv-{i}"))]), Notify, Notify);
        Assert.Equal(3, asked.Count);
        Assert.StartsWith("5 items were shared with you.", asked[2], StringComparison.Ordinal);

        // A notice that throws is one not taken, and takes nothing else down with it.
        notices.SayShared = (_, _) => throw new InvalidOperationException("No session bus");
        notices.Update(Looked(3, Invitation("inv-1")), Notify, Notify);
        notices.SayShared = (_, body) =>
        {
            asked.Add(body);

            return Task.FromResult(true);
        };
        notices.Update(Looked(4, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(4, asked.Count);
        notices.Update(Looked(5, Invitation("inv-1")), Notify, Notify);
        Assert.Equal(4, asked.Count);
    }

    // --- The file of invitations said, read at start

    [Fact]
    public async Task No_more_of_the_file_of_invitations_said_is_read_than_it_can_rightly_hold()
    {
        // It was read whole, whatever its length. Far more lines than are ever kept: only the first 64 KiB are read.
        var file = Path.Combine(_folder, "invitations-said");
        File.WriteAllText(file, string.Concat(Enumerable.Range(0, 20_000).Select(i => Kept($"inv-{i}") + "\n")));
        Assert.True(new FileInfo(file).Length > 4 * DesktopNotices.ReadAtMost);
        var read = DesktopNotices.ReadAtMost / 17;

        var notices = Kept(new DesktopNotices(file));
        notices.Update(Looked(1, Invitation($"inv-{read - 1}"), Invitation("inv-19999")), Notify, Notify);

        // The last one within what is read was taken as said; the file's last line was never read, so that one is said.
        Assert.Single(_said);

        // (What is kept now is written off this thread: waited for, so that the folder can go.)
        Assert.Equal(Kept("inv-19999"), (await KeptInAsync(file, DesktopNotices.KeptAtMost))[^1]);
    }

    [Fact]
    public async Task Only_a_plain_file_is_read_as_the_file_of_invitations_said()
    {
        // A link in its place leads anywhere: not followed.
        var real = Path.Combine(_folder, "elsewhere");
        File.WriteAllText(real, Kept("inv-1") + "\n");
        var link = Path.Combine(_folder, "invitations-said");
        File.CreateSymbolicLink(link, real);
        Kept(new DesktopNotices(link)).Update(Looked(1, Invitation("inv-1")), Notify, Notify);
        Assert.Single(_said);

        // What is kept from then on is a file of the app's own in the link's place (written off this thread: waited for).
        var replaced = Stopwatch.StartNew();
        while (new FileInfo(link).LinkTarget is not null)
        {
            Assert.True(replaced.Elapsed < TimeSpan.FromSeconds(10), "the link was not replaced by the app's own file");
            await Task.Delay(10, Ct);
        }

        Assert.Equal([Kept("inv-1")], await KeptInAsync(link, 1));

        // A pipe in its place never ends, and opening it waits for someone to write: it is not waited for at all.
        var pipe = Path.Combine(_folder, "pipe");
        using (var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [pipe]) { UseShellExecute = false })!)
        {
            await mkfifo.WaitForExitAsync(Ct);
            Assert.Equal(0, mkfifo.ExitCode);
        }

        var notices = new DesktopNotices();
        var limit = TimeSpan.FromSeconds(20);
        var waited = Stopwatch.StartNew();
        notices.KeepIn(pipe, limit);
        Assert.True(waited.Elapsed < limit / 2, $"the pipe was waited for: {waited.Elapsed}");
    }

    // --- Notifications on a session bus of the test's own

    [Fact]
    public async Task A_notice_that_something_was_shared_names_the_app_and_calls_back_when_it_is_clicked()
    {
        await using var bus = await PrivateBus.StartAsync(Ct);
        using var desktop = await bus.DesktopAsync();

        var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clicks = 0;
        var notices = new ClickableNotices(() => bus.Address);
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "friend@proton.me shared a folder with you.", () =>
        {
            Interlocked.Increment(ref clicks);
            clicked.TrySetResult();
        }));
        var shown = await desktop.Server.NextAsync(Ct);
        Assert.Equal("default", shown.Actions[0]);
        Assert.Equal("dadrive", shown.DesktopEntry);

        // Another application's notification clicked is not this one: the signal goes to everyone. Signals from one
        // sender come in the order sent, so the other's has been seen once this one's is.
        desktop.Click(shown.Id + 100);
        desktop.Click(shown.Id);
        await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(1, Volatile.Read(ref clicks));
    }

    [Fact]
    public async Task With_no_notifications_on_the_desktop_a_notice_is_said_not_to_be_taken_and_a_later_one_is_once_there_are()
    {
        // Every failure was swallowed, and the invitation remembered as said whether or not it was shown.
        await using var bus = await PrivateBus.StartAsync(Ct);
        var notices = new ClickableNotices(() => bus.Address);
        Assert.False(await notices.NotifyAsync("DA Drive: shared with you", "Someone shared a file with you.", () => { }).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(0, notices.Remembered);

        using var desktop = await bus.DesktopAsync();
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "Someone shared a file with you.", () => { }).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(1, notices.Remembered);
    }

    [Fact]
    public async Task With_no_session_bus_a_notice_is_said_not_to_be_taken()
    {
        var notices = new ClickableNotices(() => null);
        Assert.False(await notices.NotifyAsync("DA Drive: shared with you", "Someone shared a file with you.", () => { }).WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task A_connection_to_the_session_bus_that_never_comes_about_is_let_go_of_and_a_later_notice_connects_anew()
    {
        // The connecting had no limit of its own: its notice gave up after three seconds, but the connecting went on
        // holding the turn to connect, and every later notice of the app was dropped after waiting for that turn.
        await using var bus = await PrivateBus.StartAsync(Ct);
        using var desktop = await bus.DesktopAsync();

        // Something that takes the connection and never says a word: as a session bus that hangs.
        var silent = Path.Combine(_folder, "silent.sock");
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(silent));
        listener.Listen(4);

        var address = "unix:path=" + silent;
        var notices = new ClickableNotices(() => address) { StepLimit = TimeSpan.FromMilliseconds(300) };
        Assert.False(await notices.NotifyAsync("DA Drive: shared with you", "Someone shared a file with you.", () => { }).WaitAsync(TimeSpan.FromSeconds(20), Ct));

        // The bus is there again: the next notice is not held up by the one before, and is shown.
        address = bus.Address;
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "Someone shared a file with you.", () => { }).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        await desktop.Server.NextAsync(Ct);
    }

    [Fact]
    public async Task A_notification_that_was_closed_is_no_longer_clicked_through()
    {
        // Its number is no longer this notification's once the desktop has closed it: remembered all the same, a click
        // on whatever is given the number later opened DA Drive.
        await using var bus = await PrivateBus.StartAsync(Ct);
        using var desktop = await bus.DesktopAsync();
        var notices = new ClickableNotices(() => bus.Address);

        var stale = 0;
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "The first.", () => Interlocked.Increment(ref stale)));
        var first = await desktop.Server.NextAsync(Ct);
        desktop.Close(first.Id);

        var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "The second.", () => clicked.TrySetResult()));
        var second = await desktop.Server.NextAsync(Ct);

        // Signals from one sender come in the order sent: the first's click has been seen once the second's is.
        desktop.Click(first.Id);
        desktop.Click(second.Id);
        await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, Volatile.Read(ref stale));
        Assert.Equal(0, notices.Remembered);
    }

    [Fact]
    public async Task When_the_desktops_notification_service_starts_again_what_it_numbered_before_is_no_longer_clicked_through()
    {
        // A panel or notification daemon started again numbers from the start: a click on another application's
        // notification that got a remembered number opened DA Drive at Shared with me.
        await using var bus = await PrivateBus.StartAsync(Ct);
        var before = await bus.DesktopAsync();
        var notices = new ClickableNotices(() => bus.Address);

        var stale = 0;
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "Before.", () => Interlocked.Increment(ref stale)));
        var old = await before.Server.NextAsync(Ct);
        Assert.Equal(1, notices.Remembered);

        // The service goes, and with it what it numbered: forgotten as soon as the bus says so.
        before.Dispose();
        var waited = Stopwatch.StartNew();
        while (notices.Remembered != 0)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "what the old notification service numbered was not forgotten");
            await Task.Delay(10, Ct);
        }

        // It is there again, and gives another application's notification the number DA Drive's had: clicked, that one
        // opens nothing here. One of DA Drive's own, said after, still does.
        using var again = await bus.DesktopAsync();
        again.Click(old.Id);
        var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "After.", () => clicked.TrySetResult()));
        var shown = await again.Server.NextAsync(Ct);
        again.Click(shown.Id);
        await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, Volatile.Read(ref stale));
    }

    [Fact]
    public async Task Every_notice_is_sent_on_the_connection_that_is_kept_which_stays_on_the_bus()
    {
        // GNOME Shell takes a notification away when its sender leaves the bus, if it can tell which application it is
        // of: a notice with nothing to open was sent on a connection closed as soon as it was sent.
        await using var bus = await PrivateBus.StartAsync(Ct);
        using var desktop = await bus.DesktopAsync();
        var notices = new ClickableNotices(() => bus.Address);

        Assert.True(await notices.NotifyAsync("DA Drive is not syncing", "A reminder: nothing to open."));
        var plain = await desktop.Server.NextAsync(Ct);
        Assert.Empty(plain.Actions);
        Assert.Equal("dadrive", plain.DesktopEntry);
        Assert.Equal(0, notices.Remembered);
        Assert.True(await desktop.HasOwnerAsync(plain.Sender));

        Assert.True(await notices.NotifyAsync("DA Drive: shared with you", "One that opens Shared with me.", () => { }));
        var clickable = await desktop.Server.NextAsync(Ct);
        Assert.Equal(plain.Sender, clickable.Sender);
        Assert.True(await desktop.HasOwnerAsync(plain.Sender));
    }

    /// <summary>A session bus of the test's own: never the real one.</summary>
    private sealed class PrivateBus(Process daemon, string address) : IAsyncDisposable
    {
        public string Address => address;

        public static async Task<PrivateBus> StartAsync(CancellationToken cancellationToken)
        {
            var daemon = Process.Start(new ProcessStartInfo("dbus-daemon", ["--session", "--nofork", "--nopidfile", "--print-address=1"])
            {
                RedirectStandardOutput = true, UseShellExecute = false,
            })!;
            try
            {
                return new PrivateBus(daemon, (await daemon.StandardOutput.ReadLineAsync(cancellationToken))!);
            }
            catch
            {
                daemon.Kill();
                daemon.Dispose();
                throw;
            }
        }

        /// <summary>A desktop on the bus: what owns <c>org.freedesktop.Notifications</c> there, numbering from the start.</summary>
        public async Task<Desktop> DesktopAsync()
        {
            var connection = new Connection(address);
            try
            {
                await connection.ConnectAsync();
                var server = new NotificationServer();
                connection.AddMethodHandler(server);

                // Its owner at once, or once the one before has gone.
                await connection.CallMethodAsync(RequestName(connection));
                var desktop = new Desktop(connection, server);
                var waited = Stopwatch.StartNew();
                while (await desktop.OwnerAsync("org.freedesktop.Notifications") != connection.UniqueName)
                {
                    Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "the notification service's name was not taken");
                    await Task.Delay(10, CancellationToken.None);
                }

                return desktop;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            daemon.Kill();
            await daemon.WaitForExitAsync(CancellationToken.None);
            daemon.Dispose();
        }
    }

    /// <summary>The desktop's end: its notification server, and what it says of the notifications it showed.</summary>
    private sealed class Desktop(Connection connection, NotificationServer server) : IDisposable
    {
        public NotificationServer Server => server;

        /// <summary>The notification's default action was invoked: it was clicked.</summary>
        public void Click(uint id) => connection.TrySendMessage(Invoked(connection, id, "default"));

        /// <summary>The notification was closed: it passed (reason 1).</summary>
        public void Close(uint id) => connection.TrySendMessage(Closed(connection, id));

        public async Task<bool> HasOwnerAsync(string name) => await OwnerAsync(name) is not null;

        /// <summary>Who owns a name on the bus, as the bus says it; null if no one.</summary>
        public async Task<string?> OwnerAsync(string name)
        {
            try
            {
                return await connection.CallMethodAsync(BusCall(connection, "GetNameOwner", name), static (message, _) => message.GetBodyReader().ReadString());
            }
            catch (DBusException)
            {
                return null;
            }
        }

        public void Dispose() => connection.Dispose();
    }

    /// <summary>The desktop's notification server, as far as a notice needs it: it says what it was asked to show.</summary>
    private sealed class NotificationServer : IMethodHandler
    {
        private readonly System.Threading.Channels.Channel<Shown> _shown = System.Threading.Channels.Channel.CreateUnbounded<Shown>();
        private uint _lastId = 40;

        public string Path => "/org/freedesktop/Notifications";

        /// <summary>The next notification it was asked to show, in the order asked.</summary>
        public async Task<Shown> NextAsync(CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));

            return await _shown.Reader.ReadAsync(limit.Token);
        }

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

            var id = ++_lastId;
            _shown.Writer.TryWrite(new Shown(id, context.Request.SenderAsString!, actions, entry));
            using var reply = context.CreateReplyWriter("u");
            reply.WriteUInt32(id);
            context.Reply(reply.CreateMessage());

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A notification the desktop was asked to show: the number it gave it, and who asked.</summary>
    private sealed record Shown(uint Id, string Sender, string[] Actions, string? DesktopEntry);

    private static MessageBuffer RequestName(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", "su");
        writer.WriteString("org.freedesktop.Notifications");
        writer.WriteUInt32(0);

        return writer.CreateMessage();
    }

    private static MessageBuffer BusCall(Connection connection, string member, string name)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", member, "s");
        writer.WriteString(name);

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

    private static MessageBuffer Closed(Connection connection, uint id)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteSignalHeader(null, "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "NotificationClosed", "uu");
        writer.WriteUInt32(id);
        writer.WriteUInt32(1);

        return writer.CreateMessage();
    }
}
