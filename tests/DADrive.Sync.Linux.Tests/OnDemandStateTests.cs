// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>The state kept on an item of a store: read from its bytes, and read for each item as a folder is listed.</summary>
public sealed class OnDemandStateTests
{
    [Theory]
    [InlineData("v1", null, false, false, null)]
    [InlineData("v1 p=12345:638000000000000000 k s=12345:638000000000000001", 12345L, true, false, 12345L)]
    [InlineData("v1 k f", null, true, true, null)]
    [InlineData("v1 s=0:0", null, false, false, 0L)]
    public void A_state_is_read_from_its_bytes_as_it_is_written(string text, long? driveSize, bool keep, bool free, long? inSyncSize)
    {
        Assert.True(OnDemandState.TryParse(Encoding.UTF8.GetBytes(text), out var state));
        Assert.Equal(driveSize, state.DriveSize);
        Assert.Equal(keep, state.Keep);
        Assert.Equal(free, state.Free);
        Assert.Equal(inSyncSize, state.InSyncSize);
        if (driveSize is not null)
        {
            Assert.Equal(638000000000000000, state.DriveTicks);
            Assert.Equal(638000000000000001, state.InSyncTicks);
        }

        // And written again as it was read.
        Assert.True(OnDemandState.TryParse(Encoding.UTF8.GetBytes(state.Format()), out var again));
        Assert.Equal(state, again);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2 p=1:0")]
    [InlineData("v1 ")]
    [InlineData(" v1")]
    [InlineData("v1  k")]
    [InlineData("v1 p=12345")]
    [InlineData("v1 p=")]
    [InlineData("v1 p=:5")]
    [InlineData("v1 p=5:")]
    [InlineData("v1 p=-1:0")]
    [InlineData("v1 p=+1:0")]
    [InlineData("v1 p=1:0 p=2:0")]
    [InlineData("v1 k k")]
    [InlineData("v1 f f")]
    [InlineData("v1 s=1:0 s=1:0")]
    [InlineData("v1 x")]
    [InlineData("v1 K")]
    [InlineData("v1 p=1:9999999999999999999")]
    [InlineData("v1 p=1:3155378975999999999 s=1:3155378976000000000")]
    [InlineData("v1 p=１:0")]
    [InlineData("v1\tk")]
    [InlineData("v1 k\n")]
    public void A_state_that_is_not_as_DA_Drive_writes_it_is_not_read_as_any_state(string text)
    {
        Assert.False(OnDemandState.TryParse(Encoding.UTF8.GetBytes(text), out var state));
        Assert.Equal(default, state);
    }

    [Fact]
    public void Bytes_that_are_not_text_are_not_a_state()
    {
        Assert.False(OnDemandState.TryParse([(byte)'v', (byte)'1', (byte)' ', 0xFF, 0xFE], out _));
        Assert.False(OnDemandState.TryParse([0xEF, 0xBB, 0xBF, (byte)'v', (byte)'1'], out _));
    }

    [Fact]
    public void A_stores_folder_is_listed_with_each_items_state_and_one_that_cannot_be_read_is_not_one_that_has_none()
    {
        using var folder = new TestFolder();
        Directory.CreateDirectory(folder.Combine("kept folder"));
        Directory.CreateDirectory(folder.Combine("plain folder"));
        foreach (var name in new[] { "away.txt", "here.txt", "kept.txt", "no state.txt", "damaged.txt" })
        {
            File.WriteAllText(folder.Combine(name), name == "away.txt" ? string.Empty : "content");
        }

        File.CreateSymbolicLink(folder.Combine("link"), folder.Combine("kept.txt"));
        Write(folder.Combine("away.txt"), new OnDemandState().Placeholder(1234, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Write(folder.Combine("here.txt"), new OnDemandState().InSyncAt(7, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Write(folder.Combine("kept.txt"), new OnDemandState(Keep: true));
        Write(folder.Combine("kept folder"), new OnDemandState(Keep: true));
        // A state that is there and cannot be read (a size no state has).
        Write(folder.Combine("damaged.txt"), new OnDemandState(DriveSize: -1));

        var entries = FolderEntries.List(folder.Path, folder.Path, 100, onDemand: true).ToDictionary(e => e.Name);
        Assert.True(entries["away.txt"].OnDemand is { IsPlaceholder: true, DriveSize: 1234, Keep: false });
        Assert.True(entries["here.txt"].OnDemand is { IsPlaceholder: false, Keep: false, InSyncSize: 7 });
        Assert.True(entries["kept.txt"].OnDemand is { IsPlaceholder: false, Keep: true });
        Assert.True(entries["kept folder"].OnDemand is { Keep: true });
        Assert.Equal(default(OnDemandState), entries["plain folder"].OnDemand);
        Assert.Equal(default(OnDemandState), entries["no state.txt"].OnDemand);
        Assert.Null(entries["damaged.txt"].OnDemand);
        Assert.Null(entries["link"].OnDemand);

        // Not asked for (any other sync folder): nothing is opened, and nothing said.
        Assert.All(FolderEntries.List(folder.Path, folder.Path, 100), e => Assert.Null(e.OnDemand));
    }

    private static void Write(string path, OnDemandState state)
    {
        using var item = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY, "open");
        state.Write(item, 0);
    }
}
