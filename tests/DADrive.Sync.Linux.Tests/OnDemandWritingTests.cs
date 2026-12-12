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

        // An upload refused while it was open: tried again at its close, once.
        store.NoteWriting(6, open: true);
        store.NoteWriting(7, open: true);
        Assert.True(store.IsBeingWritten(6));
        Assert.True(store.IsBeingWritten(6));
        Assert.False(store.IsBeingWritten(8));
        store.NoteWriting(7, open: false);
        Assert.Equal(0, asked);
        store.NoteWriting(6, open: false);
        Assert.Equal(1, asked);
        Assert.False(store.IsBeingWritten(6));
        store.NoteWriting(6, open: false);
        Assert.Equal(1, asked);

        // The mount ended with one refused still open: what it said is open is not any more.
        store.NoteWriting(9, open: true);
        Assert.True(store.IsBeingWritten(9));
        store.ForgetWriting();
        Assert.Equal(2, asked);
        Assert.False(store.IsBeingWritten(9));
        store.ForgetWriting();
        Assert.Equal(2, asked);
    }
}
