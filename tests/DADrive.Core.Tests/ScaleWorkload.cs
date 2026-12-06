// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public abstract class ScaleWorkload : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromHours(8);

    // A long scale run still needs recent diagnostics without retaining a string for every operation.
    private protected readonly ProtonDriveHarness _drive = new() { Log = new RecordingLogger(keepOnlyRecent: true) };
    private readonly StringBuilder _report = new();
    private protected readonly Stopwatch _clock = Stopwatch.StartNew();

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    /// <summary>The files on the stand-in Drive, counted again if the service changed its list while it was counted.</summary>
    private protected long DriveFileCount()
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
    private protected async Task WaitAsync(DADriveService service, Func<bool> done, string what, Action<string>? sample = null)
    {
        var lastNote = _clock.Elapsed;
        while (!done())
        {
            Assert.True(_clock.Elapsed < Limit, $"{what} did not finish within {Limit}");
            if (_clock.Elapsed - lastNote > TimeSpan.FromMinutes(1))
            {
                lastNote = _clock.Elapsed;
                sample?.Invoke(what);
                Note($"{what}: {DriveFileCount()} files on the Drive, {service.GetState().Status}");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        }
    }

    /// <summary>
    /// A tree as a person's folders are: about twenty files a folder, five levels deep at most, mostly small files and
    /// a few large ones, of random (so incompressible) content, adding up to about <paramref name="totalBytes"/>.
    /// </summary>
    private protected static async Task<(long Written, int Folders)> WriteTreeAsync(string root, int count, long totalBytes)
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
            // The reusable buffer above already batches writes. A 1 MiB stream buffer would allocate on the large object heap even for a tiny file.
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.Asynchronous))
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

    private protected void Note(string line)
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
