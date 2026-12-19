// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Core.OnDemand;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder with files on demand through the whole service, as the app adds it: Proton's engine and SDK against the
/// stand-in server, and the real mount. Skipped where FUSE cannot be mounted by a user.
/// </summary>
public sealed class OnDemandFolderTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    public void Dispose() => _drive.Dispose();

    [Theory]
    [InlineData("occupied")]
    [InlineData("link")]
    [InlineData("file")]
    public async Task Removing_a_folder_keeps_the_store_if_downloads_cannot_be_put_back(string obstacle)
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();
        var store = Directory.CreateDirectory(_drive.Paths.OnDemandStoreOf(1)).FullName;
        var shown = _drive.Folder.Combine("Shown");
        var other = Directory.CreateDirectory(_drive.Folder.Combine("other")).FullName;
        var local = Path.Combine(store, "file");
        await File.WriteAllTextAsync(local, "local edit", Ct);
        Assert.True(DADrive.Sync.Linux.FileSystem.LinuxRootInspector.TryIdentify(store, out var root));
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, new OnDemandFolderList(
            [new SyncFolder(1, store, root.FolderId, "remote", "Sync", Paused: true, MountPath: shown)]));
        if (obstacle == "file")
        {
            await File.WriteAllTextAsync(shown, "existing", Ct);
        }
        else if (obstacle == "link")
        {
            Directory.CreateSymbolicLink(shown, other);
        }
        else
        {
            Directory.CreateDirectory(shown);
            await File.WriteAllTextAsync(Path.Combine(shown, "file"), "existing", Ct);
        }

        await using var service = await _drive.StartServiceAsync(signIn: false);
        Directory.Move(store, store + "-aside");
        Directory.CreateDirectory(store);
        await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: false));
        Directory.Delete(store);
        Directory.Move(store + "-aside", store);
        await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: true));
        Assert.Single(service.GetState().Folders);
        Assert.Equal("local edit", await File.ReadAllTextAsync(local, Ct));
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));

        // Make room and retry. The ordinary folder holding the files must stay private.
        if (obstacle == "occupied")
        {
            File.Move(Path.Combine(shown, "file"), Path.Combine(other, "existing"));
        }
        else
        {
            File.Delete(shown);
        }

        await service.RemoveFolderAsync(1, Ct, keepFetched: true);
        Assert.Equal("local edit", await File.ReadAllTextAsync(Path.Combine(shown, "file"), Ct));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(shown));
        Assert.False(Directory.Exists(store));
    }

    [Fact]
    public async Task Availability_is_marked_only_in_the_store_even_for_paths_through_links_or_with_extra_slashes()
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();
        var store = _drive.Paths.OnDemandStoreOf(1);
        var shown = _drive.Folder.Combine("Shown");
        var inside = Directory.CreateDirectory(Path.Combine(store, "inside")).FullName;
        var outside = Directory.CreateDirectory(_drive.Folder.Combine("outside")).FullName;
        var link = Directory.CreateSymbolicLink(Path.Combine(store, "link"), outside);
        var local = Path.Combine(inside, "file");
        var other = Path.Combine(outside, "file");
        await File.WriteAllTextAsync(local, "inside", Ct);
        await File.WriteAllTextAsync(other, "outside", Ct);
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, new OnDemandFolderList(
            [new SyncFolder(1, store, 42, "remote", "Sync", Paused: true, MountPath: shown)]));
        await using var service = await _drive.StartServiceAsync(signIn: false);

        await Assert.ThrowsAsync<ServiceException>(() => service.SetAvailabilityAsync([shown + "/" + other], "keep", Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.SetAvailabilityAsync([Path.Combine(shown, link.Name, "file")], "keep", Ct));
        await service.SetAvailabilityAsync([shown], "keep", Ct);
        Assert.True(State(local).Keep);
        Assert.Equal(default, State(other));
        await service.SetAvailabilityAsync([Path.Combine(shown, "inside", "file")], "free", Ct);
        Assert.True(State(local).Free);
        Assert.False(State(local).Keep);

        // Opened as DA Drive opens it: File.OpenHandle takes a shared flock, which fails while freeing space holds the
        // file's exclusive one.
        static OnDemandState State(string path)
        {
            using var file = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path, DADrive.Sync.Linux.Interop.Libc.O_RDONLY | DADrive.Sync.Linux.Interop.Libc.O_NONBLOCK, "open");
            Assert.True(OnDemandState.TryRead(file.Value, out var state));
            return state;
        }
    }

    /// <summary>
    /// The sync engine's own files come and go in a store while it syncs. A child gone between its folder's listing
    /// and its opening, one turned into a link, and one whose state cannot be read are passed over, and everything
    /// else in the folder is still marked. (The first of them ended the whole marking with an error for a day.)
    /// The item asked for itself must still be there.
    /// </summary>
    [Fact]
    public async Task Keeping_a_folder_marks_the_rest_when_a_file_in_it_goes_or_cannot_be_marked_meanwhile()
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();
        var store = _drive.Paths.OnDemandStoreOf(1);
        var shown = _drive.Folder.Combine("Shown");
        var inside = Directory.CreateDirectory(Path.Combine(store, "inside")).FullName;
        var outside = _drive.Folder.Combine("outside-file");
        await File.WriteAllTextAsync(outside, "outside", Ct);
        string[] names = ["first", "goes", "becomes-a-link", "unreadable", "last"];
        foreach (var name in names)
        {
            await File.WriteAllTextAsync(Path.Combine(inside, name), name, Ct);
        }

        File.SetUnixFileMode(Path.Combine(inside, "unreadable"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        SetState(Path.Combine(inside, "unreadable"), "not a state");
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, new OnDemandFolderList(
            [new SyncFolder(1, store, 42, "remote", "Sync", Paused: true, MountPath: shown)]));
        await using var service = await _drive.StartServiceAsync(signIn: false);
        var met = new List<string>();
        service.BeforeMarkingChild = name =>
        {
            met.Add(name);
            if (name == "goes")
            {
                File.Delete(Path.Combine(inside, name));
            }
            else if (name == "becomes-a-link")
            {
                File.Delete(Path.Combine(inside, name));
                File.CreateSymbolicLink(Path.Combine(inside, name), outside);
            }
        };

        await service.SetAvailabilityAsync([Path.Combine(shown, "inside")], "keep", Ct);

        Assert.Equal(names.Order(StringComparer.Ordinal), met.Where(names.Contains).Order(StringComparer.Ordinal));
        Assert.True(State(Path.Combine(inside, "first")).Keep);
        Assert.True(State(Path.Combine(inside, "last")).Keep);
        Assert.True(State(inside).Keep);
        Assert.Equal(default, State(outside));
        using (var handle = File.OpenHandle(Path.Combine(inside, "unreadable")))
        {
            Assert.False(OnDemandState.TryRead((int)handle.DangerousGetHandle(), out _));
        }

        // Asked for by name and gone: said, not passed over.
        service.BeforeMarkingChild = null;
        await Assert.ThrowsAsync<ServiceException>(() => service.SetAvailabilityAsync([Path.Combine(shown, "inside", "goes")], "keep", Ct));

        static OnDemandState State(string path)
        {
            var bytes = new byte[256];
            var length = GetXAttr(path, "user.dadrive.state", bytes, (nuint)bytes.Length);
            if (length < 0)
            {
                return default;
            }

            Assert.True(OnDemandState.TryParse(bytes.AsSpan(0, (int)length), out var state));
            return state;
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetXAttr([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size);

    private static void SetState(string path, string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        Assert.Equal(0, SetXAttr(path, "user.dadrive.state", bytes, (nuint)bytes.Length, 0));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetXAttr([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

    [Fact]
    public async Task A_folder_added_with_files_on_demand_shows_the_Drive_fetches_what_is_opened_and_keeps_it_when_removed()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "opened.txt"), "opened through the mount");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "left.txt"), "never opened");
        service.StartUpload(Path.Combine(sources, "opened.txt"), remote);
        service.StartUpload(Path.Combine(sources, "left.txt"), remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "the uploads");

        var shown = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        Assert.Equal(shown, added.LocalPath);
        // Both files: the engine puts them there one by one, and the one opened below may be the later (it was not there yet
        // once, on a loaded machine, when only the other was waited for).
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "left.txt")) && File.Exists(Path.Combine(shown, "opened.txt")),
            "the folder mounted, with the Drive's files");

        Assert.Equal("never opened".Length, new FileInfo(Path.Combine(shown, "left.txt")).Length);
        Assert.Equal("opened through the mount", await File.ReadAllTextAsync(Path.Combine(shown, "opened.txt"), Ct));

        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Empty(_drive.Proton.Unexpected);

        // A file manager asking about the folder where it is shown is told where each file's content is, with its mark,
        // from the one look at the store's folder; asked about the store itself, only the marks.
        ItemStatesInfo? states = null;
        await _drive.WaitUntilAsync(async () => (states = await service.ItemStatesAsync(shown, Ct)).Items.Count == 2, "both files known to the engine");
        Assert.Equal(shown, states!.Folder);
        Assert.Equal((ItemState.Synced, "away"), (states.Items["left.txt"].State, states.Items["left.txt"].Availability));
        Assert.Equal((ItemState.Synced, "here"), (states.Items["opened.txt"].State, states.Items["opened.txt"].Availability));
        var stored = await service.ItemStatesAsync(_drive.Paths.OnDemandStoreOf(added.Id), Ct);
        Assert.All(stored.Items.Values, i => Assert.Null(i.Availability));
        Assert.Equal(2, stored.Items.Count);

        // Removed, keeping what was fetched: the place is an ordinary folder holding it, and nothing else.
        await service.RemoveFolderAsync(added.Id, Ct, keepFetched: true);
        Assert.Null(MountTable.TypeAt(shown));
        Assert.Equal(["opened.txt"], Directory.EnumerateFileSystemEntries(shown).Select(p => Path.GetFileName(p)!).ToArray());
        Assert.Equal("opened through the mount", await File.ReadAllTextAsync(Path.Combine(shown, "opened.txt"), Ct));
        await File.WriteAllTextAsync(Path.Combine(shown, "mine now.txt"), "writable", Ct);
        Assert.False(Directory.Exists(_drive.Paths.OnDemandStoreOf(added.Id)));

        // And the Drive is as it was.
        Assert.Equal(["left.txt", "opened.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Review of 16 December, B2: a file a program kept open for writing in a folder with files on demand was uploaded
    /// after two minutes, as it was then (perhaps half written), and meanwhile the folder called it one this computer
    /// does not allow to be read. It waits for its close, however long, and the folder names it, as waiting for the
    /// program, once it has waited a while. Closed, it goes up.
    /// </summary>
    [Fact]
    public async Task A_file_kept_open_for_writing_is_named_while_it_waits_and_goes_up_once_closed()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        service.WritingNamedAfter = TimeSpan.FromSeconds(1);
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "log.txt"), "first line\n");
        service.StartUpload(Path.Combine(sources, "log.txt"), remote);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1, "the upload");

        var shown = _drive.Folder.Combine("Drive");
        await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        var log = Path.Combine(shown, "log.txt");
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(log),
            "the folder mounted, with the Drive's file");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // A program keeps it open, as a log is kept: the engine tries to upload it, and it waits.
        var writer = new FileStream(log, FileMode.Append, FileAccess.Write);
        try
        {
            await writer.WriteAsync("second line\n"u8.ToArray(), Ct);
            await writer.FlushAsync(Ct);
            await _drive.WaitUntilAsync(
                () => service.GetState().Folders.Single().NotSynced?.Contains("A file here is not synced yet: log.txt is open for writing in a program, and goes up once the program closes it, or now with Upload now.", StringComparison.Ordinal) == true,
                () => $"the file named as waiting for its program (the folder says: {service.GetState().Folders.Single().NotSynced})");

            // The engine tries the file again now and then, and the folder is Syncing while it does: Incomplete between.
            // Read once, the status was caught during a try (the full run for 1.3.0-beta.1, under load).
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Incomplete, "the folder incomplete between the engine's tries");
            var folder = service.GetState().Folders.Single();
            Assert.DoesNotContain("does not allow", folder.NotSynced, StringComparison.Ordinal);
            Assert.Equal("first line\n".Length, (await service.ListDriveAsync(remote, Ct)).Single().Size);
        }
        finally
        {
            await writer.DisposeAsync();
        }

        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Single().Size == "first line\nsecond line\n".Length, "the file up, once closed");
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().NotSynced is null, "nothing more said of it");
    }

    /// <summary>
    /// B2 of the review of 16 December, "Upload now": a file a program keeps open for good (a log) waits for its close,
    /// and the folder names it; said to, it goes up as it is, while still open, and again whenever it changes, until it
    /// is closed.
    /// </summary>
    [Fact]
    public async Task Upload_now_sends_a_file_kept_open_for_writing_as_it_is_and_as_it_changes()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        service.WritingNamedAfter = TimeSpan.FromSeconds(1);
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "log.txt"), "first line\n");
        service.StartUpload(Path.Combine(sources, "log.txt"), remote);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1, "the upload");

        var shown = _drive.Folder.Combine("Drive");
        var folder = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        var log = Path.Combine(shown, "log.txt");
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(log),
            "the folder mounted, with the Drive's file");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        async Task<long?> OnTheDrive() => (await service.ListDriveAsync(remote, Ct)).Single().Size;

        var writer = new FileStream(log, FileMode.Append, FileAccess.Write);
        try
        {
            await writer.WriteAsync("second line\n"u8.ToArray(), Ct);
            await writer.FlushAsync(Ct);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().WaitingForWriters == 1, "the file named as waiting for its program");
            Assert.Equal("first line\n".Length, await OnTheDrive());

            service.UploadWhileOpen(folder.Id);
            await _drive.WaitUntilAsync(async () => await OnTheDrive() == "first line\nsecond line\n".Length, "the file up while open");
            Assert.Equal(0, service.GetState().Folders.Single().WaitingForWriters);

            await writer.WriteAsync("third line\n"u8.ToArray(), Ct);
            await writer.FlushAsync(Ct);
            await _drive.WaitUntilAsync(async () => await OnTheDrive() == "first line\nsecond line\nthird line\n".Length, "its change up while open");
        }
        finally
        {
            await writer.DisposeAsync();
        }
    }

    /// <summary>
    /// Review of 16 December, A6 and B1: the answer for a program held was given before it was written down, so a list
    /// full already (a hundred programs) dropped it without a word, and a settings file that could not be written lost
    /// it once the program had been let through. It is kept first, and the program answered only then: else the
    /// program goes on waiting, and the user is told why. "Allow this time" lets that run through and keeps nothing.
    /// </summary>
    [Fact]
    public async Task A_program_is_answered_only_once_its_answer_is_kept_and_this_time_keeps_nothing()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        var grep = new[] { "/usr/bin/grep", "/bin/grep" }.FirstOrDefault(File.Exists);
        Assert.SkipWhen(grep is null, "Needs grep");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        var count = ProgramBrake.MostPerMinute + 1;
        for (var i = 0; i < count; i++)
        {
            var source = Path.Combine(sources, $"f{i:00}.txt");
            await ProtonDriveHarness.WriteOldAsync(source, $"line {i}");
            service.StartUpload(source, remote);
        }

        // The Drive's own list: the service lists the last twenty transfers done.
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == count, "the uploads");
        var full = Enumerable.Range(0, AppSettings.MostPrograms).Select(i => $"/opt/tool{i}/bin/tool").ToList();
        await service.UpdateSettingsAsync(service.GetState().Settings with { AllowedPrograms = full }, Ct);

        var shown = _drive.Folder.Combine("Drive");
        await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        var files = Enumerable.Range(0, count).Select(i => Path.Combine(shown, $"f{i:00}.txt")).ToList();
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && files.All(File.Exists),
            "the folder mounted, with the Drive's files");

        // One program opens every file, one after the other: the last waits for the answer.
        using var reader = Programs.Start(new System.Diagnostics.ProcessStartInfo(grep!, ["-c", "line", .. files]) { RedirectStandardOutput = true });
        try
        {
            HeldProgramInfo? held = null;
            await _drive.WaitUntilAsync(() => (held = service.GetState().HeldPrograms?.SingleOrDefault()) is not null, "grep held");
            Assert.Equal(("grep", true), (held!.Program, held.CanRemember));
            Assert.Equal([shown], held.Folders);
            Assert.EndsWith("/grep", held.Executable, StringComparison.Ordinal);

            // The list is full: refused, nothing kept, and the program still waits.
            var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.AnswerProgramAsync(held.Key!, allow: true, remember: true, Ct));
            Assert.Contains("already remembers 100 programs it allows", refusal.Message, StringComparison.Ordinal);
            Assert.Equal(full, service.GetState().Settings.AllowedPrograms);
            Assert.Single(service.GetState().HeldPrograms ?? []);
            Assert.False(reader.HasExited);

            // The settings cannot be written: refused, nothing kept, and the program still waits.
            Directory.CreateDirectory(_drive.Paths.SettingsFile + ".new");
            refusal = await Assert.ThrowsAsync<ServiceException>(() => service.AnswerProgramAsync(held.Key!, allow: false, remember: true, Ct));
            Assert.Contains("could not save your settings", refusal.Message, StringComparison.Ordinal);
            Assert.Empty(service.GetState().Settings.BlockedPrograms ?? []);
            Assert.Single(service.GetState().HeldPrograms ?? []);
            Assert.False(reader.HasExited);
            Directory.Delete(_drive.Paths.SettingsFile + ".new");

            // This time: the run goes on to the end, and nothing is kept.
            await service.AnswerProgramAsync(held.Key!, allow: true, remember: false, Ct);
            await reader.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
            Assert.Equal(count, (await reader.StandardOutput.ReadToEndAsync(Ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.Equal(0, reader.ExitCode);
            Assert.Empty(service.GetState().HeldPrograms ?? []);
            Assert.Equal(full, service.GetState().Settings.AllowedPrograms);
            Assert.Empty(service.GetState().Settings.BlockedPrograms ?? []);
        }
        finally
        {
            if (!reader.HasExited)
            {
                reader.Kill();
            }
        }
    }

    /// <summary>
    /// Review of 16 December, A2: a file marked "Keep on this computer" was said to be kept (the arrow down in the file
    /// managers) from the moment it was marked, also while its download had not come, or had failed, and then it did not
    /// open without a connection. It is on the Drive only until it has arrived, and marked to be kept meanwhile.
    /// </summary>
    [Fact]
    public async Task A_file_marked_to_be_kept_is_on_the_Drive_only_until_it_has_arrived()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "photo.jpg"), "a picture");
        service.StartUpload(Path.Combine(sources, "photo.jpg"), remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Status == ActivityStatus.Done), "the upload");

        var shown = _drive.Folder.Combine("Drive");
        await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "photo.jpg")),
            "the folder mounted, with the Drive's file");
        await _drive.WaitUntilAsync(async () => (await service.ItemStatesAsync(shown, Ct)).Items.ContainsKey("photo.jpg"), "the file known to the engine");

        // The download is held at the Drive's file storage: marked to be kept, it has not arrived.
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
        {
            if (request.RequestUri!.Host != FakeDrive.StorageHost || request.Method != HttpMethod.Get)
            {
                return null;
            }

            fetching.TrySetResult();
            return release.Task;
        };
        try
        {
            await service.SetAvailabilityAsync([Path.Combine(shown, "photo.jpg")], "keep", Ct);
            await fetching.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            var waiting = (await service.ItemStatesAsync(shown, Ct)).Items["photo.jpg"];
            Assert.Equal(("away", true), (waiting.Availability, waiting.Keep));
        }
        finally
        {
            release.TrySetResult();
            _drive.Proton.HoldAnswer = null;
        }

        await _drive.WaitUntilAsync(async () => (await service.ItemStatesAsync(shown, Ct)).Items["photo.jpg"].Availability == "kept", "kept, once it has arrived");
        Assert.True((await service.ItemStatesAsync(shown, Ct)).Items["photo.jpg"].Keep);
    }

    [Fact]
    public async Task Check_space_works_without_a_cache_target_but_trim_is_refused()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var (_, id) = await SetUpWithOneFileReadAsync(service);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        var dispatcher = new RequestDispatcher(service, () => { });
        var result = await dispatcher.HandleAsync(Methods.CheckCache, Protocol.ToNode(new CacheRequest(id)), Ct);
        Assert.Equal(new CacheUsageInfo("read once".Length, 0, "never read".Length, 0, 0, 0, false),
            Protocol.FromNode<CacheUsageInfo>(result));
        await Assert.ThrowsAsync<ServiceException>(() =>
            dispatcher.HandleAsync(Methods.CheckCache, Protocol.ToNode(new CacheRequest(id, Trim: true)), Ct));
        var store = _drive.Paths.OnDemandStoreOf(id);
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(store, "read.txt"), Ct));
        Assert.Equal(0, new FileInfo(Path.Combine(store, "unread.txt")).Length);
    }

    /// <summary>
    /// The budget for downloads is kept by the service's maintenance pass, once something changed in a store (review of
    /// 16 December: nothing showed it end to end once the pass took it over). From a file read to its download freed,
    /// with nobody asking; read again, it is downloaded again.
    /// </summary>
    [Fact]
    public async Task Over_the_budget_a_folders_downloads_are_freed_by_themselves_once_closed()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        _drive.Options = options => options with { TrimAfterQuiet = TimeSpan.FromMilliseconds(400) };
        await using var service = await _drive.StartServiceAsync();
        service.CacheCheckEvery = TimeSpan.Zero;
        service.CacheBudgetBytes = () => 1;
        await service.UpdateSettingsAsync(service.GetState().Settings with { CacheGiB = 1 }, Ct);
        var (shown, id) = await SetUpWithOneFileReadAsync(service);
        var stored = Path.Combine(_drive.Paths.OnDemandStoreOf(id), "read.txt");
        await _drive.WaitUntilAsync(() => new FileInfo(stored).Length == 0, "the download freed by itself");
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(shown, "read.txt"), Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_cache_limit_respects_open_handles_and_the_next_open_downloads_the_original_again()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { CacheGiB = 1 }, Ct);
        var (shown, id) = await SetUpWithOneFileReadAsync(service);
        var path = Path.Combine(shown, "read.txt");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        var usage = await service.CheckCacheAsync(new(id), Ct);
        Assert.Equal(new CacheUsageInfo("read once".Length, 0, "never read".Length, "read once".Length, 1L << 30, 0, false), usage);
        Assert.Equal(usage, await service.CheckCacheAsync(new(id, Trim: true), Ct));
        Assert.Equal(0, new FileInfo(Path.Combine(_drive.Paths.OnDemandStoreOf(id), "unread.txt")).Length);
        using (var held = File.OpenRead(path))
        {
            Assert.Equal(0, service.TrimDownloadCache(id, () => 1, Ct));
            Assert.Equal("read once".Length, held.Length);
        }

        await _drive.WaitUntilAsync(() => service.TrimDownloadCache(id, () => 1, Ct) > 0, "the download freed after close");
        Assert.Equal("read once".Length, new FileInfo(path).Length);
        Assert.Equal(0, new FileInfo(Path.Combine(_drive.Paths.OnDemandStoreOf(id), "read.txt")).Length);
        Assert.Equal(usage with { OnlineBytes = usage.OnlineBytes + usage.LocalBytes, LocalBytes = 0, ManagedBytes = 0 },
            await service.CheckCacheAsync(new(id), Ct));
        Assert.Equal("read once", await File.ReadAllTextAsync(path, Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>A folder with files on demand holding one file that was read (so it is here) and one that never was.</summary>
    private async Task<(string Shown, int Id)> SetUpWithOneFileReadAsync(DADriveService service)
    {
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "read.txt"), "read once");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "unread.txt"), "never read");
        service.StartUpload(Path.Combine(sources, "read.txt"), remote);
        service.StartUpload(Path.Combine(sources, "unread.txt"), remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "the uploads");

        var shown = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "read.txt")) && File.Exists(Path.Combine(shown, "unread.txt")),
            "mounted, with both files listed");
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(shown, "read.txt"), Ct));

        return (shown, added.Id);
    }

    private static string[] NamesIn(string folder) => [.. Directory.EnumerateFileSystemEntries(folder).Select(e => Path.GetFileName(e)!).Order(StringComparer.Ordinal)];

    /// <summary>
    /// DA Drive started without a connection: the folder is shown all the same, listing everything in it, and what was
    /// downloaded opens. What is on the Drive only is refused at once, and comes when the connection is back. (The
    /// folder was mounted by the start of its engine, which needs Proton's answer: started without a connection it
    /// stayed an empty folder, and the files kept on the computer for just that could not be reached.)
    /// </summary>
    [Fact]
    public async Task Started_without_a_connection_the_folder_is_shown_and_what_was_downloaded_opens()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        string shown;
        await using (var service = await _drive.StartServiceAsync())
        {
            (shown, _) = await SetUpWithOneFileReadAsync(service);
        }

        Assert.Null(MountTable.TypeAt(shown));
        _drive.Proton.AnswerWith = _ => throw new HttpRequestException("No route to host");
        await using var offline = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => offline.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted, "mounted without a connection");
        Assert.True(offline.GetState().Account.SignedIn);
        Assert.Equal(["read.txt", "unread.txt"], NamesIn(shown));
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(shown, "read.txt"), Ct));

        // On the Drive only: refused, not waited for.
        var unread = Path.Combine(shown, "unread.txt");
        await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() => File.ReadAllText(unread), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // And says why as it is: not "paused, or not syncing just now", which left the user to guess.
        await _drive.WaitUntilAsync(() => offline.GetState().OpenFailures?.Any(f => f.Path == unread) == true, "the refusal said");
        var said = offline.GetState().OpenFailures!.First(f => f.Path == unread);
        Assert.Contains("cannot reach Proton", said.Why, StringComparison.Ordinal);

        _drive.Proton.AnswerWith = null;
        await _drive.WaitUntilAsync(
            () =>
            {
                try
                {
                    return File.ReadAllText(unread) == "never read";
                }
                catch (IOException)
                {
                    return false;
                }
            },
            "the file on the Drive only opens once Proton answers again");
    }

    /// <summary>A folder paused before DA Drive started is shown too, as one paused while it ran stays shown.</summary>
    [Fact]
    public async Task A_folder_paused_before_the_start_is_shown_with_what_was_downloaded()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        string shown;
        await using (var service = await _drive.StartServiceAsync())
        {
            (shown, var id) = await SetUpWithOneFileReadAsync(service);
            await service.SetFolderPausedAsync(id, true, Ct);
            Assert.Equal(MountState.Mounted, service.GetState().Folders.Single().OnDemand?.Mount);
        }

        Assert.Null(MountTable.TypeAt(shown));
        await using var again = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => again.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted, "mounted while paused");
        Assert.True(again.GetState().Folders.Single().Paused);
        Assert.Equal(["read.txt", "unread.txt"], NamesIn(shown));
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(shown, "read.txt"), Ct));

        // A file on the Drive only is refused, and said to be so because the folder is paused.
        var unread = Path.Combine(shown, "unread.txt");
        await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() => File.ReadAllText(unread), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await _drive.WaitUntilAsync(() => again.GetState().OpenFailures?.Any(f => f.Path == unread) == true, "the refusal said");
        var said = again.GetState().OpenFailures!.First(f => f.Path == unread);
        Assert.StartsWith("its folder is paused.", said.Why, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Forgetting_an_on_demand_folder_waits_for_the_engine_without_holding_up_sign_out()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var shown = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted, "mounted");
        var store = _drive.Paths.OnDemandStoreOf(added.Id);
        var records = _drive.Paths.OnDemandEngineOf(added.Id);
        await File.WriteAllTextAsync(Path.Combine(shown, "local.txt"), "keep this edit", Ct);
        var engine = service.EngineOf(added.Id)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DuringQuery = () =>
        {
            entered.TrySetResult();

            return release.Task;
        };
        service.EngineStopLimit = TimeSpan.FromMilliseconds(100);
        var query = engine.ItemStatesAsync(store, 10, Ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await service.SignOutAsync(forgetSetUp: true, Ct).WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.False(service.GetState().Account.SignedIn);
            Assert.Empty(service.GetState().Folders);
            Assert.Null(MountTable.TypeAt(shown));
            Assert.False(engine.StillStopping.IsCompleted);
            Assert.True(Directory.Exists(records));
            Assert.Equal("keep this edit", await File.ReadAllTextAsync(Path.Combine(store, "local.txt"), Ct));

            // Said as it is: the files are moved once the folder has stopped, not "could not be moved".
            Assert.Contains("had not stopped syncing yet", service.GetState().Account.SignInError, StringComparison.Ordinal);
            Assert.DoesNotContain("could not be moved", service.GetState().Account.SignInError, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
        }

        await query.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        // The store is let go of first, then the engine's records are deleted: both waited for.
        await _drive.WaitUntilAsync(() => !Directory.Exists(store) && !Directory.Exists(records), "cleanup after the last query");
        Assert.Equal("keep this edit", await File.ReadAllTextAsync(Path.Combine(shown, "local.txt"), Ct));
        Assert.Empty(service.GetState().Folders);

        // And no longer said to be still to come, nor to be in DA Drive's own folder.
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInError is null, "what the sign-out said was taken back");
    }

    [Fact]
    public async Task Signing_out_and_forgetting_the_folders_unmounts_and_keeps_what_was_fetched()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "read.txt"), "read once");
        service.StartUpload(Path.Combine(sources, "read.txt"), remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Status == ActivityStatus.Done), "the upload");

        var shown = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "read.txt")), "mounted");
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(shown, "read.txt"), Ct));

        await service.SignOutAsync(forgetSetUp: true, Ct);
        Assert.Null(MountTable.TypeAt(shown));
        Assert.Equal("read once", await File.ReadAllTextAsync(Path.Combine(shown, "read.txt"), Ct));
        Assert.False(Directory.Exists(Path.Combine(_drive.Paths.OnDemandDirectory, added.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Empty(service.GetState().Folders);
    }

    /// <summary>
    /// Signed out with the folders kept: the folder is unmounted (nothing of the account is shown while it is signed
    /// out), its store stays, and it is mounted again when the same account signs in. What is fetched then is told to
    /// the record of the engine that runs then: the store outlives its engines, and went on telling the first one's
    /// record, which no longer saved anything (review of 12 December, finding 4).
    /// </summary>
    [Fact]
    public async Task Signing_out_unmounts_the_folder_and_what_is_fetched_after_signing_in_again_is_recorded()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "first.txt"), "read before signing out");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "second.txt"), "read after signing in again");
        service.StartUpload(Path.Combine(sources, "first.txt"), remote);
        service.StartUpload(Path.Combine(sources, "second.txt"), remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "the uploads");

        var shown = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        var store = _drive.Paths.OnDemandStoreOf(added.Id);
        // Both shown: the engine makes the two placeholders one by one, in no set order (on a loaded Fedora VM the
        // second was there and the first not yet, 19 December).
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "first.txt")) && File.Exists(Path.Combine(shown, "second.txt")),
            "mounted");
        Assert.Equal("read before signing out", await File.ReadAllTextAsync(Path.Combine(shown, "first.txt"), Ct));
        Assert.True(service.ContentRecordsOf(added.Id)!.TryGet(TestFolder.IdOf(Path.Combine(store, "first.txt")), out _));
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        await service.SignOutAsync(Ct);
        Assert.Null(MountTable.TypeAt(shown));
        Assert.Empty(Directory.EnumerateFileSystemEntries(shown));
        Assert.Equal(MountState.Stopped, Assert.Single(service.GetState().Folders).OnDemand?.Mount);
        Assert.True(File.Exists(Path.Combine(store, "first.txt")));

        // The user asked for a retry just before signing out. It reaches the service afterwards.
        try
        {
            await service.MountAgainAsync(added.Id, Ct);
        }
        catch (ServiceException)
        {
            // Refusing a request that no longer applies is fine.
        }

        Assert.Null(MountTable.TypeAt(shown));
        Assert.Empty(Directory.EnumerateFileSystemEntries(shown));

        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "second.txt")), "mounted again");
        Assert.Equal("read after signing in again", await File.ReadAllTextAsync(Path.Combine(shown, "second.txt"), Ct));
        Assert.True(
            service.ContentRecordsOf(added.Id)!.TryGet(TestFolder.IdOf(Path.Combine(store, "second.txt")), out _),
            "what was fetched after signing in again was not told to the folder's record");
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task The_folder_is_kept_in_a_list_of_its_own_and_mounted_again_after_a_restart()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        var shown = _drive.Folder.Combine("Drive");
        int id;
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            id = (await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct)).Id;
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted, "mounted");

            // A second click on Mount again must not detach a working mount.
            var process = Assert.Single(service.MountsReport()).ProcessId;
            Assert.NotNull(process);
            await service.MountAgainAsync(id, Ct);
            Assert.Equal(process, Assert.Single(service.MountsReport()).ProcessId);
        }

        // Unmounted when the service ended, and no earlier version would ever read it as an ordinary folder.
        Assert.Null(MountTable.TypeAt(shown));
        Assert.DoesNotContain("Drive", await File.ReadAllTextAsync(_drive.Paths.FoldersFile, Ct));
        Assert.Contains(shown.Replace("/", "\\/", StringComparison.Ordinal).Length > 0 ? "Drive" : string.Empty, await File.ReadAllTextAsync(_drive.Paths.OnDemandFoldersFile, Ct));
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(shown, "beside.txt"), "x"));

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Folders.SingleOrDefault(f => f.Id == id)?.OnDemand?.Mount == MountState.Mounted, "mounted again");
        }
    }
}
