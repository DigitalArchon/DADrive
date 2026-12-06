// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class MixedTransferTests : ScaleWorkload
{
    [Fact(Explicit = true)]
    public async Task Concurrent_upload_and_download_in_separate_roots_finish_with_the_expected_contents()
    {
        var files = int.Parse(Environment.GetEnvironmentVariable("DADRIVE_SCALE_FILES") ?? "120", System.Globalization.CultureInfo.InvariantCulture);
        var bytes = long.Parse(Environment.GetEnvironmentVariable("DADRIVE_SCALE_BYTES") ?? "96000000", System.Globalization.CultureInfo.InvariantCulture);
        var seed = Directory.CreateDirectory(_drive.Folder.Combine("seed")).FullName;
        var downloads = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;
        var uploads = Directory.CreateDirectory(_drive.Folder.Combine("uploads")).FullName;
        await WriteTreeAsync(seed, files, bytes);
        await WriteTreeAsync(uploads, files, bytes);
        _drive.Proton.RecordRequests = false;
        _drive.Proton.Drive.BlobDirectory = Directory.CreateDirectory(_drive.Folder.Combine("blocks")).FullName;

        await using var service = await _drive.StartServiceAsync();
        var source = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Download from", Ct);
        var target = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Upload to", Ct);
        var first = await service.AddFolderAsync(seed, source, "Download from", Ct);
        await WaitAsync(service, () => DriveFileCount() == files && service.GetState().Status == OverallStatus.UpToDate, "seeding");
        await service.RemoveFolderAsync(first.Id, Ct);

        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var both = Task.WhenAll(uploading.Task, downloading.Task);
        _drive.Proton.HoldAnswer = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/storage/blocks")
            {
                uploading.TrySetResult();
            }
            else if (path.StartsWith("/storage/blobs/", StringComparison.Ordinal))
            {
                downloading.TrySetResult();
            }
            else
            {
                return null;
            }

            return both.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        };

        // Read counters from the actual SDK pool. Its public manager type is exposed by an internal SDK property.
        var pool = (Microsoft.IO.RecyclableMemoryStreamManager)typeof(Proton.Drive.Sdk.ProtonDriveClient)
            .GetProperty("MemoryStreamManager", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        void Sample(string phase)
        {
            using var process = Process.GetCurrentProcess();
            var free = pool.SmallPoolFreeSize + pool.LargePoolFreeSize;
            var used = pool.SmallPoolInUseSize + pool.LargePoolInUseSize;
            Note($"{phase}: RSS {process.WorkingSet64 / 1e6:F1} MB, GC committed {GC.GetGCMemoryInfo().TotalCommittedBytes / 1e6:F1} MB, "
                + $"pool free {free / 1e6:F1} MB, in use {used / 1e6:F1} MB");
        }

        Sample("after seeding");
        await service.AddFolderAsync(downloads, source, "Download from", Ct);
        await service.AddFolderAsync(uploads, target, "Upload to", Ct);
        await both.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Sample("both directions active");
        await WaitAsync(service, () => DriveFileCount() == files * 2 && service.GetState().Status == OverallStatus.UpToDate, "mixed sync", Sample);
        Sample("up to date");
        foreach (var path in Directory.EnumerateFiles(seed, "*", SearchOption.AllDirectories))
        {
            await using var original = File.OpenRead(path);
            await using var copy = File.OpenRead(Path.Combine(downloads, Path.GetRelativePath(seed, path)));
            Assert.Equal(await SHA256.HashDataAsync(original, Ct), await SHA256.HashDataAsync(copy, Ct));
        }

        await Task.Delay(TimeSpan.FromSeconds(30), Ct);
        Sample("30 seconds idle");

        // After the ordinary idle reading, estimate how much managed data remains reachable in the whole harness.
        var liveBytes = GC.GetTotalMemory(forceFullCollection: true);
        Note($"after diagnostic collection: managed heap {liveBytes / 1e6:F1} MB, {_drive.Log.Lines.Count} retained test log lines");
        var heap = GC.GetGCMemoryInfo();
        var largeObjectFragmentation = heap.GenerationInfo[3].FragmentationAfterBytes;
        Note($"after diagnostic collection: GC heap {heap.HeapSizeBytes / 1e6:F1} MB, fragmented {heap.FragmentedBytes / 1e6:F1} MB "
            + $"(large object heap {largeObjectFragmentation / 1e6:F1} MB), committed {heap.TotalCommittedBytes / 1e6:F1} MB");
        Sample("after diagnostic collection");
    }
}
