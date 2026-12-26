// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>Several items selected on the Drive page at once: moved, moved to the trash, downloaded, and in the trash restored or deleted for good.</summary>
public sealed class DriveSelectionScreenTests
{
    private static List<object?> Sent(FakeService service, string method) => [.. service.Calls.Where(c => c.Method == method).Select(c => c.Parameters)];

    [Fact]
    public Task A_late_root_lookup_does_not_clear_the_file_shown_from_the_file_manager() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Paths["docs"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("docs", "Documents")]);
        var drive = new DriveViewModel(service, _ => { });
        var release = service.Held[Methods.DriveRoot] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = drive.ShownAsync();
        await drive.ShowAsync("docs", "w");
        release.TrySetResult();
        await opening;

        Assert.Equal("docs", drive.CurrentId);
        Assert.Equal("w", drive.Selected?.Info.Id);
        Assert.Single(Sent(service, Methods.StartListing));
    });

    [Fact]
    public Task Signing_out_while_the_Drive_path_is_read_does_not_reopen_the_previous_account() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Paths["docs"] = new DrivePathInfo([new DrivePlaceInfo("docs", "Documents")]);
        var drive = new DriveViewModel(service, _ => { });
        var release = service.Held[Methods.DrivePath] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var showing = drive.ShowAsync("docs", "w");
        drive.Update(FakeService.SignedOut());
        release.TrySetResult();
        await showing;

        Assert.Empty(drive.Path);
        Assert.Empty(drive.Items);
        Assert.Empty(Sent(service, Methods.StartListing));
    });

    [Fact]
    public Task The_Drive_row_displays_a_verified_preview_and_leaves_encrypted_items_alone() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive["root"] = [
            new("plain", "root", "photo.png", false, 120, FakeService.Now),
            new("sealed", "root", "private.png", false, 120, FakeService.Now, Encrypted: true),
        ];
        service.Thumbnails["plain"] = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGOYYuQKRAwQCgAefgQtzq+MZgAAAABJRU5ErkJggg==");
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Drive;
        await model.Drive.ShownAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            Headless.Settle();
            if (window.GetVisualDescendants().OfType<DADrive.App.Controls.DriveThumbnail>().Any(row =>
                row.DataContext is DriveItemViewModel { Info.Id: "plain" } && row.Source is not null)) break;
            await Task.Delay(20, limit.Token);
        }
        Assert.DoesNotContain(new RemoteIdRequest("sealed"), Sent(service, Methods.DriveThumbnail));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Shared_folder_controls_follow_the_verified_role(bool editor) => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var folder = new DriveItemInfo("volume~folder", "", "Work", true, null, FakeService.Now, SharedEditor: editor);
        service.SharedWithMe.Add(folder);
        service.Drive[folder.Id] = [new("volume~file", folder.Id, "report.odt", false, 120, FakeService.Now, SharedEditor: editor)];
        var (_, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowSharedCommand.ExecuteAsync(null);
        Assert.False(drive.CanWriteHere);
        await drive.OpenCommand.ExecuteAsync(Assert.Single(drive.Items));
        drive.Selected = Assert.Single(drive.Items);
        Assert.Equal(editor, drive.CanWriteHere);
        Assert.Equal(editor, drive.CanUploadSharedVersion);
        Assert.Equal(editor, drive.SelectedCanRename);
        drive.StartRenameCommand.Execute(null);
        Assert.Equal(editor, drive.IsNaming);
        drive.CancelModeCommand.Execute(null);
        drive.StartNewFolderCommand.Execute(null);
        Assert.Equal(editor, drive.IsNaming);
    });

    /// <summary>
    /// A folder is uploaded from the Drive page as files are: a button of its own, offered where files can go up. Its
    /// line says how far it is and what came of it; and the line of an import of photos, which counts in its name, does
    /// not stay at the name it began with.
    /// </summary>
    [Theory]
    [InlineData(1040)]
    [InlineData(760)]
    public Task A_folder_can_be_uploaded_and_its_line_says_how_far_it_is(int width) => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        window.Width = width;
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Upload a folder…"));
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
        Assert.True(right <= window.Bounds.Width, $"the button ends at {right} in a window of {window.Bounds.Width}");

        await drive.UploadFolderAsync("/home/jamie/Holiday 2026", "root", drive.CurrentPlace);
        Assert.Equal([new UploadRequest("/home/jamie/Holiday 2026", "root")], Sent(service, Methods.UploadFolder));

        // Where the page is goes with it, for the activity list: "My files", where everything is, is left out of it.
        Assert.Equal(string.Empty, drive.CurrentPlace.Shown);
        drive.Path.Add(new Crumb("work", "Work"));
        drive.Path.Add(new Crumb("2019", "2019"));
        Assert.Equal("Work/2019", drive.CurrentPlace.Shown);
        Assert.Equal([drive.Path[0].Id, "work", "2019"], drive.CurrentPlace.Folders);
        drive.Path.RemoveAt(2);
        drive.Path.RemoveAt(1);

        void Transfers(params TransferInfo[] transfers)
        {
            service.Set(service.State! with { Transfers = transfers });
            Headless.Settle();
        }

        Transfers(
            new TransferInfo(1, "Importing into Photos", TransferDirection.Upload, ActivityStatus.InProgress, 0, null),
            new TransferInfo(2, "Holiday 2026", TransferDirection.Upload, ActivityStatus.InProgress, 0.1, null, Doing: "Looking through the folder: 3,400 files so far"));
        var lines = drive.Transfers.ToList();
        Assert.Equal(("Looking through the folder: 3,400 files so far", string.Empty), (lines[0].What, lines[0].FileWhat));

        // Its files on their way: how far all of it is, and how far the large one is that the count waits for.
        var film = new FileOnItsWay("a film with quite a long name, as they have, from the second day of the holiday 2026.mkv", 4_000_000_000, 20_000_000_000, Checking: false);
        Transfers(
            new TransferInfo(1, "Importing into Photos", TransferDirection.Upload, ActivityStatus.InProgress, 0, null),
            new TransferInfo(2, "Holiday 2026", TransferDirection.Upload, ActivityStatus.InProgress, 0.2, null, Folder: new FolderProgress(19, 20, 5_000_000_000, 21_000_000_000, 10_000_000, film)));
        Assert.Equal(lines, drive.Transfers);
        Assert.Equal("19 of 20 files are on your Drive · 5 GB of 21 GB · 10 MB/s · ~26 min left", lines[0].What);
        Assert.Equal($"Uploading 4 GB of 20 GB (20%): {film.Name}", lines[0].FileWhat);
        Assert.Equal(string.Empty, lines[1].FileWhat);
        Headless.Screenshot(window, $"10u-drive-upload-folder-{width}");

        Transfers(
            new TransferInfo(1, "Importing into Photos: 12 uploaded, 3 there already", TransferDirection.Upload, ActivityStatus.InProgress, 0.5, null),
            new TransferInfo(2, "Holiday 2026", TransferDirection.Upload, ActivityStatus.Done, 1, null, Outcome: "Uploaded 3,400 files"));
        Assert.Equal(lines, drive.Transfers);
        Assert.Equal(("Uploaded 3,400 files", string.Empty), (lines[0].What, lines[0].FileWhat));
        Assert.Equal("Importing into Photos: 12 uploaded, 3 there already", lines[1].Name);

        // Left by an earlier run of DA Drive: what became of it is there to its end, and so is Resume.
        const string cutOff = "DA Drive ended before this was done. What went up is on your Drive, in \"Holiday 2026\". Resume goes on from there.";
        Transfers(new TransferInfo(1, "Holiday 2026", TransferDirection.Upload, ActivityStatus.Cancelled, 0, cutOff, CanResume: true));
        var left = Assert.Single(drive.Transfers);
        Assert.Contains(cutOff, left.What, StringComparison.Ordinal);
        Assert.All(window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == left.What && t.IsEffectivelyVisible).TextLayout.TextLines, line => Assert.False(line.HasCollapsed));
        Headless.Screenshot(window, $"10y-drive-upload-folder-left-{width}");

        // In the trash nothing goes up, a folder no more than a file.
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.False(button.IsEffectivelyVisible);
    });

    /// <summary>
    /// The transfers under the list: a line stays where it is and stays the same line while its transfer goes on, ends,
    /// or another starts (lines changed places at every change of state, and each change of progress made a line, and
    /// its Cancel, anew); and Cancel asks once more before it stops one, as the line under the pointer can be another's,
    /// a whole folder's included.
    /// </summary>
    [Fact]
    public Task Transfer_lines_stay_in_place_and_Cancel_asks_before_it_stops_one() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();

        void Transfers(params TransferInfo[] transfers)
        {
            service.Set(service.State! with { Transfers = transfers });
            Headless.Settle();
        }

        Transfers(
            new TransferInfo(1, "Photos", TransferDirection.Download, ActivityStatus.Waiting, 0, null),
            new TransferInfo(2, "a.txt", TransferDirection.Download, ActivityStatus.InProgress, 0.1, null),
            new TransferInfo(3, "b.txt", TransferDirection.Download, ActivityStatus.InProgress, 0.2, null));
        Assert.Equal([3, 2, 1], drive.Transfers.Select(t => t.Id));
        var lines = drive.Transfers.ToList();
        Button CancelOf(int id) => window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Content as string == "Cancel" && b.DataContext is TransferItemViewModel line && line.Id == id);
        var cancelOfPhotos = CancelOf(1);

        // Progress, one ending and the waiting one starting: the same lines, in the same places, with the same Cancel.
        Transfers(
            new TransferInfo(1, "Photos", TransferDirection.Download, ActivityStatus.InProgress, 0.05, null),
            new TransferInfo(2, "a.txt", TransferDirection.Download, ActivityStatus.Done, 1, null),
            new TransferInfo(3, "b.txt", TransferDirection.Download, ActivityStatus.InProgress, 0.6, null));
        Assert.Equal(lines, drive.Transfers);
        Assert.Same(cancelOfPhotos, CancelOf(1));
        Assert.Equal(60, drive.Transfers[0].Progress, 3);
        Assert.Equal("Downloaded", drive.Transfers[1].What);
        Assert.False(drive.Transfers[1].CanCancel);

        // Cancel once: asked, nothing stopped. Keep: nothing stopped.
        service.Calls.Clear();
        var photos = drive.Transfers[2];
        photos.CancelCommand.Execute(null);
        Headless.Settle();
        Assert.True(photos.IsConfirmingCancel);
        Assert.False(cancelOfPhotos.IsEffectivelyVisible);
        Headless.Screenshot(window, "10l-drive-transfer-stop-asked");
        photos.KeepGoingCommand.Execute(null);
        Assert.Empty(Sent(service, Methods.CancelTransfer));

        // Cancel, then Stop: that one, and only it, is stopped.
        photos.CancelCommand.Execute(null);
        await photos.StopCommand.ExecuteAsync(null);
        Assert.Equal([new TransferIdRequest(1)], Sent(service, Methods.CancelTransfer));
        Assert.False(photos.IsConfirmingCancel);

        // A transfer that ends while asked: the question goes with it.
        photos.CancelCommand.Execute(null);
        Transfers(
            new TransferInfo(1, "Photos", TransferDirection.Download, ActivityStatus.Done, 1, null),
            new TransferInfo(2, "a.txt", TransferDirection.Download, ActivityStatus.Done, 1, null),
            new TransferInfo(3, "b.txt", TransferDirection.Download, ActivityStatus.InProgress, 0.7, null));
        Assert.False(photos.IsConfirmingCancel);

        // A folder download that did not all arrive and kept what it brought: Resume, on its line alone, starts it again.
        Transfers(
            new TransferInfo(1, "Photos", TransferDirection.Download, ActivityStatus.Cancelled, 0.4, "What had arrived is in \"Photos.part\", in the folder you chose.", CanResume: true),
            new TransferInfo(2, "a.txt", TransferDirection.Download, ActivityStatus.Failed, 0, "It did not work"),
            new TransferInfo(3, "b.txt", TransferDirection.Download, ActivityStatus.Done, 1, null));
        var resume = window.GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == "Resume" && b.IsEffectivelyVisible).ToList();
        Assert.Equal([1], resume.Select(b => ((TransferItemViewModel)b.DataContext!).Id));
        Headless.Screenshot(window, "10m-drive-transfer-resume");
        service.Calls.Clear();
        await photos.ResumeCommand.ExecuteAsync(null);
        Assert.Equal([new TransferIdRequest(1)], Sent(service, Methods.ResumeTransfer));
        Assert.False(photos.CanResume);
    });

    [Fact]
    public Task A_link_is_made_to_one_item_copied_changed_and_removed_from_its_share_box() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();
        string? copied = null;
        drive.CopyText = text =>
        {
            copied = text;

            return Task.CompletedTask;
        };

        var notes = drive.Items.Single(i => i.Name == "notes.md");
        drive.Selected = notes;
        Assert.True(drive.SelectedCanShare);
        await drive.StartShareCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.IsSharing);
        Assert.True(drive.HasNoLink);
        Assert.Equal("Share \"notes.md\"", drive.ShareHeading);

        // A week, and a password besides.
        drive.ExpiryChoice = 2;
        drive.LinkPassword = "hunter2";
        await drive.MakeLinkCommand.ExecuteAsync(null);
        Headless.Settle();
        var made = (DriveLinkRequest)Sent(service, Methods.CreateDriveLink).Single()!;
        Assert.Equal(notes.Info.Id, made.Id);
        Assert.Equal("hunter2", made.Password);
        Assert.InRange(made.ExpiresUtc!.Value, DateTime.UtcNow.AddDays(6.9), DateTime.UtcNow.AddDays(7.1));
        Assert.True(drive.HasLink);
        Assert.Equal(string.Empty, drive.LinkPassword);
        Assert.Contains("Asks for your password too.", drive.LinkDetails, StringComparison.Ordinal);
        Headless.Screenshot(window, "10n-drive-share-link");

        await drive.CopyLinkCommand.ExecuteAsync(null);
        Assert.Equal(service.Links[notes.Info.Id].Url, copied);

        // Changed one setting at a time, the other kept as it is (review of 6 December, finding 5): first the expiry, the
        // password kept; then the password taken away, the expiry kept.
        Assert.Equal((0, 0), (drive.ChangeExpiryChoice, drive.ChangePasswordChoice));
        drive.ChangeExpiryChoice = 1;
        await drive.ChangeLinkCommand.ExecuteAsync(null);
        Assert.Equal(new DriveLinkRequest(notes.Info.Id, null, null, KeepExpiry: false, KeepPassword: true), Sent(service, Methods.UpdateDriveLink).Single());
        Assert.Equal("Does not expire. Asks for your password too.", drive.LinkDetails);
        Assert.Equal((0, 0), (drive.ChangeExpiryChoice, drive.ChangePasswordChoice));

        drive.ChangePasswordChoice = 1;
        await drive.ChangeLinkCommand.ExecuteAsync(null);
        Assert.Equal(new DriveLinkRequest(notes.Info.Id, null, null, KeepExpiry: true, KeepPassword: false), Sent(service, Methods.UpdateDriveLink).Last());
        Assert.Equal("Does not expire.", drive.LinkDetails);

        // A new password, typed beside it: none typed, nothing sent.
        drive.ChangePasswordChoice = 2;
        Assert.True(drive.TakesNewPassword);
        await drive.ChangeLinkCommand.ExecuteAsync(null);
        Assert.Equal(2, Sent(service, Methods.UpdateDriveLink).Count);
        drive.LinkPassword = "a new one";
        await drive.ChangeLinkCommand.ExecuteAsync(null);
        Assert.Equal(new DriveLinkRequest(notes.Info.Id, null, "a new one", KeepExpiry: true, KeepPassword: false), Sent(service, Methods.UpdateDriveLink).Last());
        Assert.Equal("Does not expire. Asks for your password too.", drive.LinkDetails);

        // Stop sharing asks first.
        drive.AskToStopSharingCommand.Execute(null);
        Assert.True(drive.IsConfirmingStopSharing);
        drive.KeepSharingCommand.Execute(null);
        Assert.Empty(Sent(service, Methods.StopSharing));
        drive.AskToStopSharingCommand.Execute(null);
        await drive.StopSharingCommand.ExecuteAsync(null);
        Assert.Equal([new RemoteIdRequest(notes.Info.Id)], Sent(service, Methods.StopSharing));
        Assert.True(drive.HasNoLink);

        // Closed and opened again: as the Drive has it.
        drive.CancelModeCommand.Execute(null);
        Assert.False(drive.IsSharing);
        await drive.StartShareCommand.ExecuteAsync(null);
        Assert.True(drive.HasNoLink);
    });

    /// <summary>
    /// Review of 16 December, B3: moving something into a folder the user shares, or into a folder inside one, made it
    /// seen by those it is shared with, and nothing said so. The move picker says it, without asking: not where the
    /// items are in that folder already, nor where what is shared is not known.
    /// </summary>
    [Fact]
    public Task Moving_into_a_shared_folder_says_who_can_then_see_it() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.SharedByMe.Add(new DriveItemInfo("docs", string.Empty, "Documents", true, null, null));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await WaitForAsync(() => drive.Items.Single(i => i.Name == "Documents").IsShared);

        drive.SetSelection([drive.Items.Single(i => i.Name == "notes.md")]);
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.Null(drive.MoveSharedNote);
        drive.MovePicker.Selected = drive.MovePicker.Folders.Single(f => f.Name == "Documents");
        Assert.Equal("\"Documents\" is shared, so those it is shared with can see what you move into it.", drive.MoveSharedNote);
        Headless.Screenshot(window, "10r-drive-move-into-shared");
        drive.MovePicker.Selected = drive.MovePicker.Folders.Single(f => f.Name == "Photos");
        Assert.Null(drive.MoveSharedNote);

        // A folder inside it.
        await drive.MovePicker.OpenCommand.ExecuteAsync(drive.MovePicker.Folders.Single(f => f.Name == "Documents"));
        drive.MovePicker.Selected = drive.MovePicker.Folders.Single(f => f.Name == "Taxes");
        Assert.Equal("\"Taxes\" is in \"Documents\", which is shared, so those it is shared with can see what you move into it.", drive.MoveSharedNote);
        drive.CancelModeCommand.Execute(null);

        // Moving within it: those it is shared with see it already.
        await drive.OpenCommand.ExecuteAsync(drive.Items.Single(i => i.Name == "Documents"));
        await WaitForAsync(() => drive.Items.Any(i => i.Name == "Welcome.txt"));
        drive.SetSelection([drive.Items.Single(i => i.Name == "Welcome.txt")]);
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.Equal("Documents", drive.MovePicker.CurrentName);
        drive.MovePicker.Selected = drive.MovePicker.Folders.Single(f => f.Name == "Taxes");
        Assert.Null(drive.MoveSharedNote);
    });

    [Fact]
    public Task What_the_user_shares_is_marked_where_it_is_and_listed_under_Shared_by_me() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.SharedByMe.Add(new DriveItemInfo("f3", string.Empty, "notes.md", false, null, null));
        service.SharedByMe.Add(new DriveItemInfo("taxes", string.Empty, "Taxes", true, null, null));
        service.Paths["taxes"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("docs", "Documents"), new DrivePlaceInfo("taxes", "Taxes")]);
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await WaitForAsync(() => drive.Items.Single(i => i.Name == "notes.md").IsShared);
        Assert.False(drive.Items.Single(i => i.Name == "Budget 2026.ods").IsShared);

        // Shared by me: what the user shares, to share differently or download; a folder opens where it is.
        await drive.ShowSharedByMeCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.InSharedByMe);
        Assert.False(drive.InOwnFolder);
        Assert.Equal(["Taxes", "notes.md"], drive.Items.Select(i => i.Name));
        drive.Selected = drive.Items.Single(i => i.Name == "notes.md");
        Assert.True(drive.SelectedCanShare);
        Assert.True(drive.CanDownload);
        Headless.Screenshot(window, "10q-drive-shared-by-me");
        await drive.OpenCommand.ExecuteAsync(drive.Items.Single(i => i.Name == "Taxes"));
        Assert.Equal(["My files", "Documents", "Taxes"], drive.Path.Select(c => c.Name));
        Assert.True(drive.InOwnFolder);
    });

    [Fact]
    public Task A_folder_at_the_top_this_computer_cannot_place_is_asked_about_before_anything_is_put_into_it() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.TopQuestions["docs"] = new TopFolderQuestionInfo("docs", "Documents");
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Assert.True(drive.CanWriteHere);

        // Opened: asked, and nothing can be put into it or renamed there until the user answers.
        await drive.OpenCommand.ExecuteAsync(drive.Items.Single(i => i.Name == "Documents"));
        await WaitForAsync(() => drive.TopQuestion is not null);
        Assert.Contains("\"Documents\"", drive.TopQuestionText, StringComparison.Ordinal);
        Assert.False(drive.CanWriteHere);
        drive.Selected = drive.Items.Single(i => i.Name == "Welcome.txt");
        Assert.False(drive.SelectedCanRename);
        Headless.Screenshot(window, "10r-drive-top-folder-question");

        // Its folders below are the same folder at the top: still asked.
        await drive.OpenCommand.ExecuteAsync(drive.Items.Single(i => i.Name == "Taxes"));
        await WaitForAsync(() => drive.TopQuestion is not null);

        await drive.AnswerTopFolderCommand.ExecuteAsync("plain");
        Assert.Equal([new TopFolderAnswer("docs", false)], Sent(service, Methods.AnswerTopFolder));
        Assert.Null(drive.TopQuestion);
        Assert.True(drive.CanWriteHere);
    });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            Headless.Settle();
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    [Fact]
    public Task Someone_Proton_says_is_an_editor_but_DA_Drive_did_not_make_one_is_asked_about() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { EditorsToConfirm = ["friend@proton.me"] } };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();

        Assert.True(drive.HasEditorsToConfirm);
        Assert.StartsWith("Proton says friend@proton.me can edit something you share", drive.EditorsToConfirmText, StringComparison.Ordinal);
        Headless.Screenshot(window, "10q-drive-editor-to-confirm");

        await drive.ConfirmEditorCommand.ExecuteAsync("friend@proton.me");
        await drive.NotAnEditorCommand.ExecuteAsync("friend@proton.me");
        Assert.Equal([new EditorAnswer("friend@proton.me", true), new EditorAnswer("friend@proton.me", false)], Sent(service, Methods.AnswerAboutEditor));

        service.Set(FakeService.Busy());
        Assert.False(drive.HasEditorsToConfirm);
    });

    [Fact]
    public Task An_item_is_shared_with_people_from_its_share_box_and_what_others_share_is_read_from_Shared_with_me() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { ChangedKeys = ["friend@proton.me"] } };
        service.Invitations.Add(new InvitationInfo("invitation-1", "friend@proton.me", "Holiday 2026", true, false, FakeService.Now, Verified: true, Token: "token-1"));
        service.Invitations.Add(new InvitationInfo("invitation-2", "friend@proton.me", "invoice.pdf", false, false, FakeService.Now, Verified: false, Token: "token-2"));
        service.Invitations.Add(new InvitationInfo("invitation-3", "someone@proton.me", string.Empty, false, false, FakeService.Now, Verified: false, Token: "token-3", Readable: false));
        service.SharedWithMe.Add(new DriveItemInfo("friends-volume~report", string.Empty, "Report.odt", false, 4_000, FakeService.Now));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();

        // People, in the share box: invited by address, as an editor, and taken off again.
        drive.Selected = drive.Items.Single(i => i.Name == "notes.md");
        await drive.StartShareCommand.ExecuteAsync(null);
        drive.InviteEmail = "colleague@proton.me";
        drive.InviteRole = 1;
        await drive.InviteCommand.ExecuteAsync(null);
        Assert.Equal(new ShareWithRequest(drive.Selected!.Info.Id, "colleague@proton.me", true), Sent(service, Methods.ShareWith).Single());
        Assert.Equal([("colleague@proton.me", "Can edit, invited")], drive.People.Select(p => (p.Email, p.What)));
        Assert.Equal(string.Empty, drive.InviteEmail);
        Headless.Settle();
        Headless.Screenshot(window, "10o-drive-share-people");

        // Made a viewer instead, and the invitation's email sent once more.
        await drive.ChangeRoleCommand.ExecuteAsync(drive.People[0]);
        // With the address the user was shown: whom they made an editor is noted under it, not asked of the server again.
        Assert.Equal(new RoleRequest(drive.Selected!.Info.Id, drive.People[0].Info.Id, true, false, "colleague@proton.me"), Sent(service, Methods.ChangeRole).Single());
        Assert.Equal([("colleague@proton.me", "Can view, invited")], drive.People.Select(p => (p.Email, p.What)));
        Assert.True(drive.People[0].CanResend);
        await drive.ResendInvitationCommand.ExecuteAsync(drive.People[0]);
        Assert.Equal([new PersonRequest(drive.Selected!.Info.Id, drive.People[0].Info.Id, true)], Sent(service, Methods.ResendInvitation));
        await drive.RemovePersonCommand.ExecuteAsync(drive.People[0]);
        Assert.Empty(drive.People);
        drive.CancelModeCommand.Execute(null);

        // Shared with me: the invitations above what others share; nothing there but reading and downloading.
        await drive.ShowSharedCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.InSharedTop);
        Assert.False(drive.InOwnFolder);
        Assert.Equal(["Report.odt"], drive.Items.Select(i => i.Name));
        // A friend's keys changed since DA Drive first saw them: said, and trusted again on the user's word.
        Assert.True(drive.HasChangedKeys);
        Assert.Contains("friend@proton.me", drive.ChangedKeysText, StringComparison.Ordinal);
        await drive.TrustChangedKeysCommand.ExecuteAsync("friend@proton.me");
        Assert.Equal([new AddressRequest("friend@proton.me")], Sent(service, Methods.TrustChangedKeys));

        Assert.Equal(3, drive.Invitations.Count);
        Assert.False(drive.Invitations[0].HasWarning);
        Assert.True(drive.Invitations[1].HasWarning);

        // One that cannot be read here is listed, to be declined; it cannot be accepted.
        Assert.False(drive.Invitations[2].CanAccept);
        Assert.Contains("cannot be read here", drive.Invitations[2].Text, StringComparison.Ordinal);
        await drive.AcceptInvitationCommand.ExecuteAsync(drive.Invitations[2]);
        Assert.Empty(Sent(service, Methods.AcceptInvitation));
        await drive.DeclineInvitationCommand.ExecuteAsync(drive.Invitations[2]);
        Headless.Screenshot(window, "10p-drive-shared-with-me");

        // Accepted as it was shown (review of 6 December, finding 4).
        await drive.AcceptInvitationCommand.ExecuteAsync(drive.Invitations[0]);
        Assert.Equal([new InvitationAnswer("invitation-1", "token-1")], Sent(service, Methods.AcceptInvitation));
        Assert.Equal(["Holiday 2026", "Report.odt"], drive.Items.Select(i => i.Name));
        await drive.DeclineInvitationCommand.ExecuteAsync(drive.Invitations.Single());
        Assert.Empty(drive.Invitations);

        // Removed from Shared with me, asked first: the question names the item, and it is that item that goes, whatever
        // is selected by the time the user says yes (review of 6 December, finding 8).
        drive.Selected = drive.Items.Single(i => i.Name == "Report.odt");
        Assert.True(drive.CanLeaveShared);
        drive.AskToLeaveCommand.Execute(null);
        Assert.True(drive.IsConfirmingLeave);
        Assert.Contains("\"Report.odt\"", drive.LeaveQuestion, StringComparison.Ordinal);
        drive.Selected = drive.Items.Single(i => i.Name == "Holiday 2026");
        await drive.LeaveSharedCommand.ExecuteAsync(null);
        Assert.Equal([new RemoteIdRequest("friends-volume~report")], Sent(service, Methods.LeaveShared));
        Assert.Equal(["Holiday 2026"], drive.Items.Select(i => i.Name));

        // Back to My files, where the page was.
        await drive.ShowMyFilesCommand.ExecuteAsync(null);
        Assert.True(drive.InOwnFolder);
        Assert.Equal("My files", drive.Path.Single().Name);
        Assert.Contains(drive.Items, i => i.Name == "notes.md");
    });

    [Fact]
    public Task Several_items_are_selected_in_the_list_and_what_is_for_one_item_only_is_not_offered_for_them() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ItemList");
        Assert.Equal(SelectionMode.Multiple, list.SelectionMode);

        // Selected in the list (Ctrl or Shift with a click): the page has them all.
        var budget = drive.Items.Single(i => i.Name == "Budget 2026.ods");
        var notes = drive.Items.Single(i => i.Name == "notes.md");
        var music = drive.Items.Single(i => i.Name == "Music");
        list.SelectedItems!.Add(budget);
        Assert.Same(budget, drive.Selected);
        Assert.True(drive.SelectedIsOwnFile && !drive.HasSeveralSelected);
        list.SelectedItems.Add(notes);
        list.SelectedItems.Add(music);
        Assert.Equal([budget, notes, music], drive.Selection);
        Assert.Equal("3 items selected", drive.SelectionText);
        Headless.Settle();
        Headless.Screenshot(window, "10i-drive-several-selected");

        // What is for one item (a new name, its versions) is not offered for several; what is for any number is.
        Assert.Null(drive.Selected);
        Assert.False(drive.SelectedIsOwn || drive.SelectedIsOwnFile || drive.SelectedIsNotEncrypted);
        Assert.True(drive.HasSelection && drive.SelectedIsFile && drive.SelectedCanMove);
        var before = service.Calls.Count;
        drive.StartRenameCommand.Execute(null);
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.False(drive.IsPrompting);
        Assert.Equal(before, service.Calls.Count);

        // An item the page selects itself shows as the one selected in the list, and the others no longer.
        drive.Selected = notes;
        Assert.Equal([notes], list.SelectedItems.OfType<DriveItemViewModel>());
        Assert.Equal([notes], drive.Selection);
        drive.Selected = null;
        Assert.Empty(list.SelectedItems);
        Assert.False(drive.HasSelection);
    });

    [Fact]
    public Task Several_items_are_moved_to_the_trash_moved_and_downloaded_each_by_a_request_of_its_own() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        DriveItemViewModel Item(string name) => drive.Items.Single(i => i.Name == name);

        // To the trash: asked once, for all of them by their number; a yes sends one request for each.
        drive.SetSelection([Item("Budget 2026.ods"), Item("notes.md"), Item("Music")]);
        drive.StartTrashCommand.Execute(null);
        Assert.Equal("Move these 3 items to your Drive's trash: \"Budget 2026.ods\", \"notes.md\" and \"Music\"? They can be restored from there. Those in a synced folder are also moved to this computer's Trash.", drive.TrashQuestion);
        Headless.Settle();
        Headless.Screenshot(window, "10j-drive-several-to-trash");
        Assert.Empty(Sent(service, Methods.TrashDriveItem));

        // The yes is for the items the question named, whatever is selected by then.
        drive.SetSelection([Item("Photos")]);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal([new RemoteIdRequest("f1"), new RemoteIdRequest("f3"), new RemoteIdRequest("music")], Sent(service, Methods.TrashDriveItem));
        Assert.Equal("3 items moved to the trash.", model.Message);
        Assert.False(drive.IsPrompting || drive.IsDeleting);

        // A yes for several while others are still being done: said, and nothing done. It was dropped with nothing said.
        var held = new TaskCompletionSource();
        service.Held[Methods.TrashDriveItem] = held;
        drive.SetSelection([Item("Budget 2026.ods"), Item("notes.md")]);
        drive.StartTrashCommand.Execute(null);
        var first = drive.ConfirmTrashCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.IsDeleting);
        drive.SetSelection([Item("Photos"), Item("Music")]);
        drive.StartTrashCommand.Execute(null);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal(DriveViewModel.OneAtATimeText, model.Message);
        service.Held.Remove(Methods.TrashDriveItem);
        held.SetResult();
        await first;

        // One of several that the service refuses: the others are done all the same, and it is said which was not, and why.
        service.Calls.Clear();
        service.Refusals[(Methods.TrashDriveItem, "docs")] = "That Drive folder is synced with /home/jamie/Documents on this computer. To throw it away, take the folder off the list of sync folders first (Folders page).";
        drive.SetSelection([Item("Documents"), Item("Photos"), Item("Passport scan.pdf")]);
        drive.StartTrashCommand.Execute(null);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal(3, Sent(service, Methods.TrashDriveItem).Count);
        Assert.Equal("1 of 3 items were not moved to the trash. The first, \"Documents\": That Drive folder is synced with /home/jamie/Documents on this computer. To throw it away, take the folder off the list of sync folders first (Folders page).", model.Message);

        // Moved: into the folder gone into in the picker, each by its own request; the button says where to.
        service.Calls.Clear();
        drive.SetSelection([Item("Budget 2026.ods"), Item("notes.md")]);
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.Equal("Move these 2 items (\"Budget 2026.ods\" and \"notes.md\") to:", drive.MoveHeading);
        Assert.Equal("Move to \"My files\"", drive.MoveHereText);
        await drive.MovePicker.OpenCommand.ExecuteAsync(drive.MovePicker.Folders.First(f => f.Name == "Documents"));
        Assert.Equal("Move to \"Documents\"", drive.MoveHereText);
        await drive.ConfirmMoveCommand.ExecuteAsync(null);
        Assert.Equal([new MoveRequest("f1", "docs", false), new MoveRequest("f3", "docs", false)], Sent(service, Methods.MoveDriveItem));
        Assert.Equal("2 items moved to \"Documents\".", model.Message);

        // Downloaded: each under its own name into the folder chosen, a file as a file and a folder with all that is in it.
        service.Calls.Clear();
        model.Message = null;
        await drive.DownloadManyAsync([Item("Budget 2026.ods"), Item("Photos"), Item("notes.md")], "/home/jamie/Downloads", drive.CurrentPlace);
        Assert.Equal(
            [new DownloadRequest("f1", "Budget 2026.ods", "/home/jamie/Downloads"), new DownloadRequest("f3", "notes.md", "/home/jamie/Downloads")],
            Sent(service, Methods.Download));
        Assert.Equal([new DownloadRequest("photos", "Photos", "/home/jamie/Downloads")], Sent(service, Methods.DownloadFolder));
        Assert.Null(model.Message);

        // One item goes as it always did: its own question, one request, nothing said when it worked.
        service.Calls.Clear();
        drive.Selected = Item("Photos");
        drive.StartTrashCommand.Execute(null);
        Assert.StartsWith("Move \"Photos\" to your Drive's trash?", drive.TrashQuestion, StringComparison.Ordinal);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal([new RemoteIdRequest("photos")], Sent(service, Methods.TrashDriveItem));
    });

    /// <summary>
    /// The owner, 2026-12-05: what is in a sync folder is moved only within it. Moved out on the Drive, it was removed
    /// from this computer (to the Trash) and kept on the Drive, which read as a bug. The move panel opens at the sync
    /// folder's top and goes no higher.
    /// </summary>
    [Fact]
    public Task What_is_in_a_sync_folder_is_moved_only_within_it() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();

        // In one: the panel's top is the sync folder, and nothing above it is offered.
        await drive.OpenCommand.ExecuteAsync(drive.Items.Single(i => i.Name == "Documents"));
        drive.Selected = drive.Items.Single(i => i.Name == "Welcome.txt");
        await drive.StartMoveCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.IsMoving);
        Assert.Equal(new Crumb("docs", "Documents"), Assert.Single(drive.MovePicker.Path));
        Assert.True(drive.MovePicker.IsAtTop);
        Assert.Equal(["Taxes"], drive.MovePicker.Folders.Select(f => f.Name));
        Assert.Equal("Move to \"Documents\"", drive.MoveHereText);
        Headless.Screenshot(window, "10m-drive-move-within-sync-folder");
    });

    [Fact]
    public Task A_folder_clicked_in_the_move_panel_is_where_the_items_go_and_the_button_says_so() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();

        // "Move…" opens at the top of the Drive. A folder there is clicked once, as one clicks what one means, and
        // not gone into: that folder is where the item goes, and the button names it. (It went to "My files".)
        drive.Selected = drive.Items.Single(i => i.Name == "notes.md");
        await drive.StartMoveCommand.ExecuteAsync(null);
        Headless.Settle();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "MoveList");
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Command == drive.ConfirmMoveCommand);
        Assert.Equal("Move to \"My files\"", button.GetVisualDescendants().OfType<TextBlock>().Single().Text);
        list.SelectedItem = drive.MovePicker.Folders.Single(f => f.Name == "Photos");
        Headless.Settle();
        Assert.Equal("photos", drive.MovePicker.ChosenId);
        Assert.Equal("Move to \"Photos\"", button.GetVisualDescendants().OfType<TextBlock>().Single().Text);
        Headless.Screenshot(window, "10l-drive-move-folder-clicked");
        service.Calls.Clear();
        await drive.ConfirmMoveCommand.ExecuteAsync(null);
        Assert.Equal([new MoveRequest("f3", "photos", false)], Sent(service, Methods.MoveDriveItem));

        // Opened again for another item: nothing of the last move is shown or chosen, also while the top of the Drive
        // has not answered yet, and if it never does.
        drive.Selected = drive.Items.Single(i => i.Name == "Budget 2026.ods");
        service.Refusals[(Methods.DriveRoot, string.Empty)] = "Not connected to the Drive yet";
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.Empty(drive.MovePicker.Folders);
        Assert.Equal("Move here", drive.MoveHereText);
        service.Calls.Clear();
        await drive.ConfirmMoveCommand.ExecuteAsync(null);
        Assert.Empty(Sent(service, Methods.MoveDriveItem));
    });

    [Fact]
    public Task What_was_selected_is_no_longer_selected_once_its_list_is_gone() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 5).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Headless.Settle();

        // Three items selected in the trash, in the list itself; then another page, and back.
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ItemList");
        foreach (var item in drive.Items.Take(3))
        {
            list.SelectedItems!.Add(item);
        }

        Assert.Equal(3, drive.Selection.Count);
        Assert.True(drive.CanActOnTrashed);
        model.SelectedPage = model.Pages.First(p => p != drive);
        Headless.Settle();
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();

        // The list is read anew and nothing in it is selected: nothing is said to be, and nothing can be done to
        // "the three". (They stayed selected, unseen, with "Delete for good…" live for them.)
        Assert.True(drive.InTrash);
        Assert.Empty(drive.Selection);
        Assert.Equal(string.Empty, drive.SelectionText);
        Assert.False(drive.CanActOnTrashed);
        drive.StartDeleteCommand.Execute(null);
        Assert.False(drive.IsConfirmingDelete);
        service.Calls.Clear();
        await drive.RestoreFromTrashCommand.ExecuteAsync(null);
        Assert.Empty(Sent(service, Methods.RestoreFromTrash));

        // The same in a folder, and for a list read again in place.
        await drive.LeaveTrashCommand.ExecuteAsync(null);
        drive.SetSelection([drive.Items[0], drive.Items[1]]);
        Assert.True(drive.HasSelection);
        await drive.RefreshCommand.ExecuteAsync(null);
        Assert.Empty(drive.Selection);
        Assert.False(drive.HasSelection || drive.CanDownload || drive.SelectedCanMove);

        // Signed out: nothing of the account before stays selected.
        drive.SetSelection([drive.Items[0], drive.Items[1]]);
        drive.Update(FakeService.SignedOut());
        Assert.Empty(drive.Selection);
    });

    [Fact]
    public Task A_proton_doc_is_shown_as_one_and_opens_in_the_browser_and_is_not_offered_for_download() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive["root"].Add(new DriveItemInfo("d1", "root", "Meeting notes.protondoc", false, 0, null, Document: "doc"));
        service.Drive["root"].Add(new DriveItemInfo("s1", "root", "Budget.protonsheet", false, 0, null, Document: "sheet"));
        service.Drive["root"].Add(new DriveItemInfo("e1", "root", "Mine.protondoc", false, 0, null, Document: "doc"));
        service.DocumentAddresses["d1"] = "https://docs.proton.me/doc?type=doc&mode=open&volumeId=v1&linkId=d1";
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        var opened = new List<string>();
        drive.OpenAddress = opened.Add;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        DriveItemViewModel Item(string name) => drive.Items.Single(i => i.Name == name);
        Button? Named(string text) => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible
            && (Equals(b.Content, text) || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text)));

        // Said to be what it is where a file's size would be, and nothing to open while a folder or a file is selected.
        Assert.Equal(("Proton Doc", "Proton Sheet"), (Item("Meeting notes.protondoc").SizeText, Item("Budget.protonsheet").SizeText));
        drive.Selected = Item("Photos");
        Headless.Settle();
        Assert.Null(Named("Open in browser"));

        // Selected: it opens in the browser; there is nothing of it to download, and no versions to list.
        drive.Selected = Item("Meeting notes.protondoc");
        Headless.Settle();
        Assert.NotNull(Named("Open in browser"));
        Assert.False(Named("Download…")!.IsEffectivelyEnabled);
        Assert.False(Named("Versions…")!.IsEffectivelyEnabled);
        Headless.Screenshot(window, "10l-drive-proton-doc");
        await drive.OpenDocumentCommand.ExecuteAsync(null);
        Assert.Equal((Methods.DocumentAddress, (object?)new RemoteIdRequest("d1")), service.Calls[^1]);
        Assert.Equal(["https://docs.proton.me/doc?type=doc&mode=open&volumeId=v1&linkId=d1"], opened);

        // Among several: left out of a download, which takes the rest.
        drive.SetSelection([Item("Meeting notes.protondoc"), Item("Photos")]);
        Assert.True(drive.CanDownload);
        Assert.False(drive.SelectedIsDocument);
        var before = service.Calls.Count;
        await drive.DownloadManyAsync([.. drive.Selection], "/home/jamie/Downloads", drive.CurrentPlace);
        Assert.Equal([Methods.DownloadFolder], service.Calls.Skip(before).Select(call => call.Method));

        // An empty file of the user's own with the ending looks the same in the list. Selected, the Drive is asked what it
        // is, and says it is not a document: it is a file like any other, with Download and its versions (they were
        // withheld, and "Open in browser" then said it is not a document), and nothing opens in the browser.
        Assert.Equal("Proton Doc", Item("Mine.protondoc").SizeText);
        drive.Selected = Item("Mine.protondoc");
        Headless.Settle();
        Assert.Equal((Methods.DocumentKind, (object?)new RemoteIdRequest("e1")), service.Calls[^1]);
        Assert.False(drive.SelectedIsDocument);
        Assert.True(drive.CanDownload && drive.SelectedIsOwnFile);
        Assert.NotEqual("Proton Doc", Item("Mine.protondoc").SizeText);
        Assert.Null(Named("Open in browser"));
        Assert.True(Named("Download…")!.IsEffectivelyEnabled);
        Assert.True(Named("Versions…")!.IsEffectivelyEnabled);
        await drive.OpenDocumentCommand.ExecuteAsync(null);
        Assert.Single(opened);

        // Asked once: selected again, not asked again. The real document is asked once too, and stays one.
        drive.Selected = Item("Photos");
        drive.Selected = Item("Mine.protondoc");
        drive.Selected = Item("Meeting notes.protondoc");
        Assert.Equal(1, service.Calls.Count(call => call.Method == Methods.DocumentKind && Equals(call.Parameters, new RemoteIdRequest("e1"))));
        Assert.Equal(1, service.Calls.Count(call => call.Method == Methods.DocumentKind && Equals(call.Parameters, new RemoteIdRequest("d1"))));
        Assert.True(drive.SelectedIsDocument);
    });

    [Fact]
    public Task A_proton_doc_of_ones_own_drive_is_offered_for_export_as_markdown_and_what_was_not_checked_is_said() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive["root"].Add(new DriveItemInfo("d1", "root", "Meeting notes.protondoc", false, 0, null, Document: "doc"));
        service.Drive["root"].Add(new DriveItemInfo("s1", "root", "Budget.protonsheet", false, 0, null, Document: "sheet"));
        service.DocumentAddresses["d1"] = "https://docs.proton.me/doc?type=doc&mode=open&volumeId=v1&linkId=d1";
        service.DocumentAddresses["s1"] = "https://docs.proton.me/doc?type=sheet&mode=open&volumeId=v1&linkId=s1";
        service.DocumentExports["d1"] = new DocumentExportInfo(12, ["someone@proton.me"], 2, false);
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        DriveItemViewModel Item(string name) => drive.Items.Single(i => i.Name == name);
        Button? Named(string text) => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible
            && (Equals(b.Content, text) || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text)));

        // A Sheet is not written as Markdown; a Doc is, under its own name with ".md".
        drive.Selected = Item("Budget.protonsheet");
        Headless.Settle();
        Assert.Null(Named("Export as Markdown…"));
        drive.Selected = Item("Meeting notes.protondoc");
        Headless.Settle();
        Assert.NotNull(Named("Export as Markdown…"));
        Assert.Equal("Meeting notes.md", DriveViewModel.MarkdownName("Meeting notes.protondoc"));
        Headless.Screenshot(window, "10l2-drive-proton-doc-export");

        await drive.ExportDocumentAsync(Item("Meeting notes.protondoc"), "/home/jamie/Documents/Meeting notes.md");
        Assert.Equal((Methods.ExportDocument, (object?)new DocumentExportRequest("d1", "/home/jamie/Documents/Meeting notes.md")), service.Calls[^1]);
        Assert.StartsWith("\"Meeting notes.protondoc\" is written as Markdown to Meeting notes.md.", model.Message, StringComparison.Ordinal);
        Assert.Contains("someone@proton.me", model.Message, StringComparison.Ordinal);
        Assert.Contains("2 changes were made by someone without a Proton account", model.Message, StringComparison.Ordinal);

        // Not offered while among several, nor in the trash.
        drive.SetSelection([Item("Meeting notes.protondoc"), Item("Photos")]);
        Headless.Settle();
        Assert.Null(Named("Export as Markdown…"));
    });

    [Fact]
    public Task A_folder_is_downloaded_with_everything_in_it_and_one_that_cannot_be_read_here_is_not_offered() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive["root"].Add(new DriveItemInfo("h1", "root", "Unreadable item", true, null, null, Held: true));
        service.Drive["root"].Add(new DriveItemInfo("n1", "root", "Put there on the web", true, null, null, NotEncrypted: true));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        DriveItemViewModel Item(string name) => drive.Items.Single(i => i.Name == name);

        // Nothing selected: nothing to download. A folder selected: "Download…" is there for it, as for a file.
        Assert.False(drive.CanDownload);
        drive.Selected = Item("Photos");
        Assert.True(drive.CanDownload && !drive.SelectedIsFile);
        Headless.Settle();
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Download…") && b.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
        Headless.Screenshot(window, "10j-drive-folder-selected");

        // Into the folder chosen, under its own name: one request, for the folder.
        await drive.DownloadManyAsync([.. drive.Selection], "/home/jamie/Downloads", drive.CurrentPlace);
        Assert.Equal((Methods.DownloadFolder, (object?)new DownloadRequest("photos", "Photos", "/home/jamie/Downloads")), service.Calls[^1]);
        Assert.Null(model.Message);

        // A folder that cannot be read here, or that DA Drive did not make for its encrypted folder: not offered alone...
        drive.Selected = Item("Unreadable item");
        Assert.False(drive.CanDownload);
        Headless.Settle();
        Assert.False(button.IsEffectivelyEnabled);
        drive.Selected = Item("Put there on the web");
        Assert.False(drive.CanDownload);

        // ...and left out, and said to be, when it is among others.
        service.Calls.Clear();
        drive.SetSelection([Item("Music"), Item("Unreadable item"), Item("notes.md")]);
        Assert.True(drive.CanDownload);
        await drive.DownloadManyAsync([.. drive.Selection], "/mnt/usb stick", drive.CurrentPlace);
        Assert.Equal([new DownloadRequest("music", "Music", "/mnt/usb stick")], Sent(service, Methods.DownloadFolder));
        Assert.Equal([new DownloadRequest("f3", "notes.md", "/mnt/usb stick")], Sent(service, Methods.Download));

        // Each with the folders it is in, for the activity list; a folder may be an archive, and is one of them itself.
        var top = drive.Path[0].Id;
        Assert.Equal([(Methods.DownloadFolder, string.Empty, $"{top}/music"), (Methods.Download, string.Empty, top)],
            service.Places.TakeLast(2).Select(said => (said.Method, said.Place!.Shown, string.Join('/', said.Place.Folders))));
        Assert.Equal("2 downloads started. 1 folder among what was selected was left out: a folder that is held, or that DA Drive did not make for its encrypted folder, is not downloaded whole.", model.Message);

        // In the list of transfers a folder is one line; stopped, it says where what had arrived is.
        service.Set(service.State with
        {
            Transfers =
            [
                new TransferInfo(7, "Photos", TransferDirection.Download, ActivityStatus.Cancelled, 0.4, "What had arrived is in \"Photos.part\", in the folder you chose."),
                new TransferInfo(8, "Music", TransferDirection.Download, ActivityStatus.InProgress, 0.25, null),
                new TransferInfo(9, "notes.md", TransferDirection.Download, ActivityStatus.Cancelled, 0, null),
            ],
        });
        Headless.Settle();
        Assert.Equal("Stopped. What had arrived is in \"Photos.part\", in the folder you chose.", drive.Transfers.Single(t => t.Id == 7).What);
        Assert.Equal("Stopped", drive.Transfers.Single(t => t.Id == 9).What);
        Headless.Screenshot(window, "10k-drive-folder-download-stopped");

        // Nothing is downloaded out of the trash.
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Assert.False(drive.CanDownload);
    });

    [Fact]
    public Task Several_items_in_the_trash_are_put_back_together_or_deleted_for_good_after_one_question() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 5).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);

        // Put back: one request for those selected, and where each was is not asked for several at once.
        drive.SetSelection([drive.Items[0], drive.Items[1]]);
        Assert.True(drive.CanActOnTrashed);
        Assert.False(drive.HasTrashedPlace);
        await drive.RestoreFromTrashCommand.ExecuteAsync(null);
        Assert.Equal(["t0", "t1"], ((RemoteIdsRequest)Assert.Single(Sent(service, Methods.RestoreFromTrash))!).Ids);
        Assert.Equal("2 items are back where they were.", model.Message);
        Assert.Equal(3, drive.Items.Count);

        // Deleted for good: one question that says how many, and a yes for those it named.
        drive.SetSelection([drive.Items[0], drive.Items[2]]);
        drive.StartDeleteCommand.Execute(null);
        Assert.StartsWith("Delete these 2 items for good, folders with everything in them: \"scan 2.pdf\" and \"scan 4.pdf\"? This cannot be undone", drive.DeleteQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "10k-drive-trash-several-delete");
        Assert.Empty(Sent(service, Methods.DeleteFromTrash));
        await drive.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal(["t2", "t4"], ((RemoteIdsRequest)Assert.Single(Sent(service, Methods.DeleteFromTrash))!).Ids);
        Assert.Equal("2 items deleted for good.", model.Message);
        Assert.Equal(["scan 3.pdf"], drive.Items.Select(i => i.Name));
    });
}
