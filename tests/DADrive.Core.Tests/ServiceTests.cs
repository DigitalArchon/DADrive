// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>The sync service as the app uses it, over its socket, on the stand-in Drive.</summary>
public sealed class ServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task From_sign_in_to_a_synced_folder_and_back_out()
    {
        await using var f = await ServiceFixture.StartAsync();

        var signedOut = await f.GetStateAsync();
        Assert.False(signedOut.Account.SignedIn);
        Assert.Equal("test", signedOut.Account.BackendKind);
        Assert.Equal(OverallStatus.NotSyncing, signedOut.Status);

        var state = await f.SignInAsync();
        Assert.NotNull(state.Account.Name);
        await f.WaitForStateAsync(s => s.Account.TotalBytes > 0, "storage use known", 10);

        // The sample Drive, as the browser sees it.
        var root = (await f.Client.CallAsync<string>(Methods.DriveRoot, cancellationToken: Ct))!;
        Assert.Equal(["Documents", "Photos"], (await f.ListAsync(root)).Select(i => i.Name));
        var documents = await f.DriveItemAsync("Documents");

        // Sync a local folder with "Documents": first a preview, then for real.
        var local = Path.Combine(f.Home, "Docs");
        Directory.CreateDirectory(local);
        File.WriteAllText(Path.Combine(local, "mine.txt"), "from here");
        File.SetLastWriteTimeUtc(Path.Combine(local, "mine.txt"), DateTime.UtcNow.AddMinutes(-1));

        var preview = await f.Client.CallAsync<FolderPreview>(Methods.PreviewFolder, new FolderRequest(local, documents.Id, "Documents"), cancellationToken: Ct);
        Assert.Equal(new FolderPreview(null, 1, false, 2), preview);

        // A copy of the Drive folder here already: its names are on both sides, which the preview warns of.
        var copy = Path.Combine(f.Home, "Copy");
        Directory.CreateDirectory(Path.Combine(copy, "Taxes"));
        File.WriteAllText(Path.Combine(copy, "Welcome.txt"), "x");
        var both = await f.Client.CallAsync<FolderPreview>(Methods.PreviewFolder, new FolderRequest(copy, documents.Id, "Documents"), cancellationToken: Ct);
        Assert.Equal(2, both!.SameNames);

        var folder = await f.Client.CallAsync<FolderInfo>(Methods.AddFolder, new FolderRequest(local, documents.Id, "Documents"), Methods.AddFolderLimit, Ct);
        Assert.Equal(local, folder!.LocalPath);

        await f.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Welcome.txt")) && File.Exists(Path.Combine(local, "Taxes", "2025.txt")), "the Drive's files downloaded");
        await f.WaitUntilAsync(() => f.ListAsync(documents.Id).Result.Any(i => i.Name == "mine.txt"), "the local file uploaded");
        var upToDate = await f.WaitForStateAsync(s => s.Status == OverallStatus.UpToDate, "up to date");
        Assert.Contains(upToDate.Activity, a => a.Name == "mine.txt" && a.Direction == TransferDirection.Upload && a.Status == ActivityStatus.Done);
        Assert.Contains(upToDate.Activity, a => a.Name == "Welcome.txt" && a.Direction == TransferDirection.Download && a.Status == ActivityStatus.Done && !a.IsFolder);
        Assert.Contains(upToDate.Activity, a => a.Name == "Taxes" && a.IsFolder);

        // Changes made in the browser reach the folder.
        var welcome = (await f.ListAsync(documents.Id)).Single(i => i.Name == "Welcome.txt");
        await f.Client.CallAsync(Methods.RenameDriveItem, new RenameRequest(welcome.Id, "Read me.txt"), cancellationToken: Ct);
        await f.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Read me.txt")) && !File.Exists(Path.Combine(local, "Welcome.txt")), "the rename synced");

        await f.Client.CallAsync(Methods.TrashDriveItem, new RemoteIdRequest(welcome.Id), cancellationToken: Ct);
        await f.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "Read me.txt")), "the removal synced");
        Assert.True(File.Exists(Path.Combine(f.TrashPath, "files", "Read me.txt")));

        // Pausing stops syncing; resuming catches up.
        await f.Client.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(folder.Id, true), cancellationToken: Ct);
        Assert.Equal(FolderStatus.Paused, (await f.GetStateAsync()).Folders.Single().Status);
        File.WriteAllText(Path.Combine(local, "while-paused.txt"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(local, "while-paused.txt"), DateTime.UtcNow.AddMinutes(-1));
        await Task.Delay(3000, Ct);
        Assert.DoesNotContain(await f.ListAsync(documents.Id), i => i.Name == "while-paused.txt");

        await f.Client.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(folder.Id, false), cancellationToken: Ct);
        await f.WaitUntilAsync(() => f.ListAsync(documents.Id).Result.Any(i => i.Name == "while-paused.txt"), "the change made while paused uploaded");

        // Removing the folder from the list leaves the files where they are, on both sides.
        await f.Client.CallAsync(Methods.RemoveFolder, new FolderIdRequest(folder.Id), cancellationToken: Ct);
        Assert.Empty((await f.GetStateAsync()).Folders);
        Assert.True(File.Exists(Path.Combine(local, "mine.txt")));
        Assert.Contains(await f.ListAsync(documents.Id), i => i.Name == "mine.txt");

        // Signing out forgets the account; the local files stay.
        await f.Client.CallAsync(Methods.SignOut, cancellationToken: Ct);
        Assert.False((await f.GetStateAsync()).Account.SignedIn);
        Assert.True(File.Exists(Path.Combine(local, "mine.txt")));

        // The app was told about the changes as they happened.
        Assert.NotNull(f.LatestState);
    }

    [Fact]
    public async Task A_file_held_back_because_it_just_changed_shows_as_waiting_and_the_folder_as_syncing()
    {
        // Found against the real Drive: files written moments before the engine reached them were held back for a
        // minute, as in Proton's app (so a file still being written is not uploaded half done), while the folder
        // said it was up to date and every one of them said "skipped".
        await using var f = await ServiceFixture.StartAsync(minDelayBeforeFileUpload: TimeSpan.FromMinutes(10));
        await f.SignInAsync();
        var documents = await f.DriveItemAsync("Documents");
        var local = Path.Combine(f.Home, "Docs");
        Directory.CreateDirectory(local);
        await f.Client.CallAsync<FolderInfo>(Methods.AddFolder, new FolderRequest(local, documents.Id, "Documents"), Methods.AddFolderLimit, Ct);
        await f.WaitForStateAsync(s => s.Status == OverallStatus.UpToDate, "up to date");

        File.WriteAllText(Path.Combine(local, "just written.txt"), "new");

        var held = await f.WaitForStateAsync(s => s.Activity.Any(a => a.Name == "just written.txt" && a.Status == ActivityStatus.Waiting), "the file held back");
        Assert.Null(held.Activity.Single(a => a.Name == "just written.txt").Error);

        // Still so once the engine has nothing else to do: the file has not gone up yet. (Waited for by the engine's own
        // word, where a fixed eight seconds stood for it.)
        var folderId = (await f.GetStateAsync()).Folders.Single().Id;
        await f.WaitUntilAsync(() => f.Service.EngineOf(folderId) is { Status: Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus.Idle }, "the engine idle");
        var state = await f.GetStateAsync();
        Assert.Equal(FolderStatus.Syncing, state.Folders.Single().Status);
        Assert.Equal(OverallStatus.Syncing, state.Status);
        Assert.DoesNotContain(await f.ListAsync(documents.Id), i => i.Name == "just written.txt");
    }

    [Fact]
    public async Task Folders_that_must_not_be_synced_are_refused_with_a_reason()
    {
        await using var f = await ServiceFixture.StartAsync();
        await f.SignInAsync();
        var documents = await f.DriveItemAsync("Documents");
        var photos = await f.DriveItemAsync("Photos");

        async Task<string> Refusal(string path, string remoteId)
        {
            var error = await Assert.ThrowsAsync<ServiceException>(() => f.Client.CallAsync(Methods.AddFolder, new FolderRequest(path, remoteId, "x"), Methods.AddFolderLimit, Ct));

            return error.Message;
        }

        Assert.Contains("does not exist", await Refusal(Path.Combine(f.Home, "missing"), documents.Id));
        Assert.Contains("too much", await Refusal("/", documents.Id));
        Assert.Contains("too much", await Refusal("/etc", documents.Id));
        Assert.Contains("too much", await Refusal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), documents.Id));
        Assert.Contains("one of DA Drive's own folders", await Refusal(f.Paths.DataDirectory, documents.Id));
        Assert.Contains("file system", await Refusal("/sys/kernel", documents.Id));

        var linkTarget = Path.Combine(f.Home, "real");
        Directory.CreateDirectory(linkTarget);
        Directory.CreateSymbolicLink(Path.Combine(f.Home, "link"), linkTarget);
        Assert.Contains("link", await Refusal(Path.Combine(f.Home, "link"), documents.Id));

        var first = Path.Combine(f.Home, "first");
        Directory.CreateDirectory(Path.Combine(first, "inner"));
        await f.Client.CallAsync(Methods.AddFolder, new FolderRequest(first, documents.Id, "Documents"), Methods.AddFolderLimit, Ct);

        Assert.Contains("overlaps", await Refusal(Path.Combine(first, "inner"), photos.Id));
        Assert.Contains("overlaps", await Refusal(f.Home, photos.Id));
        Assert.Contains("already synced", await Refusal(linkTarget, documents.Id));

        // Nor on the Drive: a folder inside the synced one, or one that holds it (two engines would sync the same items).
        var inside = (await f.Client.CallAsync<string>(Methods.CreateDriveFolder, new CreateFolderRequest(documents.Id, "Inside"), cancellationToken: Ct))!;
        var root = (await f.Client.CallAsync<string>(Methods.DriveRoot, cancellationToken: Ct))!;
        Assert.Contains("inside one that is already synced", await Refusal(linkTarget, inside));
        Assert.Contains("holds one that is already synced", await Refusal(linkTarget, root));

        var preview = await f.Client.CallAsync<FolderPreview>(Methods.PreviewFolder, new FolderRequest("/", documents.Id, "x"), cancellationToken: Ct);
        Assert.NotNull(preview!.Problem);
    }

    [Fact]
    public async Task Settings_are_kept_and_the_journal_can_be_turned_on_and_wiped()
    {
        await using var f = await ServiceFixture.StartAsync();

        var defaults = (await f.GetStateAsync()).Settings;
        Assert.False(defaults.JournalEnabled);
        Assert.Equal(100, defaults.MassRemovalThreshold);

        await f.Client.CallAsync(Methods.UpdateSettings, defaults with { JournalEnabled = true, MassRemovalThreshold = 50 }, cancellationToken: Ct);
        Assert.Equal(defaults with { JournalEnabled = true, MassRemovalThreshold = 50 }, (await f.GetStateAsync()).Settings);
        Assert.True(File.Exists(f.Paths.SettingsFile));

        // Nonsense is brought within bounds rather than taken as it is.
        await f.Client.CallAsync(Methods.UpdateSettings, defaults with { MassRemovalThreshold = -5 }, cancellationToken: Ct);
        Assert.Equal(1, (await f.GetStateAsync()).Settings.MassRemovalThreshold);

        await f.Client.CallAsync(Methods.WipeJournal, cancellationToken: Ct);
        Assert.False(Directory.Exists(f.Paths.JournalDirectory) && Directory.EnumerateFiles(f.Paths.JournalDirectory).Any());
    }

    [Fact]
    public async Task The_log_names_no_files_unless_the_detailed_log_is_on_which_is_deleted_when_turned_off()
    {
        await using var f = await ServiceFixture.StartAsync();
        var settings = (await f.GetStateAsync()).Settings;
        Assert.False(settings.DetailedLog);
        Assert.Equal(f.DetailedLogPath, settings.DetailedLogPath);

        await f.SignInAsync();
        var documents = await f.DriveItemAsync("Documents");
        var local = Path.Combine(f.Home, "Docs");
        Directory.CreateDirectory(local);
        await f.Client.CallAsync<FolderInfo>(Methods.AddFolder, new FolderRequest(local, documents.Id, "Documents"), Methods.AddFolderLimit, Ct);
        await f.WaitForStateAsync(s => s.Status == OverallStatus.UpToDate, "up to date");

        // Synced with the detailed log off: the engine's messages are there, the names are not.
        await SyncNewFileAsync(f, local, documents.Id, "quietly named.txt");
        var normal = ReadShared(f.LogPath);
        Assert.Contains("<private>", normal);
        Assert.DoesNotContain("quietly named", normal);
        Assert.DoesNotContain("Welcome", normal);
        Assert.False(File.Exists(f.DetailedLogPath));

        // On: everything goes to the detailed log, names included, and none of it to the normal one.
        await f.Client.CallAsync(Methods.UpdateSettings, settings with { DetailedLog = true }, cancellationToken: Ct);
        Assert.True((await f.GetStateAsync()).Settings.DetailedLog);
        await SyncNewFileAsync(f, local, documents.Id, "loudly named.txt");
        Assert.Contains("loudly named", ReadShared(f.DetailedLogPath));
        Assert.DoesNotContain("loudly named", ReadShared(f.LogPath));

        // Off: the detailed log is deleted, and the normal log is as clean as before.
        await f.Client.CallAsync(Methods.UpdateSettings, settings with { DetailedLog = false }, cancellationToken: Ct);
        Assert.False(File.Exists(f.DetailedLogPath));
        Assert.False((await f.GetStateAsync()).Settings.DetailedLog);
        await SyncNewFileAsync(f, local, documents.Id, "quietly again.txt");
        normal = ReadShared(f.LogPath);
        Assert.DoesNotContain("loudly named", normal);
        Assert.DoesNotContain("quietly again", normal);
        Assert.Contains("Detailed logging is off", normal);
    }

    [Fact]
    public async Task Files_can_be_uploaded_and_downloaded_from_the_browser_and_a_download_never_replaces_a_file()
    {
        await using var f = await ServiceFixture.StartAsync();
        await f.SignInAsync();
        var photos = await f.DriveItemAsync("Photos");

        var source = Path.Combine(f.Home, "holiday.jpg");
        File.WriteAllText(source, "pixels");
        await f.Client.CallAsync<int>(Methods.Upload, new UploadRequest(source, photos.Id), cancellationToken: Ct);
        await f.WaitForStateAsync(s => s.Transfers.Any(t => t.Name == "holiday.jpg" && t.Status == ActivityStatus.Done), "upload done", 30);
        var uploaded = (await f.ListAsync(photos.Id)).Single(i => i.Name == "holiday.jpg");

        // And a folder, with what is in it.
        Directory.CreateDirectory(Path.Combine(f.Home, "Trip", "Day 1"));
        File.WriteAllText(Path.Combine(f.Home, "Trip", "Day 1", "beach.jpg"), "sand");
        var folder = await f.Client.CallAsync<int>(Methods.UploadFolder, new UploadRequest(Path.Combine(f.Home, "Trip"), photos.Id), cancellationToken: Ct);
        await f.WaitForStateAsync(s => s.Transfers.Any(t => t.Id == folder && t.Name == "Trip" && t.Outcome == "Uploaded 1 file" && t.Status == ActivityStatus.Done), "the folder up", 30);
        var trip = (await f.ListAsync(photos.Id)).Single(i => i.Name == "Trip");
        Assert.Equal("beach.jpg", Assert.Single(await f.ListAsync(Assert.Single(await f.ListAsync(trip.Id)).Id)).Name);

        var downloads = Path.Combine(f.Home, "Downloads");
        Directory.CreateDirectory(downloads);
        await f.Client.CallAsync<int>(Methods.Download, new DownloadRequest(uploaded.Id, "holiday.jpg", downloads), cancellationToken: Ct);
        await f.WaitUntilAsync(() => File.Exists(Path.Combine(downloads, "holiday.jpg")), "download done", 30);
        Assert.Equal("pixels", File.ReadAllText(Path.Combine(downloads, "holiday.jpg")));

        // A second download under the same name never replaces the file: the transfer fails, and says why. (The
        // transfer looks at the folder, not the request: the folder may be on a share that does not answer.)
        var again = await f.Client.CallAsync<int>(Methods.Download, new DownloadRequest(uploaded.Id, "holiday.jpg", downloads), cancellationToken: Ct);
        var refused = await f.WaitForStateAsync(s => s.Transfers.Any(t => t.Id == again && t.Status == ActivityStatus.Failed), "the second download refused", 30);
        Assert.Contains("already", refused.Transfers.Single(t => t.Id == again).Error, StringComparison.Ordinal);
        Assert.Equal("pixels", File.ReadAllText(Path.Combine(downloads, "holiday.jpg")));
        Assert.Equal(["holiday.jpg"], Directory.GetFileSystemEntries(downloads).Select(Path.GetFileName));

        await Assert.ThrowsAsync<ServiceException>(() => f.Client.CallAsync(Methods.Download, new DownloadRequest(uploaded.Id, "../escape.jpg", downloads), cancellationToken: Ct));
        await Assert.ThrowsAsync<ServiceException>(() => f.Client.CallAsync(Methods.CreateDriveFolder, new CreateFolderRequest(photos.Id, "a/b"), cancellationToken: Ct));

        // Files that look like a download's working file are not DA Drive's to take: one of the user's, and one as old
        // as a download a killed run left, or another computer's under way on a shared disk. Before, the download
        // either failed on the first or deleted the second (review of rc.12). Each download now works under a name of
        // its own, and both stay as they were.
        var inTheWay = Path.Combine(downloads, ".~copy.jpg-download.tmp");
        File.WriteAllText(inTheWay, "not DA Drive's");
        var olderOne = Path.Combine(downloads, ".~copy.jpg-0123456789ab-download.tmp");
        File.WriteAllText(olderOne, "another computer's download, under way");
        File.SetLastWriteTimeUtc(olderOne, DateTime.UtcNow.AddDays(-1));
        await f.Client.CallAsync<int>(Methods.Download, new DownloadRequest(uploaded.Id, "copy.jpg", downloads), cancellationToken: Ct);
        await f.WaitForStateAsync(s => s.Transfers.Any(t => t.Name == "copy.jpg" && t.Status == ActivityStatus.Done), "downloaded beside them", 30);
        Assert.Equal("pixels", File.ReadAllText(Path.Combine(downloads, "copy.jpg")));
        Assert.Equal("not DA Drive's", File.ReadAllText(inTheWay));
        Assert.Equal("another computer's download, under way", File.ReadAllText(olderOne));
        Assert.Equal([".~copy.jpg-0123456789ab-download.tmp", ".~copy.jpg-download.tmp", "copy.jpg", "holiday.jpg"], Directory.GetFileSystemEntries(downloads).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_engine_that_overruns_its_stop_is_waited_for_before_the_folder_starts_again_or_goes()
    {
        {
            // This service's own limit: no other test's engines are cut short by it.
            await using var f = await ServiceFixture.StartAsync();
            f.Service.EngineStopLimit = TimeSpan.FromTicks(1);
            await f.SignInAsync();
            var documents = await f.DriveItemAsync("Documents");
            var local = Directory.CreateDirectory(Path.Combine(f.Home, "Docs")).FullName;
            var folder = (await f.Client.CallAsync<FolderInfo>(Methods.AddFolder, new FolderRequest(local, documents.Id, "Documents"), Methods.AddFolderLimit, Ct))!;
            await f.WaitForStateAsync(s => s.Status == OverallStatus.UpToDate, "up to date");

            // Every stop overruns its limit here. Paused and at once resumed: the new engine starts only once the old one
            // has stopped, never beside it, and then syncs as before.
            await f.Client.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(folder.Id, true), cancellationToken: Ct);
            await f.Client.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(folder.Id, false), cancellationToken: Ct);
            File.WriteAllText(Path.Combine(local, "after.txt"), "x");
            File.SetLastWriteTimeUtc(Path.Combine(local, "after.txt"), DateTime.UtcNow.AddMinutes(-1));
            await f.WaitUntilAsync(() => f.ListAsync(documents.Id).Result.Any(i => i.Name == "after.txt"), "the folder syncing again");
            Assert.Null((await f.GetStateAsync()).Folders.Single().Problem);

            // Removed: refused while the engine is still stopping, done once it has.
            await f.Client.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(folder.Id, true), cancellationToken: Ct);
            var removing = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    await f.Client.CallAsync(Methods.RemoveFolder, new FolderIdRequest(folder.Id), cancellationToken: Ct);

                    break;
                }
                catch (ServiceException ex) when (ex.Message.Contains("not stopped yet", StringComparison.Ordinal) && removing.Elapsed < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(200, Ct);
                }
            }

            Assert.Empty((await f.GetStateAsync()).Folders);
        }
    }

    [Fact]
    public async Task A_large_drive_folder_comes_in_pages_and_a_listing_can_be_stopped()
    {
        await using var f = await ServiceFixture.StartAsync();
        await f.SignInAsync();
        var root = (await f.Client.CallAsync<string>(Methods.DriveRoot, cancellationToken: Ct))!;
        var big = (await f.Client.CallAsync<string>(Methods.CreateDriveFolder, new CreateFolderRequest(root, "Big"), cancellationToken: Ct))!;
        for (var i = 0; i < 1_200; i++)
        {
            await f.Service.CreateDriveFolderAsync(big, $"Folder {i:D4}", Ct);
        }

        // Every call answers at once; the items come in pages of at most 500, all of them in the end.
        var listing = await f.Client.CallAsync<int>(Methods.StartListing, new RemoteIdRequest(big), cancellationToken: Ct);
        var items = new List<DriveItemInfo>();
        var pages = 0;
        while (true)
        {
            var page = (await f.Client.CallAsync<ListingPage>(Methods.ListingPage, new ListingPageRequest(listing, items.Count), cancellationToken: Ct))!;
            Assert.InRange(page.Items.Count, 0, 500);
            items.AddRange(page.Items);
            pages += page.Items.Count > 0 ? 1 : 0;
            if (page.Done)
            {
                Assert.Null(page.Problem);
                break;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Equal(1_200, items.Select(i => i.Name).Distinct().Count());
        Assert.True(pages >= 3, $"{pages} pages");

        // Stopped, it is gone.
        await f.Client.CallAsync(Methods.StopListing, new ListingIdRequest(listing), cancellationToken: Ct);
        await Assert.ThrowsAsync<ServiceException>(() => f.Client.CallAsync<ListingPage>(Methods.ListingPage, new ListingPageRequest(listing, 0), cancellationToken: Ct));

        // Read only so far ahead of what the app has fetched: a folder that never ends cannot fill the service's memory.
        // (This service's own setting: the classes running beside this one list folders too.)
        f.Service.ListingReadAhead = 100;
        var bounded = f.Service.StartListing(big);
        await Task.Delay(1000, Ct);
        Assert.Equal(100, f.Service.ListingItemsRead(bounded));

        Assert.Equal(100, f.Service.ListingPage(bounded, 0).Items.Count);
        await f.WaitUntilAsync(() => f.Service.ListingItemsRead(bounded) == 200, "the next hundred read");
        await Task.Delay(500, Ct);
        Assert.Equal(200, f.Service.ListingItemsRead(bounded));
    }

    [Fact]
    public async Task A_service_that_does_not_answer_is_given_up_on_in_time()
    {
        var path = Path.Combine(Path.GetTempPath(), "stw-" + Guid.NewGuid().ToString("N")[..10] + ".sock");
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        try
        {
            await using var client = await IpcClient.ConnectAsync(path, TimeSpan.FromSeconds(5), Ct);
            var start = System.Diagnostics.Stopwatch.GetTimestamp();

            await Assert.ThrowsAsync<ServiceUnavailableException>(() => client.CallAsync(Methods.GetState, timeout: TimeSpan.FromSeconds(2), cancellationToken: Ct));

            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds, 1.5, 5);
        }
        finally
        {
            File.Delete(path);
        }

        await Assert.ThrowsAsync<ServiceUnavailableException>(() => IpcClient.ConnectAsync(path, TimeSpan.FromSeconds(2), Ct));
    }

    private static async Task SyncNewFileAsync(ServiceFixture f, string local, string remoteFolderId, string name)
    {
        File.WriteAllText(Path.Combine(local, name), "contents");
        await f.WaitUntilAsync(() => f.ListAsync(remoteFolderId).Result.Any(i => i.Name == name), $"{name} uploaded");
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
