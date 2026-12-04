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
    public void A_download_to_a_disk_is_capped_by_the_room_on_it_when_no_size_is_said_or_a_huge_one()
    {
        var here = Path.Combine(Path.GetTempPath(), "dad-cap-file.tmp");
        var room = new DriveInfo(Path.GetTempPath()).AvailableFreeSpace;

        // No size said (a file with no signed details): there was no limit at all.
        var unsaid = Sha1WriteStream.AtMostFor(-1, here);
        Assert.NotNull(unsaid);
        Assert.InRange(unsaid.Value, 0, room);

        // A size larger than the disk: the disk's room, with something left over.
        var huge = Sha1WriteStream.AtMostFor(long.MaxValue / 4, here);
        Assert.NotNull(huge);
        Assert.InRange(huge.Value, 0, room);

        // An ordinary file: its size and the allowance, as before.
        Assert.Equal(Sha1WriteStream.AtMostFor(1000), Sha1WriteStream.AtMostFor(1000, here));
    }
}
