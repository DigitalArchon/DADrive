// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

public sealed class FailingItemsTests
{
    private const FileSystemErrorCode NotAllowed = FileSystemErrorCode.UnauthorizedAccess;

    [Fact]
    public void A_folder_refused_by_Proton_is_marked_even_when_nothing_inside_it_was_tried()
    {
        var failing = new FailingItems(new ManualTime());
        failing.Record(1, "Scans/More", true, true, FileSystemErrorCode.TooManyChildren, null, toDrive: true);
        Assert.Contains("Proton takes no more items", failing.WhyFailing(1, "Scans/More", isFolder: true));
        Assert.Contains("Scans/More", failing.WhyFailing(1, "Scans", isFolder: true));
        failing.Record(1, "Scans/More", false, true, FileSystemErrorCode.Unknown, null);
        Assert.Null(failing.WhyFailing(1, "Scans/More", isFolder: true));
    }

    /// <summary>
    /// Review of 16 December, B2: a file whose upload waits for the program writing it (in a folder with files on
    /// demand) was named at once as one "this computer does not allow to be read or changed". It is not a failure:
    /// the folder names it, as waiting for the program, once it has waited a while.
    /// </summary>
    [Fact]
    public void A_file_waiting_for_the_program_writing_it_is_not_called_unreadable()
    {
        var failing = new FailingItems(new ManualTime());
        var refusal = DADrive.Sync.Safety.Refusal.Of(DADrive.Sync.Linux.FileSystem.OnDemand.OnDemandStore.StillWrittenRefusal, NotAllowed, 7L).Message;
        failing.Record(1, "logs/app.log", failed: true, ended: true, NotAllowed, refusal, toDrive: true);
        Assert.Null(failing.Describe(1));
        Assert.Null(failing.WhyFailing(1, "logs/app.log", isFolder: false));
    }

    /// <summary>
    /// Manual check of 18 December: a folder removed on the Drive while a file in it was being changed here stays, and
    /// the change goes up as a file of its own; its card said the folder was one "this computer does not allow to be
    /// read or changed". It says what is happening, in the activity list too.
    /// </summary>
    [Fact]
    public void A_folder_kept_for_a_change_made_in_it_says_so_not_that_it_may_not_be_read()
    {
        var failing = new FailingItems(new ManualTime());
        var refusal = DADrive.Sync.Safety.Refusal.Of(DADrive.Sync.Linux.FileSystem.NeverSynced.ChangedRefusal, NotAllowed, 7L).Message;
        failing.Record(1, "Projects/Draft", failed: true, ended: true, NotAllowed, refusal, toDrive: false);
        Assert.Equal(
            "An item here is not synced: Projects/Draft (it was removed on the Drive while a file in it was being changed here, and stays here until that change has gone up as a file of its own). It is tried again from time to time.",
            failing.Describe(1));
        Assert.Equal(
            "This folder was removed on the Drive while a file in it was being changed here; it stays here, and the change goes up as its own.",
            Failures.Describe(NotAllowed, refusal, toDrive: false));
    }

    [Fact]
    public void An_item_that_fails_for_a_lasting_reason_is_told_of_until_it_is_synced()
    {
        var failing = new FailingItems(new ManualTime());
        Assert.Null(failing.Describe(1));

        Assert.True(failing.Record(1, "Papers/sealed.pdf", failed: true, ended: true, NotAllowed, null));
        Assert.Equal(
            "An item here is not synced: Papers/sealed.pdf (this computer does not allow it to be read or changed). It is tried again from time to time.",
            failing.Describe(1));
        Assert.Null(failing.Describe(2));

        // Tried again and failing again: nothing new to say. Being tried is not yet being synced.
        Assert.False(failing.Record(1, "Papers/sealed.pdf", failed: false, ended: false, FileSystemErrorCode.Unknown, null));
        Assert.False(failing.Record(1, "Papers/sealed.pdf", failed: true, ended: true, NotAllowed, null));
        Assert.NotNull(failing.Describe(1));

        // More of them: counted, one named.
        failing.Record(1, "A too.txt", failed: true, ended: true, FileSystemErrorCode.InvalidName, null);
        failing.Record(2, "elsewhere.txt", failed: true, ended: true, NotAllowed, null);
        Assert.Equal("2 items here are not synced, A too.txt among them (its name cannot be used). They are tried again from time to time.", failing.Describe(1));

        // Synced after all: no longer told of.
        Assert.True(failing.Record(1, "A too.txt", failed: false, ended: true, FileSystemErrorCode.Unknown, null));
        Assert.True(failing.Record(1, "Papers/sealed.pdf", failed: false, ended: true, FileSystemErrorCode.Unknown, null));
        Assert.Null(failing.Describe(1));
        Assert.NotNull(failing.Describe(2));
        failing.Forget(2);
        Assert.False(failing.Any());
    }

    /// <summary>
    /// Proton takes only so many items in one folder. What it refuses for that is a lasting failure, said with why and
    /// what to do; and with more failing than are kept track of, the count is said to be that or more, not that.
    /// </summary>
    [Fact]
    public void Items_Proton_will_not_take_into_a_full_folder_are_told_of_with_what_to_do_and_counted_as_so_many_or_more()
    {
        var failing = new FailingItems(new ManualTime());
        Assert.True(failing.Record(1, "Scans/page 00001.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null, toDrive: true));
        var one = failing.Describe(1)!;
        Assert.StartsWith("An item here is not synced: Scans/page 00001.pdf (Proton takes no more items in the folder it is in: it lets one folder hold only so many, and does not say how many.", one, StringComparison.Ordinal);
        Assert.Contains("Move some of what is in that folder into another folder and the rest goes up; until then it is only on this computer", one, StringComparison.Ordinal);

        for (var i = 2; i <= FailingItems.Kept + 500; i++)
        {
            failing.Record(1, $"Scans/page {i:00000}.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null, toDrive: true);
        }

        Assert.StartsWith("1,000 items or more here are not synced, Scans/page 00001.pdf among them (Proton takes no more items", failing.Describe(1), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of 15 December: no more than a thousand items were kept track of for all sync folders together. One
    /// folder with that many failing left the failures of another unrecorded, and that other said nothing of what was
    /// not synced in it. Each folder is kept track of by itself, and one with more than are kept says "or more"
    /// whatever becomes of those that are.
    /// </summary>
    [Fact]
    public void A_folder_with_more_failing_items_than_are_kept_track_of_does_not_leave_another_folders_unsaid()
    {
        var time = new ManualTime();
        var failing = new FailingItems(time);
        for (var i = 1; i <= FailingItems.Kept + 500; i++)
        {
            failing.Record(1, $"Scans/page {i:00000}.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null, toDrive: true);
        }

        // The other folder's are recorded, each as it fails, and said.
        Assert.True(failing.Record(2, "Letters/private.txt", failed: true, ended: true, FileSystemErrorCode.UnauthorizedAccess, null, toDrive: true));
        Assert.True(failing.Record(2, "Letters/other.txt", failed: true, ended: true, FileSystemErrorCode.UnauthorizedAccess, null, toDrive: true));
        Assert.StartsWith("2 items here are not synced, Letters/other.txt among them", failing.Describe(2), StringComparison.Ordinal);
        Assert.StartsWith("Not synced: ", failing.WhyFailing(2, "Letters/private.txt", isFolder: false), StringComparison.Ordinal);
        Assert.StartsWith("1,000 items or more here are not synced", failing.Describe(1), StringComparison.Ordinal);

        // The first folder's kept items all sync: those beyond them, which could not be kept track of, are not unsaid.
        for (var i = 1; i <= FailingItems.Kept; i++)
        {
            failing.Record(1, $"Scans/page {i:00000}.pdf", failed: false, ended: true, FileSystemErrorCode.Unknown, null, toDrive: true);
        }

        Assert.Equal("Items here are not synced. They are tried again from time to time.", failing.Describe(1));
        Assert.True(failing.Any());

        // And as they fail again, there being room now, they are named.
        Assert.True(failing.Record(1, "Scans/page 01200.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null, toDrive: true));
        Assert.StartsWith("Items here are not synced, Scans/page 01200.pdf among them (Proton takes no more items", failing.Describe(1), StringComparison.Ordinal);

        // With nothing more said of those beyond for an hour, the folder says only what it keeps track of.
        time.Advance(FailingItems.PassingForgottenAfter - TimeSpan.FromMinutes(1));
        failing.Record(1, "Scans/page 01200.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null, toDrive: true);
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.StartsWith("An item here is not synced: Scans/page 01200.pdf", failing.Describe(1), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of 15 December: an item told of for a lasting reason was forgotten when a later try of it failed for one
    /// that would pass (Proton not reached just then). It is no more synced than it was, and stays told of.
    /// </summary>
    [Fact]
    public void An_item_failing_for_a_lasting_reason_stays_told_of_when_a_later_try_fails_for_a_passing_one()
    {
        var time = new ManualTime();
        var failing = new FailingItems(time);
        failing.Record(1, "Scans/page.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null, toDrive: true);
        var said = failing.Describe(1);
        Assert.NotNull(said);

        time.Advance(TimeSpan.FromMinutes(20));
        Assert.False(failing.Record(1, "Scans/page.pdf", failed: true, ended: true, FileSystemErrorCode.Offline, null, toDrive: true));
        Assert.Equal(said, failing.Describe(1));

        // Kept from that try on, as from any: still told of most of an hour later, and gone once it is synced.
        time.Advance(FailingItems.PassingForgottenAfter - TimeSpan.FromMinutes(1));
        Assert.Equal(said, failing.Describe(1));
        Assert.True(failing.Record(1, "Scans/page.pdf", failed: false, ended: true, FileSystemErrorCode.Unknown, null, toDrive: true));
        Assert.Null(failing.Describe(1));
    }

    /// <summary>
    /// The engine tries a failing item about every minute at first, then leaves longer and longer, up to half an hour,
    /// and says nothing meanwhile. The item is not forgotten for that silence: it was after three minutes, the card
    /// went quiet, and the folder said "Syncing" for good with the files only on this computer.
    /// </summary>
    [Theory]
    [InlineData(FileSystemErrorCode.TooManyChildren)]
    [InlineData(FileSystemErrorCode.UnauthorizedAccess)]
    [InlineData(FileSystemErrorCode.InvalidName)]
    [InlineData(FileSystemErrorCode.FreeSpaceExceeded)]
    [InlineData(FileSystemErrorCode.LocalStorageError)]
    public void An_item_that_keeps_failing_stays_told_of_while_the_engine_leaves_long_between_its_tries(FileSystemErrorCode lasting)
    {
        var clock = new ManualTime();
        var failing = new FailingItems(clock);
        failing.Record(1, "Scans/page 1.pdf", failed: true, ended: true, lasting, null, toDrive: true);

        // Half an hour of nothing said: still told of.
        clock.Advance(TimeSpan.FromMinutes(31));
        var said = failing.Describe(1)!;
        Assert.StartsWith("An item here is not synced: Scans/page 1.pdf (", said, StringComparison.Ordinal);
        Assert.EndsWith("It is tried again from time to time.", said, StringComparison.Ordinal);
        Assert.NotNull(failing.WhyFailing(1, "Scans/page 1.pdf", isFolder: false));

        // Tried again and failing again: told of for as long again. Synced: no longer told of.
        failing.Record(1, "Scans/page 1.pdf", failed: true, ended: true, lasting, null, toDrive: true);
        clock.Advance(TimeSpan.FromMinutes(45));
        Assert.NotNull(failing.Describe(1));
        Assert.True(failing.Record(1, "Scans/page 1.pdf", failed: false, ended: true, FileSystemErrorCode.Unknown, null));
        Assert.Null(failing.Describe(1));

        // One the engine says nothing more of at all is forgotten in the end, whoever looks for it or not.
        failing.Record(1, "Scans/page 2.pdf", failed: true, ended: true, lasting, null, toDrive: true);
        clock.Advance(FailingItems.PassingForgottenAfter + TimeSpan.FromMinutes(1));
        Assert.Null(failing.Describe(1));
        Assert.False(failing.Any());
    }

    /// <summary>
    /// A failing file that is deleted, or moved away, is one the engine says nothing more of. It is not told of for an
    /// hour after: once quiet for three minutes it is looked for, and forgotten if it is not there. Only what was going
    /// up (what could not be brought down is not here for that very reason), and not one tried again meanwhile.
    /// </summary>
    [Fact]
    public void A_failing_item_that_has_been_quiet_is_looked_for_and_forgotten_if_it_is_gone()
    {
        var clock = new ManualTime();
        var failing = new FailingItems(clock);
        failing.Record(1, "up/gone.pdf", failed: true, ended: true, NotAllowed, null, toDrive: true);
        failing.Record(1, "up/still here.pdf", failed: true, ended: true, NotAllowed, null, toDrive: true);
        failing.Record(1, "down/not here yet.pdf", failed: true, ended: true, FileSystemErrorCode.FreeSpaceExceeded, null, toDrive: false);
        failing.Record(2, "moved.pdf", failed: true, ended: true, FileSystemErrorCode.TooManyChildren, null);

        // Tried a moment ago: not looked for, and not forgotten on anyone's word.
        clock.Advance(FailingItems.ForgottenAfter - TimeSpan.FromSeconds(1));
        Assert.Empty(failing.Quiet());
        Assert.False(failing.Gone(1, "up/gone.pdf"));

        // Quiet for three minutes: those going up are to be looked for.
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal([(1, "up/gone.pdf"), (1, "up/still here.pdf")], failing.Quiet().Order());
        failing.Record(1, "up/still here.pdf", failed: true, ended: true, NotAllowed, null, toDrive: true);
        Assert.True(failing.Gone(1, "up/gone.pdf"));
        Assert.False(failing.Gone(1, "up/still here.pdf"));
        Assert.False(failing.Gone(1, "down/not here yet.pdf"));
        Assert.False(failing.Gone(1, "never failing.pdf"));
        Assert.StartsWith("2 items here are not synced, down/not here yet.pdf among them", failing.Describe(1), StringComparison.Ordinal);
        Assert.NotNull(failing.Describe(2));
    }

    /// <summary>
    /// What the Drive page says of a request that Proton would not have, or did not answer: why, and what to do. (A
    /// request given up at its time limit read "It did not work (TaskCanceledException)".)
    /// </summary>
    [Fact]
    public void A_full_folder_and_a_request_not_answered_in_time_are_each_said_as_what_they_are()
    {
        var full = new FileSystemClientException<string>("TooManyChildren", FileSystemErrorCode.TooManyChildren, "link-1");
        Assert.Equal(Failures.FullFolderText, Failures.Describe(full));
        Assert.StartsWith("Proton takes no more items in this folder", Failures.FullFolderText, StringComparison.Ordinal);
        Assert.Contains("Put it into another folder", Failures.FullFolderText, StringComparison.Ordinal);
        Assert.Equal("The Drive did not answer in time, so it was not done. Try again in a moment.", Failures.Describe(new TaskCanceledException()));
        Assert.Equal("The Drive did not answer in time.", Failures.Describe(new TimeoutException()));
    }

    [Fact]
    public void What_passes_by_itself_and_what_DA_Drive_itself_holds_is_not_told_of_here()
    {
        var failing = new FailingItems(new ManualTime());

        foreach (var passing in new[] { FileSystemErrorCode.SharingViolation, FileSystemErrorCode.TransferAbortedDueToFileChange, FileSystemErrorCode.Offline, FileSystemErrorCode.TimedOut, FileSystemErrorCode.RateLimited, FileSystemErrorCode.IntegrityFailure, FileSystemErrorCode.LastWriteTimeTooRecent })
        {
            Assert.False(failing.Record(1, "busy.odt", failed: true, ended: true, passing, null));
        }

        // A hold of DA Drive's own comes as "not allowed" too; it is shown where the user answers it.
        Assert.False(failing.Record(1, "damaged.jpg", failed: true, ended: true, NotAllowed, "Held: this file changed on the disk without being edited. Choose Restore or Keep in DA Drive."));
        Assert.Null(failing.Describe(1));

        // A refusal of DA Drive's own that is asked about nowhere else is said, in its own words, not as "not allowed".
        Assert.True(failing.Record(2, "Private/put in by mistake.txt", failed: true, ended: true, NotAllowed, "This is an encrypted folder, which is synced only as a sync folder of its own"));
        Assert.Equal(
            "An item here is not synced: Private/put in by mistake.txt (it is in an encrypted folder, which is synced only as a sync folder of its own, with your DA Drive code). It is tried again from time to time.",
            failing.Describe(2));

        // One that failed for a lasting reason and now fails for a passing one is no more synced than it was, and stays
        // told of until it is. (It was forgotten at that, as "about to be synced": review of 15 December.)
        failing.Record(1, "sealed.pdf", failed: true, ended: true, NotAllowed, null);
        Assert.False(failing.Record(1, "sealed.pdf", failed: true, ended: true, FileSystemErrorCode.SharingViolation, null));
        Assert.StartsWith("An item here is not synced: sealed.pdf", failing.Describe(1), StringComparison.Ordinal);
        Assert.True(failing.Record(1, "sealed.pdf", failed: false, ended: true, FileSystemErrorCode.Unknown, null));
        Assert.Null(failing.Describe(1));
    }

    [Fact]
    public void An_item_the_engine_says_no_more_of_is_forgotten_after_a_while()
    {
        // A failing file that is deleted: the engine has nothing more to try, and says nothing.
        var clock = new ManualTime();
        var failing = new FailingItems(clock);
        failing.Record(1, "sealed.pdf", failed: true, ended: true, NotAllowed, null);

        // Tried every minute: it stays for as long as it is.
        for (var minute = 0; minute < 5; minute++)
        {
            clock.Advance(TimeSpan.FromSeconds(62));
            Assert.NotNull(failing.Describe(1));
            failing.Record(1, "sealed.pdf", failed: true, ended: true, NotAllowed, null);
        }

        // Nothing more said of it: kept through the longest the engine leaves between two tries, and then forgotten.
        clock.Advance(FailingItems.PassingForgottenAfter - TimeSpan.FromSeconds(1));
        Assert.NotNull(failing.Describe(1));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(failing.Describe(1));
        Assert.False(failing.Any());
    }

    [Fact]
    public void An_item_that_fails_at_every_try_for_a_reason_that_should_pass_is_named_after_a_while()
    {
        // The Drive refuses it each time: a reason that would pass by itself, so nothing was said, and the folder said
        // "Syncing" for as long as it went on.
        var clock = new ManualTime();
        var failing = new FailingItems(clock);
        for (var tried = 1; tried < FailingItems.PassingTriesNamedAfter; tried++)
        {
            Assert.False(failing.Record(1, "report.pdf", failed: true, ended: true, FileSystemErrorCode.ServerError, null, toDrive: true));
            clock.Advance(TimeSpan.FromMinutes(3));
        }

        Assert.Null(failing.Describe(1));

        // The fifth try, more than ten minutes after the first: named, with why, and tried less often from now on.
        Assert.True(failing.Record(1, "report.pdf", failed: true, ended: true, FileSystemErrorCode.ServerError, null, toDrive: true));
        Assert.Equal(
            "An item here is not synced: report.pdf (it has failed at every try for a while: Proton's servers had a problem). It is tried again from time to time.",
            failing.Describe(1));

        // Tried half an hour later and failing again: still named; an hour with nothing said, and it goes.
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.NotNull(failing.Describe(1));
        failing.Record(1, "report.pdf", failed: true, ended: true, FileSystemErrorCode.ServerError, null, toDrive: true);
        clock.Advance(FailingItems.PassingForgottenAfter + TimeSpan.FromMinutes(1));
        Assert.Null(failing.Describe(1));

        // One that goes through in between starts the count again.
        for (var tried = 0; tried < FailingItems.PassingTriesNamedAfter; tried++)
        {
            failing.Record(2, "notes.txt", failed: true, ended: true, FileSystemErrorCode.NetworkError, null);
            clock.Advance(TimeSpan.FromMinutes(3));
            if (tried == 2)
            {
                failing.Record(2, "notes.txt", failed: false, ended: true, FileSystemErrorCode.Unknown, null);
            }
        }

        Assert.Null(failing.Describe(2));
    }

    [Fact]
    public void A_file_there_is_no_room_for_says_whether_the_Drive_or_this_computer_is_full()
    {
        var failing = new FailingItems(new ManualTime());
        failing.Record(1, "film.mkv", failed: true, ended: true, FileSystemErrorCode.FreeSpaceExceeded, null, toDrive: true);
        failing.Record(2, "film.mkv", failed: true, ended: true, FileSystemErrorCode.FreeSpaceExceeded, null, toDrive: false);
        Assert.Equal("An item here is not synced: film.mkv (there is not enough space left on your Drive). It is tried again from time to time.", failing.Describe(1));
        Assert.Equal("An item here is not synced: film.mkv (there is not enough space on this computer's disk). It is tried again from time to time.", failing.Describe(2));

        // The same in the activity list.
        Assert.Equal("There is not enough space left on your Drive.", Failures.Describe(FileSystemErrorCode.FreeSpaceExceeded, null, toDrive: true));
        Assert.Equal("There is not enough space on this computer's disk.", Failures.Describe(FileSystemErrorCode.FreeSpaceExceeded, null, toDrive: false));
        Assert.Equal("There is not enough space.", Failures.Describe(FileSystemErrorCode.FreeSpaceExceeded, null));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
