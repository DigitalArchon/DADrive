// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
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
public sealed class ScaleTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromHours(8);

    private readonly ProtonDriveHarness _drive = new();
    private readonly StringBuilder _report = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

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

        Note($"peak memory of the test process (service and stand-in Drive): {Process.GetCurrentProcess().PeakWorkingSet64 / 1e6:0} MB");
    }

    /// <summary>The five largest files the service keeps (records, databases), with their sizes.</summary>
    private string LargestFiles() => string.Join(", ",
        new[] { _drive.Paths.ConfigDirectory, _drive.Paths.DataDirectory }
            .Where(Directory.Exists)
            .SelectMany(d => new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories))
            .OrderByDescending(f => f.Length)
            .Take(5)
            .Select(f => $"{f.Name} {f.Length / 1e6:0.0} MB"));

    /// <summary>The files on the stand-in Drive, counted again if the service changed its list while it was counted.</summary>
    private long DriveFileCount()
    {
        while (true)
        {
            try
            {
                return _drive.Proton.Drive.Nodes.Count(n => n.Type == FakeDrive.LinkType.File && n.State == FakeDrive.LinkState.Active);
            }
            catch (InvalidOperationException)
            {
                // Changed while it was counted.
            }
        }
    }

    /// <summary>Waits, saying how far it is every minute, up to <see cref="Limit"/>.</summary>
    private async Task WaitAsync(DADriveService service, Func<bool> done, string what)
    {
        var lastNote = _clock.Elapsed;
        while (!done())
        {
            Assert.True(_clock.Elapsed < Limit, $"{what} did not finish within {Limit}");
            if (_clock.Elapsed - lastNote > TimeSpan.FromMinutes(1))
            {
                lastNote = _clock.Elapsed;
                Note($"{what}: {DriveFileCount()} files on the Drive, {service.GetState().Status}");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        }
    }

    /// <summary>
    /// A tree as a person's folders are: about twenty files a folder, five levels deep at most, mostly small files and
    /// a few large ones, of random (so incompressible) content, adding up to about <paramref name="totalBytes"/>.
    /// </summary>
    private static async Task<(long Written, int Folders)> WriteTreeAsync(string root, int count, long totalBytes)
    {
        // Sizes: 80% under 200 KB, 18% up to 20 MB, 2% up to 500 MB; then all scaled to the total.
        var random = new Random(20261201);
        var sizes = new double[count];
        for (var i = 0; i < count; i++)
        {
            var roll = random.NextDouble();
            sizes[i] = roll < 0.80 ? random.Next(1_000, 200_000) : roll < 0.98 ? random.Next(200_000, 20_000_000) : random.Next(20_000_000, 500_000_000);
        }

        var scale = totalBytes / sizes.Sum();
        var folders = new List<string> { root };
        long written = 0;
        var buffer = new byte[4 << 20];
        for (var i = 0; i < count; i++)
        {
            if (i % 20 == 0 && i > 0)
            {
                var parent = folders[random.Next(folders.Count)];
                if (Path.GetRelativePath(root, parent).Split('/').Length >= 5)
                {
                    parent = root;
                }

                folders.Add(Directory.CreateDirectory(Path.Combine(parent, $"folder {folders.Count:D5}")).FullName);
            }

            var size = Math.Max(1, (long)(sizes[i] * scale));
            var path = Path.Combine(folders[^1], $"file {i:D6}.bin");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                for (var left = size; left > 0; left -= buffer.Length)
                {
                    var part = (int)Math.Min(buffer.Length, left);
                    RandomNumberGenerator.Fill(buffer.AsSpan(0, part));
                    await file.WriteAsync(buffer.AsMemory(0, part), Ct);
                }
            }

            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            written += size;
        }

        return (written, folders.Count);
    }

    private void Note(string line)
    {
        var stamped = $"[{_clock.Elapsed:hh\\:mm\\:ss}] {line}";
        _report.AppendLine(stamped);
        TestContext.Current.SendDiagnosticMessage(stamped);
        if (Environment.GetEnvironmentVariable("DADRIVE_SCALE_REPORT") is { Length: > 0 } report)
        {
            File.WriteAllText(report, _report.ToString());
        }
    }
}
