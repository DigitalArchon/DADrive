// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>
/// The Archive page: a folder archived plain, with the DA Drive code or with a code of its own (made, or chosen), and
/// what each archive's card offers; and on the Drive page, an encrypted folder with a code of its own opened with it.
/// </summary>
public sealed class ArchiveScreenTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    /// <summary>Waits for what the page works out a moment after a change (the preview, the passphrase's strength).</summary>
    internal static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var waited = 0; waited < 10_000; waited += 20)
        {
            Headless.Settle();
            if (condition())
            {
                return;
            }

            // Not the test's token: this runs on the app's thread, where TestContext.Current may be an earlier test's.
            await Task.Delay(20, CancellationToken.None);
        }

        Assert.Fail($"Timed out waiting for {what}");
    }

    /// <summary>The last call of a method: the page lists the Drive's archives again after some, which comes after it.</summary>
    private static (string Method, object? Parameters) LastOf(FakeService service, string method) => service.Calls.Last(call => call.Method == method);

    private static FakeService WithCode() => new() { State = FakeService.Busy() with { Code = new CodeInfo(true, true, "K7QP", null) } };

    [Fact]
    public Task A_folder_is_archived_plain_with_the_DA_Drive_code_or_with_a_code_of_its_own_only_once_its_code_is_kept() => Headless.RunAsync(async () =>
    {
        var service = WithCode();
        var (window, model) = Headless.Open(service);
        var page = model.Archive;
        model.SelectedPage = page;
        Headless.Settle();
        Assert.True(page.ShowsNoArchives);

        // Plain: the folder's own name, and what it would do; "Archives" made elsewhere is asked about first.
        page.StartMakingCommand.Execute(null);
        service.ArchivesToAsk = "archives-elsewhere";
        page.LocalPath = "/home/jamie/Old projects";
        Assert.Equal("Old projects", page.Name);
        await UntilAsync(() => page.Preview is not null, "the preview");
        Assert.True(page.AsksAboutArchives);
        Assert.False(page.CanStart);
        await page.AnswerArchivesCommand.ExecuteAsync("plain");
        Assert.Contains(service.Calls, call => call.Method == Methods.AnswerTopFolder && call.Parameters is TopFolderAnswer { Id: "archives-elsewhere", Encrypted: false });
        await UntilAsync(() => page.Preview is { AskAboutArchives: null }, "the preview after the answer");
        Assert.Contains("In \"Archives\" at the top of your Drive", page.PreviewText, StringComparison.Ordinal);
        Assert.Contains("42 files and folders go up", page.PreviewText, StringComparison.Ordinal);
        Assert.True(page.CanStart);
        await page.StartCommand.ExecuteAsync(null);
        Assert.Equal((Methods.ArchiveFolder, (object?)new ArchiveRequest("/home/jamie/Old projects", "Old projects", ArchiveEncryption.None)), LastOf(service, Methods.ArchiveFolder));
        Assert.False(page.IsMaking);

        // With a code of its own, made for it: it starts only once the user says the code is kept elsewhere.
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/home/jamie/Tax papers";
        page.IsOwnCode = true;
        await UntilAsync(() => page.Preview is not null, "the preview of the encrypted archive");
        Assert.Matches("^([0-9A-HJKMNP-TV-Z]{4}-){7}[0-9A-HJKMNP-TV-Z]{4}$", page.GeneratedCode);
        Assert.False(page.CanStart);
        page.ForgetsKey = true;
        page.KeptOwnCode = true;
        Assert.True(page.CanStart);
        Headless.Screenshot(window, "11a-archive-own-code");
        var made = page.GeneratedCode;
        await page.StartCommand.ExecuteAsync(null);
        Assert.Equal(new ArchiveRequest("/home/jamie/Tax papers", "Tax papers", ArchiveEncryption.OwnCode, made, Passphrase: false, KeepKey: false), (ArchiveRequest)LastOf(service, Methods.ArchiveFolder).Parameters!);

        // A chosen passphrase: strong enough, and typed the same twice.
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/home/jamie/Letters";
        page.IsOwnCode = true;
        page.ChoosesPassphrase = true;
        page.KeptOwnCode = true;
        await UntilAsync(() => page.Preview is not null, "the preview of the passphrase archive");
        page.Passphrase = "too short";
        page.PassphraseAgain = "too short";
        await UntilAsync(() => page.StrengthText.Length > 0, "the strength of a weak passphrase");
        Assert.Contains("Add more", page.StrengthText, StringComparison.Ordinal);
        Assert.False(page.CanStart);
        page.Passphrase = "pVgXwn94Jq8ZrLaF6shECuT2W";
        page.PassphraseAgain = "pVgXwn94Jq8ZrLaF6shECuT2w";
        await UntilAsync(() => page.StrengthText.Contains("Meets the minimum", StringComparison.Ordinal), "the strength of a strong passphrase");
        Assert.False(page.CanStart);
        page.PassphraseAgain = "pVgXwn94Jq8ZrLaF6shECuT2W";
        Assert.False(page.KeptOwnCode);
        Assert.False(page.CanStart);
        page.KeptOwnCode = true;
        Assert.True(page.CanStart);
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(LastOf(service, Methods.ArchiveFolder).Parameters is ArchiveRequest { Encryption: ArchiveEncryption.OwnCode, Passphrase: true, KeepKey: true, Code: "pVgXwn94Jq8ZrLaF6shECuT2W" });

        // With the DA Drive code, as the first encrypted thing here: the user says the code is kept elsewhere first.
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/home/jamie/Diaries";
        page.IsDriveCode = true;
        await UntilAsync(() => page.Preview is not null, "the preview of the DA Drive code archive");
        Assert.True(page.AsksKeptDriveCode);
        Assert.False(page.CanStart);
        page.KeptDriveCode = true;
        Assert.True(page.CanStart);
        page.CancelMakingCommand.Execute(null);
        Assert.False(page.IsMaking);
    });

    [Fact]
    public Task Each_archive_says_how_it_stands_and_offers_what_fits_it() => Headless.RunAsync(async () =>
    {
        var service = WithCode();
        service.State = service.State! with
        {
            Archives =
            [
                new FolderInfo(10, "/home/jamie/Old projects", "a10", "Old projects", false, FolderStatus.Syncing, null, ItemsLeft: 120, ItemsToSync: 400, Archive: new ArchiveInfo(Now, null, ArchiveEncryption.None)),
                new FolderInfo(11, "/home/jamie/Letters", "a11", "Letters", true, FolderStatus.Paused, null, Encrypted: true, Archive: new ArchiveInfo(Now.AddDays(-3), Now.AddDays(-1), ArchiveEncryption.DriveCode)),
                new FolderInfo(12, "/home/jamie/Tax papers", "a12", "Tax papers", true, FolderStatus.Paused, null, Encrypted: true, Archive: new ArchiveInfo(Now.AddDays(-5), Now.AddDays(-4), ArchiveEncryption.OwnCode, KeyHere: false, KeyKept: false, ForgetKey: true)),
            ],
        };
        var (window, model) = Headless.Open(service);
        var page = model.Archive;
        model.SelectedPage = page;
        Headless.Settle();
        Assert.Equal(["Old projects", "Letters", "Tax papers"], page.Archives.Select(a => a.Name));
        var running = page.Archives[0];
        var letters = page.Archives[1];
        var tax = page.Archives[2];
        Headless.Screenshot(window, "11b-archive-cards");

        // Going up for the first time: how much is left. Nothing on the page pauses or resumes it, as for a sync folder.
        Assert.Equal("Archiving…", running.StatusText);
        Assert.Equal("About 120 items left", running.ProgressText);
        Assert.False(running.CanUpdate);
        Button? Named(string text) => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, text));
        foreach (var syncWord in (string[])["Stop", "Pause", "Resume", "Start syncing"])
        {
            Assert.Null(Named(syncWord));
        }

        // Done, with the DA Drive code: Update says first that it makes the archive a mirror of the folder, removals included.
        Assert.StartsWith("Archived as of ", letters.StatusText, StringComparison.Ordinal);
        Assert.Equal("Encrypted with your DA Drive code", letters.EncryptionText);
        var calls = service.Calls.Count;
        letters.UpdateCommand.Execute(null);
        Assert.Equal(calls, service.Calls.Count);
        Assert.True(letters.IsConfirmingUpdate);
        Assert.False(letters.AsksCodeToUpdate);
        Assert.Contains("whatever was removed from the folder since the last update is removed from the archive too", letters.UpdateQuestion, StringComparison.Ordinal);
        Assert.Contains("mirror of the folder", letters.UpdateQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "11d-archive-update-warning");
        await letters.ConfirmUpdateCommand.ExecuteAsync(null);
        Assert.Equal((Methods.UpdateArchive, (object?)new ArchiveCodeRequest(11, null, false)), service.Calls[^1]);
        Assert.False(letters.IsConfirmingUpdate);
        Assert.False(letters.IsOwnCode);

        // Its own code, its key forgotten: the same warning, with its code; a code it refuses leaves the question up.
        Assert.Contains("locked", tax.EncryptionText, StringComparison.Ordinal);
        Assert.True(tax.CanUnlock);
        Assert.False(tax.CanForgetKey);
        Assert.False(tax.CanDownload);
        calls = service.Calls.Count;
        tax.UpdateCommand.Execute(null);
        Assert.Equal(calls, service.Calls.Count);
        Assert.True(tax.AsksCodeToUpdate);
        Assert.Contains("type its own code", tax.UpdateQuestion, StringComparison.Ordinal);
        await tax.ConfirmUpdateCommand.ExecuteAsync(null);
        Assert.Equal(calls, service.Calls.Count);
        tax.TypedCode = "0000-1111-2222-3333-4444-5555-6666-7777";
        service.Refusals[(Methods.UpdateArchive, "12")] = "That code does not open this folder.";
        await tax.ConfirmUpdateCommand.ExecuteAsync(null);
        Assert.Equal("That code does not open this folder.", model.Message);
        Assert.True(tax.IsConfirmingUpdate);
        service.Refusals.Remove((Methods.UpdateArchive, "12"));
        await tax.ConfirmUpdateCommand.ExecuteAsync(null);
        Assert.Equal((Methods.UpdateArchive, (object?)new ArchiveCodeRequest(12, "0000-1111-2222-3333-4444-5555-6666-7777", false)), service.Calls[^1]);
        Assert.False(tax.IsConfirmingUpdate);
        Assert.Empty(tax.TypedCode);

        // Unlocked and kept, on the user's word.
        tax.StartUnlockCommand.Execute(null);
        Assert.True(tax.IsUnlocking);
        tax.TypedCode = "a passphrase of my own choosing";
        tax.CodeIsPassphrase = true;
        tax.KeepAfterUnlock = true;
        await tax.ConfirmUnlockCommand.ExecuteAsync(null);
        Assert.Equal((Methods.UnlockArchive, (object?)new ArchiveCodeRequest(12, "a passphrase of my own choosing", true, true)), service.Calls[^1]);

        // Its recovery sheet: its header, and a line for the code DA Drive does not keep.
        await tax.ShowSheetCommand.ExecuteAsync(null);
        Assert.True(tax.IsShowingSheet);
        Assert.Contains(new string('h', 122), tax.SheetText, StringComparison.Ordinal);
        Assert.Contains("not kept by DA Drive", tax.SheetText, StringComparison.Ordinal);
        tax.CancelModeCommand.Execute(null);

        // Taken off the list only after saying what that means.
        tax.AskToRemoveCommand.Execute(null);
        Assert.Contains("its key is forgotten on this computer", tax.RemoveQuestion, StringComparison.Ordinal);
        await tax.RemoveCommand.ExecuteAsync(null);
        Assert.Equal((Methods.RemoveArchive, (object?)new FolderIdRequest(12)), LastOf(service, Methods.RemoveArchive));

        // Shown on the Drive page, inside the archive.
        await letters.ShowOnDriveCommand.ExecuteAsync(null);
        Assert.Same(model.Drive, model.SelectedPage);
        Assert.Contains(service.Calls, call => call.Method == Methods.DrivePath && call.Parameters is RemoteIdRequest { Id: "a11" });
    });

    [Fact]
    public Task Archives_on_the_Drive_from_another_computer_are_listed_downloaded_and_opened_with_their_code() => Headless.RunAsync(async () =>
    {
        var service = WithCode();
        service.State = service.State! with
        {
            Archives = [new FolderInfo(11, "/home/jamie/Letters", "a11", "Letters", true, FolderStatus.Paused, null, Encrypted: true, Archive: new ArchiveInfo(Now, Now, ArchiveEncryption.DriveCode))],
        };
        service.DriveArchives.AddRange(
        [
            new DriveArchiveInfo("a11", "Letters", ArchiveEncryption.DriveCode, FolderId: 11),
            new DriveArchiveInfo("a20", "Old projects", ArchiveEncryption.None),
            new DriveArchiveInfo("a21", "Tax papers", ArchiveEncryption.OwnCode, Locked: true),
        ]);
        var (window, model) = Headless.Open(service);
        var page = model.Archive;
        model.SelectedPage = page;
        await UntilAsync(() => page.HasOnDrive, "the archives on the Drive");

        // Those not on this computer's list, apart from its own.
        Assert.Equal(["Letters"], page.Archives.Select(a => a.Name));
        Assert.Equal(["Old projects", "Tax papers"], page.OnDrive.Select(a => a.Name));
        var plain = page.OnDrive[0];
        var locked = page.OnDrive[1];
        Assert.True(plain.CanDownload);
        Assert.False(locked.CanDownload);
        Assert.Contains("locked on this computer", locked.KindText, StringComparison.Ordinal);
        Headless.Screenshot(window, "11e-archive-on-the-drive");

        // Downloaded, whole, into a folder chosen; the download is listed on the page as it goes.
        service.FolderDownloadId = 7;
        await plain.DownloadAsync("/home/jamie/Downloads");
        Assert.Equal(Methods.DownloadFolder, service.Calls[^1].Method);
        var asked = Assert.IsType<DownloadRequest>(service.Calls[^1].Parameters);
        Assert.Equal(new DownloadRequest("a20", "Old projects", "/home/jamie/Downloads"), asked with { Place = null });

        // The archive itself is what the activity list's line is about: not shown there while it is locked.
        Assert.Equal(["a20"], asked.Place!.Folders);
        service.Set(service.State with { Transfers = [new TransferInfo(7, "Old projects", TransferDirection.Download, ActivityStatus.InProgress, 0.3, null, Folder: new FolderProgress(7, 12, 6_000_000_000, 21_000_000_000, 10_000_000, new FileOnItsWay("disk image.iso", 5_000_000_000, 19_000_000_000, Checking: false)))] });
        Headless.Settle();
        var coming = Assert.Single(page.Transfers);
        Assert.Equal(
            ("Old projects", "7 of 12 files are here · 6 GB of 21 GB · 10 MB/s · ~25 min left", "Downloading 5 GB of 19 GB (26%): disk image.iso"),
            (coming.Name, coming.What, coming.FileWhat));
        Headless.Screenshot(window, "11g-archive-coming-down");

        // Opened with its code, it is listed open, and can be downloaded and seen on the Drive page.
        locked.StartUnlockCommand.Execute(null);
        Assert.True(locked.IsUnlocking);
        locked.TypedCode = "0000-1111-2222-3333-4444-5555-6666-7777";
        service.DriveArchives[2] = service.DriveArchives[2] with { Locked = false };
        await locked.ConfirmUnlockCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, call => call.Method == Methods.UnlockDriveFolder && call.Parameters is UnlockDriveFolderRequest { Id: "a21", Code: "0000-1111-2222-3333-4444-5555-6666-7777", Passphrase: false });
        Assert.True(page.OnDrive.Single(a => a.Name == "Tax papers").CanDownload);
        await page.OnDrive.Single(a => a.Name == "Tax papers").ShowOnDriveCommand.ExecuteAsync(null);
        Assert.Same(model.Drive, model.SelectedPage);
        Assert.Contains(service.Calls, call => call.Method == Methods.DrivePath && call.Parameters is RemoteIdRequest { Id: "a21" });
    });

    [Fact]
    public Task Signing_out_with_an_archive_whose_own_key_is_kept_here_asks_whether_its_code_is_kept_elsewhere() => Headless.RunAsync(() =>
    {
        var service = WithCode();
        service.State = service.State! with
        {
            Folders = [],
            Archives = [new FolderInfo(12, "/home/jamie/Tax papers", "a12", "Tax papers", true, FolderStatus.Paused, null, Encrypted: true, Archive: new ArchiveInfo(Now, Now, ArchiveEncryption.OwnCode))],
        };
        var (_, model) = Headless.Open(service);
        model.Account.AskToSignOutCommand.Execute(null);
        Headless.Settle();

        // Its key goes with the sign-out; the DA Drive code locks nothing here, so only the archive's code is asked about.
        Assert.False(model.Account.AsksKeptCodeOnSignOut);
        Assert.True(model.Account.AsksKeptArchiveCodesOnSignOut);
        Assert.False(model.Account.SignOutCommand.CanExecute(null));
        model.Account.KeptArchiveCodesBeforeSignOut = true;
        Assert.True(model.Account.SignOutCommand.CanExecute(null));

        // With the DA Drive code, the archive is one more thing the code opens.
        service.Set(service.State with { Archives = [new FolderInfo(11, "/home/jamie/Letters", "a11", "Letters", true, FolderStatus.Paused, null, Encrypted: true, Archive: new ArchiveInfo(Now, Now, ArchiveEncryption.DriveCode))] });
        Headless.Settle();
        Assert.True(model.Account.AsksKeptCodeOnSignOut);
        Assert.False(model.Account.AsksKeptArchiveCodesOnSignOut);

        return Task.CompletedTask;
    });

    [Fact]
    public Task An_encrypted_folder_locked_here_is_opened_with_its_own_code_on_the_Drive_page() => Headless.RunAsync(async () =>
    {
        var service = WithCode();
        service.Drive["root"].Add(new DriveItemInfo("locked", "root", "Tax papers", true, null, Now, Encrypted: true, Locked: true));
        service.Drive["locked"] = [new DriveItemInfo("held", "locked", "?", false, 56, Now, Held: true)];
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();
        var folder = drive.Items.Single(i => i.Name == "Tax papers");
        Assert.Equal("Encrypted, locked", folder.SizeText);
        drive.Selected = folder;
        Headless.Settle();
        Assert.True(drive.SelectedIsLocked);

        // Opened, what is in it is held, and the page says why and how to open it.
        await drive.OpenCommand.ExecuteAsync(folder);
        Headless.Settle();
        Assert.True(drive.InLockedFolder);
        drive.StartUnlockFolderCommand.Execute(null);
        Assert.True(drive.IsUnlockingFolder);
        Assert.Contains("Enter its code", drive.UnlockQuestion, StringComparison.Ordinal);
        Headless.Screenshot(window, "11c-drive-open-with-its-code");
        drive.UnlockCode = "0000-1111-2222-3333-4444-5555-6666-7777";
        await drive.ConfirmUnlockFolderCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, call => call.Method == Methods.UnlockDriveFolder && call.Parameters is UnlockDriveFolderRequest { Id: "locked", Code: "0000-1111-2222-3333-4444-5555-6666-7777", Passphrase: false });
        Assert.False(drive.IsUnlockingFolder);
        Assert.False(drive.InLockedFolder);
    });

    /// <summary>
    /// An archive's folder put back from a snapshot: its card offers putting the archive back as the folder is, the one
    /// choice taken for an archive, and none that would change the folder. No page offered any choice before, and the
    /// archive waited for good (manual check of 18 December). Checked on the card's model: shown in a window beside
    /// another test's Archive page, this test's run never ended (not understood; the page alone, and every other pair
    /// of tests, are fine).
    /// </summary>
    [Fact]
    public Task An_archive_whose_folder_is_an_earlier_copy_offers_putting_it_back_as_the_folder_is() => Headless.RunAsync(async () =>
    {
        const string Said = "What is at this folder's path now is an earlier copy of it (a snapshot brought back, it looks like): its files are the ones that were synced, as they were then. Nothing is synced until you choose what is to be done with it.";
        var service = WithCode();
        var archive = new FolderInfo(12, "/home/jamie/Old projects", "a12", "Old projects", false, FolderStatus.Missing, Said,
            Archive: new ArchiveInfo(Now, Now, ArchiveEncryption.None), EarlierCopy: new EarlierCopyInfo(KeepBothOffered: false));
        service.State = service.State! with { Archives = [archive] };
        var model = new MainWindowViewModel(service, () => { }, null);
        Headless.Settle();
        var card = Assert.Single(model.Archive.Archives);

        Assert.True(card.OffersPutBack);
        Assert.Contains("earlier copy", card.ProblemText, StringComparison.Ordinal);
        await card.PutBackAsTheFolderIsCommand.ExecuteAsync(null);
        Assert.Equal((Methods.AnswerEarlierCopy, (object?)new EarlierCopyAnswer(12, EarlierCopyChoice.ToDrive)), LastOf(service, Methods.AnswerEarlierCopy));

        // Being carried out: nothing to choose.
        service.Set(service.State with { Archives = [archive with { EarlierCopy = new EarlierCopyInfo(KeepBothOffered: false, Working: true) }] });
        Headless.Settle();
        Assert.False(Assert.Single(model.Archive.Archives).OffersPutBack);
    });

    /// <summary>
    /// An archive whose copy is no longer on the Drive said "Archived as of" its date all the same (found 26 December).
    /// Checked on the models, as above.
    /// </summary>
    [Theory]
    [InlineData(ArchiveCopy.InTrash, "In your Drive's trash")]
    [InlineData(ArchiveCopy.Deleted, "No longer on your Drive")]
    public Task An_archive_whose_copy_left_the_Drive_says_so_on_its_card_and_on_the_overview(ArchiveCopy copy, string says) => Headless.RunAsync(() =>
    {
        const string Why = "What became of the copy.";
        var service = WithCode();
        var there = new FolderInfo(12, "/home/jamie/Old projects", "a12", "Old projects", true, FolderStatus.Paused, null, Archive: new ArchiveInfo(Now, Now, ArchiveEncryption.None));
        service.State = service.State! with { Archives = [there], Folders = [], Status = OverallStatus.NotSyncing, Problem = null, HeldFolderRemovals = [], HeldMassRemovals = [], DamagedFiles = [] };
        var model = new MainWindowViewModel(service, () => { }, null);
        Headless.Settle();
        var card = Assert.Single(model.Archive.Archives);
        Assert.StartsWith("Archived as of ", card.StatusText, StringComparison.Ordinal);
        Assert.True(card.CanDownload);

        service.Set(service.State with
        {
            Status = OverallStatus.NeedsAttention,
            Archives = [there with { Problem = Why, Archive = there.Archive! with { Copy = copy } }],
        });
        Headless.Settle();

        card = Assert.Single(model.Archive.Archives);
        Assert.Equal((says, Why, true), (card.StatusText, card.ProblemText, card.HasProblem));
        Assert.False(card.CanDownload);

        // Asked for all the same, it says how things stand now: the copy may have been restored a moment ago.
        Assert.True(card.CanUpdate);
        Assert.Contains("See Archive", model.Overview.Detail, StringComparison.Ordinal);

        return Task.CompletedTask;
    });
}
