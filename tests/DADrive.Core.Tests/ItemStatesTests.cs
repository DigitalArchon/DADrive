// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// What a file manager marks each item of a sync folder with, as the service answers it: synced only when the engine
/// has the item synced; syncing while a change to it, or below it, is still to go; not synced, with why, for what is
/// left out on purpose; a problem for what keeps failing. What the service cannot say gets no mark.
/// </summary>
public sealed class ItemStatesTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private static bool MakesAFile(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal);

    private static HttpResponseMessage Refusal() => new(System.Net.HttpStatusCode.UnprocessableEntity)
    {
        Content = new StringContent(new JsonObject { ["Code"] = 2001, ["Error"] = "Not now" }.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private static async Task<Dictionary<string, ItemState>> StatesAsync(DADriveService service, string folder) =>
        (await service.ItemStatesAsync(folder, Ct)).Items.ToDictionary(i => i.Key, i => i.Value.State, StringComparer.Ordinal);

    private async Task<(DADriveService Service, string Local)> SyncedFolderAsync()
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "Papers"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "notes");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Papers", "tax.txt"), "the tax return");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        return (service, local);
    }

    [Fact]
    public async Task Items_are_synced_only_once_the_engine_has_them_so_and_syncing_while_a_change_is_still_to_go()
    {
        var (service, local) = await SyncedFolderAsync();
        await using var _ = service;
        var changed = new ConcurrentQueue<ItemsChangedInfo>();
        service.ItemsChanged += (_, info) => changed.Enqueue(info);

        // Everything synced: each item, a folder by what is in it, and the sync folder itself in the folder it is in.
        await _drive.WaitUntilAsync(
            async () => (await StatesAsync(service, local)) is { Count: 2 } top && top["notes.txt"] == ItemState.Synced && top["Papers"] == ItemState.Synced,
            "the items marked synced");
        Assert.Equal(new Dictionary<string, ItemState> { ["tax.txt"] = ItemState.Synced }, await StatesAsync(service, Path.Combine(local, "Papers")));
        Assert.Equal(ItemState.Synced, (await StatesAsync(service, Path.GetDirectoryName(local)!))["Sync here"]);
        Assert.Contains(await service.SyncRootsAsync(Ct), r => r.LocalPath == local && r.State == ItemState.Synced);

        // A new file the Drive does not take yet: it, the folder it is in and the sync folder are syncing, and the rest stays synced.
        _drive.Proton.AnswerWith = request => MakesAFile(request) ? Refusal() : null;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Papers", "new.txt"), "a new paper");
        var seen = string.Empty;
        await _drive.WaitUntilAsync(
            async () =>
            {
                var (file, folder, root) = ((await StatesAsync(service, Path.Combine(local, "Papers"))).GetValueOrDefault("new.txt", (ItemState)(-1)), (await StatesAsync(service, local)).GetValueOrDefault("Papers", (ItemState)(-1)), (await StatesAsync(service, Path.GetDirectoryName(local)!)).GetValueOrDefault("Sync here", (ItemState)(-1)));
                seen = $"file {file}, folder {folder}, sync folder {root}, status {service.GetState().Folders.Single().Status}";

                return (file, folder, root) == (ItemState.Syncing, ItemState.Syncing, ItemState.Syncing);
            },
            () => "the new file, its folder and the sync folder marked syncing; last seen: " + seen);
        Assert.Equal(ItemState.Synced, (await StatesAsync(service, Path.Combine(local, "Papers")))["tax.txt"]);
        Assert.Equal(ItemState.Synced, (await StatesAsync(service, local))["notes.txt"]);

        // The file managers are told which folders to ask again: the file's, every one above it, and the one the sync folder is in.
        await _drive.WaitUntilAsync(
            () => changed.Any(c => c.Folders.Contains(Path.Combine(local, "Papers")) && c.Folders.Contains(local) && c.Folders.Contains(Path.GetDirectoryName(local)!)),
            "told what to ask again");

        // Taken: synced, all of it.
        _drive.Proton.AnswerWith = null;
        await _drive.WaitUntilAsync(
            async () => (await StatesAsync(service, Path.Combine(local, "Papers"))).GetValueOrDefault("new.txt") == ItemState.Synced
                && (await StatesAsync(service, local)).GetValueOrDefault("Papers") == ItemState.Synced
                && (await StatesAsync(service, Path.GetDirectoryName(local)!)).GetValueOrDefault("Sync here") == ItemState.Synced,
            "all synced again");
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>An upload's last request: the one that makes the new content the file's on the Drive.</summary>
    private static bool IsLastOfAnUpload(HttpRequestMessage request) =>
        request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal);

    [Fact]
    public async Task A_file_changed_while_the_service_was_stopped_is_never_marked_synced_at_the_next_start_before_it_is()
    {
        // At a start the engine's records are of its last run until it has read the folder again: the marks were read
        // off them, and a file edited while DA Drive was not running had a tick, and its folder was "up to date", while
        // the watcher looked over the folder and until the engine had read each folder again. Minutes on a large tree;
        // here the watcher's look is held open.
        var (first, local) = await SyncedFolderAsync();
        await _drive.WaitUntilAsync(async () => (await StatesAsync(first, local)).GetValueOrDefault("notes.txt") == ItemState.Synced, "the file marked synced");
        var folderId = first.GetState().Folders.Single().Id;
        await first.DisposeAsync();

        await File.WriteAllTextAsync(Path.Combine(local, "notes.txt"), "notes, edited while DA Drive was not running", Ct);
        _drive.Proton.AnswerWith = request => IsLastOfAnUpload(request) ? Refusal() : null;

        using var scanned = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.HoldAfterScan[local] = () =>
        {
            scanned.Set();
            released.Wait(TimeSpan.FromSeconds(60));
        };
        try
        {
            // Looked at from the moment the service is there, while the edit cannot reach the Drive.
            var seen = new ConcurrentQueue<(ItemState? File, ItemState? Root, FolderStatus? Status, string At)>();
            using var stopLooking = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var looking = Task.CompletedTask;
            await using var second = await _drive.StartServiceAsync(signIn: false, before: service => looking = Task.Run(async () =>
            {
                while (!stopLooking.IsCancellationRequested)
                {
                    var file = (await service.ItemStatesAsync(local, Ct)).Items.GetValueOrDefault("notes.txt")?.State;
                    var root = (await service.ItemStatesAsync(Path.GetDirectoryName(local)!, Ct)).Items.GetValueOrDefault("Sync here")?.State;
                    seen.Enqueue((file, root, service.GetState().Folders.SingleOrDefault()?.Status, DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)));
                    await Task.Delay(20, Ct);
                }
            }));

            // The engine idle, with nothing found left, while the watcher has not finished: the moment the old records showed.
            await _drive.WaitUntilAsync(
                () => scanned.IsSet && second.EngineOf(folderId) is { Status: Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus.Idle, LeftWhenIdle: false },
                "the engine idle, with nothing it has found left, during the watcher's look");
            var during = (
                File: (await second.ItemStatesAsync(local, Ct)).Items.GetValueOrDefault("notes.txt")?.State,
                Root: (await second.ItemStatesAsync(Path.GetDirectoryName(local)!, Ct)).Items.GetValueOrDefault("Sync here")?.State,
                Status: second.GetState().Folders.Single().Status);
            Assert.Equal((null, ItemState.Syncing, FolderStatus.Syncing), during);

            // Let go: from then until the engine has the edit as a change to send, never synced either.
            var releasedAt = DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
            released.Set();
            await _drive.WaitUntilAsync(
                () => seen.Any(s => s.File is ItemState.Syncing or ItemState.Problem),
                () => "the edited file marked as not synced yet; seen: " + string.Join(", ", seen.Select(s => (s.File, s.Root, s.Status)).Distinct()));
            await stopLooking.CancelAsync();
            await looking.ContinueWith(_ => { }, TaskScheduler.Default);
            if (seen.FirstOrDefault(s => s.File == ItemState.Synced || s.Root == ItemState.Synced || s.Status == FolderStatus.UpToDate) is { At: not null } wrong)
            {
                Assert.Fail($"Marked synced at {wrong.At} ({wrong.File}, {wrong.Root}, {wrong.Status}), released at {releasedAt}; the log: {await _drive.KeepLogAsync()}");
            }

            // Taken by the Drive: synced.
            _drive.Proton.AnswerWith = null;
            await _drive.WaitUntilAsync(
                async () => (await StatesAsync(second, local)).GetValueOrDefault("notes.txt") == ItemState.Synced
                    && (await StatesAsync(second, Path.GetDirectoryName(local)!)).GetValueOrDefault("Sync here") == ItemState.Synced,
                "synced again");
            Assert.Empty(_drive.Proton.Unexpected);
        }
        finally
        {
            released.Set();
            DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.HoldAfterScan.TryRemove(local, out _);
        }
    }

    [Fact]
    public async Task A_folder_paused_while_its_items_are_asked_about_closes_its_records_only_once_the_question_is_answered()
    {
        // Seen on the lab machine: the engine's records were closed under a question in flight, which failed the pause
        // (and, with the question's transaction open, once ended the whole process in SQLite's rollback hook).
        var (service, local) = await SyncedFolderAsync();
        await using var _ = service;
        var folderId = service.GetState().Folders.Single().Id;
        var engine = service.EngineOf(folderId)!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DuringQuery = () =>
        {
            asked.TrySetResult();

            return answer.Task;
        };

        var reported = new ConcurrentQueue<Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus>();
        engine.StatusChanged += (_, status) => reported.Enqueue(status);

        var question = engine.ItemStatesAsync(local, 100, Ct);
        await asked.Task.WaitAsync(Ct);
        Assert.False(await engine.StopAsync(TimeSpan.FromMilliseconds(200)));

        // The engine's own stop (which says "terminating" the moment it begins, and closes its records at its end) has
        // not begun while the question is under way.
        Assert.DoesNotContain(Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus.Terminating, reported);
        Assert.False(engine.StillStopping.IsCompleted);

        // No question begins once the stop has; the one under way is answered from records still open, and the stop ends.
        Assert.Null(await engine.ItemStatesAsync(local, 100, Ct));
        answer.SetResult();
        Assert.NotNull(await question.WaitAsync(Ct));
        await engine.StillStopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [Fact]
    public async Task A_sync_folder_taken_off_the_list_is_told_so_that_the_file_managers_let_go_of_its_marks()
    {
        // Listened to from the start, as the service's socket does.
        await using var service = await _drive.StartServiceAsync();
        var changed = new ConcurrentQueue<ItemsChangedInfo>();
        service.ItemsChanged += (_, info) => changed.Enqueue(info);
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "notes");
        var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await _drive.WaitUntilAsync(() => changed.Any(c => c.Below.Contains(local)), "the sync folder told as it was first seen");

        // Off the list: the file managers are told to ask again about it as a whole, and the folder it is in, where its
        // own mark was. They then find it in no sync folder, and mark nothing.
        changed.Clear();
        await service.RemoveFolderAsync(folder.Id, Ct);
        await _drive.WaitUntilAsync(
            () => changed.Any(c => c.Below.Contains(local)) && changed.Any(c => c.Folders.Contains(Path.GetDirectoryName(local)!)),
            "told that the sync folder is gone");
        Assert.Empty((await service.ItemStatesAsync(local, Ct)).Items);
        Assert.DoesNotContain(await service.SyncRootsAsync(Ct), r => r.LocalPath == local);
    }

    [Fact]
    public async Task What_is_left_out_on_purpose_is_marked_not_synced_and_what_the_engine_has_not_seen_gets_no_mark()
    {
        var (service, local) = await SyncedFolderAsync();
        await using var _ = service;

        File.CreateSymbolicLink(Path.Combine(local, "to notes"), Path.Combine(local, "notes.txt"));
        await File.WriteAllTextAsync(Path.Combine(local, "draft.tmp"), "a temporary file", Ct);
        var states = (await service.ItemStatesAsync(local, Ct)).Items;
        Assert.Equal(ItemState.NotSynced, states["to notes"].State);
        Assert.Contains("link", states["to notes"].Why, StringComparison.Ordinal);
        Assert.Equal(ItemState.NotSynced, states["draft.tmp"].State);
        Assert.Contains("temporary", states["draft.tmp"].Why, StringComparison.Ordinal);

        // Paused, nothing in it is synced, as the manual says: each item is marked so (what is left out keeps its own
        // why), and so is the sync folder as a whole.
        await service.SetFolderPausedAsync(service.GetState().Folders.Single().Id, true, Ct);
        var paused = (await service.ItemStatesAsync(local, Ct)).Items;
        Assert.Equal((ItemState.NotSynced, "Not synced: its sync folder is paused."), (paused["notes.txt"].State, paused["notes.txt"].Why));
        Assert.Equal(ItemState.NotSynced, paused["Papers"].State);
        Assert.Contains("link", paused["to notes"].Why, StringComparison.Ordinal);
        Assert.Equal(ItemState.NotSynced, (await service.ItemStatesAsync(Path.GetDirectoryName(local)!, Ct)).Items["Sync here"].State);
        Assert.Equal(ItemState.NotSynced, Assert.Single(await service.SyncRootsAsync(Ct)).State);

        // A folder in no sync folder, with none in it: nothing.
        Assert.Empty((await service.ItemStatesAsync(_drive.Folder.Combine("elsewhere"), Ct)).Items);
    }

    [Fact]
    public async Task A_file_the_engine_fails_to_sync_is_marked_a_problem_with_why_and_so_is_its_folder()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        var (service, local) = await SyncedFolderAsync();
        await using var _ = service;

        var path = Path.Combine(local, "Papers", "sealed.pdf");
        await File.WriteAllTextAsync(path, "copied from elsewhere, with nobody allowed to read it", Ct);
        File.SetUnixFileMode(path, UnixFileMode.None);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        await _drive.WaitUntilAsync(
            async () => (await service.ItemStatesAsync(Path.Combine(local, "Papers"), Ct)).Items.GetValueOrDefault("sealed.pdf")?.State == ItemState.Problem,
            "the file marked a problem");
        var file = (await service.ItemStatesAsync(Path.Combine(local, "Papers"), Ct)).Items["sealed.pdf"];
        Assert.Equal("Not synced: this computer does not allow it to be read or changed. It is tried again from time to time.", file.Why);
        var folder = (await service.ItemStatesAsync(local, Ct)).Items["Papers"];
        Assert.Equal((ItemState.Problem, "An item in this folder is not synced: Papers/sealed.pdf (this computer does not allow it to be read or changed)."), (folder.State, folder.Why));
        Assert.Equal(ItemState.Synced, (await service.ItemStatesAsync(local, Ct)).Items["notes.txt"].State);

        // The same folder reached through a link in the sync folder (left out itself): no marks there at all. Its
        // items were marked as the engine has the folder the link leads to, and DA Drive's own lists were looked up
        // under the link's path: the failing file read "synced".
        var link = Path.Combine(local, "to papers");
        File.CreateSymbolicLink(link, Path.Combine(local, "Papers"));
        Assert.Empty((await service.ItemStatesAsync(link, Ct)).Items);
        await _drive.WaitUntilAsync(async () => (await service.ItemStatesAsync(local, Ct)).Items.GetValueOrDefault("to papers")?.State == ItemState.NotSynced, "the link itself marked not synced");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task An_item_is_found_on_the_Drive_by_its_path_for_the_Drive_page_to_open_at()
    {
        var (first, local) = await SyncedFolderAsync();
        await first.DisposeAsync();

        // Asked the moment DA Drive is there (a file manager's "Show in DA Drive" starts it): its engine is waited for,
        // not "not syncing just now".
        Task<DriveItemOfPathInfo>? asked = null;
        await using var service = await _drive.StartServiceAsync(signIn: false, before: started =>
        {
            asked = started.DriveItemOfPathAsync(Path.Combine(local, "notes.txt"), Ct);
            Assert.False(asked.IsCompleted);
        });
        var atStart = await asked!.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var remote = service.GetState().Folders.Single().RemoteFolderId;
        var papers = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Papers");
        var tax = (await service.ListDriveAsync(papers.Id, Ct)).Single(i => i.Name == "tax.txt");
        var notes = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "notes.txt");

        Assert.Equal(new DriveItemOfPathInfo(papers.Id, tax.Id), await service.DriveItemOfPathAsync(Path.Combine(local, "Papers", "tax.txt"), Ct));
        Assert.Equal(new DriveItemOfPathInfo(remote, notes.Id), await service.DriveItemOfPathAsync(Path.Combine(local, "notes.txt"), Ct));
        Assert.Equal(new DriveItemOfPathInfo(remote, notes.Id), atStart);
        Assert.Equal(new DriveItemOfPathInfo(remote, papers.Id), await service.DriveItemOfPathAsync(Path.Combine(local, "Papers"), Ct));

        // The sync folder itself opens as its own Drive folder; reached through a link to it, the same.
        Assert.Equal(new DriveItemOfPathInfo(remote, null), await service.DriveItemOfPathAsync(local, Ct));
        var link = _drive.Folder.Combine("link to sync");
        Directory.CreateSymbolicLink(link, local);
        Assert.Equal(new DriveItemOfPathInfo(papers.Id, tax.Id), await service.DriveItemOfPathAsync(Path.Combine(link, "Papers", "tax.txt"), Ct));

        // Not synced yet, or in no sync folder: said.
        await File.WriteAllTextAsync(Path.Combine(local, "draft.tmp"), "never synced", Ct);
        Assert.Equal("That is not on your Drive yet: it has not been synced.", (await Assert.ThrowsAsync<ServiceException>(() => service.DriveItemOfPathAsync(Path.Combine(local, "draft.tmp"), Ct))).Message);
        Assert.Equal("That is not in one of DA Drive's sync folders.", (await Assert.ThrowsAsync<ServiceException>(() => service.DriveItemOfPathAsync(_drive.Folder.Combine("elsewhere.txt"), Ct))).Message);

        // Paused: said at once, not waited for.
        await service.SetFolderPausedAsync(service.GetState().Folders.Single().Id, true, Ct);
        var refused = Assert.ThrowsAsync<ServiceException>(() => service.DriveItemOfPathAsync(Path.Combine(local, "notes.txt"), Ct));
        Assert.Contains("not syncing just now", (await refused.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_that_watches_items_is_sent_their_changes_and_not_the_apps_state()
    {
        // Where a socket's path fits (a test folder's path can be longer than a socket's may be).
        var socket = Path.Combine(Path.GetTempPath(), "dad-watch-" + Guid.NewGuid().ToString("N")[..10] + ".sock");
        await using var server = new IpcServer(socket, (_, _, _) => Task.FromResult<JsonNode?>(null), NullLogger.Instance);
        server.Start();
        using var watcher = await ConnectAsync(socket);
        using var app = await ConnectAsync(socket);
        var watching = new StreamReader(new NetworkStream(watcher));
        var asApp = new StreamReader(new NetworkStream(app));

        await watcher.SendAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"watchItems\"}\n"), Ct);
        Assert.Equal("{\"id\":1,\"result\":null}", await watching.ReadLineAsync(Ct));

        // A connection is told of what is broadcast once the server has taken it in, a moment after the client has
        // connected; an answer to the app's own request says that it has (broadcast before, on a busy machine, the
        // first state never reached the app, and the test waited for it until the run was cut off).
        await app.SendAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"ping\"}\n"), Ct);
        Assert.Equal("{\"id\":1,\"result\":null}", await asApp.ReadLineAsync(Ct));

        server.Broadcast(Protocol.StateEvent, new JsonObject { ["status"] = "UpToDate" });
        server.Broadcast(Protocol.ItemsEvent, Protocol.ToNode(new ItemsChangedInfo(["/home/u/Sync"], [])));
        Assert.Equal("""{"event":"items","data":{"folders":["/home/u/Sync"],"below":[]}}""", await watching.ReadLineAsync(Ct));
        Assert.Equal("""{"event":"state","data":{"status":"UpToDate"}}""", await asApp.ReadLineAsync(Ct));

        // Each was sent the one only: the next line either reads is the next event of its own kind.
        server.Broadcast(Protocol.StateEvent, new JsonObject { ["status"] = "Syncing" });
        server.Broadcast(Protocol.ItemsEvent, Protocol.ToNode(new ItemsChangedInfo([], ["/home/u/Sync"])));
        Assert.Equal("""{"event":"items","data":{"folders":[],"below":["/home/u/Sync"]}}""", await watching.ReadLineAsync(Ct));
        Assert.Equal("""{"event":"state","data":{"status":"Syncing"}}""", await asApp.ReadLineAsync(Ct));
    }

    /// <summary>
    /// A file manager's extension lives in the file manager's process. Its connection could make every request the app
    /// may, quit and sign-out included; once it has asked to watch items, it may ask only how items stand.
    /// </summary>
    [Fact]
    public async Task A_connection_that_watches_items_may_only_ask_how_items_stand()
    {
        var socket = Path.Combine(Path.GetTempPath(), "dad-watch-" + Guid.NewGuid().ToString("N")[..10] + ".sock");
        var handled = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var server = new IpcServer(socket, (method, _, _) =>
        {
            handled.Enqueue(method);

            return Task.FromResult<JsonNode?>(null);
        }, NullLogger.Instance);
        server.Start();
        using var watcher = await ConnectAsync(socket);
        using var app = await ConnectAsync(socket);
        var watching = new StreamReader(new NetworkStream(watcher));
        var asApp = new StreamReader(new NetworkStream(app));

        await watcher.SendAsync(Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"watchItems\"}\n"), Ct);
        Assert.Equal("{\"id\":1,\"result\":null}", await watching.ReadLineAsync(Ct));

        // One request at a time, so that the answers come in order.
        foreach (var (id, method) in new[] { (2, Methods.Quit), (3, Methods.SignOut), (4, Methods.ItemStates), (5, Methods.SyncRoots), (6, Methods.Ping) })
        {
            await watcher.SendAsync(Encoding.UTF8.GetBytes($"{{\"id\":{id},\"method\":\"{method}\"}}\n"), Ct);
            var answer = JsonNode.Parse((await watching.ReadLineAsync(Ct))!)!.AsObject();
            Assert.Equal(id, answer["id"]!.GetValue<int>());
            Assert.Equal(method is Methods.Quit or Methods.SignOut ? Protocol.NotForFileManagersText : null, answer["error"]?.GetValue<string>());
        }

        Assert.Equal([Methods.ItemStates, Methods.SyncRoots, Methods.Ping], handled);

        // The app's own connection is not narrowed.
        await app.SendAsync(Encoding.UTF8.GetBytes($"{{\"id\":7,\"method\":\"{Methods.Quit}\"}}\n"), Ct);
        Assert.Equal("{\"id\":7,\"result\":null}", await asApp.ReadLineAsync(Ct));
        Assert.Equal([Methods.ItemStates, Methods.SyncRoots, Methods.Ping, Methods.Quit], handled);
    }

    private static async Task<Socket> ConnectAsync(string path)
    {
        var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(path), TestContext.Current.CancellationToken);

        return client;
    }
}
