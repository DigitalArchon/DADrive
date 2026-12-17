// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A folder with files on demand: Proton's engine in its on-demand mode over DA Drive's store of the folder, through
/// DA Drive's Linux file layer. What arrives from the Drive is a placeholder (an empty file whose state carries the
/// Drive's size and time); its content is fetched when asked for, kept when marked so, and let go of when its space is
/// to be freed. Nothing of that is ever taken for an edit of the user's.
/// </summary>
public sealed class OnDemandTests
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task Freeing_a_cached_download_leaves_a_fetchable_placeholder_and_does_not_change_the_Drive()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "the content", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt") && h.Status == SyncStatus.Idle, "the placeholder");
        await using var records = DADrive.Core.Integrity.ContentRecords.Open(null, 1, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var store = h.OnDemand!;
        store.ContentWitness = records;
        store.LimitDownloads = () => true;
        var token = TestContext.Current.CancellationToken;
        await store.FetchAsync("a.txt", IdOf(h, "a.txt"), null, token);
        await h.SettleAsync();
        Assert.Equal("the content".Length, DownloadCache.Trim(store, FileIdOf(h, "."), 1, () => true, token));
        await h.SettleAsync();
        Assert.True(IsPlaceholder(h, "a.txt"));
        Assert.Equal(("the content".Length, SomeTime), DriveSizeAndTime(h, "a.txt"));
        await store.FetchAsync("a.txt", IdOf(h, "a.txt"), null, token);
        Assert.Equal("the content", File.ReadAllText(h.Local("a.txt")));
        Assert.Equal(1, h.Drive.RevisionCountOf("a.txt"));
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_is_on_the_Drive_arrives_as_placeholders_and_nothing_goes_up()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness =>
        {
            harness.Drive.CreateFolder("docs");
            harness.Drive.PutFile("docs/a.txt", "first file", SomeTime);
            harness.Drive.PutFile("b.bin", new byte[100_000], SomeTime.AddDays(1));
        }, onDemand: true);

        await h.WaitUntilAsync(() => IsPlaceholder(h, "docs/a.txt") && IsPlaceholder(h, "b.bin"), "both placeholders");
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        // Empty on disk; the Drive's size and time in its state, and as the file's own time.
        Assert.Equal(0, new FileInfo(h.Local("docs", "a.txt")).Length);
        Assert.Equal(("first file".Length, SomeTime), DriveSizeAndTime(h, "docs/a.txt"));
        Assert.Equal((100_000L, SomeTime.AddDays(1)), DriveSizeAndTime(h, "b.bin"));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(h.Local("docs", "a.txt")));

        await h.SettleAsync();
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
        Assert.Equal("first file", h.Drive.Snapshot()["docs/a.txt"]);
    }

    [Fact]
    public async Task A_fetched_file_has_the_Drives_content_and_time_and_is_not_sent_back()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "the content", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt"), "the placeholder");
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        var arrived = new List<long>();
        await h.OnDemand!.FetchAsync("a.txt", IdOf(h, "a.txt"), new SyncProgress(arrived), TestContext.Current.CancellationToken);

        Assert.Equal("the content", File.ReadAllText(h.Local("a.txt")));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(h.Local("a.txt")));
        Assert.False(IsPlaceholder(h, "a.txt"));
        Assert.Contains("the content".Length, arrived);

        // In sync at the size and time it has: neither an edit nor anything to send.
        await h.SettleAsync();
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
        Assert.Equal(1, h.Drive.RevisionCountOf("a.txt"));
        Assert.True(State(h, "a.txt").IsInSyncAt("the content".Length, SomeTime));
    }

    [Fact]
    public async Task Edits_and_new_files_here_go_up_and_Drive_changes_come_down_as_they_should()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness =>
        {
            harness.Drive.PutFile("away.txt", "on the Drive only", SomeTime);
            harness.Drive.PutFile("here.txt", "fetched", SomeTime);
        }, onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "away.txt") && IsPlaceholder(h, "here.txt"), "the placeholders");
        await h.OnDemand!.FetchAsync("here.txt", IdOf(h, "here.txt"), null, TestContext.Current.CancellationToken);

        // A new file made here (through the mount, which writes into the store) goes up.
        h.WriteLocal("new.txt", "made here");
        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("new.txt") == "made here", "the new file on the Drive");

        // An edit of a fetched file goes up.
        h.WriteLocal("here.txt", "edited here");
        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("here.txt") == "edited here", "the edit on the Drive");

        // A newer version on the Drive of a file not fetched leaves it a placeholder, with the newer size and time.
        h.Drive.PutFile("away.txt", "a longer second version", SomeTime.AddHours(2));
        await h.WaitUntilAsync(() => DriveSizeAndTime(h, "away.txt") == ("a longer second version".Length, SomeTime.AddHours(2)), "the newer version's size and time");
        Assert.True(IsPlaceholder(h, "away.txt"));
        Assert.Equal(0, new FileInfo(h.Local("away.txt")).Length);

        // A newer version on the Drive of a fetched file is fetched.
        h.Drive.PutFile("here.txt", "newer from the Drive", SomeTime.AddHours(3));
        await h.WaitUntilAsync(() => File.Exists(h.Local("here.txt")) && File.ReadAllText(h.Local("here.txt")) == "newer from the Drive", "the newer version here");
        Assert.False(IsPlaceholder(h, "here.txt"));

        // And the newer version not fetched is fetched as it now is.
        await h.OnDemand.FetchAsync("away.txt", IdOf(h, "away.txt"), null, TestContext.Current.CancellationToken);
        Assert.Equal("a longer second version", File.ReadAllText(h.Local("away.txt")));

        await h.SettleAsync();
        Assert.Equal("a longer second version", h.Drive.Snapshot()["away.txt"]);
        Assert.Equal(2, h.Drive.RevisionCountOf("away.txt"));
    }

    [Fact]
    public async Task Keep_fetches_a_file_and_free_up_space_empties_it_again()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "kept here", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt"), "the placeholder");

        SetState(h, "a.txt", State(h, "a.txt") with { Keep = true });
        await h.WaitUntilAsync(() => !IsPlaceholder(h, "a.txt"), "the kept file fetched");
        Assert.Equal("kept here", File.ReadAllText(h.Local("a.txt")));

        SetState(h, "a.txt", State(h, "a.txt") with { Keep = false, Free = true });
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt"), "the space freed");
        Assert.Equal(0, new FileInfo(h.Local("a.txt")).Length);
        Assert.Equal(("kept here".Length, SomeTime), DriveSizeAndTime(h, "a.txt"));
        Assert.False(State(h, "a.txt").Free);

        await h.SettleAsync();
        Assert.True(IsPlaceholder(h, "a.txt"));
        Assert.Equal("kept here", h.Drive.Snapshot()["a.txt"]);
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
    }

    /// <summary>
    /// A program opens, writes and closes a file after DA Drive looked at it (as synced, and to be freed) and before
    /// DA Drive took the file's lock. The file is looked at again under the lock: the edit is kept and goes up, and
    /// only then is the space freed. (The edit was emptied with the file, which then said it held the Drive's
    /// version: review of 12 December.)
    /// </summary>
    [Fact]
    public async Task An_edit_that_ends_just_before_a_files_space_is_freed_is_kept_and_goes_up()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "as synced", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt"), "the placeholder");
        await h.OnDemand!.FetchAsync("a.txt", IdOf(h, "a.txt"), null, TestContext.Current.CancellationToken);
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        var edits = 0;
        h.OnDemand.BeforeLettingGo = _ =>
        {
            if (Interlocked.Increment(ref edits) == 1)
            {
                File.WriteAllText(h.Local("a.txt"), "edited in between");
            }
        };
        SetState(h, "a.txt", State(h, "a.txt") with { Free = true });

        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("a.txt") == "edited in between", "the edit on the Drive");
        Assert.True(Volatile.Read(ref edits) >= 1);

        // Freed once it is as synced again: on the Drive only, at the edit's size.
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt") && DriveSizeAndTime(h, "a.txt").Size == "edited in between".Length, "the space freed after the edit went up");
        await h.SettleAsync();
        Assert.Equal("edited in between", h.Drive.Snapshot()["a.txt"]);
    }

    /// <summary>
    /// Live-readiness review of 16 December, finding 1: an edit whose size and time a program put back (as
    /// <c>touch -r</c> or <c>cp -p</c> do) was emptied by Free up space as if it were the synced version, though it
    /// was the only copy. The content is read and compared with the version recorded as synced first: it stays.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_whose_size_and_time_were_put_back_is_not_freed_even_when_a_new_version_arrives(bool freeFirst)
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "as synced", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt"), "the placeholder");
        await h.OnDemand!.FetchAsync("a.txt", IdOf(h, "a.txt"), null, TestContext.Current.CancellationToken);
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        // Made while the folder was not synced (paused, or DA Drive not running): nothing saw the write, and the engine,
        // started again, finds the file at the size and time it synced it at. (One it sees being written it reads and
        // uploads, and does not offer to be freed until it has.)
        await h.StopAgentAsync();
        var time = File.GetLastWriteTimeUtc(h.Local("a.txt"));
        File.WriteAllText(h.Local("a.txt"), "as edited");
        File.SetLastWriteTimeUtc(h.Local("a.txt"), time);
        Assert.Equal(("as synced".Length, time), (new FileInfo(h.Local("a.txt")).Length, File.GetLastWriteTimeUtc(h.Local("a.txt"))));
        var tries = 0;
        h.OnDemand.BeforeLettingGo = _ => Interlocked.Increment(ref tries);
        if (freeFirst)
        {
            await h.StartAgentAsync();
            await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle again");
            SetState(h, "a.txt", State(h, "a.txt") with { Free = true });
            await h.WaitUntilAsync(() => Volatile.Read(ref tries) >= 1, "a try to free its space");
            await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the try over");
            Assert.Equal("as edited", File.ReadAllText(h.Local("a.txt")));
        }
        else
        {
            SetState(h, "a.txt", State(h, "a.txt") with { Free = true });
        }

        Assert.True(State(h, "a.txt").Free);
        var before = Volatile.Read(ref tries);
        h.Drive.PutFile("a.txt", "newer on drive", SomeTime.AddHours(2));
        if (!freeFirst) await h.StartAgentAsync();
        await h.WaitUntilAsync(() => Volatile.Read(ref tries) > before, "the new version reached the file");
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the attempt ended");
        Assert.Equal("newer on drive", h.Drive.Snapshot()["a.txt"]);
        Assert.False(IsPlaceholder(h, "a.txt"), $"freed; the Drive has \"{h.Drive.Snapshot().GetValueOrDefault("a.txt")}\"");
        Assert.Equal("as edited", File.ReadAllText(h.Local("a.txt")));
    }

    /// <summary>
    /// "Keep on this computer" chosen while a file's content arrives is still chosen when it has: the fetch ends on the
    /// state as it is then. (It ended on the marks it began with.)
    /// </summary>
    [Fact]
    public async Task A_mark_made_while_a_file_is_fetched_is_still_there_when_the_fetch_ends()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "the content", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "a.txt"), "the placeholder");
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        var marked = 0;
        h.OnDemand!.BeforeFetchEnds = _ =>
        {
            Interlocked.Increment(ref marked);
            SetState(h, "a.txt", State(h, "a.txt") with { Keep = true });
        };
        await h.OnDemand.FetchAsync("a.txt", IdOf(h, "a.txt"), null, TestContext.Current.CancellationToken);

        Assert.Equal(1, marked);
        Assert.False(IsPlaceholder(h, "a.txt"));
        Assert.True(State(h, "a.txt").Keep);
        Assert.Equal("the content", File.ReadAllText(h.Local("a.txt")));
        await h.SettleAsync();
        Assert.True(State(h, "a.txt").Keep);
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removals_and_renames_go_both_ways_and_a_placeholder_never_reaches_the_Trash()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness =>
        {
            harness.Drive.CreateFolder("docs");
            harness.Drive.PutFile("docs/a.txt", "a", SomeTime);
            harness.Drive.PutFile("b.txt", "b", SomeTime);
            harness.Drive.PutFile("c.txt", "c", SomeTime);
        }, onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "docs/a.txt") && IsPlaceholder(h, "b.txt") && IsPlaceholder(h, "c.txt"), "the placeholders");
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        // Renamed here: renamed on the Drive.
        File.Move(h.Local("b.txt"), h.Local("docs", "b renamed.txt"));
        await h.WaitUntilAsync(() => h.Drive.IdOf("docs/b renamed.txt") is not null, "the rename on the Drive");

        // Removed here: in the Drive's trash.
        File.Delete(h.Local("c.txt"));
        await h.WaitUntilAsync(() => h.Drive.IdOf("c.txt") is null, "the removal on the Drive");

        // Removed on the Drive: gone here, and nothing of it in the desktop Trash.
        h.Drive.Trash("docs");
        await h.WaitUntilAsync(() => !Directory.Exists(h.Local("docs")), "the folder gone here");
        Assert.False(Directory.Exists(Path.Combine(h.TrashPath, "files")) && Directory.EnumerateFileSystemEntries(Path.Combine(h.TrashPath, "files")).Any());
    }

    [Fact]
    public async Task After_a_restart_placeholders_and_fetched_files_stay_as_they_were()
    {
        await using var h = await EngineHarness.StartAsync(prepare: harness =>
        {
            harness.Drive.PutFile("away.txt", "away", SomeTime);
            harness.Drive.PutFile("here.txt", "here", SomeTime);
        }, onDemand: true);
        await h.WaitUntilAsync(() => IsPlaceholder(h, "away.txt") && IsPlaceholder(h, "here.txt"), "the placeholders");
        await h.OnDemand!.FetchAsync("here.txt", IdOf(h, "here.txt"), null, TestContext.Current.CancellationToken);
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        await h.StopAgentAsync();
        await h.StartAgentAsync();
        await h.SettleAsync();

        Assert.True(IsPlaceholder(h, "away.txt"));
        Assert.Equal("here", File.ReadAllText(h.Local("here.txt")));
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
    }

    private sealed class SyncProgress(List<long> arrived) : IProgress<long>
    {
        public void Report(long value)
        {
            lock (arrived)
            {
                arrived.Add(value);
            }
        }
    }

    internal static ulong IdOf(EngineHarness h, string relativePath) => h.InodeOf(relativePath);

    /// <summary>The engine's file ID of a file of the store (on ext4, the inode number with its generation).</summary>
    internal static long FileIdOf(EngineHarness h, string relativePath)
    {
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, h.Local(relativePath), Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
        Assert.True(LinuxFs.TryGetId(fd.Value, out var id, out _));

        return id;
    }

    internal static OnDemandState State(EngineHarness h, string relativePath)
    {
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, h.Local(relativePath), Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
        Assert.True(OnDemandState.TryRead(fd.Value, out var state));

        return state;
    }

    internal static void SetState(EngineHarness h, string relativePath, OnDemandState state)
    {
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, h.Local(relativePath), Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
        state.Write(fd, 0);
    }

    internal static bool IsPlaceholder(EngineHarness h, string relativePath) =>
        File.Exists(h.Local(relativePath)) && State(h, relativePath).IsPlaceholder;

    internal static (long Size, DateTime Time) DriveSizeAndTime(EngineHarness h, string relativePath)
    {
        var state = State(h, relativePath);

        return (state.DriveSize ?? -1, state.DriveTimeUtc);
    }

    internal static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
