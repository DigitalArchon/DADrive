// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;
using DADrive.Ipc;
using Tmds.DBus.Protocol;

namespace DADrive.App.Tests;

public sealed class BackgroundTrayTests
{
    [Fact]
    public void Moved_exclusions_are_announced_once_across_window_and_tray()
    {
        var notices = new List<(string Title, string Body)>();
        Task Notify(string title, string body) { notices.Add((title, body)); return Task.CompletedTask; }
        var state = FakeService.Busy();
        var first = new MovedExclusionInfo("after/private\nfile", DateTime.UtcNow);
        var folder = state.Folders[0] with { MovedExclusion = first };
        state = state with { Folders = [folder] };
        var window = new DesktopNotices();
        window.Update(state, Notify, null);
        window.Update(state, Notify, Notify);
        window.Update(state, Notify, Notify);
        var tray = new DesktopNotices();
        tray.Restore(window.Export());
        tray.Update(state, Notify, Notify);
        var notice = Assert.Single(notices);
        Assert.Contains("Documents", notice.Title);
        Assert.Contains("after/private", notice.Body);
        Assert.DoesNotContain('\n', notice.Body);
        Assert.Contains("kept the existing copies", notice.Body);
        tray.Update(state with { Folders = [folder with { MovedExclusion = first with { AtUtc = first.AtUtc.AddMinutes(1) } }] }, Notify, Notify);
        Assert.Equal(2, notices.Count);
    }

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

    /// <summary>
    /// Found by the public beta review of 7 December: an updated AppImage opened while the old one ran only brought up the
    /// old window, of the old build, with the old sync service. A start of another build now has the one running make
    /// way, and starts in its place.
    /// </summary>
    [Fact]
    public async Task A_start_of_another_build_has_the_one_running_make_way_and_starts_in_its_place()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = Directory.CreateTempSubdirectory("dad-tray-");
        try
        {
            var old = await DesktopInstance.StartAsync(runtime.FullName, false, new(), version: "1.0.0-rc.7+old");
            Assert.NotNull(old);
            try
            {
                // The same build: handed over, as ever.
                Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, false, new(), version: "1.0.0-rc.7+old"));
                await old.OpenRequested.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(old.MakeWayRequested.IsCompleted);

                // Another build: the one running is asked to make way, and is waited for.
                var starting = DesktopInstance.StartAsync(runtime.FullName, false, new("/files/a.txt"), version: "1.0.0-rc.8+new");
                await old.MakeWayRequested.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(old.Request(new()));
                Assert.False(starting.IsCompleted);

                // It ends, as its process does: the new one is the one running now.
                await old.DisposeAsync();
                await using var started = await starting.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.NotNull(started);
                Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, true, new(), version: "1.0.0-rc.8+new"));
            }
            finally
            {
                await old.DisposeAsync();
            }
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

    /// <summary>
    /// A rename refused in a folder with files on demand is said once, with why: the program that made it was told only
    /// "permission denied". Neither it nor a file that did not open is said again by the tray that takes over from the
    /// window (a file that did not open was, 16 December).
    /// </summary>
    [Fact]
    public void A_refused_rename_is_said_on_the_desktop_once_with_why_also_after_the_window_goes_to_the_tray()
    {
        var said = new List<(string Summary, string Body)>();
        Task Notify(string summary, string body) { said.Add((summary, body)); return Task.CompletedTask; }
        var at = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
        var moved = new RefusedMoveInfo("/home/me/Drive/report.pdf", "Your rules leave \"report.pdf~\" out of sync, and it is on your Drive only.", false, at);
        var linked = new RefusedMoveInfo("/home/me/Drive/notes.txt", "It was to have a second name.", true, at.AddSeconds(1));
        var failed = new OpenFailureInfo("/home/me/Drive/film.mkv", "it did not arrive.", at);
        var state = FakeService.SignedOut() with { RefusedMoves = [moved], OpenFailures = [failed] };

        var window = new DesktopNotices();
        window.Update(state, Notify, Notify);
        window.Update(state, Notify, Notify);
        Assert.Equal(2, said.Count);
        Assert.Contains(("DA Drive did not rename or move \"report.pdf\"", moved.Why), said);
        Assert.Contains(("DA Drive could not open \"film.mkv\"", "It is on your Drive only, and it did not arrive."), said);

        var tray = new DesktopNotices();
        tray.Restore(window.Export());
        tray.Update(state, Notify, Notify);
        Assert.Equal(2, said.Count);
        tray.Update(state with { RefusedMoves = [linked, moved] }, Notify, Notify);
        Assert.Equal(("DA Drive did not give \"notes.txt\" a second name", "It was to have a second name."), said[^1]);
        Assert.Equal(3, said.Count);
    }

    [Fact]
    public void A_refused_request_to_delete_for_good_is_said_on_the_desktop_once_with_how_many_items_and_why()
    {
        var said = new List<(string Summary, string Body)>();
        Task Notify(string summary, string body) { said.Add((summary, body)); return Task.CompletedTask; }
        var at = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var first = new RefusedDeletionInfo(12, "They went to the trash less than three days ago.", at);
        var state = FakeService.SignedOut() with { RefusedDeletions = [first] };

        // With nothing to say it on, it is not taken for said.
        var window = new DesktopNotices();
        window.Update(state, Notify, null);
        Assert.Empty(said);
        window.Update(state, Notify, Notify);
        window.Update(state, Notify, Notify);
        Assert.Equal(
            ("DA Drive did not delete 12 items for good", "It was asked to delete them from your Drive's trash. They went to the trash less than three days ago. If it was not you who asked, a program on this computer did."),
            Assert.Single(said));

        // In the tray: not said again. A later one is; of several at once, the newest.
        var tray = new DesktopNotices();
        tray.Restore(window.Export());
        tray.Update(state, Notify, Notify);
        Assert.Single(said);
        var second = new RefusedDeletionInfo(3, "Second.", at.AddSeconds(1));
        var third = new RefusedDeletionInfo(1, "It is the header file.", at.AddSeconds(2));
        tray.Update(state with { RefusedDeletions = [third, second, first] }, Notify, Notify);
        Assert.Equal(2, said.Count);
        Assert.Equal(("DA Drive did not delete an item for good", "It was asked to delete it from your Drive's trash. It is the header file. If it was not you who asked, a program on this computer did."), said[1]);

        // And with invitations said too, both are handed on.
        var both = new DesktopNotices();
        both.Update(state with { Invitations = [new("inv-1", "friend@proton.me", IsFolder: true, Verified: true)] }, Notify, Notify);
        Assert.Equal(4, said.Count);
        var after = new DesktopNotices();
        after.Restore(both.Export());
        after.Update(state with { Invitations = [new("inv-1", "friend@proton.me", IsFolder: true, Verified: true)] }, Notify, Notify);
        Assert.Equal(4, said.Count);
    }

    /// <summary>
    /// Review of 15 December: a refused deletion was taken for said as soon as its notice was sent, so a desktop that
    /// did not take it (no notification service just then) left it unsaid for good. It is said once the desktop takes
    /// it, and offered again otherwise, though not at every word from the service.
    /// </summary>
    [Fact]
    public async Task A_refused_deletion_the_desktop_did_not_take_notice_of_is_offered_again_until_it_does()
    {
        var offered = new List<string>();
        var takes = false;
        Task Notify(string summary, string body) => Task.CompletedTask;
        var notices = new DesktopNotices
        {
            RefusedDeletionTriedAgainAfter = TimeSpan.FromMilliseconds(200),
            SayRefused = (summary, _) =>
            {
                lock (offered)
                {
                    offered.Add(summary);
                }

                return Task.FromResult(takes);
            },
        };
        var state = FakeService.SignedOut() with { RefusedDeletions = [new RefusedDeletionInfo(2, "They went to the trash less than three days ago.", new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc))] };

        // Not taken: not offered again at the next word from the service, but after a while.
        notices.Update(state, Notify, Notify);
        notices.Update(state, Notify, Notify);
        Assert.Single(offered);
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        notices.Update(state, Notify, Notify);
        Assert.Equal(2, offered.Count);

        // Taken at last: said, and not again, here or in the tray it is handed on to.
        takes = true;
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        notices.Update(state, Notify, Notify);
        Assert.Equal(3, offered.Count);
        notices.Update(state, Notify, Notify);
        var tray = new DesktopNotices { SayRefused = notices.SayRefused };
        tray.Restore(notices.Export());
        tray.Update(state, Notify, Notify);
        Assert.Equal(3, offered.Count);
        Assert.All(offered, summary => Assert.Equal("DA Drive did not delete 2 items for good", summary));

        // One whose sending fails outright is not taken either.
        var failing = new DesktopNotices { SayRefused = (_, _) => throw new InvalidOperationException("No session bus") };
        failing.Update(state, Notify, Notify);
        Assert.DoesNotContain("|", failing.Export(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of 16 December, A4: every kind of notice but refused deletions and invitations was taken for said as soon
    /// as it was sent, so one sent while the desktop had no notification service just then, or one that did not answer,
    /// was never said. Each is now offered again until the desktop takes it, and then said no more.
    /// </summary>
    [Fact]
    public async Task Notices_the_desktop_did_not_take_are_offered_again_until_it_does_and_then_no_more()
    {
        var sent = new List<string>();
        var refusedOnce = new HashSet<string>();
        Task Notify(string title, string body)
        {
            lock (sent)
            {
                sent.Add(title);

                // The first of each kind is not taken (the notification service was not there yet).
                return Task.FromResult(!refusedOnce.Add(title.Split('"')[0]));
            }
        }

        var now = DateTime.UtcNow;
        var state = FakeService.Busy() with
        {
            Reminder = "\"Music\" has been paused for 3 days: nothing in it is being synced. Resume it on the Folders page.",
            ProtonChange = new ProtonChangeInfo("AppRefused", "Proton answered that this app must be updated (code 5003)", now, SyncAnyway: false),
            HeldPrograms = [new HeldProgramInfo("rsync", "Drive", 21, now)],
            OpenFailures = [new OpenFailureInfo("/home/jamie/Drive/report.odt", "Proton could not be reached.", now)],
            RefusedMoves = [new RefusedMoveInfo("/home/jamie/Drive/a.txt", "Your rules leave it out.", false, now)],
        };
        var notices = new DesktopNotices { NoticeTriedAgainAfter = TimeSpan.Zero };

        notices.Update(state, Notify, Notify);
        await WaitForAsync(() => { lock (sent) return sent.Count == 5; });
        notices.Update(state, Notify, Notify);
        await WaitForAsync(() => { lock (sent) return sent.Count == 10; });
        notices.Update(state, Notify, Notify);
        notices.Update(state, Notify, Notify);

        // Each twice: not taken, then taken; and not again after that.
        lock (sent)
        {
            Assert.Equal(10, sent.Count);
            Assert.All(sent.GroupBy(title => title), group => Assert.Equal(2, group.Count()));
        }
    }

    [Fact]
    public void Each_invitation_is_said_once_on_the_desktop_also_after_the_window_goes_to_the_tray()
    {
        var said = new List<(string Summary, string Body)>();
        Task Notify(string summary, string body) { said.Add((summary, body)); return Task.CompletedTask; }
        var state = FakeService.SignedOut() with { Invitations = [new("inv-1", "friend@proton.me", IsFolder: true, Verified: true)] };

        var window = new DesktopNotices();
        window.Update(state, Notify, Notify);
        window.Update(state, Notify, Notify);
        var only = Assert.Single(said);
        Assert.Equal("DA Drive: shared with you", only.Summary);
        Assert.StartsWith("friend@proton.me shared a folder with you.", only.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("inv-1", window.Export(), StringComparison.Ordinal);

        // In the tray: not said again. A new one, from an address that was not checked, is, and says so.
        var tray = new DesktopNotices();
        tray.Restore(window.Export());
        tray.Update(state, Notify, Notify);
        Assert.Single(said);
        tray.Update(state with { Invitations = [.. state.Invitations!, new("inv-2", "someone@proton.me", IsFolder: false, Verified: false)] }, Notify, Notify);
        Assert.Equal(2, said.Count);
        Assert.StartsWith("Someone giving the address someone@proton.me (not checked) shared a file with you.", said[1].Body, StringComparison.Ordinal);

        // Many at once are said together; one answered, and shared again after it was missing from two looks, is said again.
        tray.Update(state with { Invitations = [.. Enumerable.Range(3, 5).Select(i => new InvitationNoticeInfo($"inv-{i}", "f@proton.me", true, true))], InvitationsLooked = 1 }, Notify, Notify);
        Assert.Equal((3, "5 items were shared with you."), (said.Count, said[2].Body[..29]));
        tray.Update(state with { Invitations = [], InvitationsLooked = 2 }, Notify, Notify);
        tray.Update(state with { InvitationsLooked = 3 }, Notify, Notify);
        Assert.Equal(4, said.Count);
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

    /// <summary>
    /// The tray icon says at a glance how things are (the owner, 2026-12-07: "it is always the same, unchanging"): synced,
    /// syncing, paused, something needs you, or not connected.
    /// </summary>
    [Fact]
    public void The_tray_badge_follows_the_service_state()
    {
        var upToDate = FakeService.Busy() with { Status = OverallStatus.UpToDate };
        var service = new FakeService { State = upToDate with { Folders = [.. upToDate.Folders.Select(f => f with { Status = FolderStatus.UpToDate })] } };
        Assert.Equal(TrayBadge.Synced, BackgroundTray.Badge(service));
        Assert.Equal("Up to date", BackgroundTray.Describe(service));

        // One folder of three paused, the others up to date: not "synced" (review of 16 December, A1).
        service.State = upToDate with { Folders = [.. upToDate.Folders.Select(f => f.Status == FolderStatus.Paused ? f : f with { Status = FolderStatus.UpToDate })] };
        Assert.Equal(TrayBadge.Paused, BackgroundTray.Badge(service));
        Assert.Equal("2 folders up to date, 1 paused", BackgroundTray.Describe(service));
        service.State = FakeService.Busy();
        Assert.Equal(TrayBadge.Syncing, BackgroundTray.Badge(service));
        service.State = FakeService.Busy() with { Status = OverallStatus.Paused };
        Assert.Equal(TrayBadge.Paused, BackgroundTray.Badge(service));
        service.State = FakeService.NeedsAttention();
        Assert.Equal(TrayBadge.Attention, BackgroundTray.Badge(service));
        service.State = FakeService.SignedOut();
        Assert.Equal(TrayBadge.Attention, BackgroundTray.Badge(service));
        service.Status = ConnectionStatus.Unavailable;
        Assert.Equal(TrayBadge.Offline, BackgroundTray.Badge(service));
    }

    /// <summary>The badge is drawn in the icon's lower right corner only, and each one differs from the others.</summary>
    [Fact]
    public void Each_badge_is_drawn_in_the_corner_and_differs_from_the_others()
    {
        var plain = new byte[TrayIcon.Size * TrayIcon.Size * 4];
        for (var i = 0; i < plain.Length; i += 4)
        {
            (plain[i], plain[i + 1], plain[i + 2], plain[i + 3]) = (255, 0x1F, 0x7A, 0x8C);
        }

        Assert.Equal(plain, TrayIcon.Draw(plain, TrayBadge.None));
        var drawn = new List<byte[]>();
        foreach (var badge in new[] { TrayBadge.Synced, TrayBadge.Syncing, TrayBadge.Paused, TrayBadge.Attention, TrayBadge.Offline })
        {
            var pixels = TrayIcon.Draw(plain, badge);
            for (var y = 0; y < TrayIcon.Size; y++)
            {
                for (var x = 0; x < TrayIcon.Size; x++)
                {
                    var i = ((y * TrayIcon.Size) + x) * 4;
                    if (x < 32 || y < 32)
                    {
                        Assert.Equal(plain.AsSpan(i, 4).ToArray(), pixels.AsSpan(i, 4).ToArray());
                    }
                }
            }

            Assert.DoesNotContain(drawn, other => other.AsSpan().SequenceEqual(pixels));
            drawn.Add(pixels);
        }
    }

    /// <summary>A changed badge reaches the panel: it is told the icon changed, and reads the new one; something that needs the user also changes the item's status.</summary>
    [Fact]
    public async Task A_panel_is_told_of_a_new_badge_and_of_one_that_needs_attention()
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
            using var tray = await StatusNotifier.RegisterAsync(_ => { }, address);
            var (owner, path) = await watcher.Item.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var plain = await panel.CallMethodAsync(GetProperty(panel, owner, path, "IconPixmap"), ReadPixmap);

            var told = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await panel.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Sender = owner, Interface = StatusNotifier.Item },
                static (m, _) => m.MemberAsString!,
                (error, member, _, _) => { if (error is null) told.Enqueue(member); },
                ObserverFlags.None,
                emitOnCapturedContext: false);

            tray.Update("Up to date", TrayBadge.Synced);
            tray.Update("Something needs you", TrayBadge.Attention);

            // A round trip after the signals: they are delivered first.
            var attention = await panel.CallMethodAsync(GetProperty(panel, owner, path, "IconPixmap"), ReadPixmap);
            var status = await panel.CallMethodAsync(GetProperty(panel, owner, path, "Status"), static (m, _) => m.GetBodyReader().ReadVariantValue().GetString());
            await WaitForAsync(() => told.Count(t => t == "NewIcon") == 2 && told.Contains("NewStatus"));

            Assert.Equal("NeedsAttention", status);
            Assert.False(plain.AsSpan().SequenceEqual(attention));
            Assert.Equal(TrayIcon.Draw(plain, TrayBadge.Attention), attention);
        }
        finally
        {
            daemon.Kill();
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Review of 16 December, A3: without a tray (stock GNOME has none), the background process said once that DA Drive
    /// syncs in the background, and ended; with the window closed, nothing said anything on the desktop any more, not
    /// even a program held waiting for the user's answer, which then got "permission denied" after ten minutes.
    /// </summary>
    [Fact]
    public async Task Without_a_tray_what_needs_the_user_is_still_said_and_why_there_is_no_icon_is_said_once()
    {
        var runtime = Directory.CreateTempSubdirectory("dad-notray-");
        try
        {
            await using var instance = await DesktopInstance.StartAsync(runtime.FullName, true, new());
            Assert.NotNull(instance);
            var notices = new List<string>();
            var said = false;
            var looks = 0;
            var desktop = Desktop(
                () => { Interlocked.Increment(ref looks); return Task.FromResult(false); },
                _ => throw new InvalidOperationException("there is no tray"),
                notices,
                () => Volatile.Read(ref said),
                () => Volatile.Write(ref said, true));
            var service = new FakeService { State = FakeService.Busy() };
            var gate = new Lock();
            var staying = BackgroundTray.StayAsync(instance, service, gate, desktop);

            lock (gate) service.Set(FakeService.Busy() with { HeldPrograms = [new HeldProgramInfo("rsync", "Drive", 21, DateTime.UtcNow)] });
            await WaitForAsync(() => Said(notices, "waiting for your answer") == 1);
            Assert.Equal(1, Said(notices, BackgroundTray.NoTrayTitle));
            Assert.True(Volatile.Read(ref said));

            // The tray is looked for again now and then; what is said, is said once.
            var looked = Volatile.Read(ref looks);
            await WaitForAsync(() => Volatile.Read(ref looks) >= looked + 2);
            Assert.Equal(1, Said(notices, BackgroundTray.NoTrayTitle));
            Assert.Equal(1, Said(notices, "waiting for your answer"));
            Assert.False(staying.IsCompleted);

            // Started again, DA Drive opens its window: this process becomes it.
            Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, false, new()));
            Assert.True(await staying.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            runtime.Delete(true);
        }
    }

    [Fact]
    public async Task Why_there_is_no_icon_is_not_said_again_at_a_later_login()
    {
        var runtime = Directory.CreateTempSubdirectory("dad-notray-");
        try
        {
            await using var instance = await DesktopInstance.StartAsync(runtime.FullName, true, new());
            Assert.NotNull(instance);
            var notices = new List<string>();
            var looks = 0;
            var desktop = Desktop(
                () => { Interlocked.Increment(ref looks); return Task.FromResult(false); },
                _ => throw new InvalidOperationException("there is no tray"),
                notices,
                () => true,
                () => throw new InvalidOperationException("noted again"));
            var staying = BackgroundTray.StayAsync(instance, new FakeService { State = FakeService.Busy() }, new Lock(), desktop);

            await WaitForAsync(() => Volatile.Read(ref looks) >= 3);
            Assert.Equal(0, Said(notices, BackgroundTray.NoTrayTitle));

            Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, false, new()));
            Assert.True(await staying.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            runtime.Delete(true);
        }
    }

    /// <summary>
    /// A panel that comes up late, or is restarted: the icon goes in when it comes, and comes back after a restart. A
    /// restart used to end the background process, and with it everything said on the desktop.
    /// </summary>
    [Fact]
    public async Task A_tray_that_comes_later_or_comes_back_gets_the_icon_and_what_needs_the_user_is_said_meanwhile()
    {
        var runtime = Directory.CreateTempSubdirectory("dad-latetray-");
        try
        {
            await using var instance = await DesktopInstance.StartAsync(runtime.FullName, true, new());
            Assert.NotNull(instance);
            var notices = new List<string>();
            var panel = false;
            var icons = new List<StandInTray>();
            var desktop = Desktop(
                () => Task.FromResult(Volatile.Read(ref panel)),
                _ =>
                {
                    var icon = new StandInTray();
                    lock (icons) icons.Add(icon);
                    return Task.FromResult<ITrayIcon>(icon);
                },
                notices,
                () => true,
                () => { });
            var service = new FakeService { State = FakeService.Busy() };
            var gate = new Lock();
            var staying = BackgroundTray.StayAsync(instance, service, gate, desktop);

            Volatile.Write(ref panel, true);
            await WaitForAsync(() => { lock (icons) return icons.Count == 1 && icons[0].Status is not null; });
            Assert.Equal(BackgroundTray.Describe(service), icons[0].Status);

            // The panel is restarted: the icon is let go of, what needs the user is still said, and the icon comes back.
            Volatile.Write(ref panel, false);
            icons[0].Disconnect();
            await WaitForAsync(() => icons[0].Disposed);
            lock (gate) service.Set(FakeService.Busy() with { HeldPrograms = [new HeldProgramInfo("rsync", "Drive", 21, DateTime.UtcNow)] });
            await WaitForAsync(() => Said(notices, "waiting for your answer") == 1);
            Volatile.Write(ref panel, true);
            await WaitForAsync(() => { lock (icons) return icons.Count == 2; });
            Assert.False(staying.IsCompleted);

            Assert.Null(await DesktopInstance.StartAsync(runtime.FullName, false, new()));
            Assert.True(await staying.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(icons[1].Disposed);
        }
        finally
        {
            runtime.Delete(true);
        }
    }

    /// <summary>A program held for the user's answer: said with a notice that opens the window, where the question is.</summary>
    [Fact]
    public void A_program_waiting_for_an_answer_is_said_with_a_notice_that_opens_the_window()
    {
        var plain = new List<string>();
        var clickable = new List<string>();
        var notices = new DesktopNotices { SayHeld = (_, body) => { clickable.Add(body); return Task.FromResult(true); } };
        Task Notify(string title, string body) { plain.Add(title); return Task.CompletedTask; }
        notices.Update(FakeService.Busy() with { HeldPrograms = [new HeldProgramInfo("rsync", "Drive", 21, DateTime.UtcNow)] }, Notify, Notify);

        Assert.Contains(clickable, body => body.Contains("\"rsync\"", StringComparison.Ordinal) && body.Contains("Click here", StringComparison.Ordinal));
        Assert.DoesNotContain(plain, title => title.Contains("waiting for your answer", StringComparison.Ordinal));
    }

    private static BackgroundDesktop Desktop(Func<Task<bool>> hasTrayHost, Func<Action<bool>, Task<ITrayIcon>> registerTray, List<string> notices, Func<bool> noTraySaid, Action noteNoTraySaid) => new()
    {
        HasTrayHost = hasTrayHost,
        RegisterTray = registerTray,
        Notify = (title, _) => { lock (notices) notices.Add(title); return Task.CompletedTask; },
        NoTraySaid = noTraySaid,
        NoteNoTraySaid = noteNoTraySaid,
        Notices = new DesktopNotices(),
        LookAtStartFor = TimeSpan.Zero,
        LookAtStartEvery = TimeSpan.FromMilliseconds(20),
        LookLaterEvery = TimeSpan.FromMilliseconds(20),
    };

    private static int Said(List<string> notices, string title)
    {
        lock (notices) return notices.Count(said => said.Contains(title, StringComparison.Ordinal));
    }

    private sealed class StandInTray : ITrayIcon
    {
        private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? Status { get; private set; }

        public bool Disposed { get; private set; }

        public Task Disconnected => _gone.Task;

        public void Update(string status, TrayBadge badge) => Status = status;

        public void Disconnect() => _gone.TrySetResult();

        public void Dispose() => Disposed = true;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var started = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), "the panel was not told");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static MessageBuffer GetProperty(Connection connection, string owner, string path, string name)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(owner, path, "org.freedesktop.DBus.Properties", "Get", "ss");
        writer.WriteString(StatusNotifier.Item);
        writer.WriteString(name);
        return writer.CreateMessage();
    }

    private static byte[] ReadPixmap(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.ReadSignature("a(iiay)");
        var array = reader.ReadArrayStart(DBusType.Struct);
        byte[] pixels = [];
        while (reader.HasNext(array))
        {
            reader.AlignStruct();
            reader.ReadInt32();
            reader.ReadInt32();
            pixels = reader.ReadArrayOfByte();
        }

        return pixels;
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
