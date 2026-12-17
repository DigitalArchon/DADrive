// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.OnDemand;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Sync.Linux.Tests;

/// <summary>What the store keeps of files a program has open for writing through the mount.</summary>
public sealed class OnDemandWritingTests
{
    [Fact]
    public void A_files_close_asks_for_its_upload_again_only_when_one_was_refused_while_it_was_written()
    {
        using var folder = new TestFolder();
        var store = new OnDemandStore(folder.Path, NullLogger.Instance);
        var asked = 0;
        store.WritingEnded += () => asked++;

        // Opened, written and closed with no upload tried meanwhile: its close is a change like any other, and nothing
        // that failed before in the folder is tried again for it.
        store.NoteWriting(5, open: true);
        store.NoteWriting(5, open: false);
        Assert.Equal(0, asked);

        // An upload refused while it was open: tried again at its close, once. Looking whether it is written (the
        // download cache does, before it frees a file) is not an upload refused.
        store.NoteWriting(6, open: true);
        store.NoteWriting(7, open: true);
        Assert.True(store.IsBeingWritten(7));
        Assert.True(store.HoldsUpload(6, "a/six"));
        Assert.True(store.HoldsUpload(6, "a/six"));
        Assert.False(store.HoldsUpload(8, "eight"));
        store.NoteWriting(7, open: false);
        Assert.Equal(0, asked);
        store.NoteWriting(6, open: false);
        Assert.Equal(1, asked);
        Assert.False(store.IsBeingWritten(6));
        store.NoteWriting(6, open: false);
        Assert.Equal(1, asked);

        // The mount ended with one refused still open: what it said is open is not any more.
        store.NoteWriting(9, open: true);
        Assert.True(store.HoldsUpload(9, "nine"));
        store.ForgetWriting();
        Assert.Equal(2, asked);
        Assert.False(store.IsBeingWritten(9));
        store.ForgetWriting();
        Assert.Equal(2, asked);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Pass(TimeSpan time) => _ticks += time.Ticks;
    }

    /// <summary>
    /// Review of 16 December, B2: a file a program kept open for writing for more than two minutes was uploaded as it
    /// was then, perhaps half written, and could be called synced; and the download cache could free it. It waits for as
    /// long as the program has it open, and after two minutes the folder names it, so that it is not unsynced unsaid.
    /// </summary>
    [Fact]
    public void A_file_open_for_writing_waits_for_its_close_however_long_and_is_named_after_a_while()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var store = new OnDemandStore(folder.Path, NullLogger.Instance) { Time = clock };
        var held = 0;
        store.UploadHeld += () => held++;

        store.NoteWriting(5, open: true);
        store.NoteWriting(6, open: true);
        Assert.True(store.HoldsUpload(5, Path.Combine(store.StorePath, "logs/app.log")));
        Assert.True(store.HoldsUpload(5, Path.Combine(store.StorePath, "logs/app.log")));
        Assert.Equal(1, held);
        clock.Pass(OnDemandStore.UsualWritingNamedAfter - TimeSpan.FromSeconds(1));
        Assert.Empty(store.WaitingForWriters());

        // Named after two minutes; still held after a day. One whose upload was never tried is not named.
        clock.Pass(TimeSpan.FromSeconds(1));
        Assert.Equal(["logs/app.log"], store.WaitingForWriters());
        clock.Pass(TimeSpan.FromDays(1));
        Assert.True(store.IsBeingWritten(5));
        Assert.True(store.HoldsUpload(5, "logs/app.log"));
        Assert.Equal(["logs/app.log"], store.WaitingForWriters());

        // Closed: let go, and no longer named.
        store.NoteWriting(5, open: false);
        Assert.False(store.IsBeingWritten(5));
        Assert.Empty(store.WaitingForWriters());
    }

    /// <summary>
    /// "Upload now" (B2 of the review of 16 December): a file the folder names as waiting for its program goes up as it
    /// is, and whenever it changes, until it is closed; one not named yet is not touched by it, and once closed and
    /// opened again it waits as any file does.
    /// </summary>
    [Fact]
    public void Upload_now_lets_a_named_file_go_up_while_open_until_it_is_closed()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var store = new OnDemandStore(folder.Path, NullLogger.Instance) { Time = clock };
        var asked = 0;
        store.WritingEnded += () => asked++;

        store.NoteWriting(5, open: true);
        Assert.True(store.HoldsUpload(5, "db/data.db"));
        Assert.Equal(0, store.UploadWhileOpen());
        Assert.Equal(0, asked);

        clock.Pass(OnDemandStore.UsualWritingNamedAfter);
        Assert.Equal(["db/data.db"], store.WaitingForWriters());
        Assert.Equal(1, store.UploadWhileOpen());
        Assert.Equal(1, asked);
        Assert.False(store.HoldsUpload(5, "db/data.db"));
        Assert.False(store.HoldsUpload(5, "db/data.db"));
        Assert.Empty(store.WaitingForWriters());
        Assert.True(store.IsBeingWritten(5));

        // Closed, and opened again: it waits again.
        store.NoteWriting(5, open: false);
        store.NoteWriting(5, open: true);
        Assert.True(store.HoldsUpload(5, "db/data.db"));
    }
}
