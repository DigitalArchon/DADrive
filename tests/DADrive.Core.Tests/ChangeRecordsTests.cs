// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Records;

namespace DADrive.Core.Tests;

/// <summary>The change records' parts that need no Drive: the code, the record files, and what is taken as recorded.</summary>
public sealed class ChangeRecordsTests
{
    private static readonly RecordsCode Code = RecordsCode.New();
    private static readonly byte[] ContentA = SHA256.HashData("a"u8);
    private static readonly byte[] ContentB = SHA256.HashData("b"u8);

    private DateTime _now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_code_reads_back_as_shown_and_as_typed_loosely_and_nothing_else_reads_as_one()
    {
        var shown = Code.ToString();

        Assert.Matches("^([0-9A-HJKMNP-TV-Z]{4}-){7}[0-9A-HJKMNP-TV-Z]{4}$", shown);
        Assert.Equal(Code.Secret.ToArray(), RecordsCode.Parse(shown)!.Secret.ToArray());
        var loose = shown.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o').Replace('1', 'l');
        Assert.Equal(Code.Secret.ToArray(), RecordsCode.Parse(loose)!.Secret.ToArray());
        Assert.Null(RecordsCode.Parse(shown[..^1]));
        Assert.Null(RecordsCode.Parse(shown + "A"));
        Assert.Null(RecordsCode.Parse(shown.Replace(shown[0], 'U')));
        Assert.Null(RecordsCode.Parse(""));

        var other = RecordsCode.New();
        Assert.NotEqual(Code.Key, other.Key);
        Assert.NotEqual(Code.Group, other.Group);
    }

    [Fact]
    public void A_record_file_reads_back_whole_and_any_change_to_it_or_another_code_is_refused()
    {
        var entries = new[]
        {
            new RecordEntry(IdKey.Of("file"), IdKey.Of("folder"), "Report.odt", false, IdKey.Of("v1"), ContentA, 3, false, _now),
            new RecordEntry(IdKey.Of("folder"), IdKey.Of("root"), "Work", true, UInt128.Zero, null, 1, false, _now),
            new RecordEntry(IdKey.Of("old"), UInt128.Zero, string.Empty, false, UInt128.Zero, null, 2, true, _now),
        };
        var file = new RecordsFile(RecordsFileKind.Recent, Guid.NewGuid(), "laptop", 7, 5, entries);

        var data = RecordsFormat.Write(Code, file);
        var read = RecordsFormat.Read(Code, data);

        Assert.Equal((file.Kind, file.Computer, file.ComputerName, file.Sequence, file.BaseSequence), (read.Kind, read.Computer, read.ComputerName, read.Sequence, read.BaseSequence));
        Assert.Equal(entries.Length, read.Entries.Count);
        for (var i = 0; i < entries.Length; i++)
        {
            Assert.Equal(entries[i] with { Sha256 = null }, read.Entries[i] with { Sha256 = null });
            Assert.Equal(entries[i].Sha256, read.Entries[i].Sha256);
        }

        // Any byte changed, the header's included (a sequence number put back, a file put under another computer's name).
        for (var at = 0; at < data.Length; at += Math.Max(1, data.Length / 40))
        {
            var altered = (byte[])data.Clone();
            altered[at] ^= 0x01;
            Assert.Throws<RecordsFileException>(() => RecordsFormat.Read(Code, altered));
        }

        Assert.Throws<RecordsFileException>(() => RecordsFormat.Read(Code, data[..^1]));
        Assert.Throws<RecordsFileException>(() => RecordsFormat.Read(RecordsCode.New(), data));
        Assert.False(RecordsFormat.IsOfGroup(RecordsCode.New(), data));
        Assert.True(RecordsFormat.IsOfGroup(Code, data));
    }

    [Fact]
    public void Items_found_at_the_start_are_trusted_as_found_and_only_as_found()
    {
        var records = New();
        records.AddStarting("file", "root", "Report.odt", false, "v1");
        records.AddStarting("folder", "root", "Work", true, null);

        Assert.True(records.Vouches(Seen("file", "root", "Report.odt", "v1")));
        Assert.True(records.Vouches(SeenFolder("folder", "root", "Work")));
        Assert.False(records.Vouches(Seen("file", "root", "Report.odt", "v2")), "a new version");
        Assert.False(records.Vouches(Seen("file", "root", "Renamed.odt", "v1")), "a rename");
        Assert.False(records.Vouches(Seen("file", "folder", "Report.odt", "v1")), "a move");
        Assert.False(records.Vouches(ObservedItem.Gone(IdKey.Of("file"))), "a removal");
        Assert.False(records.Vouches(Seen("planted", "root", "Invoice.pdf", "v1")), "an item no one recorded");
        Assert.True(records.Vouches(ObservedItem.Gone(IdKey.Of("never known"))), "nothing here to keep");
    }

    [Fact]
    public void What_this_computer_did_is_vouched_for_and_what_came_before_it_no_longer_is()
    {
        var records = New();
        records.AddStarting("file", "root", "Report.odt", false, "v1");

        records.RecordRevision("file", null, null, "v2", ContentB);
        Assert.True(records.Vouches(Seen("file", "root", "Report.odt", "v2")));
        Assert.False(records.Vouches(Seen("file", "root", "Report.odt", "v1")), "the earlier version put back");

        records.RecordMoved("file", "folder", "Final.odt");
        Assert.True(records.Vouches(Seen("file", "folder", "Final.odt", "v2")));
        Assert.False(records.Vouches(Seen("file", "root", "Report.odt", "v2")), "the earlier name and place put back");

        records.RecordRemoved("file");
        Assert.True(records.Vouches(ObservedItem.Gone(IdKey.Of("file"))));
        Assert.False(records.Vouches(Seen("file", "folder", "Final.odt", "v2")), "a removed item put back");
    }

    [Fact]
    public void Another_computers_records_count_by_their_change_count_never_by_their_clock()
    {
        var here = New();
        here.AddStarting("file", "root", "Report.odt", false, "v1");
        here.RecordRevision("file", null, null, "v2", ContentA);

        // The other computer's clock is a day behind, but its change came after this one's (it counted one more).
        var there = new RecordEntry(IdKey.Of("file"), IdKey.Of("root"), "Report.odt", false, IdKey.Of("v3"), ContentB, 2, false, _now.AddDays(-1));
        Assert.True(here.Received(new RecordsFile(RecordsFileKind.Base, Guid.NewGuid(), "desktop", 1, 1, [there])));

        Assert.True(here.Vouches(Seen("file", "root", "Report.odt", "v3")));
        Assert.False(here.Vouches(Seen("file", "root", "Report.odt", "v2")));
        Assert.Equal(ContentB, here.ExpectedContent(IdKey.Of("file"), IdKey.Of("v3")).Sha256);
    }

    [Fact]
    public void An_older_record_file_offered_again_is_not_taken()
    {
        var records = New();
        var computer = Guid.NewGuid();
        var v1 = new RecordEntry(IdKey.Of("file"), IdKey.Of("root"), "a", false, IdKey.Of("v1"), ContentA, 1, false, _now);
        var v2 = v1 with { Revision = IdKey.Of("v2"), Sha256 = ContentB, Version = 2 };

        Assert.True(records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 1, 1, [])));
        Assert.True(records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 3, 1, [v2])));
        Assert.False(records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 2, 1, [v1])), "an earlier file of changes");
        Assert.False(records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 1, 1, [v1])), "the same file of all entries again");
        Assert.False(records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 9, 4, [v1])), "changes on top of a file not read");

        Assert.True(records.Vouches(Seen("file", "root", "a", "v2")));
        Assert.False(records.Vouches(Seen("file", "root", "a", "v1")));
    }

    [Fact]
    public void A_download_must_hold_what_was_recorded_for_its_version()
    {
        var records = New();
        records.AddStarting("old", "root", "old.txt", false, "v0");
        records.RecordPresent("file", "root", "a.txt", false, "v1", ContentA);

        Assert.Equal(ContentA, records.ExpectedContent(IdKey.Of("file"), IdKey.Of("v1")) is { Allowed: true } e ? e.Sha256 : null);
        Assert.Equal(ContentA, records.ExpectedContent(IdKey.Of("file"), null).Sha256);
        Assert.False(records.ExpectedContent(IdKey.Of("file"), IdKey.Of("v9")).Allowed, "a version no one recorded");
        Assert.Equal(new ContentExpectation(true, null, false), records.ExpectedContent(IdKey.Of("old"), IdKey.Of("v0")));

        records.ContentDiffers("file", 1, Seen("file", "root", "a.txt", "v1"), "a.txt");
        Assert.False(records.ExpectedContent(IdKey.Of("file"), IdKey.Of("v1")).Allowed, "found not to match once: not downloaded again");
        Assert.Equal(HeldChangeKind.ContentDiffers, Assert.Single(records.Held).Kind);
    }

    [Fact]
    public void A_held_change_is_listed_by_what_changed_and_leaves_the_list_once_recorded()
    {
        var records = New();
        records.AddStarting("file", "root", "a.txt", false, "v1");
        records.AddStarting("gone", "root", "gone.txt", false, "v1");

        records.Hold("new", 1, Seen("new", "root", "Invoice.pdf", "v1"), "Invoice.pdf");
        records.Hold("file", 1, Seen("file", "root", "a.txt", "v2"), "a.txt");
        records.Hold("gone", 1, ObservedItem.Gone(IdKey.Of("gone")), string.Empty);
        records.Hold("file2", 1, Seen("file2", "root", "x", "v1"), "x");

        Assert.Equal(HeldChangeKind.New, records.Held.Single(h => h.Id == "new").Kind);
        Assert.Equal(HeldChangeKind.Changed, records.Held.Single(h => h.Id == "file").Kind);
        var removal = records.Held.Single(h => h.Id == "gone");
        Assert.Equal((HeldChangeKind.Removed, "gone.txt"), (removal.Kind, removal.Name));

        // Another computer's record of the new version arrives: that change is no longer held, and goes on to the engine.
        var computer = Guid.NewGuid();
        var entry = new RecordEntry(IdKey.Of("file"), IdKey.Of("root"), "a.txt", false, IdKey.Of("v2"), ContentB, 1, false, _now);
        records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 1, 1, [entry]));
        Assert.Equal("file", Assert.Single(records.TakeVouched()).Id);
        Assert.DoesNotContain(records.Held, h => h.Id == "file");
    }

    [Fact]
    public void Accepting_a_change_records_it_for_the_other_computers_a_new_version_once_its_content_is_known()
    {
        var records = New();
        records.AddStarting("file", "root", "a.txt", false, "v1");
        records.Hold("moved", 1, SeenFolder("moved", "root", "Renamed"), "Renamed");
        records.Hold("file", 1, Seen("file", "root", "a.txt", "v2"), "a.txt");

        Assert.NotNull(records.Accept(IdKey.Of("moved")));
        Assert.True(records.Vouches(SeenFolder("moved", "root", "Renamed")));
        var sent = records.NextFiles();
        Assert.Contains(sent.SelectMany(f => f.Entries), e => e.Item == IdKey.Of("moved") && e.Name == "Renamed");

        // A new version: taken here, downloaded, and only then recorded, with the content it turned out to have.
        Assert.NotNull(records.Accept(IdKey.Of("file")));
        Assert.True(records.Vouches(Seen("file", "root", "a.txt", "v2")));
        var expected = records.ExpectedContent(IdKey.Of("file"), IdKey.Of("v2"));
        Assert.Equal(new ContentExpectation(true, null, true), expected);
        Assert.DoesNotContain(records.NextFiles().SelectMany(f => f.Entries), e => e.Item == IdKey.Of("file"));

        records.AcceptedContentArrived("file", ContentB);
        Assert.Contains(records.NextFiles().SelectMany(f => f.Entries), e => e.Item == IdKey.Of("file") && e.Sha256!.SequenceEqual(ContentB));
        Assert.Empty(records.Held);
    }

    [Fact]
    public void This_computers_files_hold_everything_then_what_changed_since_and_old_removals_are_dropped()
    {
        var records = New();
        records.RecordPresent("a", "root", "a", false, "v1", ContentA);

        var first = records.NextFiles();
        Assert.Equal([RecordsFileKind.Base, RecordsFileKind.Recent], first.Select(f => f.Kind));
        Assert.Single(first[0].Entries);
        Assert.Empty(first[1].Entries);
        Assert.True(first[1].Sequence > first[0].Sequence);
        records.Written(first, records.ChangeCount);
        Assert.False(records.HasUnsentChanges);

        records.RecordPresent("b", "root", "b", false, "v1", ContentB);
        records.RecordRemoved("a");
        Assert.True(records.HasUnsentChanges);
        var second = Assert.Single(records.NextFiles());
        Assert.Equal(RecordsFileKind.Recent, second.Kind);
        Assert.Equal(first[0].Sequence, second.BaseSequence);
        Assert.Equal(2, second.Entries.Count);
        records.Written([second], records.ChangeCount);

        // Changes past a quarter of the whole (or 2000) make a new file of everything; removals past keeping are left out.
        _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(1);
        for (var i = 0; i < 2001; i++)
        {
            records.RecordPresent($"n{i}", "root", $"n{i}", false, "v1", null);
        }

        var third = records.NextFiles();
        Assert.Equal(RecordsFileKind.Base, third[0].Kind);
        Assert.DoesNotContain(third[0].Entries, e => e.Item == IdKey.Of("a"));
        Assert.Contains(third[0].Entries, e => e.Item == IdKey.Of("b"));
    }

    [Fact]
    public void The_records_kept_here_read_back_with_the_same_answers()
    {
        var records = New();
        records.AddStarting("file", "root", "a.txt", false, "v1");
        records.RecordMoved("file", "root", "b.txt");
        records.Received(new RecordsFile(RecordsFileKind.Base, Guid.NewGuid(), "desktop", 4, 4,
            [new RecordEntry(IdKey.Of("other"), IdKey.Of("root"), "c", false, IdKey.Of("v1"), ContentA, 1, false, _now)]));
        records.Hold("planted", 1, Seen("planted", "root", "Invoice.pdf", "v1"), "Invoice.pdf");
        records.RecordsFolderId = "records-folder";

        // Another computer's item is listed by this one only once this one has seen its Drive ID.
        Assert.Equal(["b.txt"], records.RecordedChildren(IdKey.Of("root")).Select(c => c.Name));
        records.Remember("other");

        var restored = New();
        restored.Restore(records.Serialize());

        Assert.True(restored.Vouches(Seen("file", "root", "b.txt", "v1")));
        Assert.False(restored.Vouches(Seen("file", "root", "a.txt", "v1")));
        Assert.True(restored.Vouches(Seen("other", "root", "c", "v1")));
        Assert.Equal("planted", Assert.Single(restored.Held).Id);
        Assert.Equal("records-folder", restored.RecordsFolderId);
        Assert.Equal(["b.txt", "c"], restored.RecordedChildren(IdKey.Of("root")).Select(c => c.Name).Order());
        Assert.Throws<InvalidDataException>(() => New().Restore([9, 9, 9]));
    }

    private static ObservedItem Seen(string id, string parent, string name, string revision) =>
        new(IdKey.Of(id), IdKey.Of(parent), name, false, IdKey.Of(revision), false);

    private static ObservedItem SeenFolder(string id, string parent, string name) =>
        new(IdKey.Of(id), IdKey.Of(parent), name, true, UInt128.Zero, false);

    private ChangeRecords New() => new(Code, Guid.NewGuid(), "this computer", () => _now);
}
