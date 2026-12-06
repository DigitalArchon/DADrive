// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A first upload at the size of a real trial, through Proton's own client code and real cryptography, against the
/// stand-in Drive with its blocks on disk. Hours long, so it runs only when asked for:
/// <c>DADrive.Core.Tests --filter-class "*ScaleTests" --explicit only</c>. Its size comes from the environment:
/// <c>DADRIVE_SCALE_FILES</c> (60,000 by default), <c>DADRIVE_SCALE_BYTES</c> (120 GB by default),
/// <c>DADRIVE_SCALE_DIR</c> (the folder for the files and the Drive's blocks; a temporary one by default), and it
/// writes what it measured to <c>DADRIVE_SCALE_REPORT</c> if set.
/// </summary>
public sealed class ScaleTests : ScaleWorkload
{
    [Fact(Explicit = true)]
    public async Task A_first_upload_of_a_whole_trials_files_goes_through_and_a_restart_uploads_nothing_again()
    {
        var files = int.Parse(Environment.GetEnvironmentVariable("DADRIVE_SCALE_FILES") ?? "60000", System.Globalization.CultureInfo.InvariantCulture);
        var bytes = long.Parse(Environment.GetEnvironmentVariable("DADRIVE_SCALE_BYTES") ?? "120000000000", System.Globalization.CultureInfo.InvariantCulture);
        var work = Environment.GetEnvironmentVariable("DADRIVE_SCALE_DIR") is { Length: > 0 } given ? given : _drive.Folder.Combine("scale");
        var local = Directory.CreateDirectory(Path.Combine(work, "Sync here")).FullName;
        _drive.Proton.Drive.BlobDirectory = Directory.CreateDirectory(Path.Combine(work, "drive-blocks")).FullName;
        _drive.Proton.RecordRequests = false;

        var (written, folders) = await WriteTreeAsync(local, files, bytes);
        Note($"wrote {files} files ({written / 1e9:0.0} GB) in {folders} folders");

        long driveFiles;
        TimeSpan stopping;
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            var started = _clock.Elapsed;
            await service.AddFolderAsync(local, remote, "Sync", Ct);

            await WaitAsync(service, () => DriveFileCount() >= files && service.GetState().Status == OverallStatus.UpToDate, "the first upload");
            var took = _clock.Elapsed - started;
            Note($"first upload: {took:hh\\:mm\\:ss}, {written / 1e6 / took.TotalSeconds:0.0} MB/s, {files / took.TotalSeconds:0.0} files/s");

            var state = service.GetState();
            Assert.Empty(state.HeldMassRemovals);
            Assert.Empty(state.HeldFolderRemovals);
            Assert.Empty(state.HeldDriveItems ?? []);
            Assert.Empty(state.DamagedFiles ?? []);
            Assert.DoesNotContain(state.Activity, a => a.Status == ActivityStatus.Failed);
            Note($"state message: {Protocol.ToNode(state)!.ToJsonString().Length / 1024} KB");
            driveFiles = DriveFileCount();
            Assert.Equal(files, driveFiles);
            Note($"the service's largest files: {LargestFiles()}");
            stopping = _clock.Elapsed;
        }

        Note($"stop: {(_clock.Elapsed - stopping).TotalSeconds:0.0} s");

        // Started again: the whole folder is looked over, and nothing goes up a second time.
        var restarted = _clock.Elapsed;
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await WaitAsync(service, () => service.GetState().Status == OverallStatus.UpToDate, "the restart");
            Note($"restart to up to date: {_clock.Elapsed - restarted:hh\\:mm\\:ss}");
            await Task.Delay(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(driveFiles, DriveFileCount());
            Assert.All(_drive.Proton.Drive.Nodes.Where(n => n.Type == FakeDrive.LinkType.File), n => Assert.Single(n.Revisions));
        }

        Note($"peak memory of the test process (service and stand-in Drive): {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1e6:0} MB");
    }

    /// <summary>The five largest files the service keeps (records, databases), with their sizes.</summary>
    private string LargestFiles() => string.Join(", ",
        new[] { _drive.Paths.ConfigDirectory, _drive.Paths.DataDirectory }
            .Where(Directory.Exists)
            .SelectMany(d => new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories))
            .OrderByDescending(f => f.Length)
            .Take(5)
            .Select(f => $"{f.Name} {f.Length / 1e6:0.0} MB"));
}
