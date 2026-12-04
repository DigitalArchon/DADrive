// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

/// <summary>What a download writes, held against what was signed for it and against the size it is said to have.</summary>
public sealed class Sha1WriteStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_was_written_matches_the_signed_digest_or_does_not()
    {
        var content = RandomNumberGenerator.GetBytes(300_000);
        var kept = new MemoryStream();
        using var written = new Sha1WriteStream(kept);
        await written.WriteAsync(content.AsMemory(0, 100_000), Ct);
        written.Write(content, 100_000, 200_000);

        Assert.Equal(content, kept.ToArray());
        Assert.Equal(300_000, written.Written);
        Assert.True(written.Matches(SHA1.HashData(content)));

        using var other = new Sha1WriteStream(new MemoryStream());
        other.Write(content);
        Assert.False(other.Matches(new byte[20]));

        // Nothing signed to hold it against (an old file without a digest): taken, as a download by sync takes it.
        using var unsigned = new Sha1WriteStream(new MemoryStream());
        unsigned.Write(content);
        Assert.True(unsigned.Matches(null));
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task A_download_that_brings_more_than_its_file_is_said_to_hold_is_stopped_before_it_fills_the_disk()
    {
        // A file said to be of 1,000 bytes: a server that sends block after block is stopped once what came is past
        // that and the allowance, not when the disk is full. (The check against what was signed comes only at the end.)
        var most = Sha1WriteStream.AtMostFor(1_000)!.Value;
        Assert.InRange(most, 1_000 + Sha1WriteStream.Allowance, 1_000 + Sha1WriteStream.Allowance + 1_000);
        var kept = new MemoryStream();
        using var written = new Sha1WriteStream(kept, most);
        var block = new byte[4 * 1024 * 1024];
        for (var i = 0; i < 4; i++)
        {
            await written.WriteAsync(block, Ct);
        }

        var refused = await Assert.ThrowsAsync<FileSystemClientException>(async () => await written.WriteAsync(block, Ct));
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, refused.ErrorCode);
        Assert.Throws<FileSystemClientException>(() => written.Write(block));
        Assert.Equal(4 * block.Length, kept.Length);

        // A size that is not known gives no limit, as before.
        Assert.Null(Sha1WriteStream.AtMostFor(-1));
    }

    [Fact]
    public void A_download_is_held_to_the_room_on_its_disk_as_it_goes_and_says_so_when_there_is_none()
    {
        const long MiB = 1024 * 1024;
        var whole = 100L * 1024 * MiB;
        var free = DiskRoom.LeftFreeAtMost + (40 * MiB);
        var room = new DiskRoom(() => (free, whole));
        var kept = new MemoryStream();
        using var written = new Sha1WriteStream(kept, atMost: null, room);
        var block = new byte[4 * MiB];

        // No size said (a file with no signed details): the room is the limit, looked at again as the download goes.
        for (var i = 0; i < 5; i++)
        {
            written.Write(block);
            free -= block.Length;
        }

        // Something else on the computer took most of what was left meanwhile: seen at the next look, at the latest
        // after another 16 MiB, and the download stops before it eats into what is left free.
        free = DiskRoom.LeftFreeAtMost + (2 * MiB);
        var refused = Assert.Throws<FileSystemClientException>(() =>
        {
            for (var i = 0; i < 10; i++)
            {
                written.Write(block);
                free -= block.Length;
            }
        });
        Assert.Equal(FileSystemErrorCode.FreeSpaceExceeded, refused.ErrorCode);
        Assert.Equal(DiskRoom.NoRoomText + ".", Failures.Describe(refused));
        Assert.True(kept.Length <= (20 * MiB) + Sha1WriteStream.RoomLookedAtEvery);

        // A file said to be larger than the room is refused before anything comes; one that fits is not.
        Assert.Throws<FileSystemClientException>(() => Sha1WriteStream.ThrowIfNoRoomFor(long.MaxValue / 4, new DiskRoom(() => (10 * MiB * 1024, whole))));
        Sha1WriteStream.ThrowIfNoRoomFor(100 * MiB, new DiskRoom(() => (10 * MiB * 1024, whole)));

        // A disk that cannot be asked: the size it is said to have is the only limit.
        Sha1WriteStream.ThrowIfNoRoomFor(long.MaxValue / 4, new DiskRoom(() => null));
    }

    [Fact]
    public void What_a_download_leaves_free_is_a_twentieth_of_a_small_disk()
    {
        const long MiB = 1024 * 1024;

        // A 256 MB stick: 12.8 MB left free, not 512 MB (which is more than the stick holds).
        Assert.Equal(256 * MiB / 20, DiskRoom.LeftFree(256 * MiB));
        Assert.Equal(DiskRoom.LeftFreeAtMost, DiskRoom.LeftFree(1024L * 1024 * MiB));
        Assert.Equal(200 * MiB - (256 * MiB / 20), new DiskRoom(() => (200 * MiB, 256 * MiB)).Spare());
    }
}
