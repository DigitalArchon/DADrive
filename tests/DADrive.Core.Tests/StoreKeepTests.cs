// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.OnDemand;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// Review of 2e7d00a, finding 3: stopping a folder with files on demand kept the files made or changed there, and
/// deleted the rest of its store with it: a symbolic link made there (never synced) and an empty folder made there (not
/// on the Drive yet) went too, with no copy anywhere. Both are kept where the folder was shown.
/// </summary>
public sealed class StoreKeepTests : IDisposable
{
    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Links_and_empty_folders_made_there_are_kept_when_the_folder_is_stopped(bool keepDownloads, bool otherDisk)
    {
        Assert.SkipWhen(otherDisk && !Directory.Exists("/dev/shm"), "Needs a second file system");
        var store = Directory.CreateDirectory(_folder.Combine("store")).FullName;
        var shown = otherDisk
            ? Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName
            : Directory.CreateDirectory(_folder.Combine("shown")).FullName;
        try
        {
            File.CreateSymbolicLink(Path.Combine(store, "notes link"), "notes.txt");
            Directory.CreateDirectory(Path.Combine(store, "new folder"));
            Directory.CreateDirectory(Path.Combine(store, "deep", "empty inside"));
            File.CreateSymbolicLink(Path.Combine(store, "deep", "up"), "..");

            StoreRemoval.Keep(store, shown, keepDownloads, null, Ct);

            Assert.Equal("notes.txt", new FileInfo(Path.Combine(shown, "notes link")).LinkTarget);
            Assert.Equal("..", new FileInfo(Path.Combine(shown, "deep", "up")).LinkTarget);
            Assert.True(Directory.Exists(Path.Combine(shown, "new folder")));
            Assert.True(Directory.Exists(Path.Combine(shown, "deep", "empty inside")));

            // A second go (one cut short and begun again) finds them kept, and goes on.
            StoreRemoval.Keep(store, shown, keepDownloads, null, Ct);
            Assert.Equal("notes.txt", new FileInfo(Path.Combine(shown, "notes link")).LinkTarget);

            // Something else in a link's place stops it, and is not written over.
            if (otherDisk)
            {
                File.Delete(Path.Combine(shown, "notes link"));
                File.WriteAllText(Path.Combine(shown, "notes link"), "mine");
                Assert.Throws<KeptPlaceTakenException>(() => StoreRemoval.Keep(store, shown, keepDownloads, null, Ct));
                Assert.Equal("mine", File.ReadAllText(Path.Combine(shown, "notes link")));
            }
        }
        finally
        {
            if (otherDisk)
            {
                Directory.Delete(shown, recursive: true);
            }
        }
    }
}
