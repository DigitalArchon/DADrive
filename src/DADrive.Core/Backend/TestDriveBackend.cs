// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DADrive.Sync.TestDrive;

namespace DADrive.Core.Backend;

/// <summary>
/// The in-memory stand-in for a Drive account. Nothing leaves the computer; everything is gone when the
/// sync service stops. For development and tests only.
/// </summary>
public sealed class TestDriveBackend : IDriveBackend
{
    private readonly FakeRemoteFactories _factories;

    public TestDriveBackend(FakeDrive? drive = null)
    {
        Drive = drive ?? new FakeDrive();
        _factories = new FakeRemoteFactories(Drive);
        Browser = new TestDriveBrowser(Drive);
    }

    public FakeDrive Drive { get; }

    public string Kind => "test";

    public string AccountId => "test";

    public string? ConnectionProblem => null;

    public string AccountName => "Test Drive (nothing leaves this computer)";

    public string VolumeId => FakeDrive.VolumeId;

    public string ShareId => FakeDrive.ShareId;

    public string RootFolderId => Drive.RootId;

    public IRemoteFileSystemClientFactory FileSystemClients => _factories;

    public IRemoteEventLogClientFactory EventLogClients => _factories;

    public IDriveBrowser Browser { get; }

    public Task<StorageUse> GetStorageUseAsync(CancellationToken cancellationToken)
    {
        var used = Drive.UsedBytes();

        return Task.FromResult(new StorageUse(used, 5L * 1024 * 1024 * 1024));
    }

    // The stand-in is always there and never signs out by itself.
    public event EventHandler? ConnectionChanged
    {
        add { }
        remove { }
    }

    public event EventHandler<string>? Ended
    {
        add { }
        remove { }
    }

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class TestDriveBrowser(FakeDrive drive) : IDriveBrowser
    {
        public Task<IReadOnlyList<DriveItem>> ListAsync(string folderId, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<DriveItem>>(
                drive.ListFolder(folderId).Select(i => new DriveItem(i.Id, i.ParentId, i.Name, i.IsFolder, i.Size, i.Modified)).ToList());
        }

        public Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken) =>
            Task.FromResult(drive.CreateFolderIn(parentId, name));

        public Task<IReadOnlyList<string>> AncestryAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult(drive.AncestryOf(id));

        public Task<IReadOnlyList<string>> AncestryThroughTrashAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult(drive.AncestryThroughTrashOf(id));

        public Task RenameAsync(string id, string newName, CancellationToken cancellationToken)
        {
            drive.RenameItem(id, newName);

            return Task.CompletedTask;
        }

        public Task MoveAsync(string id, string newParentId, CancellationToken cancellationToken)
        {
            drive.MoveItem(id, newParentId);

            return Task.CompletedTask;
        }

        public Task TrashAsync(string id, CancellationToken cancellationToken)
        {
            drive.TrashItem(id);

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<DriveItem> EnumerateTrashAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            foreach (var i in drive.ListTrash())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var above = drive.NamesDownTo(i.ParentId);

                yield return new DriveItem(i.Id, i.ParentId, i.Name, i.IsFolder, i.Size, i.Modified, TrashedUtc: i.Trashed, Location: above is null ? null : string.Join('/', above.Prepend("My files")));
            }
        }

        public Task<IReadOnlyList<TrashFailure>> RestoreFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
            Task.FromResult(Each(ids, drive.RestoreItem));

        public Task<IReadOnlyList<TrashFailure>> DeleteFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
            Task.FromResult(Each(ids, drive.DeleteTrashedItem));

        public Task<IReadOnlyDictionary<string, DateTime?>?> TrashedNowAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
        {
            var asked = ids.ToHashSet(StringComparer.Ordinal);
            IReadOnlyDictionary<string, DateTime?> now = drive.ListTrash().Where(i => asked.Contains(i.Id)).ToDictionary(i => i.Id, i => (DateTime?)i.Trashed, StringComparer.Ordinal);

            return Task.FromResult<IReadOnlyDictionary<string, DateTime?>?>(now);
        }

        private static IReadOnlyList<TrashFailure> Each(IReadOnlyList<string> ids, Action<string> act)
        {
            var failed = new List<TrashFailure>();
            foreach (var id in ids)
            {
                try
                {
                    act(id);
                }
                catch (Exception ex) when (ex is Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException or InvalidOperationException)
                {
                    failed.Add(new TrashFailure(id, Failures.Describe(ex)));
                }
            }

            return failed;
        }

        public async Task UploadAsync(string localFilePath, string parentId, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            var content = await File.ReadAllBytesAsync(localFilePath, cancellationToken).ConfigureAwait(false);
            drive.UploadInto(parentId, Path.GetFileName(localFilePath), content, File.GetLastWriteTimeUtc(localFilePath));
            progress?.Report(1);
        }

        public async Task<UploadedFile> UploadOpenFileAsync(FileStream content, string localFilePath, string name, string parentId, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            content.Position = 0;
            var bytes = new byte[content.Length];
            await content.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            drive.UploadInto(parentId, name, bytes, File.GetLastWriteTimeUtc(content.SafeFileHandle));
            progress?.Report(1);

            return new UploadedFile(null, null, Sha1Of(bytes));
        }

        public Task<string?> ContentSha1Async(string id, IProgress<double>? progress, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(Sha1Of(drive.ReadContent(id)));

#pragma warning disable CA5350 // The checksum Proton's Drive keeps; it guards against corruption, not tampering.
        private static string Sha1Of(byte[] content) => Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(content));
#pragma warning restore CA5350

        public async Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? named = null)
        {
            var content = drive.ReadContent(id);
            var temporary = DownloadTemporary.For(localFilePath);
            var created = false;

            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                }

                // Never over an existing file: the name must still be free when the download is complete.
                File.Move(temporary, localFilePath, overwrite: false);
            }
            finally
            {
                // Only ever the file this download made: a file of that name that was there before is not touched.
                if (created)
                {
                    File.Delete(temporary);
                }
            }

            var digest = Sha1Of(content);
            named?.Invoke(digest);
            progress?.Report(1);

            return digest;
        }
    }
}
