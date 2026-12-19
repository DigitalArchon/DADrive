// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using DADrive.Core.Sync;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;

namespace DADrive.Core.Tests;

/// <summary>
/// The layer that takes a file found here for the Drive's file of its name in its place, on its own, with the engine's
/// timing out of it: what a folder's listing and the watcher's side pass on.
/// </summary>
public sealed class LateAdoptionTests : IDisposable
{
    private readonly TestFolder _folder = new();

    /// <summary>What the files here held when last synced (their content records), for the layer made by SetupWith.</summary>
    private Func<long, DADrive.Core.Integrity.ContentRecord?>? _recordOf;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    /// <summary>
    /// Live (2026-12-05): the engine read a folder just made while a copy was writing into it, and a file judged half
    /// written went on without the Drive file's content version; the time the copy gave it a moment later made it a
    /// changed file, kept twice. A file whose status changed a moment ago is judged once it has been left alone, and
    /// listed then, never left out (left out in the place of a synced file, the engine took that one for removed).
    /// </summary>
    [Fact]
    public async Task A_file_being_written_when_its_folder_is_listed_is_judged_once_it_is_left_alone()
    {
        var content = RandomNumberGenerator.GetBytes(40_000);
        var path = _folder.Combine("a.txt");
        await File.WriteAllBytesAsync(path, content.AsMemory(0, 20_000), Ct);
        var (late, listing, _) = Setup(("a.txt", content, "r1", "rev1"));
        using var _late = late;
        // Judged while it is half written: the copy finishes then, and the file has just changed. Looked at again, it
        // has been left alone. Told by the file itself, not by how many times the clock is read, and independent of
        // how long a busy machine pauses the test.
        var before = DateTime.UtcNow.AddDays(-1);
        late.UtcNow = () =>
        {
            if (new FileInfo(path).Length < content.Length)
            {
                File.WriteAllBytes(path, content);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5));

                return before;
            }

            return DateTime.UtcNow + LateAdoption.SettleFor;
        };
        var entry = Assert.Single(await ListAsync(listing).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(("a.txt", Adoption.VersionOf("r1", "rev1"), (long)content.Length), (entry.Name, entry.ContentVersionHint, entry.Size));
        Assert.Equal(File.GetLastWriteTimeUtc(path), entry.LastWriteTimeUtc);
    }

    [Fact]
    public async Task A_file_left_alone_since_it_was_made_is_taken_for_the_Drives_in_the_listing_itself_and_one_that_differs_is_not()
    {
        var same = RandomNumberGenerator.GetBytes(30_000);
        var other = RandomNumberGenerator.GetBytes(30_000);
        await File.WriteAllBytesAsync(_folder.Combine("same.bin"), same, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("other.bin"), other, Ct);
        await Task.Delay(LateAdoption.SettleFor + TimeSpan.FromMilliseconds(300), Ct);
        var (late, listing, told) = Setup(("same.bin", same, "r1", "rev1"), ("other.bin", RandomNumberGenerator.GetBytes(30_000), "r2", "rev2"));
        using var _ = late;

        var listed = (await ListAsync(listing)).ToDictionary(e => e.Name);
        Assert.Equal(Adoption.VersionOf("r1", "rev1"), listed["same.bin"].ContentVersionHint);
        Assert.Equal(0, listed["other.bin"].ContentVersionHint);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        Assert.Empty(told);
    }

    /// <summary>
    /// Live (2026-12-05): a copy made a folder and a file in it at once; the watcher found the file in the new folder and
    /// told of it only as changed, as it was written on, and the engine took it in from that as a file of its own, kept
    /// twice. A file never seen before is judged when first told of as changed too; one seen before goes on at once.
    /// </summary>
    [Fact]
    public async Task A_file_never_seen_before_first_told_of_as_changed_is_judged_as_a_new_file_is()
    {
        var content = RandomNumberGenerator.GetBytes(30_000);
        await File.WriteAllBytesAsync(_folder.Combine("found.bin"), content, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("known.bin"), content, Ct);
        var known = Stat("known.bin").Id;
        var watcher = new Watcher();
        var (late, _, told, _) = SetupWith(watcher, id => id == known, null, null, ("found.bin", content, "r1", "rev1"), ("known.bin", content, "r2", "rev2"));
        using var _ = late;

        watcher.Tell(Changed("found.bin"), Changed("known.bin"));
        await WaitAsync(() => told.Count == 2, "both passed on");

        // The one seen before at once, as it is; the other once left alone, as the Drive's.
        Assert.Equal(("known.bin", 0L), (told[0].Name, told[0].ContentVersionHint));
        Assert.Equal(("found.bin", Adoption.VersionOf("r1", "rev1")), (told[1].Name, told[1].ContentVersionHint));
    }

    /// <summary>
    /// Review of 2026-12-05: a comparison that could not be made (the disk failed to read the file just then) was kept as
    /// "not the same" under the file's ID, size and time, and so was one made against a version of the Drive's file since
    /// replaced. Both are made again: the first once the file can be read, the second against the new version.
    /// </summary>
    [Fact]
    public async Task A_comparison_that_could_not_be_made_is_made_again_and_so_is_one_against_an_earlier_version_on_the_Drive()
    {
        var content = RandomNumberGenerator.GetBytes(30_000);
        var unreadable = _folder.Combine("unreadable.bin");
        var replaced = _folder.Combine("replaced.bin");
        await File.WriteAllBytesAsync(unreadable, content, Ct);
        await File.WriteAllBytesAsync(replaced, content, Ct);
        await Task.Delay(LateAdoption.SettleFor + TimeSpan.FromMilliseconds(300), Ct);
        var diskFails = true;
        var (late, listing, _, drive) = SetupWith(
            new Watcher(),
            null,
            TimeSpan.Zero,
            null,
            path => diskFails && path == unreadable ? new ContentReading(ReadOutcome.Unreadable, default, null) : ContentReader.Read(path, ReadRate.Unlimited, Ct),
            ("unreadable.bin", content, "r1", "rev1"),
            ("replaced.bin", RandomNumberGenerator.GetBytes(30_000), "r2", "rev1"));
        using var _ = late;

        var first = (await ListAsync(listing)).ToDictionary(e => e.Name);
        Assert.Equal(0, first["unreadable.bin"].ContentVersionHint);
        Assert.Equal(0, first["replaced.bin"].ContentVersionHint);

        // The disk reads the file again; the Drive's other file has a new version, the same as the one here.
        diskFails = false;
        drive.Children[1] = DriveFile("replaced.bin", content, "r2", "rev2");

        var second = (await ListAsync(listing)).ToDictionary(e => e.Name);
        Assert.Equal(Adoption.VersionOf("r1", "rev1"), second["unreadable.bin"].ContentVersionHint);
        Assert.Equal(Adoption.VersionOf("r2", "rev2"), second["replaced.bin"].ContentVersionHint);
    }

    /// <summary>
    /// A comparison that catches the file changing as it is read says nothing of the file: a copy gives a file its time
    /// after its content, and on a busy computer that can come just as the file is read. Such a file was passed on as
    /// "not the same", and kept twice, though it was the Drive's (LateSeedingTests, twice on loaded machines, 15
    /// December 2026). It is compared again; one that is compared to the end and differs goes on as it is, as before.
    /// </summary>
    [Fact]
    public async Task A_new_file_caught_changing_as_it_was_compared_is_compared_again_and_taken_for_the_Drives()
    {
        var content = RandomNumberGenerator.GetBytes(30_000);
        var caught = _folder.Combine("caught.bin");
        await File.WriteAllBytesAsync(caught, content, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("differs.bin"), RandomNumberGenerator.GetBytes(30_000), Ct);
        var reads = 0;
        var watcher = new Watcher();
        var (late, _, told, _) = SetupWith(
            watcher,
            null,
            null,
            null,
            path => path == caught && Interlocked.Increment(ref reads) == 1
                ? ContentReader.Read(path, ReadRate.Unlimited, Ct) with { Outcome = ReadOutcome.Changed, Hashes = null }
                : ContentReader.Read(path, ReadRate.Unlimited, Ct),
            ("caught.bin", content, "r1", "rev1"),
            ("differs.bin", content, "r2", "rev1"));
        using var _ = late;

        watcher.Tell(Created("caught.bin"), Created("differs.bin"));
        await WaitAsync(() => { lock (told) { return told.Count == 2; } }, "both passed on");

        // The one that differs first, as it is; the other after its second comparison, as the Drive's.
        Assert.Equal(("differs.bin", 0L), (told[0].Name, told[0].ContentVersionHint));
        Assert.Equal(("caught.bin", Adoption.VersionOf("r1", "rev1")), (told[1].Name, told[1].ContentVersionHint));
        Assert.Equal(2, Volatile.Read(ref reads));
    }

    /// <summary>
    /// Full lab run of 17 December (LateSeedingTests on p330-cachyos): the watcher's word that a copy had written the
    /// rest of a file, and given it its time, was still queued when the file's moment came; judged by the last word
    /// passed on (its making), the file was compared before the copy was done, and passed on with the size and time it
    /// had been made with. The time given a moment later made it a changed file, kept twice. What decides is the file's
    /// own change time, which every write and every time given moves: the file is passed on once that has been left
    /// alone for a moment, with its size and time as they are then.
    /// </summary>
    [Fact]
    public async Task A_file_whose_later_writes_the_watcher_has_not_told_of_yet_is_judged_once_it_is_left_alone()
    {
        var content = RandomNumberGenerator.GetBytes(40_000);
        var path = _folder.Combine("copy.bin");
        await File.WriteAllBytesAsync(path, content[..10_000], Ct);
        var watcher = new Watcher();
        var (late, _, told, _) = SetupWith(watcher, null, null, null, ("copy.bin", content, "r1", "rev1"));
        using var _ = late;

        // Made, told of; the rest written and, a moment later (within the moment it is to be left alone for), given its
        // time: neither told. Judged by the word passed on, it was judged before the time was given, with the size it was
        // made with.
        watcher.Tell(Created("copy.bin"));
        await File.WriteAllBytesAsync(path, content, Ct);
        await Task.Delay(LateAdoption.SettleFor * 0.6, Ct);
        var time = DateTime.UtcNow.AddHours(-5);
        Assert.False(Told(told, "copy.bin"), "passed on while the copy was writing it");
        File.SetLastWriteTimeUtc(path, time);

        await WaitAsync(() => Told(told, "copy.bin"), "passed on");
        EventLogEntry<long> entry;
        lock (told)
        {
            entry = told.Single(e => e.Name == "copy.bin");
        }

        Assert.Equal((Adoption.VersionOf("r1", "rev1"), (long?)content.Length, time), (entry.ContentVersionHint, entry.Size, entry.LastWriteTimeUtc));
    }

    /// <summary>Review of 2026-12-05: a folder whose name begins with two dots ("..archive") is inside the sync folder.</summary>
    [Fact]
    public async Task A_file_in_a_folder_whose_name_begins_with_two_dots_is_judged_and_one_outside_the_sync_folder_is_not()
    {
        var content = RandomNumberGenerator.GetBytes(20_000);
        var archive = Directory.CreateDirectory(_folder.Combine("..archive")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(archive, "notes.txt"), content, Ct);
        await Task.Delay(LateAdoption.SettleFor + TimeSpan.FromMilliseconds(300), Ct);
        var (late, _, _, drive) = SetupWith(new Watcher(), null, null, null, ("notes.txt", content, "r1", "rev1"));
        using var _ = late;
        drive.Children.Add(NodeInfo<string>.Directory().WithId("f1").WithParentId("root").WithName("..archive"));
        var stat = LinuxFs.Describe(LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, Path.Combine(archive, "notes.txt")));
        var here = new Scripted<long>
        {
            Children = [NodeInfo<long>.File().WithId(stat.Id).WithParentId(2).WithName("notes.txt").WithSize(stat.Size).WithLastWriteTimeUtc(stat.LastWriteTimeUtc)],
        };
        var listing = late.OverHere(new Files(here)).CreateClassicClient();

        async Task<long> HintIn(string folder)
        {
            await foreach (var entry in listing.EnumerateAsync(NodeInfo<long>.Directory().WithId(2).WithPath(folder), Ct))
            {
                return entry.ContentVersionHint;
            }

            throw new InvalidOperationException("nothing listed");
        }

        Assert.Equal(Adoption.VersionOf("r1", "rev1"), await HintIn(archive));
        Assert.Equal(0, await HintIn(Path.Combine(_folder.Path, "..", "elsewhere")));
    }

    /// <summary>
    /// Review of 2026-12-05: a new file written on every second never reached the limit on how long it is kept back
    /// (only one left alone was looked at). Kept back for the limit, it is passed on, written on still.
    /// </summary>
    [Fact]
    public async Task A_new_file_written_on_without_pause_is_passed_on_once_kept_back_for_the_limit()
    {
        var path = _folder.Combine("export.bin");
        await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(1_000), Ct);
        var watcher = new Watcher();
        var limit = TimeSpan.FromSeconds(3);
        var (late, _, told, _) = SetupWith(watcher, null, null, limit, ("export.bin", RandomNumberGenerator.GetBytes(1_000_000), "r1", "rev1"));
        using var _ = late;

        watcher.Tell(Created("export.bin"));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!Told(told, "export.bin"))
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < limit + TimeSpan.FromSeconds(5), "not passed on while written on");
            await File.AppendAllTextAsync(path, "more", Ct);
            watcher.Tell(Changed("export.bin"));
            await Task.Delay(TimeSpan.FromMilliseconds(250), Ct);
        }

        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) >= limit - TimeSpan.FromMilliseconds(500), "passed on before the limit");
    }

    /// <summary>
    /// Review of 2026-12-05: looking up the Drive's file of a new file's name was waited for in line, and held up every
    /// change behind it, of any file; and while the file was on its way to the engine, nothing said so to the guard of
    /// folder removals. The lookup goes on beside, a change of another file goes on at once, and the folder of the file
    /// is said to hold a change until the file has been passed on.
    /// </summary>
    [Fact]
    public async Task A_slow_lookup_on_the_Drive_holds_up_no_other_change_and_its_file_counts_as_held_in_its_folder()
    {
        var content = RandomNumberGenerator.GetBytes(20_000);
        var sub = Directory.CreateDirectory(_folder.Combine("sub")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(sub, "new.bin"), content, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("known.bin"), content, Ct);
        var known = Stat("known.bin").Id;
        var watcher = new Watcher();
        var (late, _, told, drive) = SetupWith(watcher, id => id == known, null, null, ("sub", [], "f1", string.Empty), ("new.bin", content, "r1", "rev1"));
        using var _ = late;
        drive.Children[0] = NodeInfo<string>.Directory().WithId("f1").WithParentId("root").WithName("sub");
        drive.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        watcher.Tell(Created(Path.Combine("sub", "new.bin")));
        watcher.Tell(Changed("known.bin"));
        await WaitAsync(() => Told(told, "known.bin"), "the other change passed on");
        Assert.False(Told(told, "new.bin"));
        Assert.True(late.HoldsChangesIn(sub));
        Assert.True(late.HoldsChangesIn(_folder.Path));
        Assert.False(late.HoldsChangesIn(_folder.Combine("other")));

        drive.Gate.SetResult();
        await WaitAsync(() => Told(told, "new.bin"), "the new file passed on");
        Assert.Equal(Adoption.VersionOf("r1", "rev1"), told.Single(e => e.Name == "new.bin").ContentVersionHint);
        Assert.False(late.HoldsChangesIn(sub));
    }

    /// <summary>
    /// Found by a full run that stopped (2026-12-19): the service asks whether changes are kept back holding its own lock,
    /// for a folder's status, and a listing of the Drive started for a new file takes that lock in its first steps (the
    /// records gate and the guards). Started holding this one's lock, while the asker waited for this one's, the two
    /// waited on each other for good, and the app's status with them.
    /// </summary>
    [Fact]
    public async Task Whether_changes_are_kept_back_is_told_at_once_while_a_listing_waits_for_the_lock_the_asker_holds()
    {
        var content = RandomNumberGenerator.GetBytes(20_000);
        await File.WriteAllBytesAsync(_folder.Combine("new.bin"), content, Ct);
        var watcher = new Watcher();
        var (late, _, told, drive) = SetupWith(watcher, null, null, null, ("new.bin", content, "r1", "rev1"));
        using var _ = late;
        // The service's lock, held by the asker: the listing's first steps wait for it, as Proton's client's do.
        using var serviceLock = new SemaphoreSlim(1, 1);
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.Starting = () =>
        {
            listing.TrySetResult();
            serviceLock.Wait(Ct);
            serviceLock.Release();
        };

        bool answered;
        bool kept;
        await serviceLock.WaitAsync(Ct);
        try
        {
            watcher.Tell(Created("new.bin"));
            await listing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            var asked = Task.Run(late.HoldsChangesBack, Ct);
            answered = await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Ct)) == asked;
            kept = answered && await asked;
        }
        finally
        {
            serviceLock.Release();
        }

        Assert.True(answered, "told whether changes are kept back, holding the lock the listing waits for");
        Assert.True(kept, "the new file kept back meanwhile");
        await WaitAsync(() => Told(told, "new.bin"), "the new file passed on");
        await WaitAsync(() => !late.HoldsChangesBack(), "nothing kept back once it is passed on");
    }

    /// <summary>
    /// Review of 2026-12-05: what queued up while the engine took what was passed on had no bound. Beyond it, what comes
    /// is let go of, and the engine told to read the whole folder again, once.
    /// </summary>
    [Fact]
    public async Task Changes_that_come_faster_than_they_can_be_passed_on_end_in_one_reading_of_the_whole_folder()
    {
        await File.WriteAllBytesAsync(_folder.Combine("a.bin"), [1, 2, 3], Ct);
        var a = Stat("a.bin").Id;
        var watcher = new Watcher();
        var (late, _, told, _) = SetupWith(watcher, _ => true, null, null);
        using var _ = late;
        var taking = new ManualResetEventSlim();
        watcher.Taking = taking;

        for (var i = 0; i < 12_000; i++)
        {
            watcher.Tell(Changed("a.bin"));
        }

        taking.Set();
        await WaitAsync(() => told.Any(e => e.ChangeType == EventLogChangeType.Skipped), "the folder read again");
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        lock (told)
        {
            Assert.Single(told, e => e.ChangeType == EventLogChangeType.Skipped);
            Assert.True(told.Count(e => e.Id == a) < 12_000, "nothing let go of");
            Assert.Equal(EventLogChangeType.Skipped, told[^1].ChangeType);
        }
    }

    /// <summary>
    /// Live (2026-12-06), in an encrypted folder: a file in a folder a copy made is told of by the watcher and found by
    /// the engine's listing of the folder alike, and each way had it compared. Found the same one way, it is recorded as
    /// seen, and the other way took it for known to the engine and gave it no version: the engine kept it twice. It is
    /// compared once, and both ways give it the Drive's version.
    /// </summary>
    [Fact]
    public async Task A_file_told_of_by_the_watcher_and_found_by_a_listing_is_compared_once_and_given_the_Drives_version_both_ways()
    {
        var content = RandomNumberGenerator.GetBytes(30_000);
        await File.WriteAllBytesAsync(_folder.Combine("a.bin"), content, Ct);
        await Task.Delay(LateAdoption.SettleFor + TimeSpan.FromMilliseconds(300), Ct);
        var seen = new Witness();
        var reads = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new Watcher();
        var (late, listing, told, _) = SetupWith(
            watcher,
            null,
            null,
            null,
            path =>
            {
                Interlocked.Increment(ref reads);
                gate.Task.Wait(Ct);

                return ContentReader.Read(path, ReadRate.Unlimited, Ct);
            },
            seen,
            ("a.bin", content, "r1", "rev1"));
        using var _ = late;
        var version = Adoption.VersionOf("r1", "rev1");

        watcher.Tell(Created("a.bin"));
        await WaitAsync(() => Volatile.Read(ref reads) == 1, "the comparison begun");
        var listed = ListAsync(listing);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        gate.SetResult();

        var entry = Assert.Single(await listed);
        Assert.Equal(version, entry.ContentVersionHint);
        await WaitAsync(() => Told(told, "a.bin"), "the watcher's side passed on");
        Assert.Equal(version, told.Single().ContentVersionHint);
        Assert.Equal(1, Volatile.Read(ref reads));

        // Recorded as seen now; told of again as it is, and listed again: the Drive's version, not "known, nothing to give".
        Assert.True(seen.Has(Stat("a.bin").Id));
        watcher.Tell(Changed("a.bin"));
        await WaitAsync(() => told.Count == 2, "the change passed on");
        Assert.Equal(version, told[1].ContentVersionHint);
        Assert.Equal(version, Assert.Single(await ListAsync(listing)).ContentVersionHint);
        Assert.Equal(1, Volatile.Read(ref reads));
    }

    /// <summary>Records what it is told was seen whole, as the content record does; "known" is what it has, as it is.</summary>
    /// <summary>
    /// Review of 16484d0: a file moved here holding just what the Drive file the engine moves with it holds is a move and
    /// nothing more: no content version, nothing sent up again (each moved while DA Drive was not running, with no content
    /// record, went up again and came down again on the other computers). One holding other bytes still carries them with
    /// the move, over the file of its new name too.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_moved_here_is_compared_with_the_Drive_file_that_moves_with_it(bool same)
    {
        var bytes = "two"u8.ToArray();
        await File.WriteAllBytesAsync(_folder.Combine("other.txt"), bytes, Ct);
        var witness = new Witness();
        var (late, listing, _, _) = SetupWith(new Watcher(), null, null, null, null, witness,
            ("other.txt", "displaced"u8.ToArray(), "target", "rev1"), ("elsewhere.txt", same ? bytes : "one"u8.ToArray(), "source", "rev0"));
        using var lifetime = late;
        late.UtcNow = () => DateTime.UtcNow + LateAdoption.SettleFor;
        late.MappedLink = (_, _) => Task.FromResult<string?>("source");

        var moved = Assert.Single(await ListAsync(listing));
        Assert.Equal(!same, moved.ContentVersionHintForKnown);
        Assert.Equal(same, witness.Has(moved.Id));
    }

    /// <summary>
    /// Review of 16484d0: a file still where the engine had it, whose Drive file was moved on the Drive (by another
    /// computer while this one was not running), is not taken for one moved here: nothing is given to it, and the engine
    /// takes the Drive's move in as one. Under another name than the engine had, it was moved here.
    /// </summary>
    [Fact]
    public async Task A_file_still_where_the_engine_had_it_is_not_taken_for_one_moved_here()
    {
        await File.WriteAllBytesAsync(_folder.Combine("five.txt"), "five"u8.ToArray(), Ct);
        var (late, listing, _, _) = SetupWith(new Watcher(), null, null, null, null, new Witness(), ("moved-on-drive.txt", "other"u8.ToArray(), "link", "rev1"));
        using var lifetime = late;
        late.UtcNow = () => DateTime.UtcNow + LateAdoption.SettleFor;
        late.MappedLink = (_, _) => Task.FromResult<string?>("link");
        using var root = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.Path);
        var rootId = LinuxFs.Describe(root).Id;

        late.KnownPlace = (_, _) => Task.FromResult<(string Name, long FolderId)?>(("five.txt", rootId));
        var listed = Assert.Single(await ListAsync(listing));
        Assert.False(listed.ContentVersionHintForKnown);
        Assert.Equal(0, listed.ContentVersionHint);

        late.KnownPlace = (_, _) => Task.FromResult<(string Name, long FolderId)?>(("four.txt", rootId));
        Assert.True(Assert.Single(await ListAsync(listing)).ContentVersionHintForKnown);
    }

    [Fact]
    public async Task A_move_of_the_parent_waits_out_a_read_caught_changing_and_retries_the_edit_against_its_own_link()
    {
        await File.WriteAllBytesAsync(_folder.Combine("notes.txt"), "two"u8.ToArray(), Ct);
        var witness = new Witness();
        // Caught changing as it was read: that passes, so it is compared again. (One the disk cannot read at all is
        // left to the engine: SyncUnverifiableMoveTests.)
        var unreadable = true;
        var (late, listing, _, _) = SetupWith(new Watcher(), null, null, null,
            path => unreadable ? ContentReader.Read(path, ReadRate.Unlimited, Ct) with { Outcome = ReadOutcome.Changed, Hashes = null } : ContentReader.Read(path, ReadRate.Unlimited, Ct),
            witness, ("notes.txt", "two"u8.ToArray(), "target", "rev1"), ("elsewhere.txt", "old"u8.ToArray(), "source", "rev0"));
        using var lifetime = late;
        late.UtcNow = () => DateTime.UtcNow + LateAdoption.SettleFor;
        using var root = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.Path);
        var rootId = LinuxFs.Describe(root).Id;
        late.MappedLink = (_, _) => Task.FromResult<string?>("source");
        late.KnownPlace = (_, _) => Task.FromResult<(string Name, long FolderId)?>(("notes.txt", rootId));
        late.SyncedRevision = (_, _, _, _) => Task.FromResult<(string Id, string Revision)?>(("source", "rev0"));

        var waiting = Assert.Single(await ListAsync(listing));
        Assert.Equal(0, waiting.ContentVersionHint);
        Assert.Equal(["notes.txt"], late.Unverified);
        unreadable = false;
        var moved = Assert.Single(await ListAsync(listing));
        Assert.True(moved.ContentVersionHintForKnown);
        Assert.False(witness.Has(moved.Id));
        Assert.Empty(late.Unverified);
    }

    [Fact]
    public async Task A_file_the_disk_cannot_read_under_a_moved_link_goes_to_the_engine_as_changed_not_refused_for_good()
    {
        await File.WriteAllBytesAsync(_folder.Combine("notes.txt"), "two"u8.ToArray(), Ct);
        var (late, listing, _, _) = SetupWith(new Watcher(), null, null, null,
            _ => new ContentReading(ReadOutcome.Unreadable, default, null),
            new Witness(), ("elsewhere.txt", "two"u8.ToArray(), "source", "rev0"));
        using var lifetime = late;
        late.UtcNow = () => DateTime.UtcNow + LateAdoption.SettleFor;
        using var root = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.Path);
        var rootId = LinuxFs.Describe(root).Id;
        late.MappedLink = (_, _) => Task.FromResult<string?>("source");
        late.KnownPlace = (_, _) => Task.FromResult<(string Name, long FolderId)?>(("notes.txt", rootId));
        late.SyncedRevision = (_, _, _, _) => Task.FromResult<(string Id, string Revision)?>(("source", "rev0"));

        // Refused, the engine's listing of the whole folder failed again every minute, for good (review of f7db3f5). Left
        // as unchanged, an edit in it was called up to date (review of ec1169c): taken for changed, the engine tries to
        // send it, cannot read it and names it, the same version at every look.
        var listed = Assert.Single(await ListAsync(listing));
        Assert.True(listed.ContentVersionHintForKnown);
        Assert.NotEqual(0, listed.ContentVersionHint);
        Assert.Equal(listed.ContentVersionHint, Assert.Single(await ListAsync(listing)).ContentVersionHint);
    }

    private sealed class Witness : DADrive.Sync.Linux.FileSystem.Client.IContentWitness
    {
        private readonly ConcurrentDictionary<long, (long Size, DateTime Time)> _seen = new();

        public void Saw(long fileId, long size, DateTime lastWriteTimeUtc, DADrive.Sync.Linux.FileSystem.Client.ContentHashes hashes) => _seen[fileId] = (size, lastWriteTimeUtc);

        public bool Has(long id) => _seen.ContainsKey(id);

        public bool Knows(long id, long size, DateTime time) => _seen.TryGetValue(id, out var seen) && seen == (size, time);
    }

    private static bool Told(List<EventLogEntry<long>> told, string name)
    {
        lock (told)
        {
            return told.Any(e => e.Name == name);
        }
    }

    private static NodeInfo<string> DriveFile(string name, byte[] content, string id, string revision) =>
        NodeInfo<string>.File().WithId(id).WithParentId("root").WithName(name).WithRevisionId(revision).WithSize(content.Length)
            .WithSha1Digest(Convert.ToHexString(SHA1.HashData(content)));

    private EventLogEntry<long> Created(string relativePath) => Changed(relativePath) with { ChangeType = EventLogChangeType.CreatedOrMovedTo };

    private EventLogEntry<long> Changed(string name)
    {
        var stat = Stat(name);

        return new EventLogEntry<long>(EventLogChangeType.Changed)
        {
            Id = stat.Id,
            ParentId = 1,
            Name = Path.GetFileName(name),
            Path = name,
            Size = stat.Size,
            LastWriteTimeUtc = stat.LastWriteTimeUtc,
            Attributes = FileAttributes.Normal,
        };
    }

    private NodeStat Stat(string name)
    {
        using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.Combine(name));

        return LinuxFs.Describe(fd);
    }

    /// <summary>
    /// Live (1.0.0-rc.1): the original files copied into a folder while its first download ran wrote over files already
    /// downloaded, and each went up again as a new version. A synced file written over is compared, once left alone, with
    /// what it held when last synced: the same bytes are no edit, whatever the time (and the empty file a copy starts
    /// with is never passed on as one); other bytes of the same size are.
    /// </summary>
    [Fact]
    public async Task A_synced_file_written_over_with_what_it_held_is_no_edit_and_one_written_with_other_bytes_is()
    {
        var same = RandomNumberGenerator.GetBytes(50_000);
        var before = RandomNumberGenerator.GetBytes(50_000);
        await File.WriteAllBytesAsync(_folder.Combine("same.bin"), same, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("edited.bin"), before, Ct);
        var synced = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(_folder.Combine("same.bin"), synced);
        File.SetLastWriteTimeUtc(_folder.Combine("edited.bin"), synced);
        var records = new Dictionary<long, DADrive.Core.Integrity.ContentRecord>
        {
            [Stat("same.bin").Id] = new(same.Length, synced, SHA256.HashData(same), SHA1.HashData(same), synced, synced, Verified: true),
            [Stat("edited.bin").Id] = new(before.Length, synced, SHA256.HashData(before), SHA1.HashData(before), synced, synced, Verified: true),
        };
        _recordOf = id => records.TryGetValue(id, out var record) ? record : null;
        var watcher = new Watcher();
        var witness = new Witness();
        var (late, _, told, _) = SetupWith(watcher, records.ContainsKey, null, null, null, witness);
        using var _late = late;
        var reported = new System.Collections.Concurrent.ConcurrentBag<(string Path, bool Unchanged)>();
        late.Matched = (path, _, unchanged) => reported.Add((path, unchanged));

        // As cp writes over a file: emptied first (and told of so), then written, then given its time.
        foreach (var (name, content) in new[] { ("same.bin", same), ("edited.bin", RandomNumberGenerator.GetBytes(50_000)) })
        {
            var path = _folder.Combine(name);
            await using (var file = new FileStream(path, FileMode.Truncate, FileAccess.Write))
            {
                await file.FlushAsync(Ct);
                watcher.Tell(Changed(name));
                await file.WriteAsync(content, Ct);
            }

            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5));
            watcher.Tell(Changed(name));
        }

        await WaitAsync(() => Told(told, "same.bin") && Told(told, "edited.bin"), "both passed on");
        lock (told)
        {
            var sameTold = Assert.Single(told, e => e.Name == "same.bin");
            Assert.True(sameTold.ContentUnchanged);
            Assert.Equal(same.Length, sameTold.Size);
            var editedTold = Assert.Single(told, e => e.Name == "edited.bin");
            Assert.False(editedTold.ContentUnchanged);
            Assert.Equal(50_000, editedTold.Size);
        }

        // Shown as done, with nothing sent; the edited one is not.
        Assert.Equal([("same.bin", true)], reported.ToArray());

        // Recorded as it is now: known from here on.
        Assert.True(witness.Knows(Stat("same.bin").Id, same.Length, File.GetLastWriteTimeUtc(_folder.Combine("same.bin"))));
    }

    /// <summary>
    /// Live (1.0.0-rc.5, 2026-12-07): the originals copied in the Dolphin way (written beside, then moved over the file
    /// already downloaded) went up again as new versions: the engine takes a new file in a synced one's place for an edit of
    /// it. The removal and the new file are kept back together, and the new file compared with what the synced one held:
    /// the same bytes are told as unchanged; other bytes of the same size are not. The removal always goes on first.
    /// </summary>
    [Fact]
    public async Task A_synced_file_replaced_by_a_copy_of_what_it_held_is_no_edit_and_one_replaced_by_other_bytes_is()
    {
        var same = RandomNumberGenerator.GetBytes(50_000);
        var before = RandomNumberGenerator.GetBytes(50_000);
        await File.WriteAllBytesAsync(_folder.Combine("same.mp4"), same, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("other.mp4"), before, Ct);
        var synced = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(_folder.Combine("same.mp4"), synced);
        File.SetLastWriteTimeUtc(_folder.Combine("other.mp4"), synced);
        var records = new Dictionary<long, DADrive.Core.Integrity.ContentRecord>
        {
            [Stat("same.mp4").Id] = new(same.Length, synced, SHA256.HashData(same), SHA1.HashData(same), synced, synced, Verified: true),
            [Stat("other.mp4").Id] = new(before.Length, synced, SHA256.HashData(before), SHA1.HashData(before), synced, synced, Verified: true),
        };
        _recordOf = id => records.TryGetValue(id, out var record) ? record : null;
        var watcher = new Watcher();
        var witness = new Witness();
        var (late, _, told, _) = SetupWith(watcher, records.ContainsKey, null, null, null, witness);
        using var _late = late;
        var reported = new System.Collections.Concurrent.ConcurrentBag<(string Path, bool Unchanged)>();
        late.Matched = (path, _, unchanged) => reported.Add((path, unchanged));

        // As Dolphin copies over a file: written beside under another name, given its time, then moved into place. The
        // watcher tells of the synced file gone and the new one there, together.
        var gone = new Dictionary<string, long>();
        foreach (var (name, content) in new[] { ("same.mp4", same), ("other.mp4", RandomNumberGenerator.GetBytes(50_000)) })
        {
            var path = _folder.Combine(name);
            var removed = Changed(name) with { ChangeType = EventLogChangeType.DeletedOrMovedFrom };
            gone[name] = removed.Id;
            await File.WriteAllBytesAsync(path + ".part", content, Ct);
            File.SetLastWriteTimeUtc(path + ".part", synced.AddHours(-5));
            File.Move(path + ".part", path, overwrite: true);
            var put = Created(name);
            Assert.NotEqual(removed.Id, put.Id);
            watcher.Tell(removed, put);
        }

        bool BothOf(string name)
        {
            lock (told)
            {
                return told.Count(e => e.Name == name) == 2;
            }
        }

        await WaitAsync(() => BothOf("same.mp4") && BothOf("other.mp4"), "both pairs passed on");
        lock (told)
        {
            foreach (var name in new[] { "same.mp4", "other.mp4" })
            {
                var pair = told.Where(e => e.Name == name).ToList();
                Assert.Equal(EventLogChangeType.DeletedOrMovedFrom, pair[0].ChangeType);
                Assert.Equal(gone[name], pair[0].Id);
                Assert.Equal(EventLogChangeType.CreatedOrMovedTo, pair[1].ChangeType);
                Assert.Equal(Stat(name).Id, pair[1].Id);
                Assert.Equal(name == "same.mp4", pair[1].ContentUnchanged);
            }
        }

        // Shown as done, with nothing sent; the other one is not.
        Assert.Equal([("same.mp4", true)], reported.ToArray());

        // The new file recorded as it is now: known from here on.
        Assert.True(witness.Knows(Stat("same.mp4").Id, same.Length, File.GetLastWriteTimeUtc(_folder.Combine("same.mp4"))));
    }

    /// <summary>
    /// The engine's refusals to put the Drive's file in the place of one here found the same as it (a download it had in
    /// hand before it heard of the file) are no failures, even once the file is recorded; one in the place of a synced file
    /// that is not the Drive's is.
    /// </summary>
    [Fact]
    public async Task A_refusal_in_the_place_of_a_file_found_the_same_as_the_Drives_is_no_failure()
    {
        var same = RandomNumberGenerator.GetBytes(30_000);
        await File.WriteAllBytesAsync(_folder.Combine("same.bin"), same, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("synced.bin"), RandomNumberGenerator.GetBytes(10), Ct);
        await Task.Delay(LateAdoption.SettleFor + TimeSpan.FromMilliseconds(300), Ct);
        var witness = new Witness();
        var syncedStat = Stat("synced.bin");
        witness.Saw(syncedStat.Id, syncedStat.Size, syncedStat.LastWriteTimeUtc, new DADrive.Sync.Linux.FileSystem.Client.ContentHashes([], []));
        var (late, listing, _, _) = SetupWith(new Watcher(), null, null, null, null, witness, ("same.bin", same, "r1", "rev1"));
        using var _late = late;

        Assert.Equal(Adoption.VersionOf("r1", "rev1"), (await ListAsync(listing)).Single(e => e.Name == "same.bin").ContentVersionHint);
        await Task.Delay(LateAdoption.QuietFor, Ct);

        Assert.True(witness.Knows(Stat("same.bin").Id, same.Length, File.GetLastWriteTimeUtc(_folder.Combine("same.bin"))));
        Assert.True(late.IsWaiting("same.bin"));
        Assert.False(late.IsWaiting("synced.bin"));
    }

    [Fact]
    public async Task An_unavailable_mapping_cannot_certify_a_match_with_the_file_about_to_be_replaced()
    {
        var bytes = "two"u8.ToArray();
        await File.WriteAllBytesAsync(_folder.Combine("other.txt"), bytes, Ct);
        var witness = new Witness();
        var (late, listing, _, _) = SetupWith(new Watcher(), null, null, null, null, witness, ("other.txt", bytes, "target", "rev1"));
        using var lifetime = late;
        late.UtcNow = () => DateTime.UtcNow + LateAdoption.SettleFor;
        late.MappedLink = (_, _) => throw new TimeoutException();

        // Not told: passed on as it is and named as not yet compared, never certified as the Drive's (and never refused,
        // which stopped the listing of the whole folder: review of 8daf93c).
        var waiting = Assert.Single(await ListAsync(listing));
        Assert.Equal(0, waiting.ContentVersionHint);
        Assert.Equal(["other.txt"], late.Unverified);
        Assert.False(witness.Has(Stat("other.txt").Id));

        late.MappedLink = (_, _) => Task.FromResult<string?>("source");
        var moved = Assert.Single(await ListAsync(listing));
        Assert.True(moved.ContentVersionHintForKnown);
        Assert.NotEqual(Adoption.VersionOf("target", "rev1"), moved.ContentVersionHint);
        Assert.False(witness.Has(moved.Id));
        Assert.Empty(late.Unverified);
        Assert.Equal(moved.ContentVersionHint, Assert.Single(await ListAsync(listing)).ContentVersionHint);
    }

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30), $"Timed out waiting for: {what}");
            await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        }
    }

    private (LateAdoption Late, IFileSystemClient<long> Listing, List<EventLogEntry<long>> Told) Setup(params (string Name, byte[] Content, string Id, string Revision)[] onDrive)
    {
        var (late, listing, told, _) = SetupWith(new Watcher(), null, null, null, onDrive);

        return (late, listing, told);
    }

    private (LateAdoption Late, IFileSystemClient<long> Listing, List<EventLogEntry<long>> Told, Scripted<string> Drive) SetupWith(
        Watcher watcher, Func<long, bool>? seenBefore, TimeSpan? listingLifetime, TimeSpan? holdLimit, params (string Name, byte[] Content, string Id, string Revision)[] onDrive) =>
        SetupWith(watcher, seenBefore, listingLifetime, holdLimit, null, onDrive);

    private (LateAdoption Late, IFileSystemClient<long> Listing, List<EventLogEntry<long>> Told, Scripted<string> Drive) SetupWith(
        Watcher watcher, Func<long, bool>? seenBefore, TimeSpan? listingLifetime, TimeSpan? holdLimit, Func<string, ContentReading>? reader, params (string Name, byte[] Content, string Id, string Revision)[] onDrive) =>
        SetupWith(watcher, seenBefore, listingLifetime, holdLimit, reader, null, onDrive);

    private (LateAdoption Late, IFileSystemClient<long> Listing, List<EventLogEntry<long>> Told, Scripted<string> Drive) SetupWith(
        Watcher watcher, Func<long, bool>? seenBefore, TimeSpan? listingLifetime, TimeSpan? holdLimit, Func<string, ContentReading>? reader, Witness? witness, params (string Name, byte[] Content, string Id, string Revision)[] onDrive)
    {
        var drive = new Scripted<string>
        {
            Children = [.. onDrive.Select(f => DriveFile(f.Name, f.Content, f.Id, f.Revision))],
        };
        var late = new LateAdoption(() => drive, "root", _folder.Path, (id, size, time) => witness?.Knows(id, size, time) == true, witness, NullLogger.Instance, seenBefore: seenBefore ?? (id => witness?.Has(id) == true), recordOf: _recordOf)
        {
            ListingLifetime = listingLifetime ?? TimeSpan.FromSeconds(20),
            HoldLimit = holdLimit ?? LateAdoption.HoldAtMost,
            Reader = reader is null ? (path, cancellationToken) => ContentReader.Read(path, ReadRate.Unlimited, cancellationToken) : (path, _) => reader(path),
        };
        var here = new Scripted<long>
        {
            Children = [.. Directory.GetFiles(_folder.Path).Select(p =>
            {
                using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, p);
                var stat = LinuxFs.Describe(fd);

                return NodeInfo<long>.File().WithId(stat.Id).WithParentId(1).WithName(Path.GetFileName(p)).WithSize(stat.Size).WithLastWriteTimeUtc(stat.LastWriteTimeUtc);
            })],
        };

        var told = new List<EventLogEntry<long>>();
        var events = late.OverHere(watcher).Create();
        events.LogEntriesReceived += (_, args) =>
        {
            // The engine taking a while over what it is given (see Watcher.Taking).
            watcher.Taking?.Wait(TimeSpan.FromSeconds(30));
            lock (told)
            {
                told.AddRange(args.Entries);
            }
        };
        events.Enable(new Root(1, _folder.Path));

        return (late, late.OverHere(new Files(here)).CreateClassicClient(), told, drive);
    }

    private async Task<List<NodeInfo<long>>> ListAsync(IFileSystemClient<long> client)
    {
        var listed = new List<NodeInfo<long>>();
        await foreach (var entry in client.EnumerateAsync(NodeInfo<long>.Directory().WithId(1).WithPath(_folder.Path), Ct))
        {
            listed.Add(entry);
        }

        return listed;
    }

    private sealed record Root(long Id, string Path) : IRootDirectory<long>;

    /// <summary>A watcher that tells of what the test says, and of nothing itself.</summary>
    private sealed class Watcher : ILocalEventLogClientFactory, IRootableEventLogClient<long>
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

        /// <summary>Set: what is passed on is taken only once it is set (the engine busy meanwhile).</summary>
        public ManualResetEventSlim? Taking { get; set; }

        public void Tell(params EventLogEntry<long>[] entries) => LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries, null));

        public IRootableEventLogClient<long> Create() => this;

        public void Enable(IRootDirectory<long> rootDirectory)
        {
        }

        public void Disable()
        {
        }
    }

    private sealed class Files(IFileSystemClient<long> client) : ILocalFileSystemClientFactory
    {
        public IFileSystemClient<long> CreateClassicClient() => client;

        public IFileSystemClient<long> CreateOnDemandHydrationClient() => client;

        public IPhotoFileSystemClient<long> CreatePhotoClient() => throw new NotSupportedException();
    }

    /// <summary>One folder's listing as the test sets it (the same for every folder).</summary>
    private sealed class Scripted<TId>() : FileSystemClientDecoratorBase<TId>(DispatchProxy.Create<IFileSystemClient<TId>, NotScripted>())
        where TId : IEquatable<TId>
    {
        public List<NodeInfo<TId>> Children { get; init; } = [];

        /// <summary>Set: a listing answers only once it completes (a slow connection).</summary>
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>
        /// Set: run at the very start of a listing, by whoever starts it, before anything is awaited: Proton's client goes
        /// through the records gate and the guards in its first steps, and they take the service's lock.
        /// </summary>
        public Action? Starting { get; set; }

        public override async IAsyncEnumerable<NodeInfo<TId>> EnumerateAsync(NodeInfo<TId> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Starting?.Invoke();
            await Task.Yield();
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            foreach (var child in Children)
            {
                yield return child.Copy();
            }
        }

        /// <summary>An item by its ID, as the Drive answers: one it does not have is not found.</summary>
        public override Task<NodeInfo<TId>> GetInfoAsync(NodeInfo<TId> info, CancellationToken cancellationToken) =>
            Children.FirstOrDefault(child => EqualityComparer<TId>.Default.Equals(child.Id, info.Id)) is { } found
                ? Task.FromResult(found.Copy())
                : throw new FileSystemClientException<TId>("Not found", FileSystemErrorCode.ObjectNotFound, info.Id);
    }

    private class NotScripted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }
}
