// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>
/// The stream Proton's transfers read a file through, and write a downloaded one through: its reads and writes for
/// them run on a thread of their own, so that one stuck on a disk that has stopped answering can be let go of. What
/// they read and write is as it was.
/// </summary>
public sealed class FdStreamTests : IDisposable
{
    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Reads_and_writes_that_do_not_hold_their_caller_read_and_write_what_they_did()
    {
        var path = _folder.Combine("file.bin");
        var content = RandomNumberGenerator.GetBytes(300_000);
        using (var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_CLOEXEC, "open", 0x180))
        {
            var stream = new FdStream(fd, writable: true, fileId: 1);
            await stream.WriteAsync(content.AsMemory(0, 100_000), Ct);
            await stream.WriteAsync(content.AsMemory(100_000), Ct);
            Assert.Equal(content.Length, stream.Position);

            // Asked to stop before it began: nothing is written.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.WriteAsync(new byte[10], new CancellationToken(canceled: true)).AsTask());
        }

        Assert.Equal(content, await File.ReadAllBytesAsync(path, Ct));

        using (var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_CLOEXEC, "open"))
        {
            var stream = new FdStream(fd, writable: false, fileId: 1);
            var back = new MemoryStream();
            await stream.CopyToAsync(back, 7_000, Ct);
            Assert.Equal(content, back.ToArray());

            stream.Position = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[10], new CancellationToken(canceled: true)).AsTask());
            Assert.Equal(0, stream.Position);
        }
    }
    /// <summary>
    /// Third review, H16: a download by sync wrote whatever came until the end's check: a server sending block after
    /// block filled the disk first. It stops past the size the file is said to have, and an allowance.
    /// </summary>
    [Fact]
    public async Task Writes_past_the_limit_are_refused_and_nothing_of_them_is_written()
    {
        var path = _folder.Combine("download.bin");
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_CLOEXEC, "open", 0x180);
        var stream = new FdStream(fd, writable: true, fileId: 1) { WriteLimit = 1000 };
        await stream.WriteAsync(new byte[600], Ct);
        stream.Write(new byte[400]);

        var refused = await Assert.ThrowsAsync<Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException<long>>(() => stream.WriteAsync(new byte[1], Ct).AsTask());
        Assert.Equal(Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.IntegrityFailure, refused.ErrorCode);
        Assert.Throws<Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException<long>>(() => stream.Write(new byte[1]));
        Assert.Equal(1000, new FileInfo(path).Length);

        Assert.Equal((16L * 1024 * 1024) + 1000 + 62, FdStream.LimitFor(1000));
        Assert.Null(FdStream.LimitFor(-1));
    }

    /// <summary>
    /// Sync-failure review of 6 December, item 129: a download by sync checked only that the disk had room for itself
    /// before it began, against the same free space as the downloads beside it, and several together could take the disk
    /// to nothing. It leaves the room every download leaves, looked at again as it writes.
    /// </summary>
    [Fact]
    public async Task A_download_stops_before_it_takes_the_room_every_download_leaves_free_looked_at_again_as_it_writes()
    {
        const int MiB = 1024 * 1024;
        var path = _folder.Combine("download.bin");
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_CLOEXEC, "open", 0x180);

        // Room for 20 MiB at first; something else then takes most of it.
        long? spare = 20 * MiB;
        var looks = 0;
        var stream = new FdStream(fd, writable: true, fileId: 1) { Room = _ => { looks++; return spare; } };
        await stream.WriteAsync(new byte[4 * MiB], Ct);
        await stream.WriteAsync(new byte[4 * MiB], Ct);
        Assert.Equal(1, looks);
        spare = 6 * MiB;
        await stream.WriteAsync(new byte[4 * MiB], Ct);
        Assert.Equal(2, looks);
        spare = 3 * MiB;
        var refused = await Assert.ThrowsAsync<Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException<long>>(() => stream.WriteAsync(new byte[4 * MiB], Ct).AsTask());
        Assert.Equal(Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.FreeSpaceExceeded, refused.ErrorCode);
        Assert.Equal(12L * MiB, new FileInfo(path).Length);

        // The disk itself, as asked: what is free less what is left free.
        var drive = new DriveInfo(_folder.Path);
        var asked = DiskReserve.Spare(fd);
        Assert.NotNull(asked);
        Assert.InRange(asked.Value, drive.AvailableFreeSpace - DiskReserve.LeftFree(drive.TotalSize) - (64L * MiB), drive.AvailableFreeSpace - DiskReserve.LeftFree(drive.TotalSize) + (64L * MiB));
        Assert.Equal(DiskReserve.LeftFreeAtMost, DiskReserve.LeftFree(1024L * 1024 * MiB));
        Assert.Equal(100L * MiB, DiskReserve.LeftFree(2000L * MiB));
    }

    /// <summary>
    /// Sync-failure review of 6 December, item 119: a write let go of (stuck on a disk that stopped answering) went on
    /// by the descriptor's number alone after its owner had closed it, and could land in whichever file was given that
    /// number next. The descriptor is now closed only once the write is over, and the write goes no further.
    /// </summary>
    [Fact]
    public async Task A_write_let_go_of_keeps_its_descriptor_until_it_ends_and_writes_nothing_more()
    {
        var path = _folder.Combine("download.bin");
        var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_CLOEXEC, "open", 0x180);
        var number = fd.Value;
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        // Held inside the write, as a stuck disk holds it.
        var stream = new FdStream(fd, writable: true, fileId: 1)
        {
            Room = _ =>
            {
                reached.Set();
                release.Wait(TimeSpan.FromSeconds(30));

                return null;
            },
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writing = stream.WriteAsync(new byte[1000], stop.Token).AsTask();
        Assert.True(reached.Wait(TimeSpan.FromSeconds(10), Ct));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);

        // Its owner closes the descriptor, and a file is opened: it is not given that number while the write goes on.
        fd.Dispose();
        var other = _folder.Combine("other.bin");
        using (var otherFd = LinuxFs.Open(Libc.AT_FDCWD, other, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_CLOEXEC, "open", 0x180))
        {
            Assert.NotEqual(number, otherFd.Value);
            Assert.Equal(path, new FileInfo($"/proc/self/fd/{number}").LinkTarget);

            // The write goes on, finds it was let go of, and writes nothing; then the descriptor is closed.
            release.Set();
            var until = DateTime.UtcNow.AddSeconds(10);
            while (new FileInfo($"/proc/self/fd/{number}").LinkTarget == path && DateTime.UtcNow < until)
            {
                await Task.Delay(10, Ct);
            }

            Assert.NotEqual(path, new FileInfo($"/proc/self/fd/{number}").LinkTarget);
        }

        Assert.Equal(0, new FileInfo(path).Length);
        Assert.Equal(0, new FileInfo(other).Length);
    }
}
