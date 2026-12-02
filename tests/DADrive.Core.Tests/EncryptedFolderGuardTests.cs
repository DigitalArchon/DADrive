// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Tests;

/// <summary>
/// The guard that keeps a plain sync folder out of an encrypted folder found inside it, on its own: what it shows the
/// engine, what it refuses, and what it remembers. <c>EncryptedFolderTests</c> has it under the real engine.
/// </summary>
public sealed class EncryptedFolderGuardTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly Scripted _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_holding_a_header_is_shown_held_with_all_in_it_and_nothing_goes_in_or_out_or_away()
    {
        var guard = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance);
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        var found = 0;
        guard.Changed += (_, _) => found++;

        // The header comes last in the listing: nothing before it may have gone to the engine as a file to download.
        _drive.Children["root"] = [Folder("private", "root", "Private"), Folder("docs", "root", "Documents")];
        _drive.Children["private"] = [File("one", "private", "kA3x0"), Folder("sub", "private", "p9Zq"), File("header", "private", FolderHeader.FileName)];
        _drive.Children["docs"] = [File("a", "docs", "a.txt"), Folder(".dadrive-encrypted-folder", "docs", FolderHeader.FileName)];

        Assert.All(await ListAsync(client, "root"), item => Assert.False(item.IsHeld));
        var inside = await ListAsync(client, "private");
        Assert.Equal(["header", "one", "sub"], inside.Select(i => i.Id).Order());
        Assert.All(inside, item => Assert.True(item.IsHeld && item.Name.Length == 0));
        Assert.Equal(["private"], guard.Found);
        Assert.Equal(1, found);

        // A folder called like the header is no header, and a folder without one is listed as it is.
        Assert.Equal([FolderHeader.FileName, "a.txt"], (await ListAsync(client, "docs")).Select(i => i.Name).Order(StringComparer.Ordinal));

        // From then on the folder itself comes up held where its parent is listed, and is not answered for.
        Assert.Equal([("docs", false), ("private", true)], (await ListAsync(client, "root")).Select(i => (i.Id!, i.IsHeld)).Order());
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(Folder("private", "root", "Private"), Ct))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(File("one", "private", "kA3x0"), Ct))).ErrorCode);

        // Nothing is made in it, moved into it, read out of it, or renamed, moved or removed: the folder and what is in it.
        var into = File(null, "private", "new.txt").WithSize(3);
        var extras = new NoExtras();
        Task[] refused =
        [
            client.CreateDirectoryAsync(Folder(null, "private", "New"), Ct),
            client.CreateFileAsync(into, null, extras, extras, null, Ct),
            client.CreateRevisionAsync(File("one", "private", "kA3x0"), 3, default, null, extras, extras, null, Ct),
            client.OpenFileForReadingAsync(File("one", "private", "kA3x0"), Ct),
            client.MoveAsync(File("a", "docs", "a.txt"), File("a", "private", "a.txt"), Ct),
            client.MoveAsync([File("a", "docs", "a.txt")], Folder("private", "root", "Private"), Ct),
            client.MoveAsync(File("one", "private", "kA3x0"), File("one", "docs", "kA3x0"), Ct),
            client.MoveAsync(Folder("private", "root", "Private"), Folder("private", "root", "Renamed"), Ct),
            client.MoveAsync(Folder("private", "root", "Private"), Folder("private", "docs", "Private"), Ct),
            client.DeleteAsync(Folder("private", "root", "Private"), Ct),
            client.DeletePermanentlyAsync(Folder("private", "root", "Private"), Ct),
            client.DeleteAsync(File("one", "private", "kA3x0"), Ct),
            client.DeleteRevisionAsync(File("one", "private", "kA3x0"), Ct),
        ];
        foreach (var call in refused)
        {
            Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => call)).ErrorCode);
        }

        Assert.Empty(_drive.Calls);

        // A header never goes up from a plain folder, as a new file or by a rename; a folder of that name may.
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.CreateFileAsync(File(null, "docs", FolderHeader.FileName).WithSize(3), null, extras, extras, null, Ct))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.MoveAsync(File("a", "docs", "a.txt"), File("a", "docs", FolderHeader.FileName), Ct))).ErrorCode);
        Assert.Empty(_drive.Calls);
        await client.CreateDirectoryAsync(Folder(null, "docs", FolderHeader.FileName), Ct);
        await client.MoveAsync(File("a", "docs", "a.txt"), File("a", "docs", "b.txt"), Ct);
        await client.DeleteAsync(File("a", "docs", "b.txt"), Ct);
        Assert.Equal(["CreateDirectoryAsync", "MoveAsync", "DeleteAsync"], _drive.Calls);

        // Remembered with the sync folder's state: another start has it without any listing.
        var later = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance);
        Assert.Equal(["private"], later.Found);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => later.Wrap(new Factory(_drive)).CreateClient(default).CreateDirectoryAsync(Folder(null, "private", "New"), Ct));

        // A state file that cannot be read does not stop the folder syncing: what is in it is found again as it is listed.
        await System.IO.File.WriteAllTextAsync(_folder.Combine("broken.json"), "{ not json", Ct);
        var afterDamage = new EncryptedFolderGuard(_folder.Combine("broken.json"), NullLogger.Instance);
        Assert.Empty(afterDamage.Found);
        Assert.All(await ListAsync(afterDamage.Wrap(new Factory(_drive)).CreateClient(default), "private"), item => Assert.True(item.IsHeld));
        Assert.Equal(["private"], afterDamage.Found);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public void The_feed_says_nothing_of_an_encrypted_folder_or_of_what_is_in_it()
    {
        var guard = new EncryptedFolderGuard(null, NullLogger.Instance);
        var feed = new Feed();
        var gated = guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        var passed = new List<string?>();
        gated.LogEntriesReceived += (_, e) => passed.AddRange(e.Entries.Select(entry => entry.Id));

        // One batch: a new folder, items in it, and its header last. All of it is dropped, the folder's own entry too.
        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "private", ParentId = "root", Name = "Private", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "one", ParentId = "private", Name = "kA3x0" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "docs", ParentId = "root", Name = "Documents", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "a", ParentId = "docs", Name = "a.txt" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "header", ParentId = "private", Name = FolderHeader.FileName });
        Assert.Equal(["docs", "a"], passed);
        Assert.Equal(["private"], guard.Found);

        // Later: more in it, its removal, a change to the folder itself. And what does not mark a folder: a folder called
        // like the header, and a header's removal.
        passed.Clear();
        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "two", ParentId = "private", Name = "p9Zq" },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "one", ParentId = "private" },
            new EventLogEntry<string>(EventLogChangeType.Moved) { Id = "private", ParentId = "docs", Name = "Private", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "private", ParentId = "root" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "named", ParentId = "docs", Name = FolderHeader.FileName, Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "gone", ParentId = "docs", Name = FolderHeader.FileName },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = "a", ParentId = "docs", Name = "a.txt" });
        Assert.Equal(["named", "gone", "a"], passed);
        Assert.Equal(["private"], guard.Found);
    }

    private static NodeInfo<string> File(string? id, string parent, string name) =>
        NodeInfo<string>.File().WithId(id).WithParentId(parent).WithName(name);

    private static NodeInfo<string> Folder(string? id, string parent, string name) =>
        NodeInfo<string>.Directory().WithId(id).WithParentId(parent).WithName(name);

    private static async Task<List<NodeInfo<string>>> ListAsync(IFileSystemClient<string> client, string folder)
    {
        var listed = new List<NodeInfo<string>>();
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder), Ct))
        {
            listed.Add(child);
        }

        return listed;
    }

    private sealed class NoExtras : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc => default;

        public DateTime LastWriteTimeUtc => default;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>>(new HashSet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>());
    }

    /// <summary>The Drive's listings as the test sets them; every change asked of it is noted, and none is expected to fail.</summary>
    private sealed class Scripted() : FileSystemClientDecoratorBase<string>(DispatchProxy.Create<IFileSystemClient<string>, NotScripted>())
    {
        public Dictionary<string, List<NodeInfo<string>>> Children { get; } = [];

        public List<string> Calls { get; } = [];

        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var child in Children.GetValueOrDefault(info.Id!) ?? [])
            {
                yield return child.Copy();
            }
        }

        public override Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken) => Noted(info, nameof(CreateDirectoryAsync));

        public override Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken) => Noted(info, nameof(MoveAsync));

        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken) => Noted(info, nameof(DeleteAsync));

        private Task<NodeInfo<string>> Noted(NodeInfo<string> info, string call)
        {
            Calls.Add(call);

            return Task.FromResult(info);
        }
    }

    private sealed class Factory(IFileSystemClient<string> client) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => client;
    }

    private sealed class Feed : IRemoteEventLogClientFactory, IEventLogClient<string>
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public void Enable()
        {
        }

        public void Disable()
        {
        }

        public Task GetEventsAsync() => Task.CompletedTask;

        public void Raise(params EventLogEntry<string>[] entries) =>
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(entries));
    }

    /// <summary>Anything the tests do not script is not expected to be asked: a call that gets here was not refused.</summary>
    private class NotScripted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }
}
