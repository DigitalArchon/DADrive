// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.OnDemand;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// How the mount of a folder with files on demand is doing, as the service reports it (mountsInfo): the performance
/// review of 12 December asked for the opens waiting, how long they take and what is still to be said to the mount to
/// be kept track of, with the mount program counted in the memory. Through the whole service and the real mount;
/// skipped where FUSE cannot be mounted by a user.
/// </summary>
public sealed class MountReportTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_mount_reports_its_program_the_opens_waiting_and_how_long_the_answered_took()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "first.txt"), "read at once");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "second.txt"), "read while the Drive holds it back");
        service.StartUpload(Path.Combine(sources, "first.txt"), remote);
        service.StartUpload(Path.Combine(sources, "second.txt"), remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "the uploads");

        var shown = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().OnDemand?.Mount == MountState.Mounted && File.Exists(Path.Combine(shown, "second.txt")), "the folder mounted, with the Drive's files");

        // Mounted, nothing opened yet: its program, and no times.
        var mounted = Assert.Single(service.MountsReport());
        Assert.Equal((added.Id, "Mounted"), (mounted.FolderId, mounted.State));
        Assert.True(mounted.ProcessId > 0 && mounted.PrivateBytes > 0 && mounted.Descriptors > 0 && mounted.Threads > 0, $"the program counted: {mounted}");
        Assert.Equal((0, 0L, null), (mounted.OpensWaiting, mounted.OpensAnswered, mounted.OpenMedianMs));

        Assert.Equal("read at once", await File.ReadAllTextAsync(Path.Combine(shown, "first.txt"), Ct));
        var once = Assert.Single(service.MountsReport());
        Assert.Equal(1, once.OpensAnswered);
        Assert.True(once.OpenMedianMs > 0 && once.Open95Ms >= once.OpenMedianMs && once.OpenLongestMs >= once.Open95Ms, $"the time it took: {once}");

        // A file the Drive holds back: its program is reported waiting, for longer and longer, until it gets it.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal) ? held.Task : null;
        Task<string>? reading = null;
        var waited = 0.0;
        try
        {
            reading = Task.Run(() => File.ReadAllTextAsync(Path.Combine(shown, "second.txt"), Ct), Ct);
            await _drive.WaitUntilAsync(() => service.MountsReport().Single() is { OpensWaiting: 1, OldestOpenSeconds: > 0 }, "the open reported waiting");
            var first = service.MountsReport().Single().OldestOpenSeconds!.Value;
            await _drive.WaitUntilAsync(() => (waited = service.MountsReport().Single().OldestOpenSeconds ?? 0) > first, "the wait reported longer");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            held.TrySetResult();
        }

        Assert.Equal("read while the Drive holds it back", await reading!.WaitAsync(TimeSpan.FromSeconds(60), Ct));
        var after = Assert.Single(service.MountsReport());
        Assert.Equal((0, null, 2L), (after.OpensWaiting, after.OldestOpenSeconds, after.OpensAnswered));
        // The held one took at least as long as it was seen waiting (the first may have taken longer still, under load).
        Assert.True(after.OpenLongestMs >= waited * 1000, $"the held one's wait counted: {after}, seen waiting {waited} s");
        await _drive.WaitUntilAsync(() => service.MountsReport().Single() is { LineQueued: 0, LineWritingSeconds: null }, "all said to the mount");
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
