// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder of the Drive downloaded with everything below it (<see cref="FolderDownload"/>), against a Drive that
/// says what the test wants it to: what arrives, under which name, and what is never written.
/// </summary>
public sealed class FolderDownloadTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly Drive _drive = new();
    private readonly SemaphoreSlim _slots = new(FolderDownload.FilesAtOnce, FolderDownload.FilesAtOnce);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _folder.Dispose();
        _slots.Dispose();
    }

    private FolderDownload Download(TimeSpan? stallLimit = null, TimeSpan? downloadStallLimit = null) => new(_drive, _slots, stallLimit ?? TimeSpan.FromSeconds(30), downloadStallLimit);

    /// <summary>Everything below a place on this computer: files with their text, folders with a slash behind them.</summary>
    private static SortedDictionary<string, string?> Tree(string root) => new(
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).ToDictionary(
            p => Path.GetRelativePath(root, p) + (Directory.Exists(p) ? "/" : string.Empty),
            p => Directory.Exists(p) ? null : File.ReadAllText(p)),
        StringComparer.Ordinal);

    private sealed class Reported : IProgress<double>
    {
        public ConcurrentQueue<double> Values { get; } = [];

        public void Report(double value) => Values.Enqueue(value);
    }

    [Fact]
    public async Task A_folder_arrives_whole_under_its_name_with_every_folder_and_file_below_it()
    {
        var top = _drive.Folder("root", "Projects 2026");
        _drive.File(top, "plan.txt", "the plan");
        _drive.File(top, "empty.bin", string.Empty);
        var sub = _drive.Folder(top, "Drawings ü");
        _drive.File(sub, "front.svg", "<svg front>");
        var deeper = _drive.Folder(sub, "old");
        _drive.File(deeper, "front.svg", "<svg as it was>");
        _drive.Folder(top, "Nothing in here yet");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var progress = new Reported();

        var download = Download();
        await download.RunAsync(top, "Projects 2026", into, progress, Ct);

        // The folder, under its name, with all of it; nothing beside it, and nothing left of the way there.
        Assert.Equal(["Projects 2026"], Directory.EnumerateFileSystemEntries(into).Select(Path.GetFileName));
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Drawings ü/"] = null,
                ["Drawings ü/front.svg"] = "<svg front>",
                ["Drawings ü/old/"] = null,
                ["Drawings ü/old/front.svg"] = "<svg as it was>",
                ["Nothing in here yet/"] = null,
                ["empty.bin"] = string.Empty,
                ["plan.txt"] = "the plan",
            },
            Tree(Path.Combine(into, "Projects 2026")));
        Assert.Null(download.StoppedNote);

        // Read to the end before anything was fetched; each file asked for once; "all of it" said only at the end.
        Assert.Equal(4, _drive.Asked.Count);
        Assert.True(_drive.ListedBeforeTheFirstDownload >= 4);
        Assert.Equal(1, progress.Values.Last());
        Assert.All(progress.Values.SkipLast(1), value => Assert.InRange(value, 0, 0.999));
    }

    [Fact]
    public async Task Nothing_that_is_on_this_computer_is_written_over()
    {
        var top = _drive.Folder("root", "Photos");
        _drive.File(top, "a.jpg", "from the Drive");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        // Something of the folder's name is there: a folder with the user's own file in it, or a file.
        Directory.CreateDirectory(Path.Combine(into, "Photos"));
        await File.WriteAllTextAsync(Path.Combine(into, "Photos", "a.jpg"), "the user's own", Ct);
        var refused = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Photos", into, null, Ct));
        Assert.Contains("already something called \"Photos\"", refused.Message, StringComparison.Ordinal);
        Assert.Equal("the user's own", await File.ReadAllTextAsync(Path.Combine(into, "Photos", "a.jpg"), Ct));

        // Or of the name it has while it is on its way: what an earlier download left, which is the user's to remove.
        var other = Directory.CreateDirectory(_folder.Combine("Elsewhere")).FullName;
        await File.WriteAllTextAsync(Path.Combine(other, "Photos.part"), "something", Ct);
        refused = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Photos", other, null, Ct));
        Assert.Contains("already something called \"Photos.part\"", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["Photos.part"], Directory.EnumerateFileSystemEntries(other).Select(Path.GetFileName));

        // Refused before the Drive was asked for anything; and a folder that is not there is said to be.
        Assert.Empty(_drive.Asked);
        Assert.Equal(0, _drive.Listed);
        Assert.Contains("not there", (await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Photos", _folder.Combine("no such folder"), null, Ct))).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Third review, U23: the working folder was made long after it was looked for, by a call that takes a folder that
    /// is there for one it made: two downloads of one folder into one place shared one tree. Each folder is now made
    /// for this download alone. (The same goes for the folders in it: on a disk that does not tell names apart by case,
    /// a vfat or exFAT stick, the Drive's "A" and "a" became one folder here. That needs such a disk, and is not tried.)
    /// </summary>
    [Fact]
    public async Task Each_folder_is_made_for_this_download_alone()
    {
        var top = _drive.Folder("root", "Photos");
        _drive.File(_drive.Folder(top, "Album"), "one.jpg", "one");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var working = Path.Combine(into, "Photos.part");

        // Another download of it takes the working name while this one reads the Drive.
        _drive.BeforeList = folderId =>
        {
            Directory.CreateDirectory(working);

            return Task.CompletedTask;
        };
        var refused = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Photos", into, null, Ct));
        Assert.Contains("already something called \"Photos.part\"", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(working));
        Directory.Delete(working);
        _drive.BeforeList = null;

        await Download().RunAsync(top, "Photos", into, null, Ct);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(into, "Photos", "Album", "one.jpg"), Ct));
    }

    [Fact]
    [Trait("Attack", "Names")]
    public async Task An_item_with_no_place_of_its_own_here_is_left_out_and_the_folder_keeps_its_working_name()
    {
        var top = _drive.Folder("root", "Shared");
        _drive.File(top, "kept.txt", "kept");

        // Names a server could send to write somewhere else, or over another item of this download.
        _drive.File(top, "../escaped.txt", "outside the folder");
        _drive.File(top, "..", "the folder above");
        _drive.File(top, "sub/inside.txt", "into a folder by its path");
        _drive.Folder(top, "/etc");
        _drive.File(top, "kept.txt", "a second item of the same name");
        _drive.File(top, new string('n', 300), "a name no disk here takes");

        // What cannot be read here, and what DA Drive did not make for its encrypted folder.
        _drive.Add(top, new DriveItem("held-1", top, "Unreadable item", false, null, null, Held: true));
        _drive.Add(top, new DriveItem("foreign-1", top, "added on the web.txt", false, 5, null, NotEncrypted: true));
        _drive.Add(top, new DriveItem("foreign-2", top, "swapped.txt", false, 5, null, ContentNotOurs: true));
        var sub = _drive.Folder(top, "sub");
        _drive.File(sub, "inside.txt", "the real one");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var said = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Shared", into, null, Ct));

        // Only what has a place of its own arrived, each where it belongs, and nothing anywhere else.
        Assert.Equal(["Downloads"], Directory.EnumerateFileSystemEntries(_folder.Path).Select(Path.GetFileName));
        Assert.Equal(["Shared.part"], Directory.EnumerateFileSystemEntries(into).Select(Path.GetFileName));
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["kept.txt"] = "kept", ["sub/"] = null, ["sub/inside.txt"] = "the real one" },
            Tree(Path.Combine(into, "Shared.part")));
        Assert.Equal(2, _drive.Asked.Count);

        // And it says what is missing, and why the folder has that name.
        Assert.Equal(
            "1 item in it cannot be read here and was left out: held, or in an encrypted folder that this computer does not have the code for. "
            + "2 items in it were not made by DA Drive for its encrypted folder and were left out: the Drive page marks them, and downloads each by itself. "
            + "6 items in it have a name that cannot be used on this computer, or the name of another item beside it, and were left out. "
            + "What did arrive is in \"Shared.part\", in the folder you chose: it keeps that name because it is not the whole folder.",
            said.Message);
    }

    [Fact]
    public async Task A_file_that_failed_is_asked_for_once_more_and_one_that_fails_again_is_named()
    {
        var top = _drive.Folder("root", "Reports");
        var once = _drive.File(top, "fails once.txt", "second time lucky");
        var always = _drive.File(_drive.Folder(top, "2025"), "never.txt", "not to be had");
        _drive.File(top, "fine.txt", "fine");
        _drive.FailuresLeft[once] = 1;
        _drive.FailuresLeft[always] = int.MaxValue;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var download = Download();
        var said = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Reports", into, null, Ct));

        Assert.Equal(
            "1 file of 3 could not be downloaded: \"2025/never.txt\" (Proton could not be reached. Try again in a moment). "
            + "What did arrive is in \"Reports.part\", in the folder you chose: it keeps that name because it is not the whole folder.",
            said.Message);
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["2025/"] = null, ["fails once.txt"] = "second time lucky", ["fine.txt"] = "fine" },
            Tree(Path.Combine(into, "Reports.part")));
        Assert.Equal(2, _drive.Asked.Count(id => id == once));
        Assert.Equal(2, _drive.Asked.Count(id => id == always));

        // With the one that failed there the second time, all of it arrives: under the folder's name.
        _drive.FailuresLeft.Clear();
        var again = Directory.CreateDirectory(_folder.Combine("Again")).FullName;
        await Download().RunAsync(top, "Reports", again, null, Ct);
        Assert.Equal(["Reports"], Directory.EnumerateFileSystemEntries(again).Select(Path.GetFileName));
        Assert.Equal("not to be had", await File.ReadAllTextAsync(Path.Combine(again, "Reports", "2025", "never.txt"), Ct));
    }

    /// <summary>
    /// Review of 2026-12-05 (client mechanics): past twenty files that could not be fetched, none was asked for again, so
    /// one failure more left the twenty before it missing too. Twenty-one, each between files that arrive: the first
    /// twenty are asked for again and arrive, and the one left is named.
    /// </summary>
    [Fact]
    public async Task Of_many_files_that_failed_here_and_there_the_first_twenty_are_asked_for_again_and_the_one_left_is_named()
    {
        var top = _drive.Folder("root", "Big");
        for (var i = 0; i < 63; i++)
        {
            var id = _drive.File(top, $"f {i:00}.txt", $"file {i}");
            if (i % 3 == 0)
            {
                _drive.FailuresLeft[id] = 1;
            }
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var said = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Big", into, null, Ct));

        Assert.StartsWith("1 file of 63 could not be downloaded: \"f ", said.Message, StringComparison.Ordinal);
        Assert.Equal(62, Tree(Path.Combine(into, "Big.part")).Count);
        Assert.Equal(63 + 20, _drive.Asked.Count);
    }

    /// <summary>
    /// Review of 2026-12-05 (client mechanics): a download that brought nothing removed the empty folders at every place of
    /// its plan: also one it could not make, something of that name being there already, and one put in the place of one
    /// it made. Only the folders it made itself go, each if it is still the one it made.
    /// </summary>
    [Fact]
    public async Task A_download_that_brought_nothing_removes_only_the_folders_it_made_itself()
    {
        var top = _drive.Folder("root", "Reports");
        _drive.Folder(top, "theirs");
        var replaced = _drive.Folder(top, "replaced");
        var mine = _drive.Folder(top, "mine");
        _drive.FailuresLeft[_drive.File(top, "a.txt", "a")] = int.MaxValue;
        _drive.FailuresLeft[_drive.File(replaced, "b.txt", "b")] = int.MaxValue;
        _drive.FailuresLeft[_drive.File(mine, "c.txt", "c")] = int.MaxValue;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var working = Path.Combine(into, "Reports.part");

        // Something else makes a folder of a name in the download's plan, as the download begins; and once files are being
        // fetched, takes one the download made away and puts an empty one of its own in its place.
        var download = Download();
        download.AfterMakingItsFolder = path => Directory.CreateDirectory(Path.Combine(path, "theirs"));
        var swapped = 0;
        _drive.BeforeDownload = (_, _) =>
        {
            if (Interlocked.Exchange(ref swapped, 1) == 0)
            {
                Directory.Delete(Path.Combine(working, "replaced"));
                Directory.CreateDirectory(Path.Combine(working, "replaced"));
            }

            return Task.CompletedTask;
        };

        var said = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Reports", into, null, Ct));

        Assert.Contains("Nothing arrived", said.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(working, "theirs")), "someone else's folder was removed");
        Assert.True(Directory.Exists(Path.Combine(working, "replaced")), "the folder put in the place of one it made was removed");
        Assert.False(Directory.Exists(Path.Combine(working, "mine")), "a folder it made itself was left");
    }

    [Fact]
    public async Task When_file_after_file_fails_the_rest_are_not_asked_for_and_a_download_that_brought_nothing_leaves_nothing()
    {
        var top = _drive.Folder("root", "Archive");
        var sub = _drive.Folder(top, "2019");
        for (var i = 0; i < 200; i++)
        {
            _drive.FailuresLeft[_drive.File(i % 2 == 0 ? top : sub, $"file {i:000}.txt", "x")] = int.MaxValue;
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var download = Download();
        var said = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", into, null, Ct));

        // The Drive is not answering: it is not asked two hundred times over, and nothing is asked for again.
        Assert.StartsWith("The download was given up after 10 files in a row could not be fetched (the last: Proton could not be reached. Try again in a moment). 0 files of 200 arrived.", said.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing arrived, and nothing was left on this computer.", said.Message, StringComparison.Ordinal);
        Assert.InRange(_drive.Asked.Count, FolderDownload.GivenUpAfter, FolderDownload.GivenUpAfter + FolderDownload.FilesAtOnce - 1);
        Assert.Empty(Directory.EnumerateFileSystemEntries(into));

        // Every one of them is known not to have arrived: those that failed, and those not asked for after that.
        Assert.Equal(200, download.NotFetched.Select(n => n.Relative).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(200 - _drive.Asked.Count, download.NotFetched.Count(n => n.Why.StartsWith("Not asked for", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Giving_up_lists_only_failed_and_unclaimed_files_even_after_successes()
    {
        var top = _drive.Folder("root", "Archive");
        var success = _drive.File(top, "first.txt", "here");
        for (var i = 0; i < 80; i++)
        {
            _drive.FailuresLeft[_drive.File(top, $"missing {i}.txt", "x")] = int.MaxValue;
        }

        var download = Download();
        await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", _folder.Path, null, Ct));
        Assert.Equal(1, download.Arrived);
        Assert.Contains(success, _drive.Asked);
        Assert.Equal(80, download.NotFetched.Count);
        Assert.DoesNotContain(download.NotFetched, item => item.Relative == "first.txt");
        var asked = _drive.Asked.Select(_drive.NameOf).ToHashSet(StringComparer.Ordinal);
        Assert.All(download.NotFetched, item => Assert.Equal(!asked.Contains(item.Relative), item.Why.StartsWith("Not asked for", StringComparison.Ordinal)));
    }

    /// <summary>The message names the first file that did not arrive; the full list of a restore needs every one.</summary>
    [Fact]
    public async Task Every_file_that_did_not_arrive_is_known_not_only_the_first()
    {
        var top = _drive.Folder("root", "Archive");
        var failing = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var id = _drive.File(top, $"file {i:00}.txt", "x");
            if (i % 3 == 0)
            {
                _drive.FailuresLeft[id] = int.MaxValue;
                failing.Add($"file {i:00}.txt");
            }
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var download = Download();
        var said = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", into, null, Ct));

        Assert.Contains("10 files of 30 could not be downloaded; the first", said.Message, StringComparison.Ordinal);
        Assert.Equal(failing, download.NotFetched.Select(n => n.Relative).Order(StringComparer.Ordinal));
        Assert.All(download.NotFetched, n => Assert.Equal("Proton could not be reached. Try again in a moment.", n.Why));
        Assert.Equal(20, download.Arrived);
    }

    [Fact]
    public async Task Stopping_during_a_retry_keeps_the_failures_already_known()
    {
        var top = _drive.Folder("root", "Archive");
        var failed = _drive.File(top, "failed.txt", "x");
        _drive.FailuresLeft[failed] = int.MaxValue;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _drive.BeforeDownload = (_, _) => _drive.Asked.Count == 2 ? stop.CancelAsync() : Task.CompletedTask;

        var download = Download();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.RunAsync(top, "Archive", into, null, stop.Token));
        Assert.Equal(("failed.txt", "Proton could not be reached. Try again in a moment."), Assert.Single(download.NotFetched));
    }

    [Fact]
    public async Task Stopped_part_way_what_had_arrived_stays_under_the_working_name_and_the_download_says_where()
    {
        var top = _drive.Folder("root", "Films");
        for (var i = 0; i < 30; i++)
        {
            _drive.File(top, $"film {i:00}.mkv", $"film {i}");
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // The user presses Stop while the sixth file is on its way.
        _drive.BeforeDownload = async (_, ct) =>
        {
            if (_drive.Asked.Count >= 6)
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }
        };
        var download = Download();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.RunAsync(top, "Films", into, null, stop.Token));

        Assert.Equal("What had arrived is in \"Films.part\", in the folder you chose.", download.StoppedNote);
        Assert.Equal(["Films.part"], Directory.EnumerateFileSystemEntries(into).Select(Path.GetFileName));
        var arrived = Tree(Path.Combine(into, "Films.part"));
        Assert.InRange(arrived.Count, 1, 8);
        Assert.All(arrived, file => Assert.Equal($"film {int.Parse(file.Key.AsSpan(5, 2), System.Globalization.CultureInfo.InvariantCulture)}", file.Value));
        Assert.InRange(_drive.Asked.Count, 6, 8);

        // Stopped while the folder was still being read: nothing was made here, and there is nothing to say.
        _drive.Asked.Clear();
        _drive.BeforeDownload = null;
        using var early = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _drive.BeforeList = _ => early.CancelAsync();
        var second = Download();
        var elsewhere = Directory.CreateDirectory(_folder.Combine("Elsewhere")).FullName;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.RunAsync(top, "Films", elsewhere, null, early.Token));
        Assert.Null(second.StoppedNote);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Empty(_drive.Asked);
    }

    [Fact]
    [Trait("Attack", "Names")]
    public async Task A_folder_that_holds_itself_or_goes_too_deep_is_not_followed_without_end()
    {
        // A Drive that says a folder is inside itself, and one whose folders never end.
        var top = _drive.Folder("root", "Loop");
        _drive.File(top, "a.txt", "a");
        _drive.Add(top, new DriveItem(top, top, "Loop again", true, null, null));
        var inner = _drive.Folder(top, "inner");
        _drive.Add(inner, new DriveItem(top, inner, "back to the top", true, null, null));
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var said = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(top, "Loop", into, null, Ct));
        Assert.Contains("2 folders in it lie more than 100 folders deep, or inside themselves, and were left out.", said.Message, StringComparison.Ordinal);
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["a.txt"] = "a", ["inner/"] = null },
            Tree(Path.Combine(into, "Loop.part")));

        _drive.Asked.Clear();
        var deep = _drive.Folder("root", "Deep");
        var at = deep;
        for (var level = 1; level <= FolderDownload.Deepest + 5; level++)
        {
            at = _drive.Folder(at, "d");
        }

        _drive.File(at, "at the bottom.txt", "bottom");
        var other = Directory.CreateDirectory(_folder.Combine("Elsewhere")).FullName;
        said = await Assert.ThrowsAsync<ServiceException>(() => Download().RunAsync(deep, "Deep", other, null, Ct));
        Assert.Contains("1 folder in it lies more than 100 folders deep, or inside itself, and was left out.", said.Message, StringComparison.Ordinal);
        Assert.Empty(_drive.Asked);

        // Nothing arrived of that one (it holds folders only): the folders made for it are gone again.
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
    }

    [Fact]
    public async Task A_folder_whose_path_is_too_long_for_this_computer_takes_only_what_is_in_it_with_it()
    {
        // Fit sixteen levels below the actual test root, leaving room for the file name and cleanup.
        // The seventeenth folder crosses Linux's 4095-byte path limit even with a short DADRIVE_TEST_DIR.
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var part = Path.Combine(into, "Long.part");
        const int fittingLevels = 16;
        var bytesPerLevel = (4095 - 128 - Encoding.UTF8.GetByteCount(part)) / fittingLevels;
        var top = _drive.Folder("root", "Long");
        _drive.File(top, "at the top.txt", "top");
        var name = new string('d', bytesPerLevel - 1); // One byte for the slash.
        var (at, levels) = (top, 0);
        while (levels < 20)
        {
            at = _drive.Folder(at, name);
            levels++;
            _drive.File(at, $"level {levels:00}.txt", $"level {levels}");
        }

        // How far it is, is said of what has a place: the rest is never fetched, and is not waited for.
        var howFar = new TaskCompletionSource<FolderProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeDownload = (_, ct) => howFar.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        var download = new FolderDownload(_drive, _slots, TimeSpan.FromSeconds(30)) { HowFarEvery = TimeSpan.FromMilliseconds(10), HowFar = progress => howFar.TrySetResult(progress) };
        var said = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Long", into, null, Ct));
        Assert.Equal((21, "top".Length + Enumerable.Range(1, fittingLevels).Sum(level => $"level {level}".Length)), ((await howFar.Task).Files, (await howFar.Task).TotalBytes));

        // What has a place arrived; what is too deep was not asked for, and is counted.
        var arrived = Directory.EnumerateFiles(part, "*", SearchOption.AllDirectories).Count();
        Assert.Equal(fittingLevels + 1, arrived); // Includes the file at the top.
        Assert.Equal("top", await File.ReadAllTextAsync(Path.Combine(part, "at the top.txt"), Ct));
        Assert.Equal(arrived, _drive.Asked.Count);
        var missing = 21 - arrived;
        Assert.StartsWith($"{missing} folders in it could not be made on this computer, and what is in them was left out; the first: \"", said.Message, StringComparison.Ordinal);
        Assert.Contains($"(Its path is longer than this computer takes). {missing} files of 21 could not be downloaded; the first: \"", said.Message, StringComparison.Ordinal);
        Assert.EndsWith("What did arrive is in \"Long.part\", in the folder you chose: it keeps that name because it is not the whole folder.", said.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Drive_that_stops_sending_a_folders_items_is_not_waited_for_and_nothing_is_made()
    {
        var top = _drive.Folder("root", "Slow");
        _drive.File(top, "a.txt", "a");
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeList = _ => never.Task;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var said = await Assert.ThrowsAsync<ServiceException>(() => Download(TimeSpan.FromMilliseconds(200)).RunAsync(top, "Slow", into, null, Ct));

        Assert.Equal("The Drive stopped sending the folder's items, so nothing was downloaded. Try again later.", said.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(into));
        never.SetResult();
    }

    [Fact]
    public async Task A_file_of_which_nothing_comes_is_given_up_on_and_the_rest_of_the_folder_arrives()
    {
        var top = _drive.Folder("root", "Films");
        var stuck = _drive.File(top, "never comes.mkv", "not to be had");
        _drive.File(top, "comes.mkv", "a film");

        // The Drive answers for the file and then sends nothing of it, for good.
        _drive.BeforeDownload = (id, ct) => id == stuck ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        // The limit is the same for the file that does come: long enough for it to arrive on a machine busy with
        // every other test at once. (At a fifth of a second it was once counted as stuck too, on a lab machine.)
        var said = await Assert.ThrowsAsync<ServiceException>(() => Download(downloadStallLimit: TimeSpan.FromSeconds(2)).RunAsync(top, "Films", into, null, Ct));

        Assert.StartsWith("1 file of 2 could not be downloaded: \"never comes.mkv\" (" + FolderDownload.NoProgressText.TrimEnd('.') + ").", said.Message, StringComparison.Ordinal);
        Assert.Equal("a film", await File.ReadAllTextAsync(Path.Combine(into, "Films.part", "comes.mkv"), Ct));
        Assert.Equal(FolderDownload.FilesAtOnce, _slots.CurrentCount);
    }

    [Fact]
    public async Task A_file_whose_write_never_returns_is_given_up_at_the_limit_by_itself_and_the_rest_arrives()
    {
        var top = _drive.Folder("root", "Films");
        var stuck = _drive.File(top, "to a dead share.mkv", "never written");
        _drive.File(top, "comes.mkv", "a film");

        // The one file's write hangs and takes no notice of being stopped: nobody presses Stop here.
        var share = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeDownload = (id, _) => id == stuck ? share.Task : Task.CompletedTask;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        // It ends, by itself: the stuck file failed (asked for twice, as a file that failed is), the other is there,
        // and every place is free for the next download. (It waited for the write for good, with the folder
        // downloads' three places taken until DA Drive was restarted.)
        var said = await Assert.ThrowsAsync<ServiceException>(() => Download(downloadStallLimit: TimeSpan.FromSeconds(1)).RunAsync(top, "Films", into, null, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.StartsWith("1 file of 2 could not be downloaded: \"to a dead share.mkv\" (" + FolderDownload.NoProgressText.TrimEnd('.') + ").", said.Message, StringComparison.Ordinal);
        Assert.Equal("a film", await File.ReadAllTextAsync(Path.Combine(into, "Films.part", "comes.mkv"), Ct));
        Assert.Equal(FolderDownload.FilesAtOnce, _slots.CurrentCount);

        // The share answers after all: what comes back from it is not kept.
        share.SetResult();
        await WaitForAsync(() => _drive.Ended == _drive.Asked.Count, "the stuck downloads returned");
        Assert.False(File.Exists(Path.Combine(into, "Films.part", "to a dead share.mkv")));
        Assert.Equal(FolderDownload.FilesAtOnce, _slots.CurrentCount);
    }

    [Fact]
    public async Task A_file_that_has_all_come_is_given_longer_to_reach_the_disk_than_the_Drive_is_given_to_send()
    {
        var top = _drive.Folder("root", "Films");
        _drive.File(top, "large.mkv", "a large film");

        // All of it has come, and the disk takes its time over the last of it: longer than the stall limit. (The
        // limit is two seconds, not a fraction of one: the content has to come within it first, on a machine busy
        // with every other test.)
        _drive.AfterContent = (_, _) => Task.Delay(TimeSpan.FromSeconds(3), Ct);
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        await Download(downloadStallLimit: TimeSpan.FromSeconds(2)).RunAsync(top, "Films", into, null, Ct);
        Assert.Equal("a large film", await File.ReadAllTextAsync(Path.Combine(into, "Films", "large.mkv"), Ct));
    }

    [Fact]
    public async Task A_file_that_may_be_a_document_is_failed_not_fetched_as_empty_when_the_Drive_cannot_say_what_it_is()
    {
        // The question had no limit, and any failure was taken for "an ordinary file": a real document then came down
        // as an empty, writable file, and the download said Done.
        var top = _drive.Folder("root", "Notes");
        var refused = _drive.File(top, "Plan.protondoc", string.Empty);
        var stalls = _drive.File(top, "Budget.protonsheet", string.Empty);
        _drive.File(top, "readme.txt", "read me");
        _drive.KindOf = async (id, ct) =>
        {
            if (id == refused)
            {
                throw new HttpRequestException("no route to host");
            }

            if (id == stalls)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return null;
        };
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        var said = await Assert.ThrowsAsync<ServiceException>(() => Download(downloadStallLimit: TimeSpan.FromSeconds(1)).RunAsync(top, "Notes", into, null, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.StartsWith("2 files of 3 could not be downloaded", said.Message, StringComparison.Ordinal);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["readme.txt"] = "read me" }, Tree(Path.Combine(into, "Notes.part")));
        Assert.DoesNotContain(refused, _drive.Asked);
        Assert.DoesNotContain(stalls, _drive.Asked);
    }

    /// <summary>A file's download as the real one is while it runs: its temporary file beside the name it will get.</summary>
    private static string TemporaryFor(string localFilePath) =>
        Path.Combine(Path.GetDirectoryName(localFilePath)!, ".~" + Path.GetFileName(localFilePath) + "-" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)) + "-download.tmp");

    [Fact]
    public async Task Stopped_before_anything_arrived_it_leaves_nothing_once_the_files_downloads_have_taken_their_temporaries()
    {
        // Each file's download is let go of at the stop, and ends a moment later, taking its temporary with it (Proton's
        // client gives a write half a second). The empty folders were removed at once, while the temporaries were
        // still in them: "Films.part" stayed, and the next download of the folder was refused because of it.
        var top = _drive.Folder("root", "Films");
        var extras = _drive.Folder(top, "Extras");
        for (var i = 0; i < 6; i++)
        {
            _drive.File(i % 2 == 0 ? top : extras, $"film {i}.mkv", $"film {i}");
        }

        _drive.BeforeDownload = async (id, ct) =>
        {
            var temporary = TemporaryFor(_drive.WrittenTo[id]);
            await File.WriteAllTextAsync(temporary, "part of it", CancellationToken.None);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                await Task.Delay(300, CancellationToken.None);
                File.Delete(temporary);
            }
        };
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var download = Download();
        var running = download.RunAsync(top, "Films", into, null, stop.Token);
        await WaitForAsync(() => Directory.Exists(Path.Combine(into, "Films.part")) && Directory.EnumerateFiles(Path.Combine(into, "Films.part"), ".~*", SearchOption.AllDirectories).Count() == FolderDownload.FilesAtOnce, "the first files on their way");

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // Gone once the downloads have ended: within the second the stop waits for them, or after it, when the
        // machine is busy (seen failing under load when only the first was looked at).
        await WaitForAsync(() => !Directory.EnumerateFileSystemEntries(into).Any(), "nothing left once the downloads ended");
        await WaitForAsync(() => download.StoppedNote is null, "nothing said to be left behind");
    }

    [Fact]
    public async Task Stopped_before_anything_arrived_its_empty_folders_go_once_downloads_that_take_longer_to_end_have_ended()
    {
        // Seen as an intermittent failure under load: the downloads let go of at the stop are waited for a second, and
        // ones that took longer to end left the empty folders behind, "Films.part" with them, for good.
        var top = _drive.Folder("root", "Films");
        for (var i = 0; i < 4; i++)
        {
            _drive.File(top, $"film {i}.mkv", $"film {i}");
        }

        using var ending = new SemaphoreSlim(0);
        _drive.BeforeDownload = async (id, ct) =>
        {
            var temporary = TemporaryFor(_drive.WrittenTo[id]);
            await File.WriteAllTextAsync(temporary, "part of it", CancellationToken.None);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                // Ends only when the test says, well after the stop has been waited for.
                await ending.WaitAsync(CancellationToken.None);
                File.Delete(temporary);
            }
        };
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var download = Download();
        var running = download.RunAsync(top, "Films", into, null, stop.Token);
        await WaitForAsync(() => Directory.Exists(Path.Combine(into, "Films.part")) && Directory.EnumerateFiles(Path.Combine(into, "Films.part"), ".~*", SearchOption.AllDirectories).Count() == FolderDownload.FilesAtOnce, "the first files on their way");

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(Directory.Exists(Path.Combine(into, "Films.part")));

        // The downloads end: the folder they were in goes with them.
        ending.Release(FolderDownload.FilesAtOnce);
        await WaitForAsync(() => !Directory.EnumerateFileSystemEntries(into).Any(), "the empty folder gone once the downloads ended");

        // Nothing is said to be left, once the removal that just emptied the folder has noted it: the note is taken
        // back a moment after the folder goes, and looked at in that moment it still stood (seen once on a lab machine).
        await WaitForAsync(() => download.StoppedNote is null, "nothing said to be left behind");
    }

    [Fact]
    public async Task Stopped_before_anything_arrived_its_empty_folders_go_when_downloads_end_just_after_the_first_try_to_remove_them()
    {
        // Found by reading: the folders were tried again only if the downloads had not ended when the first try was
        // looked at. Ending in the instant between the try (which found their temporaries) and that look, they left
        // the empty folders behind for good.
        var top = _drive.Folder("root", "Films");
        for (var i = 0; i < 4; i++)
        {
            _drive.File(top, $"film {i}.mkv", $"film {i}");
        }

        using var ending = new SemaphoreSlim(0);
        _drive.BeforeDownload = async (id, ct) =>
        {
            var temporary = TemporaryFor(_drive.WrittenTo[id]);
            await File.WriteAllTextAsync(temporary, "part of it", CancellationToken.None);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                await ending.WaitAsync(CancellationToken.None);
                File.Delete(temporary);
            }
        };
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var download = Download();
        var tried = 0;
        download.AfterFirstRemoval = async ended =>
        {
            // The first try found the temporaries. The downloads end now, before anything looks at whether they have.
            Interlocked.Increment(ref tried);
            Assert.True(Directory.Exists(Path.Combine(into, "Films.part")));
            ending.Release(FolderDownload.FilesAtOnce);
            await Task.WhenAny(ended);
        };
        var running = download.RunAsync(top, "Films", into, null, stop.Token);
        await WaitForAsync(() => Directory.Exists(Path.Combine(into, "Films.part")) && Directory.EnumerateFiles(Path.Combine(into, "Films.part"), ".~*", SearchOption.AllDirectories).Count() == FolderDownload.FilesAtOnce, "the first files on their way");

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(1, Volatile.Read(ref tried));

        await WaitForAsync(() => !Directory.EnumerateFileSystemEntries(into).Any(), "the empty folder gone once the downloads ended");
        await WaitForAsync(() => download.StoppedNote is null, "nothing said to be left behind");
    }

    /// <summary>
    /// A resumable download of four films, stopped before anything arrived while every film's download holds its
    /// temporary in the folder: they end only when <paramref name="ending"/> is released. Returns once it has stopped.
    /// </summary>
    private async Task<(FolderDownload Download, string Into)> StoppedWithItsDownloadsStillEndingAsync(SemaphoreSlim ending)
    {
        var top = _drive.Folder("root", "Films");
        for (var i = 0; i < 4; i++)
        {
            _drive.File(top, $"film {i}.mkv", $"film {i}");
        }

        _drive.BeforeDownload = async (id, ct) =>
        {
            var temporary = TemporaryFor(_drive.WrittenTo[id]);
            await File.WriteAllTextAsync(temporary, "part of it", CancellationToken.None);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                await ending.WaitAsync(CancellationToken.None);
                File.Delete(temporary);
            }
        };
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var download = Resumable();
        var running = download.RunAsync(top, "Films", into, null, stop.Token);
        await WaitForAsync(() => Directory.Exists(Path.Combine(into, "Films.part")) && Directory.EnumerateFiles(Path.Combine(into, "Films.part"), ".~*", SearchOption.AllDirectories).Count() == FolderDownload.FilesAtOnce, "the first files on their way");

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(Directory.Exists(Path.Combine(into, "Films.part")));
        Assert.True(download.CanResume);

        return (download, into);
    }

    [Fact]
    public async Task A_stopped_download_whose_empty_folder_goes_later_forgets_its_record_and_says_nothing_is_left()
    {
        // Found by the review of 10 December: removed later, the folder was still said to be "left behind… can be
        // removed", and Resume was offered for a folder that was gone, its record kept.
        using var ending = new SemaphoreSlim(0);
        var (download, into) = await StoppedWithItsDownloadsStillEndingAsync(ending);
        var line = new TransferInfo(1, "Films", TransferDirection.Download, ActivityStatus.Cancelled, 0, download.StoppedNote, CanResume: true);
        Assert.Contains("was left behind", line.Error, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(_folder.Combine("records")));
        var removedLate = 0;
        download.RemovedLate = () => Interlocked.Increment(ref removedLate);

        ending.Release(FolderDownload.FilesAtOnce);
        await WaitForAsync(() => Volatile.Read(ref removedLate) == 1, "the folder removed once the downloads ended");
        Assert.Empty(Directory.EnumerateFileSystemEntries(into));
        Assert.Empty(Directory.GetFiles(_folder.Combine("records")));
        Assert.False(download.CanResume);
        Assert.Null(download.StoppedNote);
        Assert.Equal(line with { Error = null, CanResume = false }, download.AsItIsNow(line));

        // A failure's words say nothing is left, the rest of what they say as it was.
        var failed = line with { Status = ActivityStatus.Failed, Error = "1 file of 4 could not be downloaded: \"film 0.mkv\" (no). Nothing arrived, and \"Films.part\", in the folder you chose, was left behind: it holds nothing that arrived whole, and can be removed." };
        Assert.Equal(failed with { Error = "1 file of 4 could not be downloaded: \"film 0.mkv\" (no). Nothing arrived, and nothing was left on this computer.", CanResume = false }, download.AsItIsNow(failed));
        Assert.Empty(_underWay);
    }

    [Fact]
    public async Task A_stopped_downloads_folder_taken_up_again_meanwhile_is_not_removed_from_under_the_new_download()
    {
        // Found by the review of 10 December: the late removal ran after the download had let its folder go, and took it
        // from under a Resume pressed in that instant.
        using var ending = new SemaphoreSlim(0);
        var (download, into) = await StoppedWithItsDownloadsStillEndingAsync(ending);
        var working = Path.Combine(into, "Films.part");
        var lateTry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        download.AfterLateTry = () => lateTry.TrySetResult();

        // Another download of it (a Resume) has the folder now.
        Assert.True(new FolderDownloadRecords(_folder.Combine("records"), "account", _underWay, new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash(_folder.Combine("Trash"))).Claim(working));
        ending.Release(FolderDownload.FilesAtOnce);
        await lateTry.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(Directory.Exists(working));
        Assert.Single(Directory.GetFiles(_folder.Combine("records")));
        Assert.Equal([working], _underWay);
    }

    [Fact]
    public async Task Stopped_before_anything_arrived_on_a_share_that_does_not_answer_it_ends_at_once_and_says_what_was_left()
    {
        var top = _drive.Folder("root", "Films");
        for (var i = 0; i < 6; i++)
        {
            _drive.File(top, $"film {i}.mkv", $"film {i}");
        }

        // Each file's download has its temporary, and then never ends, stopped or not.
        var share = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeDownload = async (id, _) =>
        {
            await File.WriteAllTextAsync(TemporaryFor(_drive.WrittenTo[id]), "part of it", CancellationToken.None);
            await share.Task;
        };
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var download = Download();
        var running = download.RunAsync(top, "Films", into, null, stop.Token);
        try
        {
            await WaitForAsync(() => Directory.Exists(Path.Combine(into, "Films.part")) && Directory.EnumerateFiles(Path.Combine(into, "Films.part"), ".~*").Count() == FolderDownload.FilesAtOnce, "the first files on their way");

            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            Assert.Equal("Nothing had arrived, and \"Films.part\", in the folder you chose, was left behind: it holds nothing that arrived whole, and can be removed.", download.StoppedNote);
            Assert.True(Directory.Exists(Path.Combine(into, "Films.part")));
        }
        finally
        {
            share.SetResult();
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "waited in vain for " + what);
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task A_download_stuck_where_it_writes_gives_its_places_back_when_it_is_let_go_of()
    {
        var top = _drive.Folder("root", "Films");
        for (var i = 0; i < 6; i++)
        {
            _drive.File(top, $"film {i}.mkv", $"film {i}");
        }

        // Every file's write hangs and takes no notice of being stopped: a share that no longer answers.
        var share = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeDownload = (_, _) => share.Task;
        var into = Directory.CreateDirectory(_folder.Combine("on a share")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var stuck = Download();
        var running = stuck.RunAsync(top, "Films", into, null, stop.Token);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (_drive.Asked.Count < FolderDownload.FilesAtOnce)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), "the downloads did not start");
            await Task.Delay(10, Ct);
        }

        Assert.Equal(0, _slots.CurrentCount);

        // Stopped, it ends at once, though the writes never return: they are no longer waited for, and hold no place
        // any more. (Letting go of it, as the service does after a few seconds for a download that does not end, then
        // has nothing left to do.)
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(FolderDownload.FilesAtOnce, _slots.CurrentCount);
        stuck.LetGo();
        Assert.Equal(FolderDownload.FilesAtOnce, _slots.CurrentCount);

        // Another folder download, to a disk that answers, runs as if the first had never been.
        _drive.BeforeDownload = null;
        var askedOfTheShare = _drive.Asked.Count;
        _drive.Asked.Clear();
        var elsewhere = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        await Download().RunAsync(top, "Films", elsewhere, null, Ct);
        Assert.Equal(6, Directory.GetFiles(Path.Combine(elsewhere, "Films")).Length);

        // The share answers after all: what comes back from it is not used, and no place is given back twice.
        share.SetResult();
        await WaitForAsync(() => _drive.Ended == askedOfTheShare + _drive.Asked.Count, "the stuck downloads returned");
        Assert.Empty(Directory.EnumerateFiles(into, "*", SearchOption.AllDirectories));
        Assert.Equal(FolderDownload.FilesAtOnce, _slots.CurrentCount);
    }

    private readonly HashSet<string> _underWay = new(StringComparer.Ordinal);

    /// <summary>A download that keeps what it brings, so that it can be resumed (as the service makes them).</summary>
    private FolderDownload Resumable(string account = "account", Action<FolderProgress>? howFar = null, Action? keptRead = null) => new(
        _drive,
        _slots,
        TimeSpan.FromSeconds(30),
        records: new FolderDownloadRecords(_folder.Combine("records"), account, _underWay, new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash(_folder.Combine("Trash"))))
    {
        HowFarEvery = TimeSpan.FromMilliseconds(10),
        HowFar = howFar,
        KeptRead = keptRead,
    };

    /// <summary>
    /// A large file that is there already is read whole to be known, for minutes: the line said "Downloading 0 bytes of
    /// 20 GB" all the while, as if nothing came (review of 26 December 2026).
    /// </summary>
    [Fact]
    public async Task While_a_file_that_is_there_already_is_read_a_resumed_download_says_that_it_is_checked_and_how_far()
    {
        var top = _drive.Folder("root", "Films");
        var film = new string('f', 5 * 1024 * 1024);
        _drive.File(top, "film.mkv", film);
        var missing = _drive.File(top, "notes.txt", "notes");
        _drive.FailuresLeft[missing] = int.MaxValue;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Films", into, null, Ct));
        _drive.FailuresLeft.Clear();

        // Read on only once it was said how far it is.
        var said = new ConcurrentQueue<FolderProgress>();
        var parts = 0;
        var resumed = Resumable(
            howFar: said.Enqueue,
            keptRead: () =>
            {
                if (Interlocked.Increment(ref parts) == 2)
                {
                    SpinWait.SpinUntil(() => said.Any(p => p.File is { DoneBytes: > 0 }), TimeSpan.FromSeconds(20));
                }
            });
        await resumed.RunAsync(top, "Films", into, null, Ct);
        Assert.Equal(new FileOnItsWay("film.mkv", 2 * 1024 * 1024, film.Length, Checking: true), said.First(p => p.File is { DoneBytes: > 0 }).File);
        Assert.Equal((1, film), (resumed.Kept, await File.ReadAllTextAsync(Path.Combine(into, "Films", "film.mkv"), Ct)));
    }

    /// <summary>What is in the Trash, by name, with its text.</summary>
    private SortedDictionary<string, string?> Trashed() =>
        Directory.Exists(_folder.Combine("Trash", "files")) ? Tree(_folder.Combine("Trash", "files")) : [];

    [Fact]
    public async Task A_new_download_closes_its_record_when_only_some_files_arrive()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "first.txt", "here");
        await FirstRunWithoutAsync(top, _drive.File(top, "second.txt", "later"));

        var path = Assert.Single(Directory.GetFiles(_folder.Combine("records")));
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    /// <summary>
    /// Review of the changes since 1.0.0-beta.3, finding 1: each file was written by its path. With the download's
    /// folder moved aside while files were coming, and another made at its path, the files still to come (and the
    /// ones being fetched) were written into the other one. Each is written through its own folder, held open.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_still_to_come_go_into_the_downloads_own_folder_whatever_is_put_at_its_path_meanwhile(bool recorded)
    {
        var top = _drive.Folder("root", "Archive");
        var sub = _drive.Folder(top, "Sub");
        for (var i = 0; i < 6; i++)
        {
            _drive.File(i < 4 ? top : sub, $"{i}.txt", $"file {i}");
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var part = Path.Combine(into, "Archive.part");
        var moved = Path.Combine(into, "moved");

        // The first three wait, asked for and not yet written: all the download fetches at once.
        var asked = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeDownload = async (_, ct) =>
        {
            if (Interlocked.Increment(ref asked) == FolderDownload.FilesAtOnce)
            {
                waiting.TrySetResult();
            }

            await release.Task.WaitAsync(ct);
        };

        var download = recorded ? Resumable() : Download();
        var running = download.RunAsync(top, "Archive", into, null, Ct);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // Moved aside, and another folder of its name, with a folder of the same name in it, put in its place.
        Directory.Move(part, moved);
        Directory.CreateDirectory(Path.Combine(part, "Sub"));
        release.SetResult();

        var failure = await Assert.ThrowsAsync<ServiceException>(() => running);
        Assert.Contains("has moved", failure.Message, StringComparison.Ordinal);
        Assert.False(download.CanResume);
        Assert.False(Directory.Exists(Path.Combine(into, "Archive")));

        // Nothing went into the folder put in its place; all of it is in the download's own, where it was moved to.
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Sub/"] = null }, Tree(part));
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal)
            {
                ["0.txt"] = "file 0",
                ["1.txt"] = "file 1",
                ["2.txt"] = "file 2",
                ["3.txt"] = "file 3",
                ["Sub/"] = null,
                ["Sub/4.txt"] = "file 4",
                ["Sub/5.txt"] = "file 5",
            },
            Tree(moved));
    }

    /// <summary>
    /// A folder of the download swapped for a link while files are coming: what is still to come for it is not written
    /// through the link. Two folders with a file each: whichever file comes first (the download starts on several at
    /// once, and which of them gets the one turn is not said), it is the other's folder that is swapped. With one
    /// folder, and the swap after a file named beforehand, the test failed on a machine where the other file came first
    /// (lab run of 12 December).
    /// </summary>
    [Fact]
    public async Task A_link_put_in_place_of_a_folder_of_the_download_is_not_written_through()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(_drive.Folder(top, "One"), "one.txt", "one");
        _drive.File(_drive.Folder(top, "Two"), "two.txt", "two");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var part = Path.Combine(into, "Archive.part");
        var elsewhere = Directory.CreateDirectory(_folder.Combine("elsewhere")).FullName;
        string? first = null;
        _drive.AfterContent = (id, _) =>
        {
            var name = _drive.NameOf(id);
            if (Interlocked.CompareExchange(ref first, name, null) is null)
            {
                // The other file's folder: made already, and still empty.
                var other = Path.Combine(part, name == "one.txt" ? "Two" : "One");
                Directory.Delete(other);
                Directory.CreateSymbolicLink(other, elsewhere);
            }

            return Task.CompletedTask;
        };

        // One at a time, so that the folder is a link by the time its file is asked for.
        using var one = new SemaphoreSlim(1, 1);
        var download = new FolderDownload(_drive, one, TimeSpan.FromSeconds(30));
        var failure = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", into, null, Ct));
        Assert.Contains("DA Drive does not write through it", failure.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.NotNull(first);
        var (cameIn, content) = first == "one.txt" ? ("One", "one") : ("Two", "two");
        Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(part, cameIn, first), Ct));
    }

    /// <summary>
    /// The folder has its own name, and the disk does not say that it was written through (it fails, it does not answer
    /// in time, or Stop comes first): all of it is there under its name, and it is not a download to resume. It forgot
    /// its record and said it could be resumed all the same, and the resume failed on the name the folder had (review
    /// of the changes since 1.0.0-beta.3, finding 3).
    /// </summary>
    [Theory]
    [InlineData("failed")]
    [InlineData("stalled")]
    [InlineData("stopped")]
    public async Task A_folder_that_has_its_name_is_whole_and_not_one_to_resume_when_the_disk_does_not_say_it_was_written_through(string how)
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        _drive.File(top, "b.txt", "b");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var release = new ManualResetEventSlim();
        var download = new FolderDownload(
            _drive,
            _slots,
            TimeSpan.FromSeconds(30),
            how == "stalled" ? TimeSpan.FromSeconds(1) : null,
            new FolderDownloadRecords(_folder.Combine("records"), "account", _underWay, new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash(_folder.Combine("Trash"))));
        download.BeforeWrittenThrough = how switch
        {
            // Written to and searched, not read: it cannot be opened to be flushed.
            "failed" => () => File.SetUnixFileMode(into, UnixFileMode.UserWrite | UnixFileMode.UserExecute),
            "stalled" => () => release.Wait(TimeSpan.FromSeconds(30), Ct),
            _ => () =>
            {
                stop.Cancel();
                release.Wait(TimeSpan.FromSeconds(30), Ct);
            },
        };

        try
        {
            if (how == "stopped")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.RunAsync(top, "Archive", into, null, stop.Token));
                Assert.Contains("has its name \"Archive\"", download.StoppedNote, StringComparison.Ordinal);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", into, null, stop.Token));
                Assert.Equal(FolderDownload.NotWrittenThroughText("Archive"), failure.Message);
            }
        }
        finally
        {
            release.Set();
            File.SetUnixFileMode(into, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.True(download.Named);
        Assert.False(download.CanResume);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Archive/"] = null, ["Archive/a.txt"] = "a", ["Archive/b.txt"] = "b" }, Tree(into));
        Assert.Empty(Directory.Exists(_folder.Combine("records")) ? Directory.GetFiles(_folder.Combine("records"), "*", SearchOption.AllDirectories) : []);
    }

    /// <summary>
    /// A file has its name, and its folder could not be written through: it has arrived (it is there, and recorded), and
    /// only the disk's word is missing, which the download says at its end. Counted as not fetched, it was asked for
    /// again and failed on its own name.
    /// </summary>
    [Fact]
    public async Task A_file_that_has_its_name_has_arrived_though_the_disk_did_not_say_its_folder_was_written_through()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        _drive.File(top, "b.txt", "b");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        _drive.AfterContent = (id, _) => _drive.NameOf(id) == "a.txt" ? throw new NamedNotWrittenThroughException() : Task.CompletedTask;

        var download = Resumable();
        var failure = await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", into, null, Ct));
        Assert.Equal(FolderDownload.NotWrittenThroughText("Archive"), failure.Message);
        Assert.True(download.Named);
        Assert.Equal((2, 0, false), (download.Arrived, download.NotFetched.Count, download.CanResume));
        Assert.Equal(2, _drive.Asked.Count);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Archive/"] = null, ["Archive/a.txt"] = "a", ["Archive/b.txt"] = "b" }, Tree(into));
    }

    [Fact]
    public async Task A_directory_that_replaces_the_working_folder_is_never_given_the_downloads_name()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "mine.txt", "here");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var part = Path.Combine(into, "Archive.part");
        var moved = Path.Combine(into, "moved");
        _drive.AfterContent = async (_, ct) =>
        {
            Directory.Move(part, moved);
            Directory.CreateDirectory(part);
            await File.WriteAllTextAsync(Path.Combine(part, "theirs.txt"), "theirs", ct);
        };

        var download = Resumable();
        await Assert.ThrowsAsync<ServiceException>(() => download.RunAsync(top, "Archive", into, null, Ct));
        Assert.False(download.CanResume);
        Assert.False(Directory.Exists(Path.Combine(into, "Archive")));
        Assert.Equal("here", await File.ReadAllTextAsync(Path.Combine(moved, "mine.txt"), Ct));
        Assert.Equal("theirs", await File.ReadAllTextAsync(Path.Combine(part, "theirs.txt"), Ct));
    }

    [Fact]
    public async Task A_download_that_did_not_all_arrive_goes_on_from_where_it_got_to_and_fetches_only_what_is_missing_or_changed()
    {
        var top = _drive.Folder("root", "Archive");
        var sub = _drive.Folder(top, "2025");
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i <= 6; i++)
        {
            ids[$"a{i}.txt"] = _drive.File(top, $"a{i}.txt", $"a{i}");
            ids[$"b{i}.txt"] = _drive.File(sub, $"b{i}.txt", $"b{i}");
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var part = Path.Combine(into, "Archive.part");

        // The first time, three files cannot be fetched: what did arrive stays under the working name, and can be gone on from.
        foreach (var missing in new[] { "a6.txt", "b5.txt", "b6.txt" })
        {
            _drive.FailuresLeft[ids[missing]] = int.MaxValue;
        }

        var first = Resumable();
        await Assert.ThrowsAsync<ServiceException>(() => first.RunAsync(top, "Archive", into, null, Ct));
        Assert.True(first.CanResume);
        Assert.Equal(9, Directory.GetFiles(part, "*", SearchOption.AllDirectories).Length);

        // Meanwhile: one that arrived is changed here, one is changed on the Drive, one is removed there (and is as it
        // came, here), and a file of the user's own is put beside them.
        await File.WriteAllTextAsync(Path.Combine(part, "a2.txt"), "a2, edited here", Ct);
        _drive.Edit(ids["a3.txt"], "a3, edited on the web");
        _drive.Remove(ids["a4.txt"]);
        await File.WriteAllTextAsync(Path.Combine(part, "mine.txt"), "my own", Ct);
        _drive.FailuresLeft.Clear();
        _drive.Asked.Clear();

        // Again, into the same place: only what is missing or changed is fetched.
        var second = Resumable();
        await second.RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal(
            new[] { ids["a2.txt"], ids["a3.txt"], ids["a6.txt"], ids["b5.txt"], ids["b6.txt"] }.Order(StringComparer.Ordinal),
            _drive.Asked.Order(StringComparer.Ordinal));
        Assert.Equal(6, second.Kept);

        // The folder is the Drive's as it is now, with the user's own file kept; nothing of what was here is lost: what
        // was not as the Drive has it now went to the Trash, the edit made here included.
        var expected = new SortedDictionary<string, string?>(StringComparer.Ordinal)
        {
            ["2025/"] = null,
            ["a1.txt"] = "a1",
            ["a2.txt"] = "a2",
            ["a3.txt"] = "a3, edited on the web",
            ["a5.txt"] = "a5",
            ["a6.txt"] = "a6",
            ["mine.txt"] = "my own",
        };
        for (var i = 1; i <= 6; i++)
        {
            expected[$"2025/b{i}.txt"] = $"b{i}";
        }

        Assert.False(Directory.Exists(part));
        Assert.Equal(expected, Tree(Path.Combine(into, "Archive")));
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["a2.txt"] = "a2, edited here", ["a3.txt"] = "a3", ["a4.txt"] = "a4" },
            Trashed());

        // Nothing is left to resume.
        Assert.Empty(Directory.GetFiles(_folder.Combine("records")));
        Assert.False(second.CanResume);
    }

    [Fact]
    public async Task A_folder_of_the_working_name_that_this_download_did_not_leave_is_still_refused_and_left_as_it_is()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        var c = _drive.File(top, "c.txt", "c");
        var other = _drive.Folder("root", "Other");
        _drive.File(other, "b.txt", "b");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var part = Path.Combine(into, "Archive.part");
        const string Refused = "There is already something called \"Archive.part\" in that folder";

        // Made by hand: no download's.
        Directory.CreateDirectory(part);
        await File.WriteAllTextAsync(Path.Combine(part, "a.txt"), "someone else's", Ct);
        Assert.StartsWith(Refused, (await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Archive", into, null, Ct))).Message, StringComparison.Ordinal);
        Assert.Equal("someone else's", await File.ReadAllTextAsync(Path.Combine(part, "a.txt"), Ct));
        Directory.Delete(part, recursive: true);

        // Left by this download, which did not all arrive.
        _drive.FailuresLeft[c] = int.MaxValue;
        await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Archive", into, null, Ct));
        Assert.Equal(["a.txt"], Directory.GetFiles(part).Select(Path.GetFileName));
        _drive.FailuresLeft.Clear();
        _drive.Asked.Clear();

        // Another Drive folder downloaded under the same name, and the same one by another account: not theirs.
        Assert.StartsWith(Refused, (await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(other, "Archive", into, null, Ct))).Message, StringComparison.Ordinal);
        Assert.StartsWith(Refused, (await Assert.ThrowsAsync<ServiceException>(() => Resumable("another account").RunAsync(top, "Archive", into, null, Ct))).Message, StringComparison.Ordinal);

        // Moved away and another folder of its name made in its place, with the same in it: not the folder it made.
        Directory.Move(part, Path.Combine(into, "aside"));
        Directory.CreateDirectory(part);
        File.Copy(Path.Combine(into, "aside", "a.txt"), Path.Combine(part, "a.txt"));
        Assert.StartsWith(Refused, (await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Archive", into, null, Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(_drive.Asked);
        Assert.Equal(["a.txt"], Directory.GetFiles(part).Select(Path.GetFileName));

        // Put back: its own again, and resumed.
        Directory.Delete(part, recursive: true);
        Directory.Move(Path.Combine(into, "aside"), part);
        await Resumable().RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal([c], _drive.Asked);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["a.txt"] = "a", ["c.txt"] = "c" }, Tree(Path.Combine(into, "Archive")));
    }

    [Fact]
    public async Task A_file_named_as_the_download_is_stopped_is_counted_and_recorded_and_kept_by_a_resume()
    {
        var top = _drive.Folder("root", "Archive");
        var a = _drive.File(top, "a.txt", "a");
        _drive.File(top, "b.txt", "b");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;

        // a's file has its name; the download is stopped before it has said so to whoever waits for it.
        var named = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.AfterContent = async (id, _) =>
        {
            if (id == a)
            {
                named.SetResult();
                await release.Task;
            }
        };
        _drive.BeforeDownload = (id, ct) => id == a ? Task.CompletedTask : release.Task.WaitAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var download = Resumable();
        var running = download.RunAsync(top, "Archive", into, null, stop.Token);
        await named.Task.WaitAsync(Ct);
        await stop.CancelAsync();
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        Assert.Equal("What had arrived is in \"Archive.part\", in the folder you chose. Resume, or a download of it into the same folder again, goes on from there.", download.StoppedNote);
        Assert.True(download.CanResume);

        // Resumed: a is kept, as the record knows it.
        _drive.AfterContent = null;
        _drive.BeforeDownload = null;
        _drive.Asked.Clear();
        var resumed = Resumable();
        await resumed.RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal(1, resumed.Kept);
        Assert.DoesNotContain(a, _drive.Asked);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["a.txt"] = "a", ["b.txt"] = "b" }, Tree(Path.Combine(into, "Archive")));
    }

    /// <summary>A first run of a download into "Downloads" in which the files named fail: it is left to resume.</summary>
    /// <summary>
    /// A record whose last line was cut short (the service stopped as it was written) is gone on from, and what the
    /// next run brings is written on lines of its own: the first of them was joined to the cut-short one, and the run
    /// after that did not know the file.
    /// </summary>
    [Fact]
    public async Task What_a_resumed_download_brings_is_recorded_apart_from_a_line_that_was_cut_short()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        var b = _drive.File(top, "b.txt", "b");
        var c = _drive.File(top, "c.txt", "c");
        var (into, _) = await FirstRunWithoutAsync(top, b, c);
        await File.AppendAllTextAsync(Assert.Single(Directory.GetFiles(_folder.Combine("records"))), "{\"P\":\"b.tx", Ct);

        // Taken up again: b.txt arrives, c.txt still does not.
        _drive.FailuresLeft[c] = int.MaxValue;
        await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Archive", into, null, Ct));
        _drive.FailuresLeft.Clear();
        _drive.Asked.Clear();

        // And again: only c.txt is asked for.
        await Resumable().RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal([c], _drive.Asked);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Archive/"] = null, ["Archive/a.txt"] = "a", ["Archive/b.txt"] = "b", ["Archive/c.txt"] = "c" }, Tree(into));
    }

    private async Task<(string Into, string Part)> FirstRunWithoutAsync(string top, params string[] failing)
    {
        foreach (var id in failing)
        {
            _drive.FailuresLeft[id] = int.MaxValue;
        }

        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var first = Resumable();
        await Assert.ThrowsAsync<ServiceException>(() => first.RunAsync(top, "Archive", into, null, Ct));
        Assert.True(first.CanResume);
        _drive.FailuresLeft.Clear();
        _drive.Asked.Clear();

        return (into, Path.Combine(into, "Archive.part"));
    }

    /// <summary>
    /// Review of the changes since 1.0.0-beta.3, finding 2: a copy of a folder as it was, taken up again with a plan
    /// that no longer had a file the first run brought (its name had become doubtful), sent that file to the Trash
    /// and ended as done. It goes only where the plan knows the folder whole; elsewhere it stays, and is said to.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_an_earlier_run_brought_that_the_plan_no_longer_has_goes_to_the_Trash_only_where_the_plan_is_whole(bool whole)
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        var b = _drive.File(top, "b.txt", "b");
        var items = await _drive.ListAsync(top, Ct);
        FolderDownload.Plan PlanOf(params string[] names)
        {
            var plan = new FolderDownload.Plan();
            plan.Files.AddRange(items.Where(i => names.Contains(i.Name)).Select(i => new FolderDownload.PlannedFile(i.Id, i.Name, i.Size ?? 0, RevisionId: i.RevisionId)));

            return plan;
        }

        // The first run brings a.txt, and b.txt fails.
        _drive.FailuresLeft[b] = int.MaxValue;
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var first = Resumable();
        await Assert.ThrowsAsync<ServiceException>(() => first.RunAsync("copy", _ => Task.FromResult(PlanOf("a.txt", "b.txt")), "Archive", into, null, Ct));
        Assert.True(first.CanResume);
        _drive.FailuresLeft.Clear();

        // Taken up again with a plan that has only b.txt.
        var again = PlanOf("b.txt");
        if (!whole)
        {
            again.NotWhole.Add(string.Empty);
        }

        var resumed = Resumable();
        await resumed.RunAsync("copy", _ => Task.FromResult(again), "Archive", into, null, Ct);

        var expected = new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["b.txt"] = "b" };
        if (!whole)
        {
            expected["a.txt"] = "a";
        }

        Assert.Equal(expected, Tree(Path.Combine(into, "Archive")));
        Assert.Equal(whole ? [] : ["a.txt"], resumed.LeftFromEarlier);
        Assert.Equal(whole ? ["a.txt"] : [], resumed.MovedToTrash);
        Assert.Equal(whole ? ["a.txt"] : [], Trashed().Keys);
    }

    [Fact]
    public async Task What_the_Drive_holds_back_on_a_resume_is_not_taken_for_removed_and_stays()
    {
        // Found by the review of 6 December (finding 10): the held file's copy here went to the Trash.
        var top = _drive.Folder("root", "Archive");
        var a = _drive.File(top, "a.txt", "a");
        var b = _drive.File(top, "b.txt", "b");
        var sub = _drive.Folder(top, "Sub");
        _drive.File(sub, "s.txt", "s");
        var (into, part) = await FirstRunWithoutAsync(top, b);

        // The Drive still lists the file and the folder, but cannot give them now.
        _drive.Hold(a);
        _drive.Hold(sub);
        var message = (await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Archive", into, null, Ct))).Message;
        Assert.Contains("cannot be read here", message, StringComparison.Ordinal);

        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Sub/"] = null, ["Sub/s.txt"] = "s", ["a.txt"] = "a", ["b.txt"] = "b" },
            Tree(part));
        Assert.Empty(Trashed());
    }

    [Fact]
    public async Task A_file_of_the_users_at_the_place_of_one_still_to_come_is_left_as_it_is_and_named()
    {
        // Found by the review of 6 December (finding 11): it went to the Trash, and the Drive's took its place.
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        var b = _drive.File(top, "b.txt", "b");
        var (into, part) = await FirstRunWithoutAsync(top, b);
        await File.WriteAllTextAsync(Path.Combine(part, "b.txt"), "my own b", Ct);

        var resumed = Resumable();
        var message = (await Assert.ThrowsAsync<ServiceException>(() => resumed.RunAsync(top, "Archive", into, null, Ct))).Message;
        Assert.Contains("b.txt", message, StringComparison.Ordinal);
        Assert.Contains("DA Drive did not bring", message, StringComparison.Ordinal);
        Assert.True(resumed.CanResume);
        Assert.Equal("my own b", await File.ReadAllTextAsync(Path.Combine(part, "b.txt"), Ct));
        Assert.Empty(Trashed());

        // Moved out of the way: the resume ends.
        File.Move(Path.Combine(part, "b.txt"), Path.Combine(into, "my b.txt"));
        await Resumable().RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["a.txt"] = "a", ["b.txt"] = "b" }, Tree(Path.Combine(into, "Archive")));
    }

    [Fact]
    public async Task What_a_resume_moves_to_the_Trash_is_looked_for_only_inside_the_downloads_folder()
    {
        // Found by the review of 6 December (finding 9): a link in place of a folder on the way led the Trash elsewhere.
        var top = _drive.Folder("root", "Archive");
        var sub = _drive.Folder(top, "Sub");
        _drive.File(sub, "s.txt", "s");
        _drive.File(top, "a.txt", "a");
        var b = _drive.File(top, "b.txt", "b");
        var (into, part) = await FirstRunWithoutAsync(top, b);

        // The folder goes from the Drive; here it is moved elsewhere, and a link to it left in its place.
        _drive.Remove(sub);
        var elsewhere = Directory.CreateDirectory(_folder.Combine("elsewhere")).FullName;
        Directory.Move(Path.Combine(part, "Sub"), Path.Combine(elsewhere, "Sub"));
        File.CreateSymbolicLink(Path.Combine(part, "Sub"), Path.Combine(elsewhere, "Sub"));

        await Resumable().RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal("s", await File.ReadAllTextAsync(Path.Combine(elsewhere, "Sub", "s.txt"), Ct));
        Assert.Empty(Trashed());
    }

    [Fact]
    public async Task The_record_of_a_download_whose_disk_is_away_at_the_start_is_kept_for_when_it_is_back()
    {
        // Found by the review of 6 December (finding 12): the record went, and the folder could not be resumed.
        var top = _drive.Folder("root", "Archive");
        var a = _drive.File(top, "a.txt", "a");
        var b = _drive.File(top, "b.txt", "b");
        var (into, part) = await FirstRunWithoutAsync(top, b);
        var records = _folder.Combine("records");

        // Away: the folder it was downloaded into is not there (a disk unplugged, a share not mounted yet).
        Directory.Move(into, into + " (away)");
        FolderDownloadRecord.ForgetGone(records);
        Directory.Move(into + " (away)", into);
        Assert.Single(Directory.GetFiles(records));

        var resumed = Resumable();
        await resumed.RunAsync(top, "Archive", into, null, Ct);
        Assert.Equal(1, resumed.Kept);
        Assert.DoesNotContain(a, _drive.Asked);

        // Gone from a folder that is there: nothing is left to resume, and the record goes.
        var other = _drive.Folder("root", "Other");
        var c = _drive.File(other, "c.txt", "c");
        _drive.File(other, "d.txt", "d");
        _drive.FailuresLeft[c] = int.MaxValue;
        await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(other, "Other", into, null, Ct));
        Assert.Single(Directory.GetFiles(records));
        Directory.Delete(Path.Combine(into, "Other.part"), recursive: true);
        FolderDownloadRecord.ForgetGone(records);
        Assert.Empty(Directory.GetFiles(records));
    }

    [Fact]
    public void A_resume_reads_split_lines_through_the_limit_and_the_final_line_without_a_newline()
    {
        var records = _folder.Combine("records");
        var working = Directory.CreateDirectory(_folder.Combine("Archive.part")).FullName;
        using (FolderDownloadRecord.Begin(records, "account", "folder", working))
        {
        }

        var path = Assert.Single(Directory.GetFiles(records));
        var end = "{\"D\":\"last\"}";
        File.AppendAllText(path,
            "{\"D\":\"first\"}".PadRight(FolderDownloadRecord.MostLineChars) + "\n"
            + "{\"D\":\"oversized\"}".PadRight(FolderDownloadRecord.MostLineChars + 1) + "\n"
            + string.Concat(Enumerable.Repeat("{\"D\":\"árvíz\"}\n", 1024)) + end);
        using (var resumed = FolderDownloadRecord.Resume(records, "account", "folder", working))
        {
            Assert.NotNull(resumed);
            Assert.Equal(["first", "last", "árvíz"], resumed.Folders.Order(StringComparer.Ordinal));
            resumed.Made("next");
        }

        Assert.EndsWith(end + "\n{\"D\":\"next\"}\n", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Reading_many_short_records_does_not_allocate_a_line_builder_per_entry()
    {
        var records = _folder.Combine("records");
        var working = Directory.CreateDirectory(_folder.Combine("Archive.part")).FullName;
        using (FolderDownloadRecord.Begin(records, "account", "folder", working))
        {
        }

        var path = Assert.Single(Directory.GetFiles(records));
        File.AppendAllText(path, string.Concat(Enumerable.Repeat("{\"D\":\"d\"}".PadRight(200) + "\n", 10_000)));
        var before = GC.GetAllocatedBytesForCurrentThread();
        using var resumed = FolderDownloadRecord.Resume(records, "account", "folder", working);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotNull(resumed);
        Assert.Equal(["d"], resumed.Folders);
        Assert.True(allocated < 8 * 1024 * 1024, $"reading the record allocated {allocated:N0} bytes");
    }

    /// <summary>
    /// A record damaged on the disk into one line without end is not read whole into memory before it is looked at:
    /// a line longer than any DA Drive writes is read past. As a header it is not a record to resume (the folder is
    /// then left alone, as one with no record is, and nothing in it is written over); among the lines it is left out
    /// and the rest is still read. (Review of 12 December, finding 7.)
    /// </summary>
    [Fact]
    public void A_record_with_a_line_longer_than_any_that_is_written_is_read_past_not_read_whole()
    {
        var records = Directory.CreateDirectory(_folder.Combine("records damaged")).FullName;
        var working = Directory.CreateDirectory(_folder.Combine("Archive.part")).FullName;
        using (var begun = FolderDownloadRecord.Begin(records, "account", "folder", working))
        {
            begun.Made("Sub");
            begun.Arrived("Sub/a.txt", "file", "revision", new string('a', 40), 5);
        }

        var path = Assert.Single(Directory.GetFiles(records));
        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);

        // A line of damage between the others: left out, the others read.
        File.WriteAllText(path, string.Join('\n', [lines[0], new string('x', FolderDownloadRecord.MostLineChars * 4), lines[1], lines[2]]) + "\n");
        using (var resumed = FolderDownloadRecord.Resume(records, "account", "folder", working))
        {
            Assert.NotNull(resumed);
            Assert.Equal(["Sub/a.txt"], resumed.Files.Keys);
            Assert.Equal(["Sub"], resumed.Folders);
        }

        // The whole record one line without end: not a record, and not thrown at; left where it is for a look by hand.
        File.WriteAllText(path, new string('x', 8 * 1024 * 1024));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(FolderDownloadRecord.CanResume(records, "account", "folder", working));
        Assert.Null(FolderDownloadRecord.Resume(records, "account", "folder", working));
        FolderDownloadRecord.ForgetGone(records);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 4 * 1024 * 1024, "the endless line was read into memory");
        Assert.Equal(8 * 1024 * 1024, new FileInfo(path).Length);
    }

    [Fact]
    public async Task A_second_download_of_a_folder_into_the_same_place_does_not_run_beside_the_first()
    {
        var top = _drive.Folder("root", "Archive");
        _drive.File(top, "a.txt", "a");
        var into = Directory.CreateDirectory(_folder.Combine("Downloads")).FullName;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.BeforeDownload = (_, ct) => release.Task.WaitAsync(ct);

        var first = Resumable().RunAsync(top, "Archive", into, null, Ct);
        await WaitUntilAsync(() => !_drive.Asked.IsEmpty);
        Assert.Contains("under way already", (await Assert.ThrowsAsync<ServiceException>(() => Resumable().RunAsync(top, "Archive", into, null, Ct))).Message, StringComparison.Ordinal);

        release.SetResult();
        await first;
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["a.txt"] = "a" }, Tree(Path.Combine(into, "Archive")));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    [Fact]
    public void The_working_name_is_a_name_a_disk_takes_however_long_the_folders_own_is()
    {
        Assert.Equal("Photos.part", FolderDownload.WorkingName("Photos"));

        // 255 bytes already, in characters of one, three and four bytes: the folder's name gives way, by whole characters.
        foreach (var name in new[] { new string('a', 255), string.Concat(Enumerable.Repeat("写", 85)), string.Concat(Enumerable.Repeat("😀", 63)) + "abc" })
        {
            var working = FolderDownload.WorkingName(name);
            Assert.EndsWith(".part", working, StringComparison.Ordinal);
            Assert.InRange(Encoding.UTF8.GetByteCount(working), 248, 255);
            Assert.StartsWith(working[..^5], name, StringComparison.Ordinal);
            Assert.Equal(working, new UTF8Encoding(false, true).GetString(new UTF8Encoding(false, true).GetBytes(working)));
        }
    }

    /// <summary>A Drive that holds what the test puts on it, and fails where the test says.</summary>
    private sealed class Drive : IDriveBrowser
    {
        private readonly ConcurrentDictionary<string, List<DriveItem>> _folders = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (string Name, string Content)> _files = new(StringComparer.Ordinal);
        private int _next;
        private int _listed;

        /// <summary>The files asked for, in the order they were, one entry for each time.</summary>
        public ConcurrentQueue<string> Asked { get; } = [];

        private int _ended;

        /// <summary>How many downloads have returned, whichever way.</summary>
        public int Ended => Volatile.Read(ref _ended);

        /// <summary>Where each file asked for is to be written.</summary>
        public ConcurrentDictionary<string, string> WrittenTo { get; } = new(StringComparer.Ordinal);

        /// <summary>How many more times the download of a file fails, as a request does that did not reach Proton.</summary>
        public ConcurrentDictionary<string, int> FailuresLeft { get; } = new(StringComparer.Ordinal);

        public Func<string, CancellationToken, Task>? BeforeDownload { get; set; }

        /// <summary>What the Drive says a file is (a Proton Doc or Sheet: its kind); null for an ordinary file.</summary>
        public Func<string, CancellationToken, Task<string?>>? KindOf { get; set; }

        public Task<string?> DocumentKindAsync(string id, CancellationToken cancellationToken) =>
            KindOf?.Invoke(id, cancellationToken) ?? Task.FromResult<string?>(null);

        /// <summary>Runs once all of a file's content has come and been said to have, before the download ends: the disk taking its time.</summary>
        public Func<string, CancellationToken, Task>? AfterContent { get; set; }

        public Func<string, Task>? BeforeList { get; set; }

        public int Listed => Volatile.Read(ref _listed);

        public int ListedBeforeTheFirstDownload { get; private set; } = -1;

        public string? NameOf(string id) => _files.TryGetValue(id, out var file) ? file.Name : null;

        public string Folder(string parentId, string name)
        {
            var id = $"folder-{Interlocked.Increment(ref _next)}";
            _folders[id] = [];
            if (_folders.TryGetValue(parentId, out var siblings))
            {
                siblings.Add(new DriveItem(id, parentId, name, true, null, null));
            }

            return id;
        }

        public string File(string parentId, string name, string content)
        {
            var id = $"file-{Interlocked.Increment(ref _next)}";
            _files[id] = (name, content);
            _folders[parentId].Add(new DriveItem(id, parentId, name, false, Encoding.UTF8.GetByteCount(content), new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc), RevisionId: $"revision-{Interlocked.Increment(ref _next)}"));

            return id;
        }

        /// <summary>A new version of a file, as an edit on the web makes.</summary>
        public void Edit(string id, string content)
        {
            var name = _files[id].Name;
            _files[id] = (name, content);
            foreach (var items in _folders.Values)
            {
                var at = items.FindIndex(i => i.Id == id);
                if (at >= 0)
                {
                    items[at] = items[at] with { Size = Encoding.UTF8.GetByteCount(content), RevisionId = $"revision-{Interlocked.Increment(ref _next)}" };
                }
            }
        }

        /// <summary>A file taken off the Drive (to its trash).</summary>
        public void Remove(string id)
        {
            foreach (var items in _folders.Values)
            {
                items.RemoveAll(i => i.Id == id);
            }
        }

        /// <summary>An item the Drive still lists, but cannot give (its signature fails, say): held back.</summary>
        public void Hold(string id)
        {
            foreach (var items in _folders.Values)
            {
                var at = items.FindIndex(i => i.Id == id);
                if (at >= 0)
                {
                    items[at] = items[at] with { Held = true };
                }
            }
        }

        public void Add(string parentId, DriveItem item) => _folders[parentId].Add(item);

        public async Task<IReadOnlyList<DriveItem>> ListAsync(string folderId, CancellationToken cancellationToken)
        {
            if (BeforeList is { } before)
            {
                await before(folderId).WaitAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _listed);

            return [.. _folders[folderId]];
        }

        public async Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? named = null)
        {
            try
            {
                if (ListedBeforeTheFirstDownload < 0)
                {
                    ListedBeforeTheFirstDownload = Listed;
                }

                WrittenTo[id] = localFilePath;
                Asked.Enqueue(id);
                if (BeforeDownload is { } before)
                {
                    await before(id, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (FailuresLeft.TryGetValue(id, out var left) && left > 0)
                {
                    FailuresLeft[id] = left == int.MaxValue ? left : left - 1;

                    throw new HttpRequestException("no route to host");
                }

                progress?.Report(0.5);

                // As the real one does: only ever a new file, and all of it or none.
                using (var file = new FileStream(localFilePath, FileMode.CreateNew, FileAccess.Write))
                {
                    file.Write(Encoding.UTF8.GetBytes(_files[id].Content));
                }

#pragma warning disable CA5350 // The Drive's own checksum.
                named?.Invoke(Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(_files[id].Content))));
#pragma warning restore CA5350

                progress?.Report(1);

                // Asynchronous after the content, not before it: the content comes the moment it is asked for, without
                // waiting for a turn of the thread pool, which on a lab machine whose CPUs were all busy came only after
                // a test's two-second limit had passed.
                await Task.Yield();
                if (AfterContent is { } after)
                {
                    await after(id, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                }

#pragma warning disable CA5350 // The Drive's own checksum.
                return Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(_files[id].Content)));
#pragma warning restore CA5350
            }
            finally
            {
                // Returned, however: what a stuck download does once its disk answers has happened by then.
                Interlocked.Increment(ref _ended);
            }
        }

        public Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> AncestryAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RenameAsync(string id, string newName, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MoveAsync(string id, string newParentId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task TrashAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task UploadAsync(string localFilePath, string parentId, IProgress<double>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
