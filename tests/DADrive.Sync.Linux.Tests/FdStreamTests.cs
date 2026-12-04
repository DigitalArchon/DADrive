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
}
