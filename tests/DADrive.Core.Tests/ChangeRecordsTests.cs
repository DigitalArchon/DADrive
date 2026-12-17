// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Records;
using DADrive.Encryption;

namespace DADrive.Core.Tests;

/// <summary>The change records' parts that need no Drive: the code, the record files, and what is taken as recorded.</summary>
public sealed class ChangeRecordsTests
{
    private static readonly DADriveCode Code = DADriveCode.New();
    private static readonly byte[] ContentA = SHA256.HashData("a"u8);
    private static readonly byte[] ContentB = SHA256.HashData("b"u8);

    private DateTime _now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_code_reads_back_as_shown_and_as_typed_loosely_and_nothing_else_reads_as_one()
    {
        var shown = Code.ToString();

        Assert.Matches("^([0-9A-HJKMNP-TV-Z]{4}-){7}[0-9A-HJKMNP-TV-Z]{4}$", shown);
        Assert.Equal(Code.Secret.ToArray(), DADriveCode.Parse(shown)!.Secret.ToArray());
        var loose = shown.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o').Replace('1', 'l');
        Assert.Equal(Code.Secret.ToArray(), DADriveCode.Parse(loose)!.Secret.ToArray());
        Assert.Null(DADriveCode.Parse(shown[..^1]));
        Assert.Null(DADriveCode.Parse(shown + "A"));
        Assert.Null(DADriveCode.Parse(shown.Replace(shown[0], 'U')));
        Assert.Null(DADriveCode.Parse(""));

        var other = DADriveCode.New();
        Assert.NotEqual(Code.RecordsKey, other.RecordsKey);
        Assert.NotEqual(Code.RecordsGroup, other.RecordsGroup);
    }

    [Fact]
    public void A_record_files_length_says_roughly_how_much_is_recorded_and_nothing_of_the_names()
    {
        // Review finding F9: the entries were compressed and locked as they were, so the file's length on the Drive
        // was the compressed size of the names (plain, of files in encrypted folders too): how well a new name
        // compressed against the others showed in it.
        RecordsFile With(params string[] names) => new(
            RecordsFileKind.Recent,
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            "laptop",
            7,
            5,
            [.. names.Select((name, i) => new RecordEntry(IdKey.Of($"file {i}"), IdKey.Of("folder"), name, false, IdKey.Of($"v{i}"), ContentA, i + 1, false, _now))]);

        // A handful of entries, whatever their names: one length, the least there is.
        var alike = RecordsFormat.Write(Code, With("Report 2026.odt", "Report 2025.odt", "Report 2024.odt"));
        var unlike = RecordsFormat.Write(Code, With("x9$Kq-ledger#77.ods", "Zürich notes ÅÄÖ.md", "f"));
        var one = RecordsFormat.Write(Code, With("a"));
        Assert.Equal(alike.Length, unlike.Length);
        Assert.Equal(alike.Length, one.Length);
        Assert.True(alike.Length > 4096);

        // Many entries: lengths fall on few steps, each within a ninth above what it holds.
        var lengths = new HashSet<int>();
        for (var count = 200; count <= 260; count++)
        {
            var written = RecordsFormat.Write(Code, With([.. Enumerable.Range(0, count).Select(i => $"Scan {Guid.NewGuid():N} {i}.pdf")]));
            Assert.Equal(count, RecordsFormat.Read(Code, written).Entries.Count);
            lengths.Add(written.Length);
        }

        Assert.InRange(lengths.Count, 1, 12);
        foreach (var length in (int[])[1, 4096, 4097, 5000, 70_000, 1_000_000, 50_000_000])
        {
            var padded = RecordsFormat.PaddedLength(length);
            Assert.InRange(padded, Math.Max(length, 4096), Math.Max(4096, length + (length / 8)));
            Assert.Equal(padded, RecordsFormat.PaddedLength(padded));
        }

        // What is after the entries is zeros and nothing else, checked like the rest: a file padded with anything else
        // was not written by DA Drive. And a file written before the padding is read as before.
        var before = RecordsFormat.Write(Code, With("Report 2026.odt", "Notes.md"), format: 1);
        Assert.True(before.Length < 4096);
        Assert.Equal(["Report 2026.odt", "Notes.md"], RecordsFormat.Read(Code, before).Entries.Select(e => e.Name));
        Assert.Equal(["a"], RecordsFormat.Read(Code, one).Entries.Select(e => e.Name));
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
        Assert.Throws<RecordsFileException>(() => RecordsFormat.Read(DADriveCode.New(), data));
        Assert.False(RecordsFormat.IsOfGroup(DADriveCode.New(), data));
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

    /// <summary>
    /// Fifth review, R18: a starting walk that came to an item after another computer's record of it was read added it
    /// "as found" all the same, where a record read after the walk takes it out: the starting point then spoke for the
    /// item again once that record was dropped. It is left out.
    /// </summary>
    [Fact]
    public void A_starting_walk_leaves_out_what_a_DA_Drive_has_recorded_already()
    {
        var there = New();
        there.RecordPresent("file", "root", "Report.odt", false, "v2", ContentB);
        var here = New();
        foreach (var file in there.NextFiles())
        {
            Assert.Equal(ReceivedFile.Taken, here.Received(file));
        }

        var before = here.EntryCount;
        here.AddStarting("file", "root", "Report.odt", false, "v1");
        here.AddStarting("other", "root", "Other.odt", false, "v1");
        Assert.Equal(before + 1, here.EntryCount);
        Assert.False(here.Vouches(Seen("file", "root", "Report.odt", "v1")));
    }

    [Fact]
    public void Another_computers_records_count_by_their_change_count_never_by_their_clock()
    {
        var here = New();
        here.AddStarting("file", "root", "Report.odt", false, "v1");
        here.RecordRevision("file", null, null, "v2", ContentA);

        // The other computer's clock is a day behind, but its change came after this one's (it counted one more).
        var there = new RecordEntry(IdKey.Of("file"), IdKey.Of("root"), "Report.odt", false, IdKey.Of("v3"), ContentB, 2, false, _now.AddDays(-1));
        Assert.Equal(ReceivedFile.Taken, here.Received(new RecordsFile(RecordsFileKind.Base, Guid.NewGuid(), "desktop", 1, 1, [there])));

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

        Assert.Equal(ReceivedFile.Taken, records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 5, 5, [])));
        Assert.Equal(ReceivedFile.Taken, records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 7, 5, [v2])));

        // Put back by the server: said to be older, so that the user can be told. Never used.
        Assert.Equal(ReceivedFile.Older, records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 6, 5, [v1])));
        Assert.Equal(ReceivedFile.Older, records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 4, 4, [v1])));

        // Nothing to take, and nothing wrong: the same files again (read at every start). A file of changes on top of
        // a file of all entries not read (the computer was between writing its two files, or that file did not come)
        // waits: it is to be read again, not passed over as read.
        Assert.Equal(ReceivedFile.Nothing, records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 7, 5, [v2])));
        Assert.Equal(ReceivedFile.Nothing, records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 5, 5, [v1])));
        Assert.Equal(ReceivedFile.Waiting, records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 9, 8, [v1])));

        // A new file of all entries, read while that computer's file of changes is still the one from before it.
        Assert.Equal(ReceivedFile.Taken, records.Received(new RecordsFile(RecordsFileKind.Base, computer, "desktop", 10, 10, [v2])));
        Assert.Equal(ReceivedFile.Nothing, records.Received(new RecordsFile(RecordsFileKind.Recent, computer, "desktop", 7, 5, [v2])));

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

        Assert.True(records.CanStream(IdKey.Of("old"), IdKey.Of("v0")));
        Assert.False(records.CanStream(IdKey.Of("file"), IdKey.Of("v1")));
        Assert.False(records.CanStream(IdKey.Of("file"), IdKey.Of("v9")));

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
    public void A_record_file_of_a_newer_format_is_told_apart_from_one_that_was_altered()
    {
        var code = DADrive.Encryption.DADriveCode.New();
        var file = new RecordsFile(RecordsFileKind.Base, Guid.NewGuid(), "desktop", 1, 1, []);
        var data = RecordsFormat.Write(code, file);
        Assert.NotNull(RecordsFormat.Read(code, data));

        // Written by a newer DA Drive: said as that ("update DA Drive here"), not as tampering. (A file this version
        // cannot check under any format it knows; its body here stands for one written another way.)
        var newer = (byte[])data.Clone();
        newer[5] = (byte)(data[5] + 1);
        newer[^20] ^= 1;
        Assert.Throws<RecordsFormatNewerException>(() => RecordsFormat.Read(code, newer));

        // A file of this version's own format with only its format number raised (the number is read before anything
        // vouches for it, and a server can set it): that is an altered file, and is said as one. It was taken for a
        // newer one, which also took away the warning that the file had been altered before.
        var renumbered = (byte[])data.Clone();
        renumbered[5] = (byte)(data[5] + 1);
        var said = Assert.ThrowsAny<RecordsFileException>(() => RecordsFormat.Read(code, renumbered));
        Assert.IsNotType<RecordsFormatNewerException>(said);
        Assert.Contains("format number was changed", said.Message, StringComparison.Ordinal);

        // Anything else that does not check out is what it was: not used, and said as altered.
        var altered = (byte[])data.Clone();
        altered[^1] ^= 1;
        Assert.IsNotType<RecordsFormatNewerException>(Assert.ThrowsAny<RecordsFileException>(() => RecordsFormat.Read(code, altered)));
        var unknown = (byte[])data.Clone();
        unknown[5] = 0;
        Assert.IsNotType<RecordsFormatNewerException>(Assert.ThrowsAny<RecordsFileException>(() => RecordsFormat.Read(code, unknown)));
    }

    [Fact]
    public void An_own_change_that_the_change_feed_told_of_before_it_was_recorded_is_passed_on_to_the_engine()
    {
        var records = New();
        records.AddStarting("file", "docs", "Budget.ods", false, "v1");
        var wanted = 0;
        records.ReleaseWanted += (_, _) => wanted++;

        // The user moves and renames the file on the Drive page. The Drive has done it and answers; before the answer
        // is back (and the change recorded), a sync folder's reading of the change feed shows the file in its new
        // place. No record says so yet: the gate holds it, and the feed's entry is dropped.
        records.Hold("file", 1, Seen("file", "archive", "Budget 2025.ods", "v1"), "Budget 2025.ods");
        Assert.Single(records.Held);
        Assert.Empty(records.PendingReleases);

        // The answer is back, and the change is recorded as this computer's own. It is no longer held, and it is among
        // what is shown to the engine again: the engine never saw the feed's entry, and without this the move would
        // not reach the sync folder until the folder was next listed.
        records.RecordMoved("file", "archive", "Budget 2025.ods");
        Assert.Empty(records.Held);
        Assert.Equal([("file", false)], records.PendingReleases);
        Assert.Equal(1, wanted);

        // The same for a removal; and a change recorded with nothing held asks for nothing.
        records.AddStarting("other", "docs", "old.txt", false, "v1");
        records.Hold("other", 1, ObservedItem.Gone(IdKey.Of("other")), string.Empty);
        records.RecordRemoved("other");
        Assert.Contains(("other", true), records.PendingReleases);
        Assert.Equal(2, wanted);
        records.RecordPresent("new", "docs", "new.txt", false, "v1", ContentA);
        Assert.Equal(2, wanted);
        Assert.Equal(2, records.PendingReleases.Count);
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
        Assert.False(records.CanStream(IdKey.Of("file"), IdKey.Of("v2")));
        Assert.DoesNotContain(records.NextFiles().SelectMany(f => f.Entries), e => e.Item == IdKey.Of("file"));

        // A download of another version (one accepted before, ending late) records nothing for this one.
        records.AcceptedContentArrived("file", IdKey.Of("v1"), ContentA);
        Assert.DoesNotContain(records.NextFiles().SelectMany(f => f.Entries), e => e.Item == IdKey.Of("file"));

        records.AcceptedContentArrived("file", IdKey.Of("v2"), ContentB);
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

    /// <summary>
    /// Third review, R4: removing a folder records the folder's removal only, and what was inside stayed "present" in
    /// this computer's records for ever. It is dropped with the folder's removal; an item moved out before stays.
    /// </summary>
    [Fact]
    public void What_was_inside_a_removed_folder_is_dropped_with_its_removal()
    {
        var records = New();
        records.RecordPresent("build", "root", "build", true, null, null);
        records.RecordPresent("obj", "build", "obj", true, null, null);
        records.RecordPresent("deep", "obj", "a.o", false, "v1", ContentA);
        records.RecordPresent("kept", "build", "kept.txt", false, "v1", ContentB);
        records.RecordPresent("kept", "root", "kept.txt", false, "v1", ContentB);
        records.RecordRemoved("build");
        records.Written(records.NextFiles(), records.ChangeCount);

        _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(1);
        for (var i = 0; i < 2001; i++)
        {
            records.RecordPresent($"n{i}", "root", $"n{i}", false, "v1", null);
        }

        var all = records.NextFiles();
        Assert.Equal(RecordsFileKind.Base, all[0].Kind);
        Assert.DoesNotContain(all[0].Entries, e => e.Item == IdKey.Of("build") || e.Item == IdKey.Of("obj") || e.Item == IdKey.Of("deep"));
        Assert.Contains(all[0].Entries, e => e.Item == IdKey.Of("kept"));
        records.Written(all, records.ChangeCount);
        Assert.Equal(2002, records.EntryCount);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public void An_item_whose_removal_is_no_longer_kept_is_one_no_DA_Drive_knows_of_not_one_as_found()
    {
        // Found at the start on both computers; then this one removes it.
        var here = New();
        var there = New();
        here.AddStarting("file", "root", "Report.odt", false, "v1");
        there.AddStarting("file", "root", "Report.odt", false, "v1");
        here.Remember("file");
        there.Remember("file");
        here.RecordRemoved("file");
        var first = here.NextFiles();
        here.Written(first, here.ChangeCount);
        Assert.All(first, f => Assert.Equal(ReceivedFile.Taken, there.Received(f)));
        Assert.True(there.Vouches(ObservedItem.Gone(IdKey.Of("file"))));

        // Past the time removals are kept, this computer writes all its entries anew, without the removal.
        _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(1);
        for (var i = 0; i < 2001; i++)
        {
            here.RecordPresent($"n{i}", "root", $"n{i}", false, "v1", null);
        }

        var later = here.NextFiles();
        Assert.DoesNotContain(later[0].Entries, e => e.Item == IdKey.Of("file"));
        here.Written(later, here.ChangeCount);
        Assert.All(later, f => Assert.Equal(ReceivedFile.Taken, there.Received(f)));

        // The server puts the file back, under its old version ID: on neither computer is it "as found" again.
        foreach (var records in new[] { here, there })
        {
            Assert.False(records.Vouches(Seen("file", "root", "Report.odt", "v1")), "back as it was found at the start");
            Assert.False(records.ExpectedContent(IdKey.Of("file"), IdKey.Of("v1")).Allowed, "downloaded with whatever content");
            Assert.DoesNotContain(records.RecordedChildren(IdKey.Of("root")), c => c.Id == "file");
            Assert.True(records.Vouches(ObservedItem.Gone(IdKey.Of("file"))));
        }
    }

    [Fact]
    [Trait("Attack", "Records")]
    public void A_removal_is_kept_while_another_computers_older_record_would_bring_the_item_back()
    {
        // The other computer made the file; this one removes it.
        var here = New();
        var there = New();
        there.RecordPresent("file", "root", "Report.odt", false, "v1", ContentA);
        var theirs = there.NextFiles();
        there.Written(theirs, there.ChangeCount);
        Assert.All(theirs, f => here.Received(f));
        here.RecordRemoved("file");
        var mine = here.NextFiles();
        here.Written(mine, here.ChangeCount);

        // The other computer has not read the removal (it is away, or no longer used: its files stay on the Drive).
        // However long ago the removal was, it is kept, or the other computer's "it is there" would count again.
        _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(1);
        for (var i = 0; i < 2001; i++)
        {
            here.RecordPresent($"n{i}", "root", $"n{i}", false, "v1", null);
        }

        var later = here.NextFiles();
        Assert.Contains(later[0].Entries, e => e.Item == IdKey.Of("file") && e.Removed);
        here.Written(later, here.ChangeCount);
        Assert.False(here.Vouches(Seen("file", "root", "Report.odt", "v1")), "put back by the server");

        // The other computer catches up: its own record of the file becomes the removal, and goes out in its next file.
        Assert.All(later, f => Assert.Equal(ReceivedFile.Taken, there.Received(f)));
        Assert.True(there.HasUnsentChanges);
        var caughtUp = Assert.Single(there.NextFiles());
        Assert.Contains(caughtUp.Entries, e => e.Item == IdKey.Of("file") && e.Removed);
        there.Written([caughtUp], there.ChangeCount);
        Assert.Equal(ReceivedFile.Taken, here.Received(caughtUp));

        // Now nothing says the file is there, and the removal is dropped with this computer's next file of all entries.
        for (var i = 0; i < 2001; i++)
        {
            here.RecordPresent($"m{i}", "root", $"m{i}", false, "v1", null);
        }

        Assert.DoesNotContain(here.NextFiles()[0].Entries, e => e.Item == IdKey.Of("file"));
    }

    [Fact]
    [Trait("Attack", "Records")]
    public void An_answer_counts_only_for_the_change_it_was_given_for()
    {
        var records = New();
        records.AddStarting("file", "root", "a.txt", false, "v1");
        records.Hold("file", 1, Seen("file", "root", "b.txt", "v1"), "b.txt");
        var shown = Assert.Single(records.Held);

        // Before the user answers, the server changes the item again: another change, held from now, with another token.
        _now += TimeSpan.FromMinutes(10);
        records.Hold("file", 1, Seen("file", "elsewhere", "b.txt", "v1"), "b.txt");
        var now = Assert.Single(records.Held);
        Assert.NotEqual(shown.Token, now.Token);
        Assert.Equal(_now, now.SinceUtc);

        Assert.Null(records.Accept(IdKey.Of("file"), shown.Token));
        Assert.Single(records.Held);
        Assert.False(records.Vouches(Seen("file", "elsewhere", "b.txt", "v1")));

        // The same state seen again keeps its time and its token.
        records.Hold("file", 1, Seen("file", "elsewhere", "b.txt", "v1"), "b.txt");
        Assert.Equal(now.Token, Assert.Single(records.Held).Token);
        Assert.NotNull(records.Accept(IdKey.Of("file"), now.Token));
        Assert.True(records.Vouches(Seen("file", "elsewhere", "b.txt", "v1")));
    }

    [Fact]
    public void An_accepted_change_waits_to_be_passed_on_until_the_engine_has_been_shown_the_item()
    {
        var records = New();
        records.AddStarting("file", "root", "a.txt", false, "v1");
        records.AddStarting("gone", "root", "gone.txt", false, "v1");
        records.Hold("file", 1, Seen("file", "root", "b.txt", "v1"), "b.txt");
        records.Hold("gone", 1, ObservedItem.Gone(IdKey.Of("gone")), string.Empty);

        records.Accept(IdKey.Of("file"));
        records.Accept(IdKey.Of("gone"));
        Assert.Equal([("file", false), ("gone", true)], records.PendingReleases.Order());

        // Kept across a restart: a change that could not be passed on before DA Drive stopped is passed on after.
        var restored = New();
        restored.Restore(records.Serialize());
        Assert.Equal([("file", false), ("gone", true)], restored.PendingReleases.Order());

        // The engine is shown the item as accepted: done. An item that has changed again is held, not passed on.
        Assert.True(restored.HasPendingRelease(1));
        Assert.False(restored.HasPendingRelease(2));
        restored.Passed(Seen("file", "root", "b.txt", "v1"), 2);
        Assert.Equal(2, restored.PendingReleases.Count);
        restored.Passed(Seen("file", "root", "b.txt", "v1"), 1);
        Assert.Equal([("gone", true)], restored.PendingReleases);
        restored.Hold("gone", 1, Seen("gone", "root", "back.txt", "v9"), "back.txt");
        Assert.Empty(restored.PendingReleases);
        Assert.False(restored.HasPendingRelease(1));
    }

    [Fact]
    public void Pending_changes_follow_their_folder_until_it_is_removed_or_the_item_is_gone()
    {
        var records = New();
        records.Hold("one", 1, Seen("one", "root", "a", "v1"), "a");
        records.Hold("two", 2, Seen("two", "other", "b", "v2"), "b");
        records.Accept(IdKey.Of("one"));
        records.Accept(IdKey.Of("two"));
        records.ForgetFolder(1);
        Assert.False(records.HasPendingRelease(1));
        Assert.True(records.HasPendingRelease(2));
        Assert.Equal([("two", false)], records.PendingReleases);
        records.ForgetRelease("two");
        Assert.False(records.HasPendingRelease(2));
    }

    [Fact]
    public void Ending_retries_keeps_the_folder_waiting_until_a_listing_shows_the_change()
    {
        var records = New();
        var seen = Seen("one", "root", "a", "v1");
        records.Hold("one", 1, seen, "a");
        records.Accept(seen.Item);
        records.WaitForListing("one");
        Assert.Empty(records.Releases(includeWaitingForListing: false));
        Assert.True(records.HasPendingRelease(1));
        Assert.True(records.NeedsListing(1));
        Assert.False(records.NeedsListing(2));

        var afterRestart = New();
        afterRestart.Restore(records.Serialize());
        Assert.Single(afterRestart.Releases(includeWaitingForListing: false));
        records.Passed(seen, 1);
        Assert.False(records.NeedsListing(1));
        Assert.Empty(records.PendingReleases);
    }

    /// <summary>
    /// Review of 16484d0: a change no engine took up says its folder must be compared with the Drive. An item moved to
    /// another sync folder meanwhile is never shown to this folder's engine, and the comparison the folder asked for did
    /// not let it go. What waited when a comparison began is let go of once it has listed the folder; what came to wait
    /// during it, and another folder's, wait on.
    /// </summary>
    [Fact]
    public void A_comparison_of_its_folder_lets_go_of_what_waited_for_it()
    {
        var records = New();
        foreach (var (id, folder) in new[] { ("one", 1), ("two", 2), ("late", 1) })
        {
            records.Hold(id, folder, Seen(id, "root", id, "v1"), id);
            records.Accept(IdKey.Of(id));
        }

        records.WaitForListing("one");
        records.WaitForListing("two");
        var waited = records.WaitingForListing(1);
        Assert.Equal("one", Assert.Single(waited.Releases).Id);

        records.WaitForListing("late");
        records.Listed(waited);
        Assert.Equal([("late", false), ("two", false)], records.PendingReleases.Order());
        Assert.True(records.NeedsListing(1));
        Assert.True(records.NeedsListing(2));

        // Only what still waits for a listing: after a restart each is passed on to the engines again, and a comparison
        // that began before does not let it go.
        var restarted = New();
        restarted.Restore(records.Serialize());
        restarted.Listed(records.WaitingForListing(1));
        restarted.Listed(records.WaitingForListing(2));
        Assert.Equal(2, restarted.PendingReleases.Count);

        records.Listed(records.WaitingForListing(2));
        records.Listed(records.WaitingForListing(1));
        Assert.Empty(records.PendingReleases);
    }

    [Fact]
    public void A_pending_change_from_format_two_waits_for_every_possible_owner()
    {
        var records = New();
        records.Hold("one", 2, Seen("one", "root", "a", "v1"), "a");
        records.Accept(IdKey.Of("one"));
        var earlier = records.Serialize()[..^sizeof(int)];
        earlier[0] = 2;

        var restored = New();
        restored.Restore(earlier);
        var before = restored.WaitingForListing(2);
        restored.WaitForListing("one");
        restored.Listed(before, [1, 2]);
        restored.Listed(restored.WaitingForListing(1), [1, 2]);
        restored.Listed(restored.WaitingForListing(1), [1, 2]);
        Assert.True(restored.HasPendingRelease(2));
        Assert.True(restored.NeedsListing(2));

        restored.Listed(restored.WaitingForListing(2), [1, 2]);
        Assert.Empty(restored.PendingReleases);
    }

    [Fact]
    public void A_pending_change_from_format_two_is_not_asked_of_an_archive()
    {
        var records = New();
        records.Hold("one", 2, Seen("one", "root", "a", "v1"), "a");
        records.Accept(IdKey.Of("one"));
        var earlier = records.Serialize()[..^sizeof(int)];
        earlier[0] = 2;

        var restored = New();
        restored.Restore(earlier);
        restored.WaitForListing("one");

        // Folder 3 is an archive, which is never compared: the warning is not shown on it, and the sync folders'
        // comparisons are all it waits for.
        Assert.True(restored.NeedsListing(3));
        Assert.False(restored.NeedsListing(3, includeUnowned: false));
        restored.Listed(restored.WaitingForListing(1), [1, 2]);
        Assert.True(restored.NeedsListing(2));
        restored.Listed(restored.WaitingForListing(2), [1, 2]);
        Assert.Empty(restored.PendingReleases);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_comparison_cannot_dismiss_a_newer_acceptance_of_the_same_item(int nextFolder)
    {
        var records = New();
        void Accept(int folderId, string revision)
        {
            records.Hold("one", folderId, Seen("one", "root", "a", revision), "a");
            records.Accept(IdKey.Of("one"));
            records.WaitForListing("one");
        }

        Accept(1, "v1");
        var first = records.WaitingForListing(1);
        Accept(nextFolder, "v2");
        records.Listed(first, [1, 2]);
        Assert.True(records.NeedsListing(nextFolder));
        if (nextFolder == 2)
        {
            records.Listed(records.WaitingForListing(1), [1, 2]);
            Assert.True(records.HasPendingRelease(2));
        }

        records.Listed(records.WaitingForListing(nextFolder), [1, 2]);
        Assert.Empty(records.PendingReleases);
    }

    [Fact]
    public void A_pending_change_from_format_two_is_retried_without_a_known_folder()
    {
        var records = New();
        records.Hold("one", 1, Seen("one", "root", "a", "v1"), "a");
        records.Accept(IdKey.Of("one"));
        var earlier = records.Serialize()[..^sizeof(int)];
        earlier[0] = 2;

        var restored = New();
        restored.Restore(earlier);
        Assert.True(restored.HasPendingRelease(1));
        restored.Passed(Seen("one", "root", "a", "v1"), 1);
        Assert.Empty(restored.PendingReleases);
    }

    [Fact]
    public void Records_kept_by_the_first_version_still_read()
    {
        // The first format: no newest-file-of-changes number per computer, and no changes waiting to be passed on.
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)1);
            writer.Write(7L);
            writer.Write(5L);
            writer.Write(3L);
            writer.Write(3L);
            writer.Write("records-folder");
            writer.Write7BitEncodedInt(0); // own
            writer.Write7BitEncodedInt(0); // own since the last file of all
            writer.Write7BitEncodedInt(1); // found at the start
            Key(writer, "file");
            Key(writer, "root");
            Key(writer, "v1");
            writer.Write((byte)0);
            writer.Write7BitEncodedInt64(0);
            writer.Write(_now.ToBinary());
            writer.Write("a.txt");
            writer.Write7BitEncodedInt(1); // other computers
            writer.Write(Guid.NewGuid().ToByteArray(bigEndian: true));
            writer.Write("desktop");
            writer.Write(4L);
            writer.Write(6L);
            writer.Write(_now.ToBinary());
            writer.Write7BitEncodedInt(0);
            writer.Write7BitEncodedInt(0);
            writer.Write7BitEncodedInt(0); // ids
            writer.Write7BitEncodedInt(0); // accepted
            writer.Write7BitEncodedInt(0); // bad content
            writer.Write7BitEncodedInt(0); // held
            writer.Write7BitEncodedInt(1); // started roots
            writer.Write("root");
        }

        var records = New();
        records.Restore(stream.ToArray());

        Assert.True(records.Vouches(Seen("file", "root", "a.txt", "v1")));
        Assert.True(records.HasStarted("root"));
        Assert.Equal("desktop", Assert.Single(records.OtherComputers).Name);
        Assert.Empty(records.PendingReleases);
        Assert.True(records.HasWrittenAll);

        static void Key(BinaryWriter writer, string id)
        {
            Span<byte> buffer = stackalloc byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(buffer, IdKey.Of(id));
            writer.Write(buffer);
        }
    }

    [Fact]
    public void What_is_kept_only_to_find_items_by_goes_with_them()
    {
        var records = New();
        records.AddStarting("folder", "root", "Work", true, null);
        records.AddStarting("inside", "folder", "a.txt", false, "v1");
        records.AddStarting("elsewhere", "other-root", "b.txt", false, "v1");
        records.Remember("seen once");
        records.MarkStarted("root");

        // The sync folder is no longer synced: what was found in it goes, and what is in another sync folder stays.
        records.ForgetStarted("root");
        Assert.Equal(1, records.StartingCount);
        Assert.True(records.Vouches(Seen("elsewhere", "other-root", "b.txt", "v1")));

        // The Drive IDs of items nothing speaks of any more are not kept for ever.
        records.Compact();
        Assert.Null(records.IdOf(IdKey.Of("seen once")));
        Assert.Null(records.IdOf(IdKey.Of("inside")));
        Assert.Equal("elsewhere", records.IdOf(IdKey.Of("elsewhere")));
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

    [Fact]
    public void Earlier_archive_records_stop_publishing_plain_names_and_still_check_revisions_after_unlock()
    {
        var records = new ChangeRecords(DADriveCode.New(), Guid.NewGuid(), "archive");
        records.RecordPresent("ordinary", "root", "public", false, "v1", null);
        records.RecordPresent("sub", "box", "private", true, null, null);
        records.RecordPresent("file", "sub", "secret.txt", false, "v2", ContentA);
        records.Written(records.NextFiles(), records.ChangeCount);
        records.ProtectArchive("box", null);
        Assert.True(records.HasUnsentChanges);
        var published = Assert.Single(records.NextFiles().SelectMany(f => f.Entries));
        Assert.Equal("public", published.Name);
        using var names = new NameCipher(FolderKey.New());
        records.ProtectArchive("box", names);
        Assert.True(records.Vouches(Seen("file", "sub", names.Encrypt("secret.txt"), "v2")));
        Assert.False(records.Vouches(Seen("file", "sub", names.Encrypt("secret.txt"), "v3")));
    }

    private static ObservedItem Seen(string id, string parent, string name, string revision) =>
        new(IdKey.Of(id), IdKey.Of(parent), name, false, IdKey.Of(revision), false);

    private static ObservedItem SeenFolder(string id, string parent, string name) =>
        new(IdKey.Of(id), IdKey.Of(parent), name, true, UInt128.Zero, false);

    private ChangeRecords New() => new(Code, Guid.NewGuid(), "this computer", () => _now);
}
