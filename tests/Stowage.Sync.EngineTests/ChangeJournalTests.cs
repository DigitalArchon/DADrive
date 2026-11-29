// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Stowage.Sync.Journal;

namespace Stowage.Sync.EngineTests;

/// <summary>The change journal on its own: what it stores, how it reads back, and what it does with damage and age.</summary>
public sealed class ChangeJournalTests : IAsyncDisposable
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "work", Guid.NewGuid().ToString("N"), "journal");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly ManualTime _time = new();
    private ChangeJournal _journal;

    public ChangeJournalTests()
    {
        _journal = Open();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _journal.DisposeAsync();
        Directory.Delete(Path.GetDirectoryName(_directory)!, recursive: true);
    }

    [Fact]
    public async Task Records_read_back_in_order_and_no_name_is_readable_on_disk()
    {
        _journal.RecordPresent("f1", "root", "Tax return 2025.pdf", isFolder: false, "r1", 100, null);
        _journal.RecordRemoved("f1");
        _journal.RecordGap();
        await Flush();

        Assert.Equal([JournalRecordKind.Present, JournalRecordKind.Removed, JournalRecordKind.Gap], _journal.ReadAll().Select(r => r.Kind));

        foreach (var file in Directory.EnumerateFiles(_directory))
        {
            var bytes = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain("Tax return", bytes);
            Assert.DoesNotContain("root", bytes);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public async Task The_state_at_a_moment_follows_creations_moves_new_versions_and_removals()
    {
        _journal.RecordPresent("docs", "root", "docs", isFolder: true, null, null, null);
        _journal.RecordPresent("a", "root", "a.txt", isFolder: false, "r1", 1, null);
        await Flush();
        var t1 = Tick();

        _journal.RecordPresent("a", "docs", "renamed.txt", isFolder: false, "r2", 2, null);
        await Flush();
        var t2 = Tick();

        _journal.RecordRemoved("a");
        await Flush();
        var t3 = Tick();

        Assert.Equal(["a.txt", "docs"], _journal.TreeAt(t1, "root").Keys);
        Assert.Equal("r1", _journal.TreeAt(t1, "root")["a.txt"].RevisionId);
        Assert.Equal(["docs", "docs/renamed.txt"], _journal.TreeAt(t2, "root").Keys);
        Assert.Equal("r2", _journal.TreeAt(t2, "root")["docs/renamed.txt"].RevisionId);
        Assert.Equal(["docs"], _journal.TreeAt(t3, "root").Keys);
    }

    [Fact]
    public async Task A_folder_listing_removes_what_is_no_longer_in_the_folder()
    {
        _journal.RecordPresent("a", "root", "a", isFolder: false, "r", null, null);
        _journal.RecordPresent("b", "root", "b", isFolder: false, "r", null, null);
        _journal.RecordPresent("c", "other", "c", isFolder: false, "r", null, null);
        _journal.RecordListing("root", ["b"]);
        await Flush();

        var state = _journal.StateAt(Tick());
        Assert.Equal(["b", "c"], state.Keys.Order());
    }

    [Fact]
    public async Task What_was_in_a_removed_folder_drops_out_and_comes_back_if_the_folder_does()
    {
        _journal.RecordPresent("album", "root", "album", isFolder: true, null, null, null);
        _journal.RecordPresent("p1", "album", "p1.jpg", isFolder: false, "r", null, null);
        _journal.RecordRemoved("album");
        await Flush();
        var removed = Tick();

        // Restored from the Drive's trash: the folder comes back with what was in it.
        _journal.RecordPresent("album", "root", "album", isFolder: true, null, null, null);
        await Flush();
        var restored = Tick();

        Assert.Empty(_journal.TreeAt(removed, "root"));
        Assert.Equal(["album", "album/p1.jpg"], _journal.TreeAt(restored, "root").Keys);
    }

    [Fact]
    public async Task Gaps_are_reported_so_a_restore_can_say_how_sure_it_is()
    {
        var start = Tick();
        _journal.RecordPresent("a", "root", "a", isFolder: false, "r", null, null);
        Tick();
        var gap = _time.GetUtcNow().UtcDateTime;
        _journal.RecordGap();
        await Flush();

        Assert.Equal([gap], _journal.GapsSince(start));
        Assert.Empty(_journal.GapsSince(gap.AddSeconds(1)));
    }

    [Fact]
    public async Task A_record_cut_short_by_a_crash_is_dropped_and_recording_carries_on()
    {
        _journal.RecordPresent("a", "root", "a", isFolder: false, "r", null, null);
        await Flush();
        await _journal.DisposeAsync();

        var file = Directory.EnumerateFiles(_directory).Single();
        File.AppendAllText(file, "@\u0000\u0000\u0000half a record");

        _journal = Open();
        _journal.RecordPresent("b", "root", "b", isFolder: false, "r", null, null);
        await Flush();

        Assert.Equal(["a", "b"], _journal.ReadAll().Select(r => r.Id));
    }

    [Fact]
    public async Task Records_cannot_be_swapped_or_moved_between_files_unnoticed()
    {
        _journal.RecordPresent("a", "root", "a", isFolder: false, "r", null, null);
        _journal.RecordPresent("b", "root", "b", isFolder: false, "r", null, null);
        await Flush();
        await _journal.DisposeAsync();

        // Swap the two records (each is a 4-byte length and its sealed bytes, after the 4-byte header).
        var file = Directory.EnumerateFiles(_directory).Single();
        var bytes = File.ReadAllBytes(file);
        var firstLength = 4 + BitConverter.ToInt32(bytes, 4);
        var first = bytes[4..(4 + firstLength)];
        var second = bytes[(4 + firstLength)..];
        File.WriteAllBytes(file, [.. bytes[..4], .. second, .. first]);

        _journal = Open();
        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public async Task Without_the_key_nothing_can_be_read()
    {
        _journal.RecordPresent("a", "root", "a", isFolder: false, "r", null, null);
        await Flush();
        await _journal.DisposeAsync();

        _journal = new ChangeJournal(_directory, RandomNumberGenerator.GetBytes(32), new ChangeJournalOptions(), NullLogger.Instance, _time);

        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public async Task History_older_than_the_retention_is_folded_into_a_checkpoint_that_keeps_the_state()
    {
        await _journal.DisposeAsync();
        _journal = Open(new ChangeJournalOptions { Retention = TimeSpan.FromDays(10) });

        // Twenty days of changes, one a day.
        for (var day = 0; day < 20; day++)
        {
            _journal.RecordPresent($"f{day}", "root", $"day{day}.txt", isFolder: false, $"r{day}", null, null);
            _journal.RecordPresent("log", "root", "log.txt", isFolder: false, $"log-r{day}", null, null);
            if (day == 5)
            {
                _journal.RecordRemoved("f2");
            }

            await Flush();
            _time.Advance(TimeSpan.FromDays(1));
        }

        var now = Tick();
        var before = _journal.TreeAt(now, "root");
        var segmentsBefore = Directory.EnumerateFiles(_directory).Count();

        await _journal.PruneAsync(Ct);

        Assert.True(Directory.EnumerateFiles(_directory).Count() < segmentsBefore);
        Assert.Contains(Path.Combine(_directory, "checkpoint.seg"), Directory.EnumerateFiles(_directory));
        Assert.Equal(before.ToDictionary(), _journal.TreeAt(now, "root").ToDictionary());

        // Within the retention, the detail is still there: on day 15 the log was at its day-15 version.
        Assert.Equal("log-r15", _journal.TreeAt(new DateTime(2026, 1, 16, 12, 30, 0, DateTimeKind.Utc), "root")["log.txt"].RevisionId);

        // Pruning again changes nothing.
        await _journal.PruneAsync(Ct);
        Assert.Equal(before.ToDictionary(), _journal.TreeAt(now, "root").ToDictionary());
    }

    [Fact]
    public async Task Wiping_removes_the_journal_entirely()
    {
        _journal.RecordPresent("a", "root", "a", isFolder: false, "r", null, null);
        await Flush();
        await _journal.DisposeAsync();

        ChangeJournal.Wipe(_directory);

        Assert.False(Directory.Exists(_directory));
        _journal = Open();
    }

    private ChangeJournal Open(ChangeJournalOptions? options = null) =>
        new(_directory, _key, options ?? new ChangeJournalOptions(), NullLogger.Instance, _time);

    private async Task Flush() => Assert.True(await _journal.FlushAsync(TimeSpan.FromSeconds(10), Ct));

    /// <summary>Moves the clock on a little and returns the moment in between, so "the state at" has a clear before and after.</summary>
    private DateTime Tick()
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        var moment = _time.GetUtcNow().UtcDateTime;
        _time.Advance(TimeSpan.FromSeconds(1));

        return moment;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
