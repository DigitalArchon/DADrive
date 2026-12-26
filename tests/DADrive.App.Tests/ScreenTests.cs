// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;
using DADrive.App.Controls;
using DADrive.App.Services;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>
/// Each screen, drawn as it would be on screen, in light and dark, with checks of what it shows. The pictures
/// are kept (see <see cref="Headless.ScreenshotDirectory"/>) so a person can look at them.
/// </summary>
public sealed class ScreenTests
{
    [Fact]
    public Task Removing_an_on_demand_folder_warns_about_local_edits_and_cancelling_restores_the_safe_default() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        var folder = new FolderInfo(1, "/home/jamie/Sync", "sync", "Sync", false, FolderStatus.UpToDate, null,
            OnDemand: new OnDemandInfo(MountState.Mounted));
        service.Set(FakeService.Busy() with { Folders = [folder] });
        var (_, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;
        var card = Assert.Single(model.Folders.Folders);
        card.AskToRemoveCommand.Execute(null);
        Assert.True(card.KeepFetched);
        card.KeepFetched = false;
        Assert.Contains("delete what was downloaded", card.RemoveQuestion, StringComparison.Ordinal);
        Assert.Contains("have not reached your Drive yet are not deleted", card.RemoveQuestion, StringComparison.Ordinal);
        service.Set(FakeService.Busy() with { Folders = [folder with { Status = FolderStatus.Syncing }] });
        card = Assert.Single(model.Folders.Folders);
        Assert.True(card.IsConfirmingRemove);
        Assert.False(card.KeepFetched);
        card.CancelRemoveCommand.Execute(null);
        Assert.True(card.KeepFetched);
        Assert.DoesNotContain("delete what was downloaded", card.RemoveQuestion, StringComparison.Ordinal);

        model.Folders.OnDemand = true;
        model.Folders.IsNewEncrypted = true;
        Assert.False(model.Folders.OnDemand);
        await Task.CompletedTask;
    });

    [Fact]
    public Task Before_the_service_answers_the_app_says_so_and_offers_to_try_again() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { Status = ConnectionStatus.Unavailable, Problem = "The sync service did not start.", State = null };
        var (window, model) = Headless.Open(service);

        Assert.True(model.ShowConnection);
        Assert.True(model.CanRetry);
        Assert.Equal("The sync service did not start.", model.ConnectionText);
        Headless.Screenshot(window, "00-service-unavailable");
        await Task.CompletedTask;
    });

    [Fact]
    public Task While_the_service_starts_there_is_no_sign_in_to_press() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        service.Set(FakeService.SignedOut() with { Account = FakeService.SignedOut().Account with { Starting = true } });
        var (window, model) = Headless.Open(service);

        Assert.True(model.ShowWelcome);
        Assert.False(model.Welcome.CanSignIn);
        Headless.Screenshot(window, "01b-starting");

        // The tray says so too, rather than that the account is signed out, until the service knows which it is.
        Assert.Equal("Starting…", DADrive.App.Services.BackgroundTray.Describe(service));

        service.Set(FakeService.SignedOut());
        Assert.True(model.Welcome.CanSignIn);
        Assert.Equal("Signed out", DADrive.App.Services.BackgroundTray.Describe(service));
        await Task.CompletedTask;
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Signed_out_the_welcome_screen_shows_the_required_notice_and_the_sign_in(string theme) => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        var (window, model) = Headless.Open(service, theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);

        Assert.True(model.ShowWelcome);
        Assert.False(model.ShowShell);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.IsEffectivelyVisible && text.Text == "This is a beta: try it first with files you also have elsewhere.");
        Headless.Screenshot(window, $"01-welcome-{theme}");

        await model.Welcome.SignInCommand.ExecuteAsync(null);
        Assert.Equal(Methods.SignIn, service.Calls[^1].Method);

        service.Set(FakeService.SignedOut() with
        {
            Account = new AccountInfo(false, null, "proton", true, null, null, null, null),
        });
        Headless.Screenshot(window, $"02-signing-in-{theme}");
    });

    [Fact]
    public Task Nothing_on_any_screen_is_drawn_again_without_end() => Headless.RunAsync(async () =>
    {
        // A progress bar that moves without end is an animation: the whole window is drawn again sixty times a second
        // for as long as it runs, hidden or not. That is a quarter of a processor anywhere, and a remote desktop
        // brought to a crawl. So there is none: waiting is shown by dots that step a few times a second, and only
        // while they are on screen.
        var service = new FakeService();
        var (window, model) = Headless.Open(service);

        IReadOnlyList<BusyDots> Moving(string when)
        {
            Headless.Settle();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<ProgressBar>(), bar => bar.IsIndeterminate);
            var moving = window.GetVisualDescendants().OfType<BusyDots>().Where(dots => dots.IsMoving).ToList();
            Assert.True(moving.All(dots => dots.IsEffectivelyVisible), $"dots hidden but moving, {when}");

            return moving;
        }

        Assert.True(BusyDots.Step >= TimeSpan.FromMilliseconds(250), "each step draws the window again");

        // Signed out, nothing under way: nothing moves at all.
        Assert.Empty(Moving("signed out"));

        service.Set(FakeService.SignedOut() with { Account = FakeService.SignedOut().Account with { Starting = true } });
        Assert.Single(Moving("starting"));

        service.Set(FakeService.SignedOut() with { Account = FakeService.SignedOut().Account with { SignInInProgress = true } });
        Assert.Single(Moving("waiting for the browser"));

        // Signed in, on each page in turn.
        service.Set(FakeService.Busy());
        foreach (var page in model.Pages)
        {
            model.SelectedPage = page;
            Moving($"signed in, on {page.GetType().Name}");
        }

        await Task.CompletedTask;
    });

    [Fact]
    public Task A_state_that_changes_one_line_leaves_the_rest_of_the_screen_as_it_is() => Headless.RunAsync(async () =>
    {
        // While it syncs the service sends its state several times a second. Each one used to empty the lists and
        // fill them again: every control made anew, a new button under the pointer each time, and the window as
        // busy as the sync itself.
        // Stamped now, not with FakeService.Now (the moment the class was loaded): on a slow machine the suite reached
        // this test over a minute later, and the line said "1 min ago" (lab run of 7 December).
        var at = DateTime.UtcNow;
        ActivityInfo Line(int i, double progress = 1) =>
            new(1, $"file {i:D3}.txt", "Work", TransferDirection.Upload, progress < 1 ? ActivityStatus.InProgress : ActivityStatus.Done, progress, 1000, null, at);
        var lines = Enumerable.Range(0, 100).Select(i => Line(i)).ToList();
        lines[3] = Line(3, 0.2);
        var service = new FakeService { State = FakeService.Busy() with { Activity = lines } };
        var (window, model) = Headless.Open(service);
        Headless.Settle();

        // Only the lines in view have controls, not all hundred.
        var drawn = window.GetVisualDescendants().OfType<TextBlock>().Count(text => text.Text?.StartsWith("file ", StringComparison.Ordinal) == true);
        Assert.InRange(drawn, 3, 40);

        var linesBefore = model.Overview.Activity.ToList();
        model.SelectedPage = model.Folders;
        Headless.Settle();
        var cardsBefore = model.Folders.Folders.ToList();
        var buttonsBefore = window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToList();

        // One file's progress moves on: nothing else is different.
        lines[3] = Line(3, 0.6);
        service.Set(service.State! with { Activity = [.. lines] });
        Headless.Settle();

        Assert.True(cardsBefore.SequenceEqual(model.Folders.Folders, ReferenceEqualityComparer.Instance), "the folder cards were made anew");
        Assert.True(buttonsBefore.SequenceEqual(window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible), ReferenceEqualityComparer.Instance), "buttons were replaced");
        Assert.Equal(100, model.Overview.Activity.Count);
        Assert.Equal(99, model.Overview.Activity.Count(line => linesBefore.Contains(line, ReferenceEqualityComparer.Instance)));
        Assert.Equal(60, model.Overview.Activity[3].Progress, 3);

        // A folder that changes has its card made anew, the others stay; a question asked on a card is still asked.
        model.Folders.Folders[1].AskToRemoveCommand.Execute(null);
        service.Set(service.State! with { Folders = [.. service.State!.Folders.Select(f => f.Id == 1 ? f with { Status = FolderStatus.UpToDate } : f)] });
        Headless.Settle();
        Assert.NotSame(cardsBefore[0], model.Folders.Folders[0]);
        Assert.Same(cardsBefore[1], model.Folders.Folders[1]);
        Assert.Same(cardsBefore[2], model.Folders.Folders[2]);
        Assert.True(model.Folders.Folders[1].IsConfirmingRemove);

        // A line that stays still says how long ago rightly, later.
        var old = model.Overview.Activity[10];
        Assert.Equal("just now", old.When);
        old.RefreshWhen(DateTime.UtcNow.AddMinutes(7));
        Assert.Equal("7 min ago", old.When);
        await Task.CompletedTask;
    });

    [Fact]
    public Task The_welcome_screen_says_what_is_wrong_before_signing_in() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        var (window, model) = Headless.Open(service);
        service.Set(FakeService.SignedOut() with { Problem = "The desktop keyring could not be used." });
        Headless.Settle();

        Assert.True(model.ShowWelcome);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text?.Contains("keyring could not be used", StringComparison.Ordinal) == true);

        // Nothing offers to try a keyring again when that is not what is wrong.
        Button? TryAgain() => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(button => button.IsEffectivelyVisible && Equals(button.Content, "Try the keyring again"));
        Assert.Null(TryAgain());

        // The keyring could not be used: it can be tried again, from here, and is while the user waits.
        service.Set(FakeService.SignedOut() with { Problem = "No keyring answered in this desktop session.", Account = FakeService.SignedOut().Account with { KeyringUnavailable = true } });
        Headless.Settle();
        Headless.Screenshot(window, "01c-no-keyring");
        Assert.NotNull(TryAgain());

        // And there is no signing in without it: the button is not there to press.
        Assert.False(model.Welcome.CanSignIn);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible && button.Command == model.Welcome.SignInCommand);
        await model.Welcome.RetryKeyringCommand.ExecuteAsync(null);
        Assert.Equal(Methods.RetryKeyring, service.Calls[^1].Method);

        service.Set(FakeService.SignedOut() with { Account = FakeService.SignedOut().Account with { KeyringUnavailable = true, Starting = true } });
        Headless.Settle();
        Assert.Null(TryAgain());
        Assert.False(model.Welcome.CanSignIn);

        // The keyring answers and has no key for what is kept here: it can be tried again, or what was kept set aside.
        // That second way is asked about first, and says what it costs; nothing is sent before the answer.
        Button? Named(string content) => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(button => button.IsEffectivelyVisible && Equals(button.Content, content));
        service.Set(FakeService.SignedOut() with { Problem = "The desktop keyring has no key for what DA Drive keeps on this computer.", Account = FakeService.SignedOut().Account with { StoredSecretsLocked = true } });
        Headless.Settle();
        Assert.NotNull(TryAgain());
        Assert.NotNull(Named("Start afresh on this computer…"));
        Assert.Null(Named("Start afresh"));
        Headless.Screenshot(window, "01d-keyring-has-no-key");
        var before = service.Calls.Count;
        await model.Welcome.StartAfreshCommand.ExecuteAsync(null);
        Assert.Equal(before, service.Calls.Count);
        model.Welcome.AskStartAfreshCommand.Execute(null);
        Headless.Settle();
        Assert.Null(Named("Start afresh on this computer…"));
        Assert.NotNull(Named("Start afresh"));
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text?.Contains("open again only once you paste your DA Drive code", StringComparison.Ordinal) == true);
        Headless.Screenshot(window, "01e-start-afresh-question");
        Assert.Equal(before, service.Calls.Count);
        model.Welcome.CancelStartAfreshCommand.Execute(null);
        Headless.Settle();
        Assert.Null(Named("Start afresh"));
        Assert.Equal(before, service.Calls.Count);
        model.Welcome.AskStartAfreshCommand.Execute(null);
        await model.Welcome.StartAfreshCommand.ExecuteAsync(null);
        Assert.Equal(Methods.StartAfresh, service.Calls[^1].Method);
        Assert.False(model.Welcome.IsConfirmingAfresh);
    });

    [Fact]
    public Task The_welcome_screen_asks_for_nothing_to_be_typed() => Headless.RunAsync(async () =>
    {
        // Signing in is on Proton's page in the browser, nowhere else: no password is ever typed into DA Drive.
        var service = new FakeService();
        var (window, model) = Headless.Open(service);
        Headless.Settle();

        Assert.True(model.Welcome.CanSignIn);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), box => box.IsEffectivelyVisible);

        // Nor while it waits for the browser. (No link is given here: the app would open it in the real browser.)
        service.Set(FakeService.SignedOut() with { Account = FakeService.SignedOut().Account with { SignInInProgress = true } });
        Headless.Settle();
        Assert.False(model.Welcome.CanSignIn);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), box => box.IsEffectivelyVisible);
        await Task.CompletedTask;
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task Signed_in_the_overview_shows_status_storage_and_activity(string theme) => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service, theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);

        Assert.True(model.ShowShell);

        // What is left of the sync, not how many transfers happen to be running (a dozen at most, whatever waits
        // behind them: "Syncing 12 items…" stood there for as long as a large sync took).
        Assert.Equal("Syncing: about 2,340 items left", model.Overview.Headline);
        Assert.Equal("2 items are being synced right now.", model.Overview.Detail);
        Assert.True(model.Overview.ShowsSyncProgress);
        Assert.Equal(74, model.Overview.SyncPercent);
        Assert.Equal("1.5 TB of 3 TB used", model.Overview.StorageText);
        Assert.Equal(7, model.Overview.Activity.Count);
        Assert.StartsWith("Failed: The file is in use", model.Overview.Activity[5].What);
        Assert.Equal(("Folder created here", "FolderIcon"), (model.Overview.Activity[6].What, model.Overview.Activity[6].Icon));
        Headless.Screenshot(window, $"03-overview-{theme}");
        await Task.CompletedTask;
    });

    /// <summary>
    /// Review of 16 December, B1: a program held was allowed or blocked for good, by its name, and its banner named one
    /// folder. It is allowed this time first (until it ends), or for good by its program file where DA Drive can tell it
    /// by that; a script, whose program file is its interpreter's, is answered for that run only. Every folder is named.
    /// </summary>
    [Fact]
    public Task A_held_program_is_allowed_this_time_or_for_good_by_its_file_and_a_script_for_its_run_only() => Headless.RunAsync(async () =>
    {
        var at = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
        var tool = new HeldProgramInfo("sync-tool", "/home/u/Drive", 21, at, "/usr/bin/sync-tool", "/usr/bin/sync-tool", true, ["/home/u/Drive", "/home/u/Work"]);
        var script = new HeldProgramInfo("duplicity", "/home/u/Drive", 22, at.AddSeconds(1), "duplicity (/usr/bin/python3.12)", "/usr/bin/python3.12", false, ["/home/u/Drive"]);
        var service = new FakeService { State = FakeService.Busy() with { HeldPrograms = [tool, script] } };
        var (window, model) = Headless.Open(service);

        Assert.Equal(2, model.Banners.Count);
        var first = model.Banners[0];
        Assert.Equal("\"sync-tool\" is opening many files that are on your Drive only (21 so far).", first.Message);
        Assert.Contains("downloaded into \"Drive\" and \"Work\".", first.Detail, StringComparison.Ordinal);
        Assert.Contains("\"Always\" is kept for its program file, /usr/bin/sync-tool, and", first.Detail, StringComparison.Ordinal);
        Assert.Equal(("Allow this time", "Always allow", "Always block"), (first.ActionLabel, first.OtherActionLabel, first.ThirdActionLabel));
        var second = model.Banners[1];
        Assert.Equal(("Allow this time", "Block this time", false), (second.ActionLabel, second.OtherActionLabel, second.HasThirdAction));
        Assert.Contains("It runs as python3.12, as other programs do", second.Detail, StringComparison.Ordinal);
        Headless.Screenshot(window, "04d-held-programs");

        await first.Action.ExecuteAsync(null);
        Assert.Equal(Methods.AnswerProgram, service.Calls[^1].Method);
        Assert.Equal(new ProgramAnswerRequest("/usr/bin/sync-tool", true, false), service.Calls[^1].Parameters);
        await first.OtherAction.ExecuteAsync(null);
        Assert.Equal(new ProgramAnswerRequest("/usr/bin/sync-tool", true, true), service.Calls[^1].Parameters);
        await first.ThirdAction.ExecuteAsync(null);
        Assert.Equal(new ProgramAnswerRequest("/usr/bin/sync-tool", false, true), service.Calls[^1].Parameters);
        await second.OtherAction.ExecuteAsync(null);
        Assert.Equal(new ProgramAnswerRequest("duplicity (/usr/bin/python3.12)", false, false), service.Calls[^1].Parameters);
    });

    /// <summary>
    /// Once a program had been allowed or blocked, the settings page took itself for changed for good ("You have changes
    /// that are not saved", whatever was done), and so followed the service no more: the lists were never sent with the
    /// rest, nor shown. They are listed, each to be forgotten, and count for nothing else.
    /// </summary>
    [Fact]
    public Task Programs_remembered_are_listed_to_be_forgotten_and_do_not_leave_the_settings_changed() => Headless.RunAsync(async () =>
    {
        var busy = FakeService.Busy();
        var service = new FakeService { State = busy with { Settings = busy.Settings with { AllowedPrograms = ["/usr/bin/restic", "rsync"], BlockedPrograms = ["/usr/bin/tracker-miner"] } } };
        var (window, model) = Headless.Open(service);
        var settings = model.Settings;

        Assert.False(settings.IsChanged);
        Assert.Equal(
            [("restic", "Allowed: /usr/bin/restic"), ("rsync", "Allowed, by its name alone: any program of that name"), ("tracker-miner", "Blocked: /usr/bin/tracker-miner")],
            settings.RememberedPrograms.Select(p => (p.Name, p.Detail)).ToArray());

        // A setting changed elsewhere is followed.
        service.Set(service.State! with { Settings = service.State!.Settings with { DamageCheckDays = 7 } });
        Headless.Settle();
        Assert.Equal(7m, settings.DamageCheckDays);
        Assert.False(settings.IsChanged);

        await settings.ForgetProgramCommand.ExecuteAsync(settings.RememberedPrograms[0]);
        Assert.Equal((Methods.ForgetProgram, (object?)new ForgetProgramRequest("/usr/bin/restic")), service.Calls[^1]);
        await Task.CompletedTask;
    });

    /// <summary>
    /// A request to delete for good that DA Drive refused stays across the top of the window until the user has seen it
    /// there: the desktop's notification of it passes, and may not have been taken (review of 15 December).
    /// </summary>
    [Fact]
    public Task A_refused_deletion_shows_across_the_top_until_it_is_seen_and_a_later_one_shows_again() => Headless.RunAsync(async () =>
    {
        var at = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var first = new RefusedDeletionInfo(12, "They went to the trash less than three days ago.", at);
        var service = new FakeService { State = FakeService.Busy() with { RefusedDeletions = [first] } };
        var (window, model) = Headless.Open(service);

        var banner = Assert.Single(model.Banners);
        Assert.StartsWith("DA Drive did not delete 12 items for good (", banner.Message, StringComparison.Ordinal);
        Assert.Equal("It was asked to delete them from your Drive's trash. They went to the trash less than three days ago. If it was not you who asked, a program on this computer did.", banner.Detail);
        Assert.Equal("I have seen this", banner.ActionLabel);
        Headless.Screenshot(window, "04c-refused-deletion");

        // Seen: gone, and not back with the next word from the service of the same one.
        await banner.Action.ExecuteAsync(null);
        Assert.Empty(model.Banners);
        service.Set(service.State!);
        Headless.Settle();
        Assert.Empty(model.Banners);

        // A later one shows again.
        service.Set(service.State! with { RefusedDeletions = [new RefusedDeletionInfo(1, "It is, or may be, the header file of an encrypted folder.", at.AddMinutes(5)), first] });
        Headless.Settle();
        Assert.StartsWith("DA Drive did not delete an item for good (", Assert.Single(model.Banners).Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_move_that_changes_exclusions_stays_visible_until_acknowledged() => Headless.RunAsync(async () =>
    {
        var state = FakeService.Busy();
        var move = new MovedExclusionInfo("after/sub/keep.txt", DateTime.UtcNow);
        var folder = state.Folders[0] with { MovedExclusion = move };
        var service = new FakeService { State = state with { Folders = [folder] } };
        var (window, model) = Headless.Open(service);
        try
        {
            var banner = Assert.Single(model.Banners);
            Assert.Contains("Documents", banner.Message);
            Assert.Contains("after/sub/keep.txt", banner.Detail);
            Assert.Contains("won’t sync", banner.Detail);
            Headless.Screenshot(window, "moved-exclusions");
            await banner.Action.ExecuteAsync(null);
            service.Set(service.State!);
            Headless.Settle();
            Assert.Empty(model.Banners);
            service.Set(state with { Folders = [folder with { MovedExclusion = move with { AtUtc = move.AtUtc.AddMinutes(1) } }] });
            Headless.Settle();
            Assert.Single(model.Banners);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Held_removals_show_across_the_top_and_answering_one_tells_the_service() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.NeedsAttention() };
        var (window, model) = Headless.Open(service);

        Assert.Equal(2, model.Banners.Count);
        Assert.Contains("\"Taxes\" in \"Documents\" is missing here", model.Banners[0].Message);
        Assert.Contains("412+", model.Banners[1].Message);
        Assert.Contains("in \"Documents\"", model.Banners[1].Message);
        Assert.Equal("Something needs your attention", model.Overview.Headline);
        Headless.Screenshot(window, "04-held-removals");

        // An answer that removes is asked twice: a click opens the question, and only "yes" tells the service.
        await model.Banners[1].Action.ExecuteAsync(null);
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.ConfirmMassRemoval);
        Assert.Contains("Let the 412 files held so far go ahead?", model.Banners[1].Question);
        Headless.Settle();
        Headless.Screenshot(window, "04a-held-removal-question");
        await model.Banners[1].Confirm.ExecuteAsync(null);
        Assert.Equal((Methods.ConfirmMassRemoval, (object?)new MassRemovalRequest("ToDrive", 1, 37)), service.Calls[^1]);

        await model.Banners[0].Action.ExecuteAsync(null);
        model.Banners[0].Cancel.Execute(null);
        Assert.False(model.Banners[0].IsAsking);
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.ConfirmFolderRemoval);
        await model.Banners[0].Action.ExecuteAsync(null);
        await model.Banners[0].Confirm.ExecuteAsync(null);
        Assert.Equal((Methods.ConfirmFolderRemoval, (object?)new RemoteIdRequest("taxes")), service.Calls[^1]);
    });

    /// <summary>
    /// Proton changed something this build cannot follow (its encryption, above all): the service stopped syncing. The
    /// window says so first of all, the desktop is told once, and "Sync anyway" is asked about before it is sent.
    /// </summary>
    [Fact]
    public Task A_change_of_Protons_says_update_and_sync_anyway_is_asked_first() => Headless.RunAsync(async () =>
    {
        var state = FakeService.NeedsAttention() with
        {
            ProtonChange = new ProtonChangeInfo("NewEncryption", "an item on the Drive has a key in a form this build does not know", DateTime.UtcNow, false),
        };
        var service = new FakeService { State = state };
        var notices = new List<string>();
        var (window, model) = Headless.Open(service, notify: (summary, _) =>
        {
            notices.Add(summary);

            return Task.CompletedTask;
        });

        Assert.Equal("Proton's Drive has started using a new kind of encryption. Update DA Drive.", model.Banners[0].Message);
        Assert.Contains("an item on the Drive has a key in a form this build does not know", model.Banners[0].Detail);
        Assert.Equal("Update DA Drive: syncing has stopped", model.Overview.Headline);
        Assert.Equal("Proton's Drive has started using a new kind of encryption. Update DA Drive. Syncing has stopped on this computer, and nothing here was changed; see above.", model.Overview.Detail);
        Assert.Equal(["DA Drive: Proton's Drive has started using a new kind of encryption. Update DA Drive."], notices);
        Headless.Screenshot(window, "04c-proton-change");

        // A new state of the same: the desktop is not told again.
        service.Set(state with { Reminder = null });
        Headless.Settle();
        Assert.Single(notices);

        await model.Banners[0].OtherAction.ExecuteAsync(null);
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.SyncDespiteProtonChange);
        Assert.Contains("Only if you are sure this is a false alarm", model.Banners[0].Question);
        await model.Banners[0].Confirm.ExecuteAsync(null);
        Assert.Equal(Methods.SyncDespiteProtonChange, service.Calls[^1].Method);

        // Proton refusing this version is no alarm that could be false: no "Sync anyway".
        service.Set(state with { ProtonChange = new ProtonChangeInfo("AppRefused", "Proton answered that this app must be updated (code 5003)", DateTime.UtcNow, false) });
        Headless.Settle();
        Assert.Equal("Proton no longer accepts this version of DA Drive. Update DA Drive.", model.Banners[0].Message);
        Assert.False(model.Banners[0].HasOtherAction);
    });

    /// <summary>
    /// The owner, 2026-12-05: a folder moved into another showed "Done" beside its new folder, and what had happened was
    /// not clear. A move or rename says what it was, on which side, from where and to where; a removal says why.
    /// </summary>
    [Fact]
    public void The_history_says_what_a_move_rename_or_removal_was()
    {
        string What(TransferDirection direction, string name, string folder, string? oldName = null, string? oldFolder = null) =>
            new ActivityItemViewModel(new ActivityInfo(1, name, folder, direction, ActivityStatus.Done, 1, null, null, DateTime.UtcNow, OldName: oldName, OldFolder: oldFolder)).What;

        Assert.Equal("Moved here, as on the Drive: from “Documents” to “Archive/2024”", What(TransferDirection.MoveHere, "Photos", "Archive/2024", "Photos", "Documents"));
        Assert.Equal("Moved on the Drive, as here: from “the folder's top” to “Archive”", What(TransferDirection.MoveOnDrive, "a.txt", "Archive", "a.txt", ""));
        Assert.Equal("Renamed on the Drive, as here: from “old.txt”", What(TransferDirection.MoveOnDrive, "new.txt", "Work", "old.txt", "Work"));
        Assert.Equal("Moved and renamed here, as on the Drive: from “Work/old.txt” to “Archive”", What(TransferDirection.MoveHere, "new.txt", "Archive", "old.txt", "Work"));
        Assert.Equal("Moved to the Trash here: it is gone from this folder on the Drive", What(TransferDirection.RemoveHere, "a.txt", "Work"));
        Assert.Equal("Moved to the Drive's trash, as it was removed here", What(TransferDirection.RemoveFromDrive, "a.txt", "Work"));

        // The move says where to itself: the folder beside it is not shown as well.
        Assert.Equal(string.Empty, new ActivityItemViewModel(new ActivityInfo(1, "Photos", "Archive", TransferDirection.MoveHere, ActivityStatus.Done, 1, null, null, DateTime.UtcNow, OldName: "Photos", OldFolder: "")).Folder);
    }

    /// <summary>
    /// Found by the review of rc.10: the question "Forget that … is encrypted?" went away whenever the card was made
    /// anew, which a folder that syncs or is checked does all the time. It stays while it is about the same folder.
    /// </summary>
    [Fact]
    public Task A_forget_question_stays_while_its_card_is_made_anew() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (_, model) = Headless.Open(service);
        service.Paths["found"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("docs", "Documents"), new DrivePlaceInfo("found", "Found")]);
        var folder = service.State!.Folders[0] with { FoundEncryptedId = "found" };
        service.Set(service.State! with { Folders = [folder, .. service.State!.Folders.Skip(1)] });
        model.SelectedPage = model.Folders;
        Headless.Settle();

        await model.Folders.Folders[0].AskForgetFoundCommand.ExecuteAsync(null);
        Assert.Contains("Documents/Found", model.Folders.Folders[0].ForgetQuestion, StringComparison.Ordinal);
        service.Set(service.State! with { Folders = [folder with { Status = FolderStatus.UpToDate }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        Assert.Contains("Documents/Found", model.Folders.Folders[0].ForgetQuestion, StringComparison.Ordinal);
        await model.Folders.Folders[0].ForgetFoundCommand.ExecuteAsync(null);
        Assert.Equal((Methods.ForgetEncryptedInside, new FoundEncryptedRequest(folder.Id, "found")), (service.Calls[^1].Method, (FoundEncryptedRequest)service.Calls[^1].Parameters!));

        // About another folder now: the question is not carried over.
        await model.Folders.Folders[0].AskForgetFoundCommand.ExecuteAsync(null);
        service.Set(service.State! with { Folders = [folder with { FoundEncryptedId = "other" }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        Assert.Null(model.Folders.Folders[0].ForgetQuestion);
    });

    /// <summary>
    /// The owner, 2026-12-07: the monthly check for damage should also be there on demand. Each folder's card says when
    /// it was last checked, has "Check for damage now", and says how far a check under way has got.
    /// </summary>
    [Fact]
    public Task A_folders_card_checks_for_damage_on_demand_and_says_how_far_it_has_got() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var folder = service.State!.Folders[0] with { Status = FolderStatus.UpToDate, Paused = false, DamageCheckedUtc = new DateTime(2026, 12, 3, 9, 30, 0, DateTimeKind.Utc) };
        service.Set(service.State! with { Folders = [folder, .. service.State!.Folders.Skip(1)] });
        model.SelectedPage = model.Folders;
        Headless.Settle();

        var card = model.Folders.Folders[0];
        Assert.StartsWith("Last checked for damage: 3 Dec 2026", card.DamageCheckText, StringComparison.Ordinal);
        Assert.True(card.CanCheckForDamage);
        await card.CheckForDamageNowCommand.ExecuteAsync(null);
        Assert.Equal((Methods.CheckForDamageNow, new FolderIdRequest(folder.Id)), (service.Calls[^1].Method, (FolderIdRequest)service.Calls[^1].Parameters!));

        service.Set(service.State! with { Folders = [folder with { CheckingForDamage = true, DamageCheckRead = 1234, DamageCheckTotal = 4500 }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        card = model.Folders.Folders[0];
        Assert.Contains("Checked 1,234 of 4,500 files in the current pass.", card.DamageCheckText, StringComparison.Ordinal);
        Assert.False(card.CanCheckForDamage);
        Headless.Screenshot(window, "08c-folders-checking-for-damage");

        // Paused: nothing to check with.
        service.Set(service.State! with { Folders = [folder with { Paused = true, Status = FolderStatus.Paused }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        Assert.False(model.Folders.Folders[0].CanCheckForDamage);
    });

    /// <summary>
    /// The owner, 2026-12-26: Overview showed nothing of a folder uploaded from the Drive page. Its line says what came of
    /// it, and from where to where; it is not counted among what is being synced.
    /// </summary>
    [Theory]
    [InlineData(1040)]
    [InlineData(760)]
    public Task Overview_shows_what_was_uploaded_and_downloaded_from_the_Drive_page(int width) => Headless.RunAsync(() =>
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var busy = FakeService.Busy();
        ActivityInfo Line(string name, TransferDirection direction, ActivityStatus status, ActivityTransferInfo transfer, string? error = null, long? size = null, bool newVersion = false) =>
            new(0, name, string.Empty, direction, status, status == ActivityStatus.InProgress ? 0.4 : 1, size, error, DateTime.UtcNow, NewVersion: newVersion, Transfer: transfer);
        var service = new FakeService
        {
            State = busy with
            {
                Activity =
                [
                    Line("Camera", TransferDirection.Upload, ActivityStatus.InProgress, new(Path.Combine(home, "Pictures"), "Drive", Folder: new(19, 20, 5_000_000_000, 21_000_000_000, 10_000_000, new("film.mkv", 4_000_000_000, 20_000_000_000, Checking: true)))),
                    Line("disk image.iso", TransferDirection.Upload, ActivityStatus.InProgress, new(home, "Drive", File: new(10_000_000_000, false, 10_000_000)), size: 10_000_000_000),
                    Line("Holiday 2026", TransferDirection.Upload, ActivityStatus.Done, new(Path.Combine(home, "Pictures"), "Drive: Trips", "Uploaded 3,400 files")),
                    Line("Camera", TransferDirection.Upload, ActivityStatus.Failed, new(Path.Combine(home, "Pictures"), "Drive"), "3 of 20 files did not go up; the first: \"photo\u202Egpj.exe\" (There is already another file of this name there, and nothing is written over). What went up is on your Drive, in \"Camera\". Resume goes on from there."),
                    Line("Trip", TransferDirection.Upload, ActivityStatus.Cancelled, new(home, "Drive"), "DA Drive ended before this was done. What went up is on your Drive, in \"Trip\". Resume goes on from there."),
                    Line("plan.odt", TransferDirection.Download, ActivityStatus.Done, new("/mnt/usb", "Drive: Work/2019"), size: 3_000_000),
                    Line("minutes.odt", TransferDirection.Upload, ActivityStatus.Done, new(home, "Drive: Shared with me"), newVersion: true),
                    Line("budget.ods", TransferDirection.Upload, ActivityStatus.Done, new(null, "Drive: Work", "An earlier version was made the newest again")),
                    .. busy.Activity,
                ],
            },
        };
        var (window, model) = Headless.Open(service);
        window.Width = width;
        var overview = model.Pages.OfType<OverviewViewModel>().Single();
        model.SelectedPage = overview;
        Headless.Settle();

        const string failed = "Failed: 3 of 20 files did not go up; the first: \"photo\u202Egpj.exe\" (There is already another file of this name there, and nothing is written over). What went up is on your Drive, in \"Camera\". Resume goes on from there.";
        Assert.Equal(
            [
                ("19 of 20 files are on your Drive · 5 GB of 21 GB · 10 MB/s · ~26 min left", "~/Pictures → Drive", "UploadIcon", true),
                ("Uploading 4 GB of 10 GB · 10 MB/s · ~10 min left", "~ → Drive", "UploadIcon", true),
                ("Uploaded 3,400 files", "~/Pictures → Drive: Trips", "UploadIcon", false),
                (failed, "~/Pictures → Drive", "UploadIcon", false),
                ("Stopped. DA Drive ended before this was done. What went up is on your Drive, in \"Trip\". Resume goes on from there.", "~ → Drive", "UploadIcon", false),
                ("Downloaded · " + Desktop.Bytes(3_000_000), "Drive: Work/2019 → /mnt/usb", "DownloadIcon", false),
                ("Uploaded a new version", "~ → Drive: Shared with me", "UploadIcon", false),
                ("An earlier version was made the newest again", "Drive: Work", "UploadIcon", false),
            ],
            overview.Activity.Take(8).Select(line => (line.What, line.Route, line.Icon, line.ShowProgress)));

        Assert.Equal(["Checking 4 GB of 20 GB (20%): film.mkv", "", ""], overview.Activity.Take(3).Select(line => line.FileWhat));

        // Two of the sync folders' files are on their way: the folder going up from the Drive page is not a third.
        Assert.Equal("2 items are being synced right now.", overview.Detail);

        // Why one failed is there to its end, on as many lines as it takes; and a name in it cannot turn the line around.
        var why = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.StartsWith("Failed: 3 of 20 files", StringComparison.Ordinal) == true);
        Assert.Equal(failed.Replace('\u202E', '\uFFFD'), why.Text);
        Assert.True(why.Bounds.Height > 20 && why.TextLayout.TextLines.All(line => !line.HasCollapsed), $"cut off, at {why.Bounds}");
        Headless.Screenshot(window, $"01t-overview-transfers-{width}");

        return Task.CompletedTask;
    });

    /// <summary>
    /// The owner, 2026-12-06: "Uploaded" beside a file's name was not useful: it said neither where from nor where to, nor
    /// whether it was a new file or a new version of one there already. Each line now says both.
    /// </summary>
    [Fact]
    public void A_line_says_whether_a_file_is_new_or_a_new_version_and_where_it_came_from_and_went()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folder = new FolderInfo(3, Path.Combine(home, "Documents", "Work"), "remote-3", "Work", false, FolderStatus.UpToDate, null);
        ActivityItemViewModel Line(TransferDirection direction, bool newVersion, string inside = "2019", ActivityStatus status = ActivityStatus.Done) =>
            new(new ActivityInfo(3, "report.pdf", inside, direction, status, 1, 52_980_000, null, DateTime.UtcNow, NewVersion: newVersion), folder);

        var up = Line(TransferDirection.Upload, newVersion: true);
        Assert.StartsWith("Uploaded a new version · ", up.What, StringComparison.Ordinal);
        Assert.Equal("~/Documents/Work/2019 → Drive: Work/2019", up.Route);

        var down = Line(TransferDirection.Download, newVersion: false, inside: "");
        Assert.StartsWith("Downloaded, new here · ", down.What, StringComparison.Ordinal);
        Assert.Equal("Drive: Work → ~/Documents/Work", down.Route);

        Assert.StartsWith("Uploaded, new on the Drive", Line(TransferDirection.Upload, newVersion: false).What, StringComparison.Ordinal);
        Assert.StartsWith("Waiting to download a new version", Line(TransferDirection.Download, newVersion: true, status: ActivityStatus.Waiting).What, StringComparison.Ordinal);
        Assert.Equal("Drive: Work/2019", Line(TransferDirection.RemoveFromDrive, newVersion: false).Route);
        Assert.Equal("~/Documents/Work/2019", Line(TransferDirection.RemoveHere, newVersion: false).Route);

        // Taken for the Drive's, or unchanged though written over: said so, with nothing sent, between both places.
        var matched = Line(TransferDirection.Matched, newVersion: false);
        Assert.Equal("Already on the Drive and the same: nothing sent", matched.What);
        Assert.Equal("~/Documents/Work/2019 ⇄ Drive: Work/2019", matched.Route);
        Assert.Equal("Written over with the same content: nothing sent", Line(TransferDirection.Unchanged, newVersion: false).What);

        // A folder outside the home folder is shown as it is.
        Assert.Equal("/mnt/data/Work", Desktop.Home("/mnt/data/Work", home));

        // In a folder with files on demand, a file from the Drive is shown here and not downloaded: tried on CachyOS,
        // the Overview said "Downloaded, new here · 20 MB" of a file that was not.
        ActivityItemViewModel Shown(bool newVersion, ActivityStatus status = ActivityStatus.Done) =>
            new(new ActivityInfo(3, "film.mkv", "", TransferDirection.Download, status, 1, 20_000_000, null, DateTime.UtcNow, NewVersion: newVersion, ShownOnly: true), folder);
        Assert.StartsWith("New on the Drive, shown here: not downloaded · ", Shown(newVersion: false).What, StringComparison.Ordinal);
        Assert.StartsWith("A new version on the Drive, shown here: not downloaded · ", Shown(newVersion: true).What, StringComparison.Ordinal);
        Assert.StartsWith("Showing here", Shown(newVersion: false, ActivityStatus.InProgress).What, StringComparison.Ordinal);
        Assert.Equal("Drive: Work → ~/Documents/Work", Shown(newVersion: false).Route);
    }

    /// <summary>
    /// Seen on a real account: "syncing" for minutes with nothing in Recent Activity. A folder that is only looking for
    /// changes, with nothing found to sync and nothing on its way, says so, apart from syncing.
    /// </summary>
    [Fact]
    public Task A_folder_only_looking_for_changes_says_checking_not_syncing() => Headless.RunAsync(async () =>
    {
        var busy = FakeService.Busy();
        var checking = busy with
        {
            Status = OverallStatus.Syncing,
            Activity = [],
            Folders = [.. busy.Folders.Select(f => f with { Status = FolderStatus.Syncing, ItemsLeft = null, Checking = true })],
        };
        var service = new FakeService { State = checking };
        var (_, model) = Headless.Open(service);
        Assert.Equal("Checking for changes…", model.StatusText);
        Assert.Equal("Checking for changes…", model.Overview.Headline);
        Assert.StartsWith("Nothing to sync so far", model.Overview.Detail, StringComparison.Ordinal);
        Assert.All(model.Folders.Folders, f => Assert.Equal("Checking for changes…", f.StatusText));

        // One that has something to sync says so.
        service.Set(checking with { Folders = [.. checking.Folders.Select((f, i) => i == 0 ? f with { Checking = false, ItemsLeft = 12 } : f)] });
        Headless.Settle();
        Assert.Equal("Syncing…", model.StatusText);
        Assert.Equal("Syncing…", model.Folders.Folders[0].StatusText);
        await Task.CompletedTask;
    });

    [Fact]
    public Task Saying_no_to_a_held_removal_keeps_it_and_the_folder_says_so_until_asked_again() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.NeedsAttention() };
        var (window, model) = Headless.Open(service);

        Assert.Equal(("Keep it on the Drive", "Keep them"), (model.Banners[0].OtherActionLabel, model.Banners[1].OtherActionLabel));
        await model.Banners[0].OtherAction.ExecuteAsync(null);
        Assert.Equal((Methods.DeclineFolderRemoval, (object?)new RemoteIdRequest("taxes")), service.Calls[^1]);
        await model.Banners[1].OtherAction.ExecuteAsync(null);
        Assert.Equal((Methods.DeclineMassRemoval, (object?)new MassRemovalRequest("ToDrive", 1, 37)), service.Calls[^1]);

        var state = FakeService.NeedsAttention();
        service.Set(state with { HeldFolderRemovals = [], HeldMassRemovals = [], Folders = [.. state.Folders.Select(f => f with { Declined = f.Id == 1 ? 38 : 0 })] });
        Headless.Settle();
        Assert.Empty(model.Banners);
        model.SelectedPage = model.Folders;
        var folder = model.Folders.Folders.Single(f => f.Info.Id == 1);
        Assert.Contains("You chose to keep 38 items", folder.Declined);
        Headless.Settle();
        Headless.Screenshot(window, "05b-declined-removals");

        await folder.AskAgainCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AskAgain, (object?)new FolderIdRequest(1)), service.Calls[^1]);
    });

    [Fact]
    public Task An_earlier_copy_of_a_folder_at_its_path_offers_the_three_ways_and_asks_before_many_files_go_to_the_Trash() => Headless.RunAsync(async () =>
    {
        const string Said = "What is at this folder's path now is an earlier copy of it (a snapshot brought back, it looks like): its files are the ones that were synced, as they were then. Nothing is synced until you choose what is to be done with it.";
        var service = new FakeService { State = FakeService.Busy() };
        var state = service.State!;
        void Folder(EarlierCopyInfo? copy, bool encrypted = false, string problem = Said)
        {
            service.Set(state with { Folders = [.. state.Folders.Select(f => f.Id == 1 ? f with { Status = FolderStatus.Missing, Problem = problem, EarlierCopy = copy, Encrypted = encrypted } : f)] });
            Headless.Settle();
        }

        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;
        Folder(new EarlierCopyInfo(KeepBothOffered: true));
        var folder = model.Folders.Folders.Single(f => f.Info.Id == 1);
        string[] Shown() => [.. window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.DataContext == folder && b.Content is string).Select(b => (string)b.Content!)
            .Where(label => label is "Bring this folder up to date from the Drive" or "Put the Drive back as this folder is" or "Keep both" or "Go ahead")];
        Assert.Equal(["Bring this folder up to date from the Drive", "Put the Drive back as this folder is", "Keep both"], Shown());
        Headless.Screenshot(window, "03m-folder-earlier-copy");

        await folder.PutDriveBackCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AnswerEarlierCopy, (object?)new EarlierCopyAnswer(1, EarlierCopyChoice.ToDrive)), service.Calls[^1]);
        await folder.BringUpToDateFromDriveCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AnswerEarlierCopy, (object?)new EarlierCopyAnswer(1, EarlierCopyChoice.FromDrive)), service.Calls[^1]);

        // Being carried out: nothing to choose. Then more files to the Trash than the limit: asked with that number.
        Folder(new EarlierCopyInfo(KeepBothOffered: true, Working: true), problem: "Bringing this folder up to date from the Drive: comparing it with the Drive first. Nothing is changed on the Drive.");
        folder = model.Folders.Folders.Single(f => f.Info.Id == 1);
        Assert.Empty(Shown());
        Folder(new EarlierCopyInfo(KeepBothOffered: true, FilesToTrash: 312), problem: "312 files here are not as they are on the Drive, or are not on the Drive at all: bringing the folder up to date from the Drive puts them in the Trash. Go ahead, or choose another way.");
        folder = model.Folders.Folders.Single(f => f.Info.Id == 1);
        Assert.Equal(["Go ahead", "Put the Drive back as this folder is", "Keep both"], Shown());
        Headless.Screenshot(window, "03n-folder-earlier-copy-go-ahead");
        await folder.GoAheadFromDriveCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AnswerEarlierCopy, (object?)new EarlierCopyAnswer(1, EarlierCopyChoice.FromDrive, 312)), service.Calls[^1]);

        // An encrypted folder: not "Keep both".
        Folder(new EarlierCopyInfo(KeepBothOffered: false), encrypted: true);
        folder = model.Folders.Folders.Single(f => f.Info.Id == 1);
        Assert.Equal(["Bring this folder up to date from the Drive", "Put the Drive back as this folder is"], Shown());
    });

    /// <summary>
    /// The state comes up to five times a second: a banner stays the same one, where it was, with its question open,
    /// and confirming lets through what the question named, not what is held by then.
    /// </summary>
    [Fact]
    public Task A_banners_open_question_survives_new_states_and_answers_what_it_asked() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.NeedsAttention() };
        var (_, model) = Headless.Open(service);
        var banner = model.Banners[1];

        await banner.Action.ExecuteAsync(null);
        service.Set(FakeService.NeedsAttention() with { HeldMassRemovals = [new HeldMassRemovalInfo("ToDrive", 1, 60, 700, DateTime.UtcNow)] });
        Headless.Settle();

        Assert.Same(banner, model.Banners[1]);
        Assert.Contains("700+", banner.Message);
        Assert.Contains("Let the 412 files held so far go ahead?", banner.Question);

        await banner.Confirm.ExecuteAsync(null);
        await banner.Confirm.ExecuteAsync(null);
        Assert.Equal([(Methods.ConfirmMassRemoval, (object?)new MassRemovalRequest("ToDrive", 1, 37))], service.Calls.Where(c => c.Method == Methods.ConfirmMassRemoval));
    });

    [Fact]
    public Task A_damaged_file_shows_across_the_top_with_restore_and_keep() => Headless.RunAsync(async () =>
    {
        var damaged = new DamagedFileInfo(
            1,
            "/home/jamie/Documents/Thesis.odt",
            "Its content changed while its size and time stayed as they were. A failing disk can do that; so can a program that puts a file's old time back after changing it (an encrypted container, by default): then keep this version. The copy on your Drive is not affected.",
            DateTime.UtcNow);
        var service = new FakeService { State = FakeService.Busy() with { Status = OverallStatus.NeedsAttention, DamagedFiles = [damaged] } };
        var (window, model) = Headless.Open(service);

        var banner = Assert.Single(model.Banners);
        Assert.Equal("\"Thesis.odt\" is damaged on this computer.", banner.Message);
        Assert.Equal(("Restore from Drive", "Keep this version"), (banner.ActionLabel, banner.OtherActionLabel));
        Assert.Equal("A file is damaged on this computer; see above.", model.Overview.Detail);
        Headless.Screenshot(window, "04b-damaged-file");

        await banner.Action.ExecuteAsync(null);
        Assert.Equal("Put the Drive's copy back? The file here is moved to the Trash.", banner.Question);
        Assert.Equal("Yes, restore from Drive", banner.ConfirmLabel);
        await banner.Confirm.ExecuteAsync(null);
        Assert.Equal((Methods.RestoreDamagedFile, (object?)new DamagedFileRequest(1, damaged.Path)), service.Calls[^1]);

        await banner.OtherAction.ExecuteAsync(null);
        await banner.Confirm.ExecuteAsync(null);
        Assert.Equal((Methods.KeepDamagedFile, (object?)new DamagedFileRequest(1, damaged.Path)), service.Calls[^1]);
    });

    /// <summary>
    /// A refusal or error is shown on every screen, the welcome one included, and stays until it is dismissed; signing
    /// out leaves nothing half done of the account before.
    /// </summary>
    [Fact]
    public Task Messages_show_on_every_screen_until_dismissed_and_signing_out_clears_what_was_half_done() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        model.Folders.StartAddingCommand.Execute(null);
        model.Folders.LocalPath = "/home/jamie/Projects";
        Assert.True(model.Folders.IsAdding);

        service.Set(FakeService.SignedOut());
        Headless.Settle();
        Assert.False(model.Folders.IsAdding);
        Assert.Equal(string.Empty, model.Folders.LocalPath);

        model.ShowMessage("Signing in did not work: the page was closed.");
        Assert.True(model.ShowMessageOutsideShell);
        Headless.Settle();
        Assert.Equal("Signing in did not work: the page was closed.", model.Message);
        Headless.Screenshot(window, "02b-welcome-message");
        model.DismissMessageCommand.Execute(null);
        Assert.False(model.ShowMessageOutsideShell);

        return Task.CompletedTask;
    });

    [Fact]
    public Task Signed_in_to_another_account_the_app_asks_which_account_the_computer_is_for_before_anything() => Headless.RunAsync(async () =>
    {
        var service = new FakeService
        {
            State = FakeService.Busy() with
            {
                Account = FakeService.Busy().Account with { Name = "second@proton.invalid", OtherAccount = new OtherAccountInfo("first@proton.invalid", Folders: 3, EncryptedFolders: 1, HasCode: true) },
            },
        };
        var (window, model) = Headless.Open(service);

        // No pages, no sidebar: only the question, with what is set up here for the other account.
        Assert.True(model.ShowOtherAccount);
        Assert.False(model.ShowShell || model.ShowWelcome);
        Assert.Equal("This computer is set up for first@proton.invalid. You have signed in as second@proton.invalid. Nothing is synced, and nothing has been changed, until you say which account this computer is for.", model.OtherAccountText);
        Assert.Equal("Set up here for it: 3 sync folders (1 of them encrypted), and its DA Drive code.", model.OtherAccountHas);
        Assert.Equal("Sign in as first@proton.invalid instead", model.SignInAsSetUpLabel);
        Headless.Settle();
        Headless.Screenshot(window, "02c-other-account");

        // Switching the computer over asks first, and says what goes; nothing is sent before the yes.
        var before = service.Calls.Count;
        model.AskToUseThisAccountCommand.Execute(null);
        Assert.True(model.IsConfirmingSwitch);
        Assert.Contains("That account's DA Drive code and the keys of its encrypted folders are removed from this computer", model.SwitchQuestion, StringComparison.Ordinal);
        Assert.Contains("Their files stay where they are", model.SwitchQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "02d-other-account-switch-question");
        model.CancelSwitchCommand.Execute(null);
        Assert.False(model.IsConfirmingSwitch);
        Assert.Equal(before, service.Calls.Count);

        // The usual answer: sign in as the account the computer is set up for. Then the yes to switching, the other time.
        await model.SignInAsSetUpAccountCommand.ExecuteAsync(null);
        Assert.Equal(Methods.SignInAsSetUpAccount, service.Calls[^1].Method);
        // It takes the other account's code and keys off this computer: not before a tick that the code is kept
        // elsewhere, asked for anew each time.
        model.AskToUseThisAccountCommand.Execute(null);
        Headless.Settle();
        Button Switch() => window.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible && Equals(button.Content, "Switch this computer"));
        Assert.True(model.AsksKeptOtherCode);
        Assert.False(Switch().IsEffectivelyEnabled);
        Assert.False(model.UseThisAccountCommand.CanExecute(null));
        model.KeptOtherCode = true;
        Headless.Settle();
        Assert.True(Switch().IsEffectivelyEnabled);
        model.CancelSwitchCommand.Execute(null);
        model.AskToUseThisAccountCommand.Execute(null);
        Assert.False(model.UseThisAccountCommand.CanExecute(null));
        model.KeptOtherCode = true;
        await model.UseThisAccountCommand.ExecuteAsync(null);
        Assert.Equal(Methods.UseThisAccount, service.Calls[^1].Method);

        // Answered (the service says so): the pages are back.
        service.Set(service.State with { Account = service.State.Account with { OtherAccount = null } });
        Assert.False(model.ShowOtherAccount);
        Assert.True(model.ShowShell);
    });

    [Fact]
    public Task An_item_not_made_by_DA_Drive_is_shown_from_its_folders_card_and_dealt_with_on_the_Drive_page() => Headless.RunAsync(async () =>
    {
        var changed = new DateTime(2026, 12, 2, 4, 30, 0, DateTimeKind.Utc);
        var service = new FakeService
        {
            State = FakeService.Busy() with
            {
                Code = new CodeInfo(true, true, "9XQ4", null),
                Folders =
                [
                    new FolderInfo(
                        1, "/home/jamie/Private", "vault", "Vault", false, FolderStatus.UpToDate, null, Encrypted: true,
                        EncryptionNote: "A file in this folder on the Drive was not made by DA Drive (added or renamed in Proton's web app, most likely): it is not encrypted like the rest, so it is not synced. Show it to encrypt it into the folder, move it out or remove it. Its name there: wg0.conf",
                        NotEncrypted: [new NotEncryptedItemInfo("w1", "papers", "wg0.conf", false)]),
                ],
            },
        };
        service.Drive["papers"] =
        [
            new DriveItemInfo("s1", "papers", "Scans", true, null, changed),
            new DriveItemInfo("w1", "papers", "wg0.conf", false, 312, changed, NotEncrypted: true),
            new DriveItemInfo("a1", "papers", "Album from the web", true, null, changed, NotEncrypted: true),
            new DriveItemInfo("c1", "papers", "Accounts.ods", false, 40, changed, ContentNotOurs: true),
            new DriveItemInfo("k1", "papers", "Will.odt", false, 48_000, changed),
        ];
        service.Surveys["a1"] = new NotEncryptedSurvey(Files: 37, Folders: 5, Bytes: 12_400_000, TooMany: false);
        service.Paths["papers"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("vault", "Vault"), new DrivePlaceInfo("papers", "Papers")]);
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = model.Folders;
        var card = model.Folders.Folders.Single();
        Assert.True(card.HasNotEncrypted);
        Headless.Settle();
        Headless.Screenshot(window, "07h-folders-not-encrypted-item");

        // From the card to the item itself: the Drive page, at the folder it is in, with it selected and said what it is.
        await card.ShowNotEncryptedCommand.ExecuteAsync(null);
        Assert.Same(drive, model.SelectedPage);
        Assert.Equal((Methods.DrivePath, (object?)new RemoteIdRequest("papers")), service.Calls.First(c => c.Method == Methods.DrivePath));
        Assert.Equal(["My files", "Vault", "Papers"], drive.Path.Select(c => c.Name));
        Assert.Equal("wg0.conf", drive.Selected?.Name);
        Assert.True(drive.Selected!.IsNotEncrypted && drive.Selected.IsMarked && !drive.Selected.IsHeld);
        Assert.Equal("Not encrypted, not synced", drive.Selected.ModifiedText);
        Assert.True(drive.ShowsNotEncrypted);
        Assert.StartsWith("\"wg0.conf\" was not made by DA Drive", drive.NotEncryptedText, StringComparison.Ordinal);
        Assert.Contains("not synced to any computer", drive.NotEncryptedText, StringComparison.Ordinal);

        // What cannot be done to it is not offered: a new name, or its versions.
        Assert.True(drive.SelectedIsFile && drive.HasSelection);
        Assert.False(drive.SelectedIsOwn || drive.SelectedIsOwnFile);
        var before = service.Calls.Count;
        drive.StartRenameCommand.Execute(null);
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.False(drive.IsPrompting);
        Assert.Equal(before, service.Calls.Count);
        Headless.Settle();
        Headless.Screenshot(window, "10d-drive-not-encrypted-item");

        // Encrypted into the folder only after a yes that says what that means; the folder is read again when it is done.
        var item = drive.Selected;
        await drive.StartEncryptCommand.ExecuteAsync(null);
        Assert.True(drive.IsConfirmingEncrypt);
        Assert.False(drive.ShowsNotEncrypted);
        Assert.Contains("synced to every computer that syncs this folder. Do this only for something you put there yourself: it is how something DA Drive did not make gets into the folder.", drive.EncryptQuestion, StringComparison.Ordinal);
        Assert.Equal(before, service.Calls.Count);
        Headless.Settle();
        Headless.Screenshot(window, "10e-drive-encrypt-question");
        drive.CancelModeCommand.Execute(null);
        Assert.Equal(before, service.Calls.Count);
        drive.Selected = item;
        await drive.StartEncryptCommand.ExecuteAsync(null);
        await drive.ConfirmEncryptCommand.ExecuteAsync(null);
        Assert.Equal((Methods.EncryptIntoFolder, (object?)new NotEncryptedRequest("w1", "wg0.conf")), service.Calls[^1]);
        Assert.Equal((Methods.EncryptIntoFolder, "Vault/Papers", "papers"), (service.Places[^1].Method, service.Places[^1].Place!.Shown, service.Places[^1].Place!.Folders[^1]));
        Assert.False(drive.IsPrompting);
        var listings = service.Calls.Count(c => c.Method == Methods.StartListing);
        service.Set(service.State with { Transfers = [new TransferInfo(41, "wg0.conf", TransferDirection.Upload, ActivityStatus.InProgress, 0.4, null)] });
        Assert.Equal(listings, service.Calls.Count(c => c.Method == Methods.StartListing));
        service.Set(service.State with { Transfers = [new TransferInfo(41, "wg0.conf", TransferDirection.Upload, ActivityStatus.Done, 1, null)] });
        Headless.Settle();
        Assert.Equal(listings + 1, service.Calls.Count(c => c.Method == Methods.StartListing));

        // Downloaded, moved out and trashed by the requests made for such an item, each saying what it does to it.
        drive.Selected = drive.Items.Single(i => i.Name == "wg0.conf");
        item = drive.Selected;
        await drive.DownloadAsync(item, "/home/jamie/Downloads/wg0 as it is.conf", drive.CurrentPlace);
        Assert.Equal((Methods.DownloadNotEncrypted, (object?)new DownloadRequest("w1", "wg0 as it is.conf", "/home/jamie/Downloads")), service.Calls[^1]);
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.Equal("Move \"wg0.conf\" out of the encrypted folder, as it is, to a folder that is not encrypted:", drive.MoveHeading);
        await drive.ConfirmMoveCommand.ExecuteAsync(null);
        Assert.Equal((Methods.MoveNotEncryptedOut, (object?)new MoveRequest("w1", "root", false)), service.Calls.Last(c => c.Method is Methods.MoveNotEncryptedOut or Methods.MoveDriveItem));
        drive.Selected = drive.Items.Single(i => i.Name == "wg0.conf");
        drive.StartTrashCommand.Execute(null);
        Assert.Contains("It was never synced, so nothing changes on your computers.", drive.TrashQuestion, StringComparison.Ordinal);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal((Methods.TrashNotEncrypted, (object?)new RemoteIdRequest("w1")), service.Calls.Last(c => c.Method is Methods.TrashNotEncrypted or Methods.TrashDriveItem));

        // A folder is counted on the Drive first: the question says how much the yes is for, and the yes is for that.
        drive.Selected = drive.Items.Single(i => i.Name == "Album from the web");
        await drive.StartEncryptCommand.ExecuteAsync(null);
        Assert.Equal((Methods.SurveyNotEncrypted, (object?)new RemoteIdRequest("a1")), service.Calls[^1]);
        Assert.Contains("with everything in it (37 files and 4 folders, 12.4 MB)", drive.EncryptQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "10f-drive-encrypt-folder-question");
        await drive.ConfirmEncryptCommand.ExecuteAsync(null);
        Assert.Equal((Methods.EncryptIntoFolder, (object?)new NotEncryptedRequest("a1", "Album from the web", new NotEncryptedSurvey(37, 5, 12_400_000, false))), service.Calls[^1]);

        // One that holds more than a yes is to cover is not asked about at all.
        service.Surveys["a1"] = new NotEncryptedSurvey(2000, 40, 1, TooMany: true);
        drive.Selected = drive.Items.Single(i => i.Name == "Album from the web");
        await drive.StartEncryptCommand.ExecuteAsync(null);
        Assert.False(drive.IsPrompting);
        Assert.Contains("holds too much to be taken into the encrypted folder on one yes", model.Message, StringComparison.Ordinal);
        model.DismissMessageCommand.Execute(null);

        // One of the user's own names with something else under it: said as that, and not to be taken in or moved.
        drive.Selected = drive.Items.Single(i => i.Name == "Accounts.ods");
        Assert.True(drive.Selected.IsContentNotOurs && drive.Selected.IsMarked && drive.ShowsNotEncrypted);
        Assert.Equal("Changed on the Drive, not synced", drive.Selected.ModifiedText);
        Assert.StartsWith("\"Accounts.ods\" has the name of one of your files, but what is on the Drive under it is not what DA Drive put there", drive.NotEncryptedText, StringComparison.Ordinal);
        Assert.False(drive.SelectedIsNotEncrypted || drive.SelectedCanMove || drive.SelectedIsOwn || drive.SelectedIsOwnFile);
        var untouched = service.Calls.Count;
        await drive.StartEncryptCommand.ExecuteAsync(null);
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.False(drive.IsPrompting);
        Assert.Equal(untouched, service.Calls.Count);
        Headless.Settle();
        Headless.Screenshot(window, "10g-drive-own-name-other-content");
        await drive.DownloadAsync(drive.Selected, "/home/jamie/Downloads/what is there.bin", drive.CurrentPlace);
        Assert.Equal((Methods.DownloadNotEncrypted, (object?)new DownloadRequest("c1", "what is there.bin", "/home/jamie/Downloads")), service.Calls[^1]);
        drive.StartTrashCommand.Execute(null);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal((Methods.TrashNotEncrypted, (object?)new RemoteIdRequest("c1")), service.Calls.Last(c => c.Method is Methods.TrashNotEncrypted or Methods.TrashDriveItem));

        // An item like any other beside it is handled as ever, with nothing said.
        drive.Selected = drive.Items.Single(i => i.Name == "Will.odt");
        Assert.False(drive.ShowsNotEncrypted);
        Assert.True(drive.SelectedIsOwn && drive.SelectedIsOwnFile);
        await drive.DownloadAsync(drive.Selected, "/home/jamie/Downloads/Will.odt", drive.CurrentPlace);
        Assert.Equal(Methods.Download, service.Calls[^1].Method);
        drive.StartTrashCommand.Execute(null);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal(Methods.TrashDriveItem, service.Calls.Last(c => c.Method is Methods.TrashNotEncrypted or Methods.TrashDriveItem).Method);

        // An item that has gone meanwhile: the page opens at its folder, and says so.
        service.Drive["papers"].RemoveAll(i => i.Id == "w1");
        await drive.ShowAsync("papers", "w1");
        Assert.Null(drive.Selected);
        Assert.Equal("That item is no longer in this folder.", model.Message);
    });

    [Fact]
    public Task The_versions_of_a_file_are_shown_and_one_is_downloaded_or_restored_only_after_a_yes() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var made = new DateTime(2026, 11, 28, 9, 30, 15, DateTimeKind.Utc);
        service.Versions["f1"] =
        [
            new DriveVersionInfo("v3", made.AddDays(4), 48_900, Current: true),
            new DriveVersionInfo("v2", made.AddDays(1), 47_100, Current: false),
            new DriveVersionInfo("v1", made, 12_000, Current: false),
        ];
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();

        // Only for a file.
        drive.Selected = drive.Items.Single(i => i.Name == "Documents");
        Assert.False(drive.SelectedIsFile);
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.False(drive.IsShowingVersions);

        drive.Selected = drive.Items.Single(i => i.Name == "Budget 2026.ods");
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.True(drive.IsShowingVersions);
        Assert.Equal((Methods.ListVersions, (object?)new RemoteIdRequest("f1")), service.Calls[^1]);
        Assert.Equal(3, drive.Versions.Count);
        Assert.False(drive.VersionsNotWhole);
        Assert.True(drive.Versions[0].IsCurrent);
        Assert.False(drive.Versions[0].CanRestore);
        Assert.True(drive.Versions[2].CanRestore);
        Headless.Settle();
        Headless.Screenshot(window, "10b-drive-versions");

        // The save dialog is offered the file's name with the version's time in it.
        var offered = drive.Versions[2].DownloadName;
        Assert.StartsWith("Budget 2026 (2026-11-28 ", offered, StringComparison.Ordinal);
        Assert.EndsWith(").ods", offered, StringComparison.Ordinal);

        // Saved where the dialog said, under the name it said: the one offered, or the user's own.
        var file = drive.Target!;
        await drive.DownloadVersionAsync(file, drive.Versions[2], "/home/jamie/Downloads/" + offered, drive.TargetPlace!);
        Assert.Equal((Methods.DownloadVersion, (object?)new VersionDownloadRequest("f1", "v1", offered, "/home/jamie/Downloads")), service.Calls[^1]);
        await drive.DownloadVersionAsync(file, drive.Versions[1], "/mnt/usb stick/予算 before the cuts.ods", drive.TargetPlace!);
        Assert.Equal((Methods.DownloadVersion, (object?)new VersionDownloadRequest("f1", "v2", "予算 before the cuts.ods", "/mnt/usb stick")), service.Calls[^1]);

        // The file as it is now: the same, and it is the file chosen when the dialog opened, whatever is selected since.
        var chosen = drive.Selected!;
        drive.Selected = drive.Items.Single(i => i.Name == "Documents");
        await drive.DownloadAsync(chosen, "/home/jamie/Desktop/Budget, a copy.ods", drive.CurrentPlace);
        Assert.Equal((Methods.Download, (object?)new DownloadRequest("f1", "Budget, a copy.ods", "/home/jamie/Desktop")), service.Calls[^1]);
        var asked = service.Calls.Count;
        await drive.DownloadAsync(drive.Selected!, "/home/jamie/Desktop/Documents", drive.CurrentPlace);
        Assert.Equal(asked, service.Calls.Count);
        drive.Selected = chosen;

        // Restoring asks first; nothing is sent until the yes, and the version the file is now cannot be restored.
        var calls = service.Calls.Count;
        drive.AskToRestoreCommand.Execute(drive.Versions[0]);
        Assert.False(drive.IsConfirmingRestore);
        drive.AskToRestoreCommand.Execute(drive.Versions[2]);
        Assert.True(drive.IsConfirmingRestore);
        Assert.Contains("the ones since stay", drive.RestoreQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "10c-drive-version-restore-question");
        drive.CancelRestoreCommand.Execute(null);
        Assert.False(drive.IsConfirmingRestore);
        Assert.Equal(calls, service.Calls.Count);

        // The folder it was opened in, wherever the page has gone behind it.
        drive.AskToRestoreCommand.Execute(drive.Versions[2]);
        drive.Path.Add(new Crumb("docs", "Documents"));
        await drive.ConfirmRestoreCommand.ExecuteAsync(null);
        drive.Path.RemoveAt(drive.Path.Count - 1);
        Assert.Equal(Methods.RestoreVersion, service.Calls[^1].Method);
        Assert.Equal((object?)new VersionRestoreRequest("f1", "v1", "Budget 2026.ods"), service.Calls[^1].Parameters);
        Assert.Equal((Methods.RestoreVersion, string.Empty), (service.Places[^1].Method, service.Places[^1].Place!.Shown));
        Assert.False(drive.IsShowingVersions);
        Assert.Empty(drive.Versions);

        // A name at the longest a name may be still gets its time, within that length.
        var longest = new VersionItemViewModel(new DriveVersionInfo("v", made, 1, false), new string('あ', 84) + ".txt");
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(longest.DownloadName), 200, 255);
        Assert.EndsWith(").txt", longest.DownloadName, StringComparison.Ordinal);
    });

    /// <summary>
    /// Proton's list of a file's versions that could not be taken whole is shown with a word that there may be more
    /// than are listed (it was shown as all there is), and the word goes with the next list that is whole.
    /// </summary>
    [Fact]
    public Task A_list_of_versions_that_is_not_whole_says_so() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var made = new DateTime(2026, 11, 28, 9, 30, 15, DateTimeKind.Utc);
        service.Versions["f1"] = [new DriveVersionInfo("v3", made.AddDays(4), 48_900, Current: true), new DriveVersionInfo("v1", made, 12_000, Current: false)];
        service.VersionsNotWhole.Add("f1");
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();

        drive.Selected = drive.Items.Single(i => i.Name == "Budget 2026.ods");
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.Equal(2, drive.Versions.Count);
        Assert.True(drive.VersionsNotWhole);
        Headless.Settle();
        Headless.Screenshot(window, "10d-drive-versions-not-whole");

        drive.CancelModeCommand.Execute(null);
        service.VersionsNotWhole.Clear();
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.Equal(2, drive.Versions.Count);
        Assert.False(drive.VersionsNotWhole);
    });

    [Fact]
    public Task A_folder_that_cannot_be_read_is_not_left_open_and_a_limit_that_turns_the_brake_off_says_so() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Unreadable.Add("docs");
        var (_, model) = Headless.Open(service);
        model.SelectedPage = model.Drive;
        await model.Drive.ShownAsync();

        await model.Drive.OpenCommand.ExecuteAsync(model.Drive.Items.Single(i => i.Name == "Documents"));
        Assert.Equal(["My files"], model.Drive.Path.Select(c => c.Name));
        Assert.Equal("That folder could not be read.", model.Message);

        Assert.Null(model.Settings.ThresholdWarning);
        model.Settings.Threshold = 50_000;
        Assert.Contains("off in practice", model.Settings.ThresholdWarning, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_folders_page_lists_folders_and_adds_one_in_three_steps() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;

        Assert.Equal(["Documents", "Camera", "Music"], model.Folders.Folders.Select(f => f.LocalName));
        Assert.Equal("Resume", model.Folders.Folders[2].PauseLabel);

        // The folder that is syncing says how much it has left, with a bar; the others say nothing of the kind.
        var syncing = model.Folders.Folders[0];
        Assert.True(syncing.HasProgress && syncing.ShowsProgressBar);
        Assert.Equal(("About 2,340 items left to sync", 74.0), (syncing.ProgressText, syncing.ProgressPercent));
        Assert.DoesNotContain(model.Folders.Folders.Skip(1), f => f.HasProgress);
        Headless.Screenshot(window, "05-folders");

        // The number changes every few seconds: the card stays the one it was (its buttons are not replaced under
        // the pointer), and says the new number.
        service.Set(service.State! with { Folders = [service.State.Folders[0] with { ItemsLeft = 1_170 }, .. service.State.Folders.Skip(1)] });
        Assert.Same(syncing, model.Folders.Folders[0]);
        Assert.Equal(("About 1,170 items left to sync", 87.0), (syncing.ProgressText, syncing.ProgressPercent));
        Assert.Equal("Syncing: about 1,170 items left", model.Overview.Headline);

        // More than is counted: said so, without a bar that would mean nothing. One item: in the singular.
        service.Set(service.State! with { Folders = [service.State.Folders[0] with { ItemsLeft = FolderInfo.MostItemsCounted, ItemsToSync = FolderInfo.MostItemsCounted }, .. service.State.Folders.Skip(1)] });
        Assert.Equal(("More than 20,000 items left to sync", false), (syncing.ProgressText, syncing.ShowsProgressBar));
        Assert.Equal(("Syncing: more than 20,000 items left", false), (model.Overview.Headline, model.Overview.ShowsSyncProgress));
        service.Set(service.State! with { Folders = [service.State.Folders[0] with { ItemsLeft = 1, ItemsToSync = 9_000 }, .. service.State.Folders.Skip(1)] });
        Assert.Equal("1 item left to sync", syncing.ProgressText);

        // Nothing left, and up to date: nothing is said of progress any more.
        service.Set(service.State! with { Status = OverallStatus.UpToDate, Folders = [service.State.Folders[0] with { Status = FolderStatus.UpToDate, ItemsLeft = null, ItemsToSync = null }, .. service.State.Folders.Skip(1)] });
        Assert.False(model.Folders.Folders[0].HasProgress);

        // The third folder is paused: not everything is up to date (review of 16 December, A1).
        Assert.Equal(("2 folders up to date, 1 paused", false), (model.Overview.Headline, model.Overview.ShowsSyncProgress));
        Assert.Equal("Nothing in the paused folder is being synced. Resume it on the Folders page.", model.Overview.Detail);
        service.Set(service.State! with { Folders = [.. service.State.Folders.Select(f => f with { Status = FolderStatus.UpToDate, Paused = false })] });
        Assert.Equal(("Everything is up to date", false), (model.Overview.Headline, model.Overview.ShowsSyncProgress));
        Assert.Equal("3 folders synced", model.Overview.Detail);
        service.Set(FakeService.Busy());

        model.Folders.StartAddingCommand.Execute(null);
        Assert.False(model.Folders.NextCommand.CanExecute(null));
        model.Folders.LocalPath = "/home/jamie/Projects";
        Headless.Screenshot(window, "06-add-folder-step1");

        await model.Folders.NextCommand.ExecuteAsync(null);
        Assert.True(model.Folders.IsStep2);
        Assert.Equal(["Documents", "Music", "Photos"], model.Folders.Picker.Folders.Select(f => f.Name));

        // A folder clicked in the list is the one chosen, and named as such; with none clicked at the top, what is
        // chosen is the whole Drive, and said to be.
        Assert.Equal("My files (your whole Drive)", model.Folders.ChosenLabel);
        model.Folders.Picker.Selected = model.Folders.Picker.Folders[2];
        Assert.Equal(("Photos", "photos"), (model.Folders.ChosenLabel, model.Folders.Picker.ChosenId));
        Assert.Equal("Click a folder to choose it, or double-click to go into it. You can also make a new one here.", model.Folders.PickHint);
        Headless.Settle();
        Headless.Screenshot(window, "07-add-folder-step2-clicked");

        // Gone into, a folder is the one chosen until one in it is clicked.
        await model.Folders.Picker.OpenCommand.ExecuteAsync(model.Folders.Picker.Folders[0]);
        Assert.Equal("Documents", model.Folders.Picker.CurrentName);
        Assert.Null(model.Folders.Picker.Selected);
        Assert.Equal(("Documents", "docs"), (model.Folders.ChosenLabel, model.Folders.Picker.ChosenId));
        Headless.Screenshot(window, "07-add-folder-step2");

        await model.Folders.NextCommand.ExecuteAsync(null);
        Assert.True(model.Folders.IsStep3);
        Assert.Contains("214 items", model.Folders.PreviewText);
        Assert.Contains("merged", model.Folders.PreviewText);
        Headless.Screenshot(window, "08-add-folder-step3");

        // "Start syncing", and while the service is at it (it reads both folders first), Cancel: the request is given
        // up, so that the service does not add the folder after all, and nothing is said of a failure. (Cancel only
        // hid the wizard: the folder turned up later, and the two trees were merged.)
        service.Held[Methods.AddFolder] = new TaskCompletionSource();
        var adding = model.Folders.AddCommand.ExecuteAsync(null);
        Assert.True(model.Folders.IsBusy && model.Folders.IsAdding);
        Assert.Empty(service.GivenUp);
        model.Message = null;
        model.Folders.CancelAddingCommand.Execute(null);
        Headless.Settle();
        Assert.True(adding.IsCompleted);
        Assert.Equal([Methods.AddFolder], service.GivenUp);
        Assert.False(model.Folders.IsAdding || model.Folders.IsBusy);
        Assert.Null(model.Message);

        // Asked for again and left alone, it is added.
        service.Held.Clear();
        model.Folders.StartAddingCommand.Execute(null);
        model.Folders.LocalPath = "/home/jamie/Projects";
        await model.Folders.NextCommand.ExecuteAsync(null);
        await model.Folders.Picker.OpenCommand.ExecuteAsync(model.Folders.Picker.Folders[0]);
        await model.Folders.NextCommand.ExecuteAsync(null);
        await model.Folders.AddCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AddFolder, (object?)new FolderRequest("/home/jamie/Projects", "docs", "Documents")), service.Calls[^1]);
        Assert.False(model.Folders.IsAdding);
        Assert.Single(service.GivenUp);

        model.Folders.Folders[0].AskToRemoveCommand.Execute(null);
        Headless.Screenshot(window, "09-stop-syncing-confirmation");
        await model.Folders.Folders[0].RemoveCommand.ExecuteAsync(null);
        Assert.Equal((Methods.RemoveFolder, (object?)new FolderIdRequest(1)), service.Calls[^1]);
    });

    /// <summary>
    /// Third review, U19: Cancel on one item's question, while its one request was out, closed the question, and the
    /// rename, move or trash went on all the same with nothing said. The request is now given up, and that it may have
    /// been done all the same is said.
    /// </summary>
    [Fact]
    public Task Cancel_gives_up_one_items_request_that_is_out_and_says_what_that_means() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (_, model) = Headless.Open(service);
        model.SelectedPage = model.Drive;
        await model.Drive.ShownAsync();
        Headless.Settle();

        service.Held[Methods.RenameDriveItem] = new TaskCompletionSource();
        model.Drive.Selected = model.Drive.Items.Single(i => i.Name == "notes.md");
        model.Drive.StartRenameCommand.Execute(null);
        model.Drive.NameInput = "notes (old).md";
        var renaming = model.Drive.ConfirmNameCommand.ExecuteAsync(null);
        Assert.False(renaming.IsCompleted);

        model.Drive.CancelModeCommand.Execute(null);
        await renaming.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([Methods.RenameDriveItem], service.GivenUp);
        Assert.Equal(DriveViewModel.OneStoppedText, model.Message);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task The_drive_page_browses_and_acts_on_the_selection(string theme) => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Transfers = [new TransferInfo(1, "Budget 2026.ods", TransferDirection.Download, ActivityStatus.InProgress, 0.4, null)] } };
        var (window, model) = Headless.Open(service, theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light);
        model.SelectedPage = model.Drive;
        await model.Drive.ShownAsync();
        Headless.Settle();

        Assert.Equal(6, model.Drive.Items.Count);
        Assert.Equal("2.4 MB", model.Drive.Items.Single(i => i.Name == "Passport scan.pdf").SizeText);
        Headless.Screenshot(window, $"10-drive-{theme}");

        model.Drive.Selected = model.Drive.Items.Single(i => i.Name == "notes.md");
        model.Drive.StartRenameCommand.Execute(null);
        Assert.Equal("notes.md", model.Drive.NameInput);
        model.Drive.NameInput = "notes (old).md";
        await model.Drive.ConfirmNameCommand.ExecuteAsync(null);
        Assert.Contains((Methods.RenameDriveItem, (object?)new RenameRequest("f3", "notes (old).md")), service.Calls);

        model.Drive.Selected = model.Drive.Items.Single(i => i.Name == "Budget 2026.ods");
        model.Drive.StartTrashCommand.Execute(null);
        Headless.Screenshot(window, $"11-drive-trash-confirmation-{theme}");

        // The prompt names the item, and acts on it, whatever is selected by the time it is confirmed.
        Assert.Contains("\"Budget 2026.ods\"", model.Drive.TrashQuestion, StringComparison.Ordinal);
        model.Drive.Selected = model.Drive.Items.Single(i => i.Name == "notes.md");
        await model.Drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Contains((Methods.TrashDriveItem, (object?)new RemoteIdRequest("f1")), service.Calls);
        Assert.DoesNotContain((Methods.TrashDriveItem, (object?)new RemoteIdRequest("f3")), service.Calls);

        await model.Drive.OpenCommand.ExecuteAsync(model.Drive.Items.Single(i => i.Name == "Documents"));
        Assert.Equal(["My files", "Documents"], model.Drive.Path.Select(c => c.Name));
        Assert.Equal(["Taxes", "Welcome.txt"], model.Drive.Items.Select(i => i.Name));
    });

    [Fact]
    public Task Settings_show_unsaved_changes_and_save_them() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Settings;

        Assert.False(model.Settings.IsChanged);
        model.Settings.JournalEnabled = true;
        model.Settings.Threshold = 250;
        model.Settings.CacheGiB = 24;
        model.Settings.DetailedLog = true;
        model.Settings.CheckEditorRoles = true;
        Assert.True(model.Settings.InvitationNotices);
        model.Settings.InvitationNotices = false;
        Assert.True(model.Settings.IsChanged);
        Headless.Screenshot(window, "12-settings");
        foreach (var scroller in window.GetVisualDescendants().OfType<ScrollViewer>())
        {
            scroller.ScrollToEnd();
        }

        Headless.Screenshot(window, "12b-settings-detailed-log");

        await model.Settings.SaveCommand.ExecuteAsync(null);
        var saved = new SettingsInfo(true, 90, 250, 10, DetailedLog: true, DetailedLogPath: "/home/me/.local/state/dadrive/daemon-detailed.log", CheckEditorRoles: true, InvitationNotices: false, CacheGiB: 24);
        Assert.Equal((Methods.UpdateSettings, (object?)saved), service.Calls[^1]);

        service.Set(FakeService.Busy() with { Settings = saved });
        Assert.False(model.Settings.IsChanged);
        Assert.Equal(saved.DetailedLogPath, model.Settings.DetailedLogPath);
        Assert.False(model.Settings.InvitationNotices);
    });

    /// <summary>
    /// Found by the review of rc.12: a passphrase was shown whole while it was typed, twice when chosen. It shows as dots
    /// unless the user asks to see it, and neither box keeps it once the page is put away.
    /// </summary>
    [Fact]
    public Task A_passphrase_is_masked_while_it_is_typed_and_gone_when_the_page_is_put_away() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Code = new CodeInfo(Available: true, Held: false, Check: null, Problem: null) } };
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Account;
        model.Account.StartChoosingPassphraseCommand.Execute(null);
        model.Account.TypedCode = "correct horse battery staple";
        model.Account.TypedAgain = "correct horse battery staple";
        Headless.Settle();

        var boxes = window.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible && (box.Text?.StartsWith("correct horse", StringComparison.Ordinal) ?? false)).ToList();
        Assert.Equal(2, boxes.Count);
        Assert.All(boxes, box => Assert.Equal('\u2022', box.PasswordChar));

        model.Account.ShowTyped = true;
        Headless.Settle();
        Assert.All(boxes, box => Assert.Equal('\0', box.PasswordChar));

        // A generated code is not a secret anyone types in public: it shows as typed.
        model.Account.StartEnteringCodeCommand.Execute(null);
        Assert.Equal('\0', model.Account.MaskChar);
        model.Account.StartChoosingPassphraseCommand.Execute(null);
        Assert.Equal('\u2022', model.Account.MaskChar);

        model.Account.TypedCode = "typed";
        model.Account.TypedAgain = "typed";
        model.Account.PutCodeAway();
        Assert.Equal((string.Empty, string.Empty), (model.Account.TypedCode, model.Account.TypedAgain));
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_account_and_about_pages() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);

        model.SelectedPage = model.Account;
        model.Account.AskToSignOutCommand.Execute(null);
        Headless.Screenshot(window, "13-account-sign-out");

        // No encrypted folders: nothing more is asked.
        Assert.False(model.Account.AsksKeptCodeOnSignOut);
        Assert.True(model.Account.SignOutCommand.CanExecute(null));
        model.Account.CancelSignOutCommand.Execute(null);

        // With the Drive history off, the question says nothing of it; on, it says it is deleted too.
        bool SaysHistoryGoes() => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.StartsWith("The Drive history kept on this computer is deleted", StringComparison.Ordinal) == true);
        Assert.False(FakeService.Busy().Settings.JournalEnabled);
        model.Account.AskToSignOutCommand.Execute(null);
        Headless.Settle();
        Assert.False(SaysHistoryGoes());
        model.Account.CancelSignOutCommand.Execute(null);
        service.Set(FakeService.Busy() with { Settings = FakeService.Busy().Settings with { JournalEnabled = true } });
        model.Account.AskToSignOutCommand.Execute(null);
        Headless.Settle();
        Assert.True(SaysHistoryGoes());
        model.Account.CancelSignOutCommand.Execute(null);

        // Change records on, and no encrypted folder: the code is their key, and signing out forgets it all the same.
        service.Set(FakeService.Busy() with { Code = new CodeInfo(true, true, "9XQ4", null), Records = new RecordsInfo(true, true, false, "desk", [], null, null, [], 0) });
        model.Account.AskToSignOutCommand.Execute(null);
        Assert.True(model.Account.AsksKeptCodeOnSignOut);
        Assert.False(model.Account.SignOutCommand.CanExecute(null));
        model.Account.CancelSignOutCommand.Execute(null);

        // With an encrypted folder set up, signing out takes the code and its key off this computer: the question
        // asks whether the code or the sheet is kept elsewhere, and "Sign out" cannot be pressed before the answer.
        var withVault = FakeService.Busy() with { Code = new CodeInfo(true, true, "9XQ4", null) };
        service.Set(withVault with { Folders = [.. withVault.Folders, new FolderInfo(7, "/home/jamie/Private", "vault", "Vault", false, FolderStatus.UpToDate, null, Encrypted: true)] });
        model.Account.AskToSignOutCommand.Execute(null);
        Headless.Settle();
        Button SignOut() => window.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible && Equals(button.Content, "Sign out"));
        Assert.True(model.Account.AsksKeptCodeOnSignOut);
        Assert.False(SignOut().IsEffectivelyEnabled);
        Assert.False(model.Account.SignOutCommand.CanExecute(null));
        Headless.Screenshot(window, "13b-account-sign-out-kept-code");
        model.Account.KeptCodeBeforeSignOut = true;
        Headless.Settle();
        Assert.True(SignOut().IsEffectivelyEnabled);

        // Cancelled and asked again: the tick is not kept from the last time.
        model.Account.CancelSignOutCommand.Execute(null);
        model.Account.AskToSignOutCommand.Execute(null);
        Assert.False(model.Account.SignOutCommand.CanExecute(null));
        model.Account.KeptCodeBeforeSignOut = true;
        await model.Account.SignOutCommand.ExecuteAsync(null);
        Assert.Equal(Methods.SignOut, service.Calls[^1].Method);

        model.SelectedPage = model.About;
        Headless.Screenshot(window, "14-about");
    });

    [Fact]
    public Task The_About_page_says_the_service_s_version_and_copies_details_that_name_no_files_and_no_account() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        service.Set(FakeService.Busy() with { ServiceVersion = "0.1.0+other" });
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.About;
        Assert.Contains("not the same build", model.About.ServiceVersionText, StringComparison.Ordinal);

        string? copied = null;
        model.About.CopyText = text =>
        {
            copied = text;

            return Task.CompletedTask;
        };
        await model.About.CopyDetailsCommand.ExecuteAsync(null);
        Assert.NotNull(copied);
        Assert.Contains("Sync folders: ", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("jamie", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("/home", copied, StringComparison.Ordinal);
        Assert.StartsWith("Copied.", model.About.CopiedNote, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "14b-about-details");
    });

    [Fact]
    public Task A_folder_is_put_back_as_it_was_from_its_card_after_a_look_at_what_it_would_do() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        var busy = FakeService.Busy();
        service.Set(busy with { Settings = busy.Settings with { JournalEnabled = false } });
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;
        var card = model.Folders.Folders[0];

        // Only with the Drive history on.
        Assert.False(card.CanPutBack);
        service.Set(busy with { Settings = busy.Settings with { JournalEnabled = true } });
        card = model.Folders.Folders[0];
        Assert.True(card.CanPutBack);

        // The moment: today, now, to begin with; what the history goes back to is said.
        await card.PickMomentCommand.ExecuteAsync(null);
        Assert.True(card.IsPickingMoment);
        Assert.False(model.Folders.Folders[1].IsPickingMoment);
        Assert.Equal(DateTime.Now.Date, card.RestoreDate);
        Assert.StartsWith("The Drive history goes back to 20 Nov 2026", card.HistoryBeginsText, StringComparison.Ordinal);
        Assert.Equal(new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc).ToLocalTime().Date, card.EarliestDate);
        Assert.Equal("Proton keeps old versions for 30 days, at most 100 old versions of a file for your account. An older version than that cannot be put back.", card.VersionLimitsText);
        Assert.Null(card.MomentWarning);

        // Longer ago than Proton keeps old versions: said before the look.
        card.RestoreDate = DateTime.Now.Date.AddDays(-45);
        Assert.StartsWith("That is longer ago than Proton keeps old versions (30 days)", card.MomentWarning, StringComparison.Ordinal);
        card.RestoreDate = new DateTime(2026, 12, 1);
        card.RestoreTime = new TimeSpan(9, 30, 0);
        Headless.Settle();
        Headless.Screenshot(window, "06c-folder-put-back-moment");

        // The day as DA Drive writes dates everywhere else, not the system's short form (12/1/2026).
        Assert.Equal("1 Dec 2026", window.GetVisualDescendants().OfType<CalendarDatePicker>().Single(p => p.IsEffectivelyVisible).Text);
        await card.LookCommand.ExecuteAsync(null);
        var asked = Assert.IsType<RestoreRequest>(service.Calls[^1].Parameters);
        Assert.Equal((Methods.LookForRestore, 1, new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Local).ToUniversalTime()), (service.Calls[^1].Method, asked.FolderId, asked.MomentUtc));

        // What it would do, then the user's word.
        var moment = asked.MomentUtc;
        var history = busy.Settings with { JournalEnabled = true };
        service.Set(busy with
        {
            Settings = history,
            Restore = new RestoreInfo(1, moment, "ready", "For 1 file, the version from then is likely no longer kept by Proton (for your account, it keeps old versions for 30 days, at most 100 old versions of a file). You can have it given the oldest version Proton still keeps instead, or left as it is. Putting the folder back as it was on 1 Dec 2026, 09:30: 3 files given back the version they had then; 1 item made since moved to the Drive's trash (with what is in them).", ["Version from then: report.odt", "To the trash: README_DECRYPT.txt", "Version from then likely gone: budget.ods"], null, VersionsGone: 1),
        });
        card = model.Folders.Folders[0];
        Assert.False(card.IsPickingMoment);
        Assert.True(card.IsRestoreReady);
        Assert.True(card.OffersOldest);
        Assert.False(model.Folders.Folders[1].HasRestore);
        Assert.True(card.CanStartRestore);
        card.OldestIfGone = true;
        Headless.Settle();
        Headless.Screenshot(window, "06d-folder-put-back-look");

        // Review of beta.3: "not ticked" from another folder's card (every card has the box, shown or not) does not take
        // this folder's tick away.
        model.Folders.Folders[1].OldestIfGone = false;
        Assert.True(card.OldestIfGone);

        // Review of beta.2, P6: the card is made again when the folder's status changes; the tick stays.
        var looked = service.State!;
        service.Set(looked with { Folders = [looked.Folders[0] with { Status = FolderStatus.UpToDate }, .. looked.Folders.Skip(1)] });
        Assert.NotSame(card, model.Folders.Folders[0]);
        card = model.Folders.Folders[0];
        Assert.True(card.OldestIfGone);
        await card.StartRestoreCommand.ExecuteAsync(null);
        Assert.Equal((Methods.StartRestore, new RestoreStartRequest(1, OldestIfGone: true)), (service.Calls[^1].Method, service.Calls[^1].Parameters));

        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "running", "Putting the folder back: 2 of 4 steps…", [], 0.5) });
        card = model.Folders.Folders[0];
        Assert.Equal((true, true, 50.0), (card.IsRestoreRunning, card.IsRestoreBusy, card.RestorePercent));
        await card.StopRestoreCommand.ExecuteAsync(null);
        Assert.Equal(Methods.StopRestore, service.Calls[^1].Method);

        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "done", "Put back as it was on 1 Dec 2026, 09:30.", [], null) });
        card = model.Folders.Folders[0];
        Assert.True(card.IsRestoreFinished);
        await card.DismissRestoreCommand.ExecuteAsync(null);
        Assert.Equal(Methods.DismissRestore, service.Calls[^1].Method);

        // A new look: the tick given for the last one is not taken for it (P6). Where Proton did not say its limits,
        // whether a version from then is gone is found out as it is put back: the choice is offered all the same (P5).
        service.Set(busy with { Settings = history });
        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "ready", "Proton did not say how long it keeps old versions for your account, so whether each version from then is still kept is found out only as it is put back. A file whose version from then turns out to be gone is left as it is, or given the oldest version Proton still keeps if you choose that. Putting the folder back as it was on 1 Dec 2026, 09:30: 1 file given back the version they had then.", ["Version from then: report.odt"], null, VersionsUnforeseen: 1) });
        card = model.Folders.Folders[0];
        Assert.True(card.OffersOldest);
        Assert.False(card.OldestIfGone);
        await card.StartRestoreCommand.ExecuteAsync(null);
        Assert.Equal((Methods.StartRestore, new RestoreStartRequest(1, OldestIfGone: false)), (service.Calls[^1].Method, service.Calls[^1].Parameters));

        // Review of beta.3: with Proton's limits read and no version foreseen gone, one may still turn out gone as it is
        // put back (the service counts every file given a version back that is not foreseen gone): offered then too.
        service.Set(busy with { Settings = history });
        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "ready", "Putting the folder back as it was on 1 Dec 2026, 09:30: 1 file given back the version they had then. Your folder here then follows, as it follows any change on the Drive. Whether Proton still keeps each version from then is known for sure only as it is put back (the Drive history may have seen fewer of a file's versions than were made). A file whose version from then turns out to be gone is left as it is, or given the oldest version Proton still keeps if you choose that.", ["Version from then: report.odt"], null, VersionsUnforeseen: 1) });
        card = model.Folders.Folders[0];
        Assert.True(card.OffersOldest);
        Assert.False(card.OldestIfGone);
        card.OldestIfGone = true;
        await card.StartRestoreCommand.ExecuteAsync(null);
        Assert.Equal((Methods.StartRestore, new RestoreStartRequest(1, OldestIfGone: true)), (service.Calls[^1].Method, service.Calls[^1].Parameters));

        // Nothing to put back: nothing to start, nor to choose.
        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "ready", "The folder on the Drive is as it was on 1 Dec 2026, 09:30, as far as the Drive history knows: there is nothing to put back.", [], null, NothingToPutBack: true) });
        card = model.Folders.Folders[0];
        Assert.True(card.IsRestoreReady);
        Assert.False(card.CanStartRestore);
        Assert.False(card.OffersOldest);

        // Proton's limits not read this time: what was said last time is not said again.
        service.Set(busy with { Settings = history });
        card = model.Folders.Folders[0];
        service.FailsAfter[Methods.VersionLimits] = (0, "The sync service did not answer in time");
        await card.PickMomentCommand.ExecuteAsync(null);
        Assert.Null(card.VersionLimitsText);
        Assert.Null(card.MomentWarning);
    });

    [Fact]
    public Task A_copy_of_a_folder_as_it_was_is_made_in_a_folder_chosen_after_a_look_at_what_it_would_hold() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        var busy = FakeService.Busy();
        var history = busy.Settings with { JournalEnabled = true };
        service.Set(busy with { Settings = history });
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;
        var card = model.Folders.Folders[0];

        // Putting the folder back is the first choice; a copy is asked for, and where.
        await card.PickMomentCommand.ExecuteAsync(null);
        Assert.Equal((true, false), (card.PutsBack, card.MakesCopy));
        card.MakesCopy = true;
        Assert.False(card.PutsBack);
        card.RestoreDate = new DateTime(2026, 12, 1);
        card.RestoreTime = new TimeSpan(9, 30, 0);
        await card.LookCommand.ExecuteAsync(null);
        Assert.Equal("Choose the folder to make the copy in.", model.Message);
        Assert.NotEqual(Methods.LookForCopy, service.Calls.LastOrDefault().Method);
        // The folder's status changes while the system picker is open. The old card receives
        // the picker result, but the replacement card must show the destination it will use.
        var picker = card;
        service.Set(busy with { Settings = history, Folders = [busy.Folders[0] with { Status = FolderStatus.UpToDate }, .. busy.Folders.Skip(1)] });
        card = model.Folders.Folders[0];
        Assert.NotSame(picker, card);
        var notified = false;
        card.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(card.CopyToText);
        picker.CopyTo = "/media/jamie/Backup";
        Assert.True(notified);
        Assert.Equal("Into a new folder in /media/jamie/Backup", card.CopyToText);
        Headless.Settle();
        Headless.Screenshot(window, "06e-folder-copy-moment");
        await card.LookCommand.ExecuteAsync(null);
        Assert.Equal(Methods.LookForCopy, service.Calls[^1].Method);
        var asked = Assert.IsType<RestoreRequest>(service.Calls[^1].Parameters);
        Assert.Equal((1, new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Local).ToUniversalTime(), "/media/jamie/Backup"), (asked.FolderId, asked.MomentUtc, asked.CopyTo));

        // What it would hold, then the user's word.
        var moment = asked.MomentUtc;
        service.Set(busy with
        {
            Settings = history,
            Restore = new RestoreInfo(1, moment, "ready", "For 1 file, the version from then is likely no longer kept by Proton (for your account, it keeps old versions for 30 days). Unless you choose to take the oldest version Proton still keeps instead, it is left out of the copy. A copy of the folder as it was on 1 Dec 2026, 09:30, 212 files in 14 folders, 1.2 GB, goes into a new folder \"Documents as it was on 1 Dec 2026 at 09.30\" in /media/jamie/Backup. Nothing on the Drive or in the sync folder is changed.", ["Version from then likely gone: budget.ods"], null, VersionsGone: 1, CopyTo: "/media/jamie/Backup"),
        });
        card = model.Folders.Folders[0];
        Assert.Equal(("Make the copy", true), (card.StartRestoreLabel, card.OffersOldest));
        Assert.EndsWith("(otherwise the file is left out of the copy)", card.OldestIfGoneText, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "06f-folder-copy-look");
        await card.StartRestoreCommand.ExecuteAsync(null);
        Assert.Equal((Methods.StartCopy, new CopyStartRequest(1, moment, asked.CopyTo!)), (service.Calls[^1].Method, service.Calls[^1].Parameters));

        // Stopped part-way: it goes on from what arrived.
        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "stopped", "Stopped. What had arrived is in \"Documents as it was on 1 Dec 2026 at 09.30.part\", in the folder you chose.", [], null, CopyTo: "/media/jamie/Backup", CanResume: true) });
        card = model.Folders.Folders[0];
        Assert.Equal((true, true, false), (card.IsRestoreFinished, card.CanResumeCopy, card.HasCopy));
        await card.ResumeCopyCommand.ExecuteAsync(null);
        Assert.Equal((Methods.StartCopy, new CopyStartRequest(1, moment, asked.CopyTo!)), (service.Calls[^1].Method, service.Calls[^1].Parameters));

        // Made: it can be opened, and the full list of what is not in it saved (the panel lists the first hundred).
        string[] listed = [.. Enumerable.Range(0, 99).Select(i => $"Scans/page {i:000}.pdf: it is no longer on the Drive (deleted for good), so no version of it is left"), "And 141 more: save the full list to see them all"];
        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "done", "The copy of the folder as it was on 1 Dec 2026, 09:30 is in \"Documents as it was on 1 Dec 2026 at 09.30\", in /media/jamie/Backup: 2,072 files in 14 folders. 240 files could not be had and are not in it, as listed.", listed, null, CopyTo: "/media/jamie/Backup", CopyPath: "/media/jamie/Backup/Documents as it was on 1 Dec 2026 at 09.30", Reported: 240, ReportId: "list-1") });
        card = model.Folders.Folders[0];
        Assert.Equal((true, false, true), (card.HasCopy, card.CanResumeCopy, card.CanSaveReport));
        Assert.Equal("Documents as it was on 1 Dec 2026 at 09.30 - copy, the full list.csv", card.ReportFileName);
        foreach (var longName in new[] { new string('界', 85), "a" + new string('\u0301', 127) })
        {
            var longCard = new FolderItemViewModel(card.Info with { LocalPath = "/home/jamie/" + longName }, model.Folders) { Restore = card.Restore };
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(longCard.ReportFileName), 1, 255);
            Assert.EndsWith(" at 09.30 - copy, the full list.csv", longCard.ReportFileName, StringComparison.Ordinal);
        }
        Headless.Settle();
        Headless.Screenshot(window, "06g-folder-copy-done");

        // Saved as the list that was on show when the place was asked for, whatever is on show once it is chosen
        // (another copy may have ended meanwhile: the service refuses to save that one under this name).
        var onShow = card.ReportId;
        Assert.Equal("list-1", onShow);
        service.Set(service.State! with { Restore = card.Restore! with { ReportId = "list-2" } });
        await model.Folders.Folders[0].SaveReportAsync("/media/jamie/Backup/list.csv", onShow);
        Assert.Equal((Methods.SaveRestoreReport, (object?)new ReportSaveRequest("/media/jamie/Backup/list.csv", "list-1")), service.Calls[^1]);
        Assert.Equal("The full list was saved: /media/jamie/Backup/list.csv", model.Message);

        // Saved, and the disk did not say it was written through: said as that, not as a save that failed.
        service.ReportWrittenThrough = false;
        await model.Folders.Folders[0].SaveReportAsync("/media/jamie/Backup/list 2.csv", "list-2");
        Assert.Equal("The full list was saved: /media/jamie/Backup/list 2.csv. The disk did not say it was written through: after a power cut it could be missing.", model.Message);
        service.ReportWrittenThrough = true;

        // Nothing to list: nothing to save.
        service.Set(busy with { Settings = history, Restore = new RestoreInfo(1, moment, "done", "The copy of the folder as it was on 1 Dec 2026, 09:30 is in \"Documents as it was on 1 Dec 2026 at 09.30\", in /media/jamie/Backup: 2,312 files in 14 folders.", [], null, CopyTo: "/media/jamie/Backup", CopyPath: "/media/jamie/Backup/Documents as it was on 1 Dec 2026 at 09.30") });
        Assert.False(model.Folders.Folders[0].CanSaveReport);

        // The place is kept for the next look; putting back stays the other choice.
        service.Set(busy with { Settings = history });
        card = model.Folders.Folders[0];
        await card.PickMomentCommand.ExecuteAsync(null);
        Assert.Equal((true, "/media/jamie/Backup"), (card.MakesCopy, card.CopyTo));
        card.PutsBack = true;
        await card.LookCommand.ExecuteAsync(null);
        Assert.Null(Assert.IsType<RestoreRequest>(service.Calls[^1].Parameters).CopyTo);
    });

    /// <summary>
    /// A copy goes on when its folder is taken off the sync list. Its panel, and with it the only Stop, was on the
    /// folder's card and went with it: now it is shown by itself, under the folder's name, with Stop while it runs and
    /// what it did once it has ended (review of the changes since 1.0.0-beta.3, finding 6).
    /// </summary>
    [Fact]
    public Task A_copy_whose_folder_was_taken_off_the_list_is_still_shown_with_its_stop_and_its_result() => Headless.RunAsync(async () =>
    {
        var service = new FakeService();
        var busy = FakeService.Busy();
        var history = busy.Settings with { JournalEnabled = true };
        var moment = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Local).ToUniversalTime();
        var running = new RestoreInfo(1, moment, "running", "Making the copy: 2 of 6 files…", [], 0.3, CopyTo: "/media/jamie/Backup", FolderName: "Documents");
        service.Set(busy with { Settings = history, Restore = running });
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;

        // On its folder's card while the folder is on the list: not shown twice.
        Assert.Null(model.Folders.DetachedRestore);
        Assert.True(model.Folders.Folders.Single(f => f.Info.Id == 1).IsRestoreRunning);

        // The folder is taken off the list (all of them, here): the copy is shown by itself, and can be stopped.
        service.Set(busy with { Settings = history, Folders = [], Restore = running });
        Assert.Empty(model.Folders.Folders);
        var shown = Assert.IsType<FolderItemViewModel>(model.Folders.DetachedRestore);
        Assert.Equal("Documents (no longer on the sync list)", model.Folders.DetachedRestoreTitle);
        Assert.Equal((true, true, "Making the copy: 2 of 6 files…"), (shown.IsRestoreBusy, shown.IsRestoreRunning, shown.RestoreText));
        Headless.Settle();
        var stop = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Stop" && b.IsEffectivelyVisible);
        Assert.Same(shown, stop.DataContext);
        Headless.Screenshot(window, "06h-folder-copy-without-its-folder");
        await shown.StopRestoreCommand.ExecuteAsync(null);
        Assert.Equal(Methods.StopRestore, service.Calls[^1].Method);

        // Progress comes to the same card: its buttons are not replaced under the pointer.
        service.Set(busy with { Settings = history, Folders = [], Restore = running with { Progress = 0.5, Text = "Making the copy: 3 of 6 files…" } });
        Assert.Same(shown, model.Folders.DetachedRestore);
        Assert.Equal("Making the copy: 3 of 6 files…", shown.RestoreText);

        // Stopped: what it left is said, its list can be saved under the folder's name, and it is not offered to be resumed.
        var stopped = new RestoreInfo(1, moment, "stopped", "Stopped. What had arrived is in /media/jamie/Backup/Documents as it was on 1 Dec 2026 at 09.30.part. The folder it is a copy of is no longer on the sync list, so it cannot be resumed.", ["Scans/a.pdf: it could not be fetched"], null, CopyTo: "/media/jamie/Backup", Reported: 1, ReportId: "list-9", FolderName: "Documents");
        service.Set(busy with { Settings = history, Folders = [], Restore = stopped });
        shown = model.Folders.DetachedRestore!;
        Assert.Equal((false, true, false, true), (shown.IsRestoreBusy, shown.IsRestoreFinished, shown.CanResumeCopy, shown.CanSaveReport));
        Assert.Equal("Documents as it was on 1 Dec 2026 at 09.30 - copy, the full list.csv", shown.ReportFileName);
        Assert.Equal("list-9", shown.ReportId);
        Headless.Settle();
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string is "Stop" or "Resume" && b.IsEffectivelyVisible);
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Save the full list…" && b.IsEffectivelyVisible);

        // Taken away: nothing is shown by itself any more.
        await shown.DismissRestoreCommand.ExecuteAsync(null);
        Assert.Equal(Methods.DismissRestore, service.Calls[^1].Method);
        service.Set(busy with { Settings = history, Folders = [] });
        Assert.Null(model.Folders.DetachedRestore);
    });

    [Fact]
    public Task Checking_the_drive_shows_progress_then_the_held_items_and_where_they_are() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { DriveCheck = new DriveCheckInfo(true, 12, 340, null, null) } };
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Account;

        Assert.True(model.Account.IsChecking);
        Assert.Equal("Checking… 340 items in 12 folders so far.", model.Account.CheckStatus);
        await model.Account.StopCheckCommand.ExecuteAsync(null);
        Assert.Equal(Methods.StopDriveCheck, service.Calls[^1].Method);

        var held = new HeldDriveItemInfo(
            "link-9",
            "unverified",
            DateTime.UtcNow,
            "It is not signed by any of your keys. Either it was not made by you, or it is old: signed with a key you no longer have, or made before Proton signed everything.",
            "My files/Photos/2019",
            IsFolder: true);
        var old = new HeldDriveItemInfo(
            "link-11",
            "unverified",
            DateTime.UtcNow,
            "It is not signed by any of your keys. Either it was not made by you, or it is old: signed with a key you no longer have, or made before Proton signed everything. If you know where it came from, you can use it anyway.",
            "My files/Tax",
            IsFolder: false,
            CanAccept: true);
        var restored = new HeldDriveItemInfo(
            "link-10",
            "rolled-back",
            DateTime.UtcNow,
            "Its version on the Drive is older than one DA Drive has seen for it: an earlier version has been put back as the current one. If you did that yourself (restoring an old version on the web), this is expected: say so with \"I put it back\", and that version is synced here as the current one. If you did not, the server did it: leave it held.",
            "My files/Accounts",
            IsFolder: false,
            CanAccept: true);
        service.Set(FakeService.Busy() with
        {
            Status = OverallStatus.NeedsAttention,
            DriveCheck = new DriveCheckInfo(false, 57, 1234, new DateTime(2026, 11, 30, 20, 15, 0, DateTimeKind.Utc), null),
            HeldDriveItems = [held, restored, old],
        });

        Assert.False(model.Account.IsChecking);
        Assert.EndsWith(": 1,234 items in 57 folders; 3 items are held (below).", model.Account.CheckStatus, StringComparison.Ordinal);
        Assert.Equal(3, model.Account.HeldItems.Count);
        var row = model.Account.HeldItems[0];
        Assert.Equal("A folder in My files/Photos/2019", row.Title);

        // Nothing from the server is shown: not its reason, nor the item's ID.
        Assert.DoesNotContain("link-9", row.Problem + row.Detail, StringComparison.Ordinal);
        Assert.StartsWith("Held since ", row.Detail, StringComparison.Ordinal);
        Assert.Equal("3 items on your Drive could not be read or verified, and are held.", Assert.Single(model.Banners).Message);
        Headless.Settle();
        Headless.Screenshot(window, "13b-account-drive-check");
        foreach (var scroller in window.GetVisualDescendants().OfType<ScrollViewer>())
        {
            scroller.ScrollToEnd();
        }

        Headless.Settle();
        Headless.Screenshot(window, "13b2-account-held-items");

        // Only an earlier version put back can be taken on the user's word: they may have restored it on the web.
        Assert.False(row.CanAccept);
        var sent = service.Calls.Count;
        await model.Account.AcceptHeldItemCommand.ExecuteAsync(row);
        Assert.Equal(sent, service.Calls.Count);
        var earlier = model.Account.HeldItems[1];
        Assert.True(earlier.CanAccept);
        Assert.Equal("A file in My files/Accounts", earlier.Title);
        await model.Account.AcceptHeldItemCommand.ExecuteAsync(earlier);
        Assert.Equal((Methods.AcceptHeldDriveItem, new RemoteIdRequest("link-10")), (service.Calls[^1].Method, (RemoteIdRequest)service.Calls[^1].Parameters!));
        Assert.False(earlier.CanUseAnyway);

        // An item whose signatures do not check out, which the service says may be accepted, is used anyway only once
        // the user confirms; one it does not say so of has no button, and asking for it does nothing.
        Assert.False(row.CanUseAnyway);
        model.Account.AskToUseHeldItemCommand.Execute(row);
        Assert.False(model.Account.IsConfirmingUseHeld);
        var unsigned = model.Account.HeldItems[2];
        Assert.True(unsigned.CanUseAnyway);
        Assert.False(unsigned.CanAccept);
        sent = service.Calls.Count;
        model.Account.AskToUseHeldItemCommand.Execute(unsigned);
        Assert.True(model.Account.IsConfirmingUseHeld);
        Assert.Equal(sent, service.Calls.Count);
        Headless.Settle();
        Headless.Screenshot(window, "13b3-account-use-held-item");
        model.Account.CancelUseHeldItemCommand.Execute(null);
        Assert.False(model.Account.IsConfirmingUseHeld);
        Assert.Equal(sent, service.Calls.Count);
        model.Account.AskToUseHeldItemCommand.Execute(unsigned);
        await model.Account.UseHeldItemCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AcceptHeldDriveItem, new RemoteIdRequest("link-11")), (service.Calls[^1].Method, (RemoteIdRequest)service.Calls[^1].Parameters!));
        Assert.False(model.Account.IsConfirmingUseHeld);

        await model.Account.StartCheckCommand.ExecuteAsync(null);
        Assert.Equal(Methods.StartDriveCheck, service.Calls[^1].Method);
    });

    [Fact]
    public Task The_DA_Drive_code_is_made_or_pasted_shown_only_while_asked_for_and_copied_within_a_limit() => Headless.RunAsync(async () =>
    {
        const string code = "7KQM-XR2P-0000-1111-2222-3333-4444-5555";
        var none = new CodeInfo(true, false, null, null);
        var held = new CodeInfo(true, true, "9XQ4", null);
        var off = new RecordsInfo(true, false, false, null, [], null, null, [], 0);
        var service = new FakeService { State = FakeService.Busy() with { Records = off, Code = none }, Code = code };
        var (window, model) = Headless.Open(service);
        var account = model.Account;
        model.SelectedPage = account;

        // Without the code, change records can neither be turned on nor joined, and the page says what comes first.
        Assert.Equal("This computer has no code yet.", account.CodeStatus);
        Assert.True(account.CanSetUpCode);
        Assert.True(account.RecordsNeedCode);
        Assert.False(account.CanTurnOnRecords);
        Headless.Screenshot(window, "13d-account-no-code");

        // Pasted from another computer: handed to the service, and not kept in the box.
        account.StartEnteringCodeCommand.Execute(null);

        // Where a code is pasted, it is said that one the user made is taken too, and what it then has to be.
        Assert.Contains("16 characters and 70 estimated bits", account.OwnCodeWarning, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "12b-account-paste-code");
        account.TypedCode = code;
        await account.EnterCodeCommand.ExecuteAsync(null);
        var (method, parameters) = service.Calls[^1];
        Assert.Equal(Methods.EnterCode, method);
        Assert.Equal(code, ((CodeRequest)parameters!).Code);
        Assert.DoesNotContain("7KQM", parameters.ToString(), StringComparison.Ordinal);
        Assert.False(account.IsEnteringCode);
        Assert.Empty(account.TypedCode);

        service.Set(FakeService.Busy() with { Records = off, Code = held });
        Assert.Contains("Check: 9XQ4", account.CodeStatus, StringComparison.Ordinal);
        Assert.False(account.CanSetUpCode);
        Assert.True(account.CanTurnOnRecords);
        Assert.False(account.RecordsNeedCode);
        Assert.Empty(account.ShownCode);

        // Shown when asked, copied through the window's clipboard, and gone from the app once hidden.
        await account.ShowCodeCommand.ExecuteAsync(null);
        Assert.Equal((code, true, false), (account.ShownCode, account.IsShowingCode, account.IsCodeNew));
        Headless.Screenshot(window, "13e-account-code-shown");
        string? copied = null;
        account.CopyText = text =>
        {
            copied = text;

            return Task.CompletedTask;
        };
        await account.CopyCodeCommand.ExecuteAsync(null);
        Assert.Equal(code, copied);
        Assert.StartsWith("Copied.", account.CopyNote, StringComparison.Ordinal);

        // A desktop that never answers for its clipboard does not hold the page: the user is told to copy by hand.
        account.CopyText = _ => new TaskCompletionSource().Task;
        var copying = account.CopyCodeCommand.ExecuteAsync(null);
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); !copying.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(15);)
        {
            // This is the UI thread: what the limit's timer hands back runs when the thread takes its jobs.
            Thread.Sleep(50);
            Headless.Settle();
        }

        Assert.True(copying.IsCompleted, "still waiting for the clipboard");
        Assert.StartsWith("The desktop did not take it.", account.CopyNote, StringComparison.Ordinal);

        account.HideCodeCommand.Execute(null);
        Assert.Equal((string.Empty, false, string.Empty), (account.ShownCode, account.IsShowingCode, account.CopyNote));

        // Forgetting asks first; once the service says the code is gone, nothing of it stays on the screen.
        await account.ShowCodeCommand.ExecuteAsync(null);
        account.AskToForgetCodeCommand.Execute(null);
        Assert.True(account.IsConfirmingForgetCode);
        await account.ForgetCodeCommand.ExecuteAsync(null);
        Assert.Equal(Methods.ForgetCode, service.Calls[^1].Method);
        service.Set(FakeService.Busy() with { Records = off, Code = none });
        Assert.Equal((string.Empty, false, false), (account.ShownCode, account.IsShowingCode, account.IsConfirmingForgetCode));

        // Made here: shown at once, marked as new so that the page says to keep it now.
        await account.CreateCodeCommand.ExecuteAsync(null);
        Assert.Equal(Methods.CreateCode, service.Calls[^1].Method);
        Assert.Equal((code, true, true), (account.ShownCode, account.IsShowingCode, account.IsCodeNew));

        // The code does not stay on a screen the user has left: another page, or the window put away to the tray.
        service.Set(FakeService.Busy() with { Records = off, Code = held });
        await account.ShowCodeCommand.ExecuteAsync(null);
        model.SelectedPage = model.Overview;
        Assert.Equal((string.Empty, false), (account.ShownCode, account.IsShowingCode));
        model.SelectedPage = account;
        await account.ShowCodeCommand.ExecuteAsync(null);
        account.StartEnteringCodeCommand.Execute(null);
        account.TypedCode = "7KQM-XR2P";
        model.WindowPutAway();
        Assert.Equal((string.Empty, false, string.Empty, false), (account.ShownCode, account.IsShowingCode, account.TypedCode, account.IsEnteringCode));

        // Nor does an answer that comes after the window was put away: the code was on the screen when it came back.
        model.SelectedPage = account;
        var late = new TaskCompletionSource();
        service.Held[Methods.ShowCode] = late;
        var showing = account.ShowCodeCommand.ExecuteAsync(null);
        model.WindowPutAway();
        late.SetResult();
        await showing;
        Headless.Settle();
        Assert.Equal((string.Empty, false), (account.ShownCode, account.IsShowingCode));
        service.Held.Remove(Methods.ShowCode);

        // A code kept here that cannot be read: there is nothing to show, but it can be forgotten (which is the way out).
        service.Set(FakeService.Busy() with { Records = off, Code = new CodeInfo(true, false, null, "The DA Drive code kept on this computer could not be read. Paste it again (from another of your computers, or from where you keep it).") });
        Assert.False(account.HasCode);
        Assert.True(account.CanForgetCode);
        Assert.StartsWith("The DA Drive code kept on this computer could not be read", account.CodeProblem, StringComparison.Ordinal);
        account.AskToForgetCodeCommand.Execute(null);
        await account.ForgetCodeCommand.ExecuteAsync(null);
        Assert.Equal(Methods.ForgetCode, service.Calls[^1].Method);
        Headless.Screenshot(window, "13f-account-code-unreadable");
        service.Set(FakeService.Busy() with { Records = off, Code = none });
        Assert.False(account.CanForgetCode);
    });

    [Fact]
    public Task An_encrypted_folder_is_added_new_or_from_another_computer_and_its_card_says_what_it_is() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var folders = model.Folders;
        model.SelectedPage = folders;

        // Without the DA Drive code on this computer an encrypted folder cannot be chosen, and the page says what comes first.
        folders.StartAddingCommand.Execute(null);
        Assert.False(folders.CanEncrypt);
        Assert.True(folders.IsPlain);
        Headless.Screenshot(window, "07d-folders-add-kind-no-code");

        service.Set(FakeService.Busy() with { Code = new CodeInfo(true, true, "9XQ4", null) });
        Assert.True(folders.CanEncrypt);

        // A new one: a name instead of a place on the Drive (it is always made at the top), and what will happen said plainly.
        folders.LocalPath = "/home/jamie/Private";
        folders.IsNewEncrypted = true;
        Assert.Equal((false, true, "2. Name the new encrypted folder"), (folders.PicksDriveFolder, folders.NamesNewFolder, folders.Step2Title));
        await folders.NextCommand.ExecuteAsync(null);
        Assert.False(folders.NextCommand.CanExecute(null), "a new encrypted folder needs a name");
        folders.NewFolderName = " Vault ";
        Headless.Screenshot(window, "07e-folders-add-new-encrypted");
        await folders.NextCommand.ExecuteAsync(null);
        Assert.Equal("Vault", folders.RemoteSummary);
        Assert.Contains("with a key Proton never has", folders.PreviewText, StringComparison.Ordinal);
        Assert.Contains("Proton still sees the folder's own name", folders.PreviewText, StringComparison.Ordinal);
        Assert.True(folders.CanAdd);

        // It is the first encrypted folder: the code becomes the only way in, so the wizard asks whether it is kept
        // somewhere else, and "Start syncing" cannot be pressed before the answer.
        Button Start() => window.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible && Equals(button.Content, "Start syncing"));
        Headless.Settle();
        Assert.True(folders.AsksKeptCode);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "Have you kept your DA Drive code?");
        Assert.False(Start().IsEffectivelyEnabled);
        Assert.False(folders.AddCommand.CanExecute(null));
        Headless.Screenshot(window, "07f-folders-add-new-encrypted-confirm");
        folders.KeptCode = true;
        Headless.Settle();
        Assert.True(Start().IsEffectivelyEnabled);

        // Going back and coming again asks again: the tick is not kept.
        folders.BackCommand.Execute(null);
        await folders.NextCommand.ExecuteAsync(null);
        Assert.False(folders.KeptCode);
        Assert.False(folders.AddCommand.CanExecute(null));
        folders.KeptCode = true;
        await folders.AddCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AddNewEncryptedFolder, new NewEncryptedFolderRequest("/home/jamie/Private", "Vault")), (service.Calls[^1].Method, (NewEncryptedFolderRequest)service.Calls[^1].Parameters!));

        // Made: the recovery sheet holds one more header from now on, and one saved before does not. Said for every
        // new encrypted folder, once its header exists.
        Assert.Equal(FoldersViewModel.NewEncryptedFolderMadeText("Vault"), model.Message);
        Assert.StartsWith("\"Vault\" is made, and what is in the local folder goes up encrypted. Save your recovery sheet again (Account, DA Drive code, Recovery sheet…)", model.Message, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "07g-folders-new-encrypted-made");
        model.DismissMessageCommand.Execute(null);

        // With an encrypted folder set up already, a second one is not asked about: the user has been through it.
        var withOne = FakeService.Busy() with { Code = new CodeInfo(true, true, "9XQ4", null) };
        service.Set(withOne with { Folders = [.. withOne.Folders, new FolderInfo(7, "/home/jamie/Private", "vault", "Vault", false, FolderStatus.UpToDate, null, Encrypted: true)] });
        folders.StartAddingCommand.Execute(null);
        folders.LocalPath = "/home/jamie/More";
        folders.IsNewEncrypted = true;
        await folders.NextCommand.ExecuteAsync(null);
        folders.NewFolderName = "More";
        await folders.NextCommand.ExecuteAsync(null);
        Assert.False(folders.AsksKeptCode);
        Assert.True(folders.AddCommand.CanExecute(null));
        folders.CancelAddingCommand.Execute(null);
        service.Set(FakeService.Busy() with { Code = new CodeInfo(true, true, "9XQ4", null) });
        Assert.False(folders.IsAdding);

        // One another computer made: picked on the Drive, and said to be encrypted by the user, not worked out.
        folders.StartAddingCommand.Execute(null);
        Assert.True(folders.IsPlain);
        folders.LocalPath = "/home/jamie/Private";
        folders.IsExistingEncrypted = true;
        await folders.NextCommand.ExecuteAsync(null);
        Assert.Equal("2. Choose the encrypted folder on your Drive", folders.Step2Title);

        // With no folder clicked at the top of the Drive there is nothing to open as an encrypted folder: "My files" is
        // not one. (Seen on a real account: the folder was clicked, "My files" was asked about, and the answer was that
        // "that folder has no header file".) Clicked, the folder is the one chosen, without being gone into.
        Assert.Equal("Click the encrypted folder to choose it. It is at the top of your Drive, marked Encrypted in the list.", folders.PickHint);
        Assert.False(folders.NextCommand.CanExecute(null));
        folders.Picker.Selected = folders.Picker.Folders.First(f => f.Name == "Documents");
        Assert.True(folders.NextCommand.CanExecute(null));
        Assert.Equal(("Documents", "docs"), (folders.ChosenLabel, folders.Picker.ChosenId));
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.StartListing && ((RemoteIdRequest)c.Parameters!).Id == "docs");
        // Looked at before it is added: a folder this computer's code does not open, or one with another folder's
        // header, is said then and cannot be added.
        service.EncryptedPreviews["docs"] = new EncryptedFolderPreview(null, "This computer's DA Drive code does not open that folder. Check the code against the one on the computer that made the folder (Account, DA Drive code): the four letters shown there are the same for the same code.");
        await folders.NextCommand.ExecuteAsync(null);
        // Asked with the local folder too: an encrypted folder is never added with files on both sides.
        Assert.Equal((Methods.PreviewEncryptedFolder, (object?)new FolderRequest("/home/jamie/Private", "docs", "Documents")), service.Calls[^1]);
        Assert.Null(folders.PreviewText);
        Assert.StartsWith("This computer's DA Drive code does not open that folder.", folders.PreviewProblem, StringComparison.Ordinal);
        Assert.False(folders.CanAdd);
        Headless.Settle();
        Headless.Screenshot(window, "07f2-folders-encrypted-not-opened");

        // One it opens: with the folder's four check letters, to compare with its card on the other computers.
        service.EncryptedPreviews.Remove("docs");
        folders.BackCommand.Execute(null);
        await folders.NextCommand.ExecuteAsync(null);
        Assert.Contains("opened with your DA Drive code", folders.PreviewText, StringComparison.Ordinal);
        Assert.Contains("This folder's check letters are K7QP. They are on the folder's card on every computer that syncs it", folders.PreviewText, StringComparison.Ordinal);
        Assert.Contains("An encrypted folder is never added with files on both sides", folders.PreviewText, StringComparison.Ordinal);
        Assert.True(folders.CanAdd);
        Headless.Settle();
        Headless.Screenshot(window, "07f3-folders-encrypted-check-letters");
        await folders.AddCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AddEncryptedFolder, new FolderRequest("/home/jamie/Private", "docs", "Documents")), (service.Calls[^1].Method, (FolderRequest)service.Calls[^1].Parameters!));

        // Its card: marked as encrypted, with what there is to say of it; a plain folder says when an encrypted one is inside it.
        service.Set(FakeService.Busy() with
        {
            Code = new CodeInfo(true, true, "9XQ4", null),
            Folders =
            [
                new FolderInfo(1, "/home/jamie/Private", "vault", "Vault", false, FolderStatus.UpToDate, null, Encrypted: true, EncryptionNote: "A file in this folder on the Drive was not made by DA Drive (added or renamed in Proton's web app, most likely): it is not encrypted like the rest, so it is not synced. Show it to encrypt it into the folder, move it out or remove it. Its name there: wg0.conf", NotEncrypted: [new NotEncryptedItemInfo("w1", "vault", "wg0.conf", false)], EncryptionCheck: "K7QP"),
                new FolderInfo(2, "/home/jamie/Everything", "root", "My files", false, FolderStatus.UpToDate, null, EncryptionNote: "An encrypted folder is inside this folder on the Drive. It is not synced through here: an encrypted folder is synced only as a sync folder of its own."),
            ],
        });
        Assert.Equal([true, false], folders.Folders.Select(f => f.IsEncrypted));
        Assert.All(folders.Folders, f => Assert.True(f.HasEncryptionNote));
        Assert.Equal([true, false], folders.Folders.Select(f => f.HasNotEncrypted));
        Assert.Equal("Encrypted", folders.Folders[0].EncryptedLabel);

        // The check letters are said for what they are, not left as a word and four characters.
        Assert.Equal("Check letters: K7QP. Every computer that syncs this folder shows the same four.", folders.Folders[0].CheckLettersText);
        Assert.Contains("If a computer shows other letters for it, that computer has a different key for the folder", folders.Folders[0].CheckLettersHelp, StringComparison.Ordinal);
        Assert.Equal("Show it on the Drive page", folders.Folders[0].ShowNotEncryptedLabel);
        Assert.Contains("forgets the folder's key", folders.Folders[0].RemoveQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("key", folders.Folders[1].RemoveQuestion, StringComparison.Ordinal);
        Headless.Screenshot(window, "07g-folders-encrypted-cards");

        // The recovery sheet: the code and each folder's header, shown when asked and put away when the page is left.
        var account = model.Account;
        model.SelectedPage = account;
        await account.ShowSheetCommand.ExecuteAsync(null);
        Assert.True(account.IsShowingSheet);
        Assert.Contains(service.Code, account.RecoverySheet, StringComparison.Ordinal);
        Assert.Contains("Encrypted folder \"Private\", header:\n" + new string('h', 110), account.RecoverySheet.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("dadrive decrypt DOWNLOAD OUTPUT", account.RecoverySheet, StringComparison.Ordinal);
        Headless.Screenshot(window, "13g-account-recovery-sheet");
        string? copied = null;
        account.CopyText = text =>
        {
            copied = text;

            return Task.CompletedTask;
        };
        await account.CopySheetCommand.ExecuteAsync(null);
        Assert.Equal(account.RecoverySheet, copied);
        model.SelectedPage = model.Overview;
        Assert.Equal((string.Empty, false), (account.RecoverySheet, account.IsShowingSheet));
    });

    [Fact]
    public Task Change_records_are_turned_on_or_joined_and_a_change_no_DA_Drive_made_is_listed_to_accept() => Headless.RunAsync(async () =>
    {
        var off = new RecordsInfo(true, false, false, null, [], null, null, [], 0);
        var service = new FakeService { State = FakeService.Busy() with { Records = off, Code = new CodeInfo(true, true, "9XQ4", null) } };
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Account;

        Assert.Equal("Off.", model.Account.RecordsStatus);
        Assert.True(model.Account.CanTurnOnRecords);
        await model.Account.JoinRecordsCommand.ExecuteAsync(null);
        Assert.Equal((Methods.JoinRecords, null), service.Calls[^1]);
        await model.Account.TurnOnRecordsCommand.ExecuteAsync(null);
        Assert.Equal((Methods.StartRecords, null), service.Calls[^1]);
        Assert.False(model.Account.IsSettingUpRecords);

        var change = new HeldChangeInfo("link-7", 1, "/home/me/Documents", "Invoice.pdf", "new", DateTime.UtcNow.AddMinutes(-5), "as-shown-7");
        var removal = new HeldChangeInfo("link-8", 1, "/home/me/Documents", "Budget.ods", "removed", DateTime.UtcNow.AddMinutes(-3), "as-shown-8");
        service.Set(FakeService.Busy() with
        {
            Status = OverallStatus.NeedsAttention,
            Records = new RecordsInfo(true, true, false, "laptop", [new RecordsComputerInfo("desktop", DateTime.UtcNow)], null, null, [change, removal], 2),
        });

        Assert.StartsWith("On. This computer is laptop. Your other computers: desktop (read ", model.Account.RecordsStatus, StringComparison.Ordinal);
        Assert.Equal(["Invoice.pdf", "Budget.ods"], model.Account.HeldChanges.Select(r => r.Title));
        Assert.Contains("Your copy here is kept", model.Account.HeldChanges[1].What, StringComparison.Ordinal);
        Assert.Equal("2 changes on your Drive that no DA Drive of yours made are held.", Assert.Single(model.Banners, b => b.Key == "held-changes").Message);
        Headless.Screenshot(window, "13c-account-change-records");

        await model.Account.AcceptChangeCommand.ExecuteAsync(model.Account.HeldChanges[0]);
        // An answer names the change as it was shown, so it cannot count for another the item has become since.
        Assert.Equal((Methods.AcceptHeldChange, new HeldChangeRequest("link-7", "as-shown-7")), (service.Calls[^1].Method, (HeldChangeRequest)service.Calls[^1].Parameters!));

        // "Accept all" is asked about first: it syncs what none of the user's computers made. Nothing is sent before the yes.
        var sent = service.Calls.Count;
        await model.Account.AcceptAllChangesCommand.ExecuteAsync(null);
        Assert.Equal(sent, service.Calls.Count);
        model.Account.AskAcceptAllCommand.Execute(null);
        Assert.True(model.Account.IsConfirmingAcceptAll);
        Assert.StartsWith("Accept the 2 changes that were listed here when you asked?", model.Account.AcceptAllQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "13d-account-accept-all-question");
        model.Account.CancelAcceptAllCommand.Execute(null);
        Assert.Equal(sent, service.Calls.Count);
        model.Account.AskAcceptAllCommand.Execute(null);

        // While the question is open a third change is held (the reading of the records found it): it is listed, the
        // question says that it is not among those asked about, and the yes accepts the two that were, not the third
        // nobody has looked at. Then the list is as the service has it again.
        var asked = service.State;
        var third = new HeldChangeInfo("link-9", 1, "/home/jamie/Documents", "Planted.exe", "new", DateTime.UtcNow, "as-shown-9");
        service.Set(asked with { Records = asked.Records! with { HeldChanges = [.. asked.Records.HeldChanges, third], HeldChangeCount = 3 } });
        Assert.Equal(3, model.Account.HeldChanges.Count);
        Assert.True(model.Account.IsConfirmingAcceptAll);
        Assert.StartsWith("Accept the 2 changes that were listed here when you asked?", model.Account.AcceptAllQuestion, StringComparison.Ordinal);
        Assert.EndsWith("Changes held since then are not among them, and stay held.", model.Account.AcceptAllQuestion, StringComparison.Ordinal);
        await model.Account.AcceptAllChangesCommand.ExecuteAsync(null);
        Assert.Equal(Methods.AcceptHeldChanges, service.Calls[^1].Method);
        Assert.Equal(
            [new HeldChangeRequest("link-7", "as-shown-7"), new HeldChangeRequest("link-8", "as-shown-8")],
            ((HeldChangesRequest)service.Calls[^1].Parameters!).Changes);
        Assert.False(model.Account.IsConfirmingAcceptAll);
        service.Set(asked);

        // The first change was accepted and its row goes: the row below moves up, to where the pointer is. The row
        // itself is the one it was (not made anew), and a click that lands on it just then is not taken as an answer
        // to a change nobody looked at.
        var below = model.Account.HeldChanges[1];
        service.Set(service.State! with { Records = service.State.Records! with { HeldChanges = [removal], HeldChangeCount = 1 } });
        Assert.Same(below, Assert.Single(model.Account.HeldChanges));
        sent = service.Calls.Count;
        model.Account.HeldChangesSettle = TimeSpan.FromHours(1);
        await model.Account.AcceptChangeCommand.ExecuteAsync(model.Account.HeldChanges[0]);
        Assert.Equal(sent, service.Calls.Count);

        // A moment later it is an answer like any other.
        model.Account.HeldChangesSettle = TimeSpan.Zero;
        await model.Account.AcceptChangeCommand.ExecuteAsync(model.Account.HeldChanges[0]);
        Assert.Equal((Methods.AcceptHeldChange, new HeldChangeRequest("link-8", "as-shown-8")), (service.Calls[^1].Method, (HeldChangeRequest)service.Calls[^1].Parameters!));
    });

    [Fact]
    public Task Quitting_asks_first_then_stops_the_service_and_the_app() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var exited = false;
        var model = new MainWindowViewModel(service, () => exited = true);
        var window = new Views.MainWindow { DataContext = model };
        window.Show();

        model.AskToQuitCommand.Execute(null);
        Headless.Settle();
        Headless.Screenshot(window, "15-quit-confirmation");
        Assert.False(exited);

        await model.QuitCommand.ExecuteAsync(null);
        Assert.Equal("quit", service.Calls[^1].Method);
        Assert.True(exited);
    });

    /// <summary>
    /// A service of another build than the app (the app was updated while the old service ran, and putting the new one
    /// in its place did not help): said once connected, where the window shows it, not on the connection screen alone,
    /// which is hidden once connected.
    /// </summary>
    [Fact]
    public Task A_service_of_another_build_is_said_in_the_window_once_connected() => Headless.RunAsync(() =>
    {
        const string Mismatch = "The sync service running is of another build (0.0.1) than this app (0.1.0). Quit DA Drive and start it again.";
        var service = new FakeService { Status = ConnectionStatus.Connected, Problem = Mismatch, State = FakeService.Busy() };
        var model = new MainWindowViewModel(service, () => { });
        var window = new Views.MainWindow { DataContext = model };
        window.Show();
        Headless.Settle();

        Assert.False(model.ShowConnection);
        Assert.Equal(Mismatch, model.Problem);

        // With a word of the service's own, both are said, this first.
        service.Set(FakeService.Busy() with { Problem = "A folder needs your attention." });
        Assert.Equal(Mismatch + "\nA folder needs your attention.", model.Problem);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), block => block.IsEffectivelyVisible && block.Text?.Contains("another build", StringComparison.Ordinal) == true);

        return Task.CompletedTask;
    });

    [Fact]
    public Task Quitting_works_from_the_connection_screen_too() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { Status = ConnectionStatus.Unavailable, Problem = "The sync service is not answering.", State = null };
        var exited = false;
        var model = new MainWindowViewModel(service, () => exited = true);
        var window = new Views.MainWindow { DataContext = model };
        window.Show();
        Assert.True(model.ShowConnection);

        model.AskToQuitCommand.Execute(null);
        await model.QuitCommand.ExecuteAsync(null);
        Assert.Equal("quit", service.Calls[^1].Method);
        Assert.True(exited);
    });

    [Fact]
    public Task A_refusal_from_the_service_is_shown_not_thrown() => Headless.RunAsync(async () =>
    {
        var service = new RefusingService();
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Drive;

        model.Drive.StartNewFolderCommand.Execute(null);
        model.Drive.NameInput = "x";
        await model.Drive.ConfirmNameCommand.ExecuteAsync(null);

        Assert.Equal("That name cannot be used", model.Message);
        Headless.Screenshot(window, "16-message");
    });

    private sealed class RefusingService : IServiceClient
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public ConnectionStatus Status => ConnectionStatus.Connected;

        public string? Problem => null;

        public ServiceState? State { get; } = FakeService.Busy();

        public Task ConnectAsync() => Task.CompletedTask;

        public Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new ServiceException("That name cannot be used");

        public Task CallAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new ServiceException("That name cannot be used");

        public Task QuitServiceAsync() => Task.CompletedTask;
    }
}
