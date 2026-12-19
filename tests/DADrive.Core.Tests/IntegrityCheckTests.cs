// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.Integrity;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// The background check on its own, on a folder of plain files: it must keep checking whatever it meets, and never
/// take a folder it cannot see properly as one whose files are gone.
/// </summary>
public sealed class IntegrityCheckTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly TestFolder _folder = new();
    private readonly ContentRecords _records = ContentRecords.Open(null, 1, NullLogger.Instance);
    private IntegrityCheck? _check;

    private string Root => _folder.Combine("Sync here");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_check is not null)
        {
            await _check.DisposeAsync();
        }

        foreach (var locked in Directory.EnumerateDirectories(_folder.Path, "*", SearchOption.AllDirectories))
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _folder.Dispose();
    }

    /// <summary>
    /// The owner, 2026-12-07: the monthly check should also be there on demand. Asked for, a pass starts at once (not after
    /// its start delay or its month), reads at full speed (not at its gentle rate), and does not wait for mains power; it
    /// finds a file damaged since, and says how far it has got.
    /// </summary>
    [Fact]
    public async Task A_record_kept_by_the_earlier_version_shows_its_last_pass_until_a_new_one_finishes()
    {
        // Found by the review of rc.10: records of the earlier format had no complete pass in them, and every card said
        // that no check had ever finished, for up to the month until the next pass.
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(new MemoryKeyring(), _folder.Combine("vault"), NullLogger.Instance, TestContext.Current.CancellationToken);
        var finished = new DateTime(2026, 12, 3, 9, 30, 0, DateTimeKind.Utc);
        var old = new byte[21];
        old[0] = 2;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(old.AsSpan(9), finished.Ticks);
        vault.Write(ContentRecords.ItemName(7), old);

        var records = ContentRecords.Open(vault, 7, NullLogger.Instance);
        Assert.Equal((finished, 0), records.LastWhole);
        Assert.Equal(finished, records.LastPassFinishedUtc);
    }

    /// <summary>
    /// Review of 01a6a8d, finding 9: a restore stopped part-way left a damaged file partly the Drive's copy, with a new
    /// time; the next pass took that for an edit and recorded what the file held then, and Restore was refused, the
    /// Drive's copy not matching the new record. A file held as damaged keeps its record; any other file changed since
    /// is recorded anew, as ever.
    /// </summary>
    [Fact]
    public async Task A_file_held_as_damaged_keeps_its_record_whatever_is_written_into_it_since()
    {
        Files("a", 2);
        var held = Path.Combine(Root, "a", "file 00.txt");
        var other = Path.Combine(Root, "a", "file 01.txt");
        var heldId = TestFolder.IdOf(held);
        _check = new IntegrityCheck(
            Root,
            _records,
            new IntegrityCheckOptions { StartDelay = TimeSpan.FromHours(1), Interval = TimeSpan.FromDays(30), Recheck = TimeSpan.FromHours(1), BytesPerSecond = 0, OnBattery = () => false },
            () => false,
            _ => { },
            NullLogger.Instance,
            rootId: TestFolder.IdOf(Root))
        {
            HeldAsDamaged = id => id == heldId,
        };
        _check.Start();
        _check.CheckNow();
        await UntilAsync(() => _records.Count == 2 && _records.LastPassFinishedUtc is not null && !_check.Checking, "the first pass");
        Assert.True(_records.TryGet(heldId, out var before));
        Assert.True(_records.TryGet(TestFolder.IdOf(other), out var otherBefore));

        await File.WriteAllTextAsync(held, "partly the Drive's copy, written since", Ct);
        await File.WriteAllTextAsync(other, "an edit, written since", Ct);
        var first = _records.LastPassFinishedUtc;
        _check.CheckNow();
        await UntilAsync(() => _records.LastPassFinishedUtc != first && !_check.Checking, "the second pass");

        Assert.True(_records.TryGet(heldId, out var after));
        Assert.Equal(before.Sha256, after.Sha256);
        Assert.Equal(before.Size, after.Size);
        Assert.True(_records.TryGet(TestFolder.IdOf(other), out var otherAfter));
        Assert.NotEqual(otherBefore.Sha256, otherAfter.Sha256);
    }

    [Fact]
    public async Task A_check_asked_for_starts_at_once_reads_at_full_speed_and_finds_damage()
    {
        Files("a", 20);
        var found = new List<IntegrityFinding>();
        var progressed = 0;
        _check = new IntegrityCheck(
            Root,
            _records,
            new IntegrityCheckOptions
            {
                StartDelay = TimeSpan.FromHours(1),
                Interval = TimeSpan.FromDays(30),
                Recheck = TimeSpan.FromHours(1),
                BytesPerSecond = 1,
                OnBattery = () => true,
            },
            () => false,
            finding =>
            {
                lock (found)
                {
                    found.Add(finding);
                }
            },
            NullLogger.Instance,
            rootId: TestFolder.IdOf(Root))
        {
            Progressed = () => Interlocked.Increment(ref progressed),
        };
        _check.Start();

        // Left to itself, nothing for an hour: asked, the whole folder at once.
        _check.CheckNow();
        await UntilAsync(() => _records.Count == 20 && _records.LastPassFinishedUtc is not null && !_check.Checking, "the first pass asked for");
        Assert.True(Volatile.Read(ref progressed) >= 2, "start and end said");
        Assert.Equal(20, _check.ReadThisPass);

        // Damaged since: the same size and time, other bytes. Asked again, found.
        var victim = Path.Combine(Root, "a", "file 07.txt");
        var time = File.GetLastWriteTimeUtc(victim);
        var bytes = await File.ReadAllBytesAsync(victim, Ct);
        bytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(victim, bytes, Ct);
        File.SetLastWriteTimeUtc(victim, time);
        var first = _records.LastPassFinishedUtc;
        _check.CheckNow();
        await UntilAsync(() => _records.LastPassFinishedUtc != first && !_check.Checking, "the second pass asked for");
        lock (found)
        {
            Assert.Equal(IntegrityProblem.ContentChanged, Assert.Single(found).Problem);
        }
    }

    /// <summary>
    /// Live-readiness review of 16 December: an edit made while the folder was paused (or DA Drive was not running), by a
    /// program that put the file's old time back, was seen by nothing: sync goes by size and time, and the check heard
    /// only of writes the watcher saw, so it waited for the next full pass, a month away. When the check starts, it looks
    /// at each file whose change time moved since it was last recorded or checked: the edit is found within moments,
    /// with no full pass and no write reported. A file not touched since is not read.
    /// </summary>
    [Fact]
    public async Task An_edit_made_while_nothing_watched_with_its_time_put_back_is_found_when_the_check_starts()
    {
        Files("a", 5);
        var found = new List<IntegrityFinding>();
        IntegrityCheck NewCheck() => new(
            Root,
            _records,
            new IntegrityCheckOptions { StartDelay = TimeSpan.FromHours(1), Recheck = TimeSpan.FromHours(1), WrittenSettle = TimeSpan.FromMilliseconds(100), OnBattery = () => false },
            () => false,
            finding =>
            {
                lock (found)
                {
                    found.Add(finding);
                }
            },
            NullLogger.Instance,
            rootId: TestFolder.IdOf(Root));

        // Recorded by a first pass, and the check stopped (the folder paused).
        _check = NewCheck();
        _check.Start();
        _check.CheckNow();
        await UntilAsync(() => _records.Count == 5 && _records.LastPassFinishedUtc is not null && !_check.Checking, "the first pass");
        await _check.DisposeAsync();
        var untouched = Path.Combine(Root, "a", "file 01.txt");
        Assert.True(_records.TryGet(TestFolder.IdOf(untouched), out var before));

        // Edited meanwhile, its size and time put back.
        var victim = Path.Combine(Root, "a", "file 03.txt");
        var time = File.GetLastWriteTimeUtc(victim);
        var bytes = await File.ReadAllBytesAsync(victim, Ct);
        bytes[^1] ^= 0x20;
        await File.WriteAllBytesAsync(victim, bytes, Ct);
        File.SetLastWriteTimeUtc(victim, time);

        // Started again: found, without a pass or a write reported; the file not touched is not read.
        _check = NewCheck();
        _check.Start();
        await UntilAsync(() => { lock (found) { return found.Count > 0; } }, "the edit found");
        lock (found)
        {
            var finding = Assert.Single(found);
            Assert.Equal((IntegrityProblem.ContentChanged, victim), (finding.Problem, finding.Path));
        }

        Assert.True(_records.TryGet(TestFolder.IdOf(untouched), out var after));
        Assert.Equal(before.CheckedUtc, after.CheckedUtc);
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var start = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(start.Elapsed < Wait, $"timed out waiting for {what}");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task A_folder_it_cannot_read_is_passed_over_and_no_record_is_dropped()
    {
        Files("a", 10);
        Files("locked", 15);
        await StartAndWaitForRecordsAsync(25);

        File.SetUnixFileMode(Path.Combine(Root, "locked"), UnixFileMode.None);
        await NextPassAsync();
        await NextPassAsync();

        Assert.Equal(25, _records.Count);
    }

    [Fact]
    public async Task An_empty_folder_in_the_sync_folders_place_drops_nothing_and_checking_resumes_when_it_is_back()
    {
        Files("a", 25);
        await StartAndWaitForRecordsAsync(25);

        // As an unplugged disk leaves it: another, empty folder where the synced one was.
        var away = _folder.Combine("away");
        Directory.Move(Root, away);
        Directory.CreateDirectory(Root);

        // A pass that was just ending when the folder went (it had checked the folder, rightly) may still be marked as
        // finished in this moment; no pass after it may be.
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        var finished = _records.LastPassFinishedUtc;
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(finished, _records.LastPassFinishedUtc);
        Assert.Equal(25, _records.Count);

        Directory.Delete(Root);
        Directory.Move(away, Root);
        await NextPassAsync();
        Assert.Equal(25, _records.Count);
    }

    [Fact]
    public async Task Most_files_gone_at_once_are_forgotten_only_when_the_next_pass_finds_the_same()
    {
        // Passes only when asked for here: on a timer, one already under way while the files go is the first to find
        // them gone, and the pass waited for next is then the second.
        Files("a", 25);
        await StartAndWaitForRecordsAsync(25, interval: TimeSpan.FromDays(1));

        foreach (var file in Directory.GetFiles(Path.Combine(Root, "a")).Order().Take(20))
        {
            File.Delete(file);
        }

        await PassNowAsync();
        Assert.Equal(25, _records.Count);

        await PassNowAsync();
        Assert.Equal(5, _records.Count);
    }

    [Fact]
    public async Task Links_and_the_engines_temporary_files_are_not_checked()
    {
        Files("a", 3);
        var outside = _folder.Combine("outside.txt");
        await File.WriteAllTextAsync(outside, "not in the sync folder", Ct);
        File.CreateSymbolicLink(Path.Combine(Root, "a", "link.txt"), outside);
        await File.WriteAllTextAsync(Path.Combine(Root, "a", ".~lock.doc#"), "lock", Ct);
        await File.WriteAllTextAsync(Path.Combine(Root, "a", "film.part"), "partial", Ct);

        await StartAndWaitForRecordsAsync(3);
        await NextPassAsync();

        Assert.Equal(3, _records.Count);
        Assert.False(_records.TryGet(TestFolder.IdOf(outside), out _));
    }

    [Fact]
    public async Task One_rate_holds_for_every_folder_together()
    {
        var rate = new ReadRate(100L * 1024 * 1024);
        var stopwatch = Stopwatch.StartNew();

        // Two readers of 150 MB each, in 1 MB steps: 300 MB at 100 MB a second, less the second saved up at the start.
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 150; i++)
            {
                rate.Take(1024 * 1024, Ct);
            }
        }, Ct)));

        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromSeconds(1.8), TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, "Full", false)]
    [InlineData(true, "Discharging", true)]
    public void The_battery_of_a_wireless_mouse_or_headset_is_not_the_computers(bool laptop, string? ownBattery, bool onBattery)
    {
        // As the kernel lists them: a desktop on mains, or a laptop, each with a wireless mouse and a headset, whose
        // batteries are always "Discharging".
        var supplies = Directory.CreateDirectory(_folder.Combine("power_supply")).FullName;
        Supply("AC", ("type", "Mains"), ("online", ownBattery == "Discharging" ? "0" : "1"));
        Supply("hidpp_battery_0", ("type", "Battery"), ("status", "Discharging"), ("scope", "Device"), ("model_name", "Wireless Mouse"));
        Supply("hid-0003:046D:C52B.0004-battery", ("type", "Battery"), ("status", "Discharging"), ("scope", "Device"));
        if (laptop)
        {
            Supply("BAT0", ("type", "Battery"), ("status", ownBattery!), ("scope", "System"));
        }

        Assert.Equal(onBattery, PowerSupply.OnBattery(supplies));

        void Supply(string name, params (string File, string Value)[] values)
        {
            var folder = Directory.CreateDirectory(Path.Combine(supplies, name)).FullName;
            foreach (var (file, value) in values)
            {
                File.WriteAllText(Path.Combine(folder, file), value + "\n");
            }
        }
    }

    [Theory]
    [InlineData("Discharging", "Mains", "0", true)]
    [InlineData("Charging", "Mains", "1", false)]
    [InlineData("Full", "Mains", "1", false)]
    [InlineData("Charging", "USB", "1", false)]
    [InlineData("Not charging", "USB", "1", false)]
    [InlineData(null, "Mains", "1", false)]
    public void On_battery_means_a_battery_that_is_discharging(string? batteryStatus, string supplyType, string supplyOnline, bool onBattery)
    {
        var supplies = Directory.CreateDirectory(_folder.Combine("power_supply")).FullName;
        Supply("AC", ("type", supplyType), ("online", supplyOnline));
        if (batteryStatus is not null)
        {
            Supply("BAT0", ("type", "Battery"), ("status", batteryStatus));
        }

        Assert.Equal(onBattery, PowerSupply.OnBattery(supplies));

        void Supply(string name, params (string File, string Value)[] values)
        {
            var folder = Directory.CreateDirectory(Path.Combine(supplies, name)).FullName;
            foreach (var (file, value) in values)
            {
                File.WriteAllText(Path.Combine(folder, file), value + "\n");
            }
        }
    }

    private void Files(string folder, int count)
    {
        var path = Directory.CreateDirectory(Path.Combine(Root, folder)).FullName;
        for (var i = 0; i < count; i++)
        {
            File.WriteAllText(Path.Combine(path, $"file {i:D2}.txt"), $"content {folder} {i}");
        }
    }

    [Fact]
    public async Task Excluded_files_and_subtrees_are_never_witnessed_by_a_disk_check()
    {
        Files("projects/private", 3);
        Files("projects", 2);
        Files("other", 1);
        await StartAndWaitForRecordsAsync(2, exclude: FolderRules.Compile("/projects/private/\n/projects/file 00.txt"));
        Assert.Equal(2, _records.Count);
        Assert.False(_records.TryGet(TestFolder.IdOf(Path.Combine(Root, "projects/private/file 01.txt")), out _));
    }

    private async Task StartAndWaitForRecordsAsync(int count, TimeSpan? interval = null, Func<string, bool, bool>? exclude = null)
    {
        _check = new IntegrityCheck(
            Root,
            _records,
            new IntegrityCheckOptions
            {
                StartDelay = TimeSpan.Zero,
                Interval = interval ?? TimeSpan.FromMilliseconds(300),
                Recheck = TimeSpan.FromMilliseconds(100),
                BytesPerSecond = 0,
                OnBattery = () => false,
            },
            () => false,
            _ => { },
            NullLogger.Instance,
            rootId: TestFolder.IdOf(Root)) { Exclude = exclude };
        _check.Start();

        var start = Stopwatch.StartNew();
        while (_records.Count < count || _records.LastPassFinishedUtc is null)
        {
            Assert.True(start.Elapsed < Wait, $"{_records.Count} records of {count}");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>One pass, begun now and waited for to its end; for a check started with an interval it never reaches.</summary>
    private async Task PassNowAsync()
    {
        Assert.Null(_records.PassStartedUtc);
        _records.MakePassDue();
        var start = Stopwatch.StartNew();
        while (_records.LastPassFinishedUtc is null || _records.PassStartedUtc is not null)
        {
            Assert.True(start.Elapsed < Wait, "no pass finished");
            await Task.Delay(20, Ct);
        }
    }

    private async Task NextPassAsync()
    {
        var finished = _records.LastPassFinishedUtc;
        var start = Stopwatch.StartNew();
        while (_records.LastPassFinishedUtc == finished || _records.PassStartedUtc is not null)
        {
            Assert.True(start.Elapsed < Wait, "no pass finished");
            await Task.Delay(50, Ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_checks_every_candidate_even_beyond_the_live_write_queue_capacity(bool changeAll)
    {
        const int count = 2050;
        Files("a", count);
        await StartAndWaitForRecordsAsync(count);
        await _check!.DisposeAsync();
        var paths = Directory.GetFiles(Path.Combine(Root, "a"));
        foreach (var path in paths)
        {
            if (changeAll || path == paths[^1])
            {
                var time = File.GetLastWriteTimeUtc(path);
                var bytes = File.ReadAllBytes(path);
                bytes[0] ^= 1;
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, time);
            }

            // Permissions also advance ctime. The one real change may be anywhere in the walk.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var found = new HashSet<string>();
        var lastPass = _records.LastPassFinishedUtc;
        _check = new IntegrityCheck(Root, _records, new IntegrityCheckOptions { StartDelay = TimeSpan.FromDays(1) },
            () => false, finding => found.Add(finding.Path), NullLogger.Instance, rootId: TestFolder.IdOf(Root));
        _check.Start();
        await UntilAsync(() => !_check.CatchingUp, "startup checks finished");
        Assert.Equal(lastPass, _records.LastPassFinishedUtc);
        Assert.Equal(changeAll ? count : 1, found.Count);
        Assert.Contains(paths[^1], found);
    }

    [Fact]
    public void A_late_check_or_Drive_confirmation_cannot_certify_a_newer_local_record()
    {
        var first = DateTime.UnixEpoch.AddDays(1);
        var second = first.AddMinutes(1);
        _records.Baseline(1, 4, first, new(new byte[32], new byte[20]) { ObservedUtc = first });
        Assert.True(_records.TryGet(1, out var old));

        // Same file ID, size and write time. The earlier comparison finishes after the new read.
        var changed = new byte[32];
        changed[0] = 1;
        _records.Baseline(1, 4, first, new(changed, new byte[20]) { ObservedUtc = second });
        _records.Checked(1, old.Sha256, second.AddMinutes(1));
        Assert.False(_records.Confirm(1, old));
        Assert.True(_records.TryGet(1, out var current));
        Assert.False(current.Verified);
        Assert.Equal(second, current.CheckedUtc);
        Assert.Equal(changed, current.Sha256);

        // Confirmation of the right bytes does not make the local read any more recent.
        Assert.True(_records.Confirm(1, current));
        Assert.Equal(second, _records.SyncedRecord(1, 4, first)?.SeenUtc);
    }

    [Fact]
    public async Task A_local_baseline_and_an_older_record_stay_unverified_across_saves()
    {
        var vault = await SecretVault.OpenAsync(new MemoryKeyring(), _folder.Combine("vault"), NullLogger.Instance, Ct);
        var time = DateTime.UtcNow;
        var records = ContentRecords.Open(vault, 1, NullLogger.Instance);
        records.Saw(1, 4, time, new(new byte[32], new byte[20]));
        await records.SaveAsync(Ct);

        // Version 3 had identical entries except for the final byte giving their origin.
        var old = vault.Read(ContentRecords.ItemName(1))![..^1];
        old[0] = 3;
        vault.Write(ContentRecords.ItemName(1), old);
        await records.DisposeAsync();
        records = ContentRecords.Open(vault, 1, NullLogger.Instance);
        records.Baseline(2, 4, time, new(new byte[32], new byte[20]));
        Assert.True(records.TryGet(2, out var baseline));
        records.Checked(2, baseline.Sha256, DateTime.UtcNow);
        records.Saw(3, 4, time, new(new byte[32], new byte[20]));
        await records.DisposeAsync();

        await using var saved = ContentRecords.Open(vault, 1, NullLogger.Instance);
        Assert.Equal(3, saved.Count);
        Assert.Null(saved.RecordedContent(1, 4, time));
        Assert.Null(saved.RecordedContent(2, 4, time));
        Assert.NotNull(saved.RecordedContent(3, 4, time));

        // As synced, for a folder removed on the Drive: what a transfer or an earlier version recorded, not a damage
        // check's record of the file alone; kept so through saving in this version's format.
        Assert.NotNull(saved.SyncedRecord(1, 4, time));
        Assert.Null(saved.SyncedRecord(2, 4, time));
        Assert.NotNull(saved.SyncedRecord(3, 4, time));
    }

    [Fact]
    public async Task A_write_beyond_the_queue_capacity_is_checked_when_the_burst_settles()
    {
        Files("a", 1);
        await StartAndWaitForRecordsAsync(1);
        await _check!.DisposeAsync();
        var found = new TaskCompletionSource<IntegrityFinding>(TaskCreationOptions.RunContinuationsAsynchronously);
        _check = new IntegrityCheck(Root, _records,
            new IntegrityCheckOptions { StartDelay = TimeSpan.FromDays(1), WrittenSettle = TimeSpan.FromMilliseconds(300) },
            () => false, finding => found.TrySetResult(finding), NullLogger.Instance, rootId: TestFolder.IdOf(Root));
        _check.Start();
        await UntilAsync(() => !_check.CatchingUp, "startup checks finished");

        var path = Directory.GetFiles(Path.Combine(Root, "a")).Single();
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 1;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
        for (var i = 0; i < 2000; i++) _check.CheckSoon(Path.Combine(Root, $"gone-{i}"));
        _check.CheckSoon(path);
        Assert.Equal(path, (await found.Task.WaitAsync(Wait, Ct)).Path);
    }
}
