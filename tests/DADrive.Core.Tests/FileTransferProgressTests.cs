// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

public sealed class FileTransferProgressTests
{
    [Fact]
    public void Large_file_counts_use_64_bits_and_start_again_after_checking()
    {
        const long size = 17L << 30;
        var clock = new Clock();
        var reports = new List<(double, FileProgress?)>();
        var progress = new FileTransferProgress((fraction, file) => reports.Add((fraction, file)), clock);
        progress.StartFile(size, checking: true);
        clock.Seconds = 2;
        progress.Report(0.5);
        progress.Report(0.6);
        Assert.Equal(2, reports.Count);
        Assert.Equal(new FileProgress(size, true, size / 4), reports[^1].Item2);
        progress.StartFile(size);
        Assert.Equal(0, reports[^1].Item1);
        clock.Seconds = 6;
        progress.Report(0.25);
        Assert.Equal(new FileProgress(size, false, size / 16), reports[^1].Item2);
        progress.Report(1);
        progress.Report(0.1);
        Assert.Equal(1, reports[^1].Item1);
    }

    [Fact]
    public async Task The_check_pass_hashes_the_last_short_read_and_honours_cancel()
    {
        using var root = new TestFolder();
        var path = root.Combine("large");
        var data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 17);
        File.WriteAllBytes(path, data);
        var reports = new List<FileProgress?>();
        var progress = new FileTransferProgress((_, file) => reports.Add(file), TimeProvider.System);
        var hash = await ProtonDriveBrowser.Sha1Async(path, progress, TestContext.Current.CancellationToken);
        Assert.Equal(SHA1.HashData(data), hash.ToArray());
        Assert.True(reports.First()!.Checking);
        Assert.False(reports.Last()!.Checking);
        using var stop = new CancellationTokenSource();
        var cancel = new FileTransferProgress((fraction, _) => { if (fraction > 0) stop.Cancel(); }, TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProtonDriveBrowser.Sha1Async(path, cancel, stop.Token));
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }
}
