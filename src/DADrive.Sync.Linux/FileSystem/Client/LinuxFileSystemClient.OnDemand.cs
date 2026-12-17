// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// The file layer in a folder with files on demand, where the engine syncs DA Drive's store of the folder (which the
/// mount shows): what arrives from the Drive is made as a placeholder, an empty file whose state carries the Drive's
/// size and time (<see cref="OnDemandState"/>), and its content is fetched when a program opens it or it is to be kept.
/// Everything else (opening folders by ID from the root down, never through a link, refusing to replace anything by
/// accident) is as in any sync folder.
/// </summary>
internal sealed partial class LinuxFileSystemClient
{
    private readonly OnDemandStore? _onDemand;

    private static void ThrowIfNotHere(NodeStat stat, long id)
    {
        if (stat.Placeholder == PlaceholderState.Invalid)
        {
            throw new FileSystemClientException<long>("What DA Drive knows of the file cannot be read", FileSystemErrorCode.IntegrityFailure, id);
        }

        if (stat.Placeholder.HasFlag(PlaceholderState.Partial))
        {
            throw new FileSystemClientException<long>("The file's content is on the Drive only", FileSystemErrorCode.Partial, id);
        }
    }

    /// <summary>Tells the mount that an item of the store changed behind it.</summary>
    private void Changed(long parentId, string name, long id, bool gone) => _onDemand?.OnChanged(parentId, name, id, gone);

    /// <summary>Where an item of the store is said to have been when it goes to the Trash: its place on the mount.</summary>
    private string TrashedPath(string path) => _onDemand?.ShownPath(path) ?? path;

    /// <summary>The state of the folder a descriptor holds (an O_PATH one included), or none if it cannot be read.</summary>
    private static OnDemandState FolderState(SafeFd folder)
    {
        var fd = Libc.OpenAt(folder.Value, ".", Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            return default;
        }

        using var opened = new SafeFd(fd);

        return OnDemandState.TryRead(opened.Value, out var state) ? state : default;
    }

    /// <summary>A folder made in a folder kept on this computer is kept too, as is everything made in it later.</summary>
    private void InheritMarks(SafeFd parent, string name)
    {
        if (!FolderState(parent).Keep)
        {
            return;
        }

        var fd = Libc.OpenAt(parent.Value, name, Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            return;
        }

        using var folder = new SafeFd(fd);
        try
        {
            new OnDemandState(Keep: true).Write(folder, 0);
        }
        catch (FileSystemClientException ex)
        {
            _loggerFactory.CreateLogger<LinuxFileSystemClient>().LogWarning("A new folder could not be marked as kept: {ExceptionType}", ex.GetType().Name);
        }
    }

    private IDestinationRevision<long> CreatePlaceholder(NodeInfo<long> info, string name, string tempName)
    {
        Ensure(info.Size >= 0, "A placeholder is made with the Drive's size", info.Id);
        var parent = OpenParent(info, out var parentStat);
        try
        {
            if (Errors.Mapped(() => LinuxFs.TryDescribeAt(parent.Value, name, out _), 0))
            {
                throw new FileSystemClientException<long>("An entry with this name already exists", FileSystemErrorCode.DuplicateName, 0);
            }

            return new PlaceholderCreation(this, parent, parentStat, info, name, tempName);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static void Ensure(bool condition, string message, long id)
    {
        if (!condition)
        {
            throw new FileSystemClientException<long>(message, FileSystemErrorCode.Unknown, id);
        }
    }

    /// <summary>
    /// A newer version of a file arrives from the Drive. A file kept on this computer, or whose content is here and is not
    /// to be freed, gets it as any download (the version it had goes to the Trash); any other stays a placeholder, which
    /// takes the newer version's size and time.
    /// </summary>
    private IDestinationRevision<long> CreateRevisionOnDemand(NodeInfo<long> info, string name, string tempName, long size, DateTime lastWriteTime, Action<Progress>? progressCallback)
    {
        var parent = OpenParent(info, out var parentStat);
        try
        {
            var original = DescribeEntry(parent, parentStat, name, info.Id);
            ThrowIfNot(NodeKind.File, original, info.Id);
            ThrowIfIdentityMismatch(original.Id, info.Id);
            ThrowIfMetadataMismatch(original, info);
            if (original.Placeholder == PlaceholderState.Invalid)
            {
                throw new FileSystemClientException<long>("What DA Drive knows of the file cannot be read", FileSystemErrorCode.IntegrityFailure, info.Id);
            }

            var keep = original.Marks.HasFlag(OnDemandState.Pinned);
            var free = original.Marks.HasFlag(OnDemandState.Unpinned);
            var away = original.Placeholder.HasFlag(PlaceholderState.Partial);
            var finalInfo = info.Copy().WithSize(size).WithLastWriteTimeUtc(lastWriteTime);

            if (!free && (keep || !away))
            {
                // Content that is here, which a program may be writing into through the mount (see Writers).
                Writers.ThrowIfAny(parent, name, original.Id, _loggerFactory.CreateLogger<LinuxFileSystemClient>(), _watchingState);

                return CreateProcess(parent, parentStat, tempName, name, initialInfo: info, finalInfo, original.Mode & 0xFFF, progressCallback, onDemandAfter: new OnDemandState(Keep: keep));
            }

            return new PlaceholderUpdate(this, parent, info, name, size, lastWriteTime);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    // Invalid has all the bits set, including Partial. Only an intact placeholder holds nothing of its own.
    internal static bool IsEmptyPlaceholder(NodeStat stat) => stat.Kind == NodeKind.File
        && stat.Placeholder != PlaceholderState.Invalid && stat.Placeholder.HasFlag(PlaceholderState.Partial);

    /// <summary>
    /// A file or folder removed on the Drive, in a folder with files on demand: a placeholder is removed for good (it held
    /// nothing, and is in the Drive's trash). Anything else is left to the removal every sync folder has (a file whose
    /// content is here goes to the Trash). Whether it was done here.
    /// </summary>
    private bool DeleteOnDemand(SafeFd parent, NodeStat parentStat, string name, NodeStat stat, NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsEmptyPlaceholder(stat))
        {
            return false;
        }

        if (Libc.UnlinkAt(parent.Value, name, 0) != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "unlink"), info.Id);
        }

        WriteThrough(parent);
        Changed(parentStat.Id, name, stat.Id, gone: true);

        return true;
    }

    /// <summary>
    /// Removes, inside a folder removed on the Drive, every placeholder (each is in the Drive's trash) and every folder
    /// left empty by that. Whether nothing is left: what was fetched (only files as synced, the removal's check made sure)
    /// then goes to the Trash with the folder, as in any sync folder.
    /// </summary>
    private static bool RemoveAway(SafeFd folder, ulong device, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var empty = true;
        foreach (var name in LinuxFs.ReadNames(folder, () => { }))
        {
            if (!LinuxFs.TryDescribeAt(folder.Value, name, out var entry, idOnlyOnDevice: device) || entry.Device != device || entry.MountRoot)
            {
                empty = false;
                continue;
            }

            switch (entry.Kind)
            {
                case NodeKind.File:
                    var seen = OnDemandView.Of(folder.Value, name, entry);
                    if (seen.Placeholder.HasFlag(PlaceholderState.Partial) && seen.Placeholder != PlaceholderState.Invalid && Libc.UnlinkAt(folder.Value, name, 0) == 0)
                    {
                        continue;
                    }

                    empty = false;
                    break;

                case NodeKind.Directory:
                    using (var inner = LinuxFs.OpenDirectory(folder.Value, name))
                    {
                        if (RemoveAway(inner, device, cancellationToken) && Libc.UnlinkAt(folder.Value, name, Libc.AT_REMOVEDIR) == 0)
                        {
                            continue;
                        }
                    }

                    empty = false;
                    break;

                default:
                    empty = false;
                    break;
            }
        }

        return empty;
    }

    private static void RemoveEmptyFolder(SafeFd parent, string name)
    {
        if (Libc.UnlinkAt(parent.Value, name, Libc.AT_REMOVEDIR) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "rmdir");
        }
    }

    /// <summary>
    /// After the engine has synced a file: it is marked in sync at its size and time, so that the engine sees it so in the
    /// next report of it. A file that is to have its space freed is emptied first, unless a program has it open.
    /// </summary>
    private void SetInSyncOnDemand(NodeInfo<long> info)
    {
        if (info.Attributes.HasFlag(FileAttributes.Directory))
        {
            return;
        }

        using var parent = OpenParent(info, out _);
        var name = Path.GetFileName(info.Path);
        using var file = Errors.Mapped(() => LinuxFs.Open(parent.Value, name, Libc.O_RDWR | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open"), info.Id);
        NodeStat first;
        lock (_onDemand!.StateLockOf(info.Id))
        {
            (var state, first) = LookAt(file, info);
            if (!state.Free || state.Keep || state.IsPlaceholder)
            {
                if (!state.IsInSyncAt(first.Size, first.LastWriteTimeUtc))
                {
                    // The attribute's change is what the watcher reports, and the engine reads the new state from.
                    state.InSyncAt(first.Size, first.LastWriteTimeUtc).Write(file, info.Id);
                }

                return;
            }
        }

        FreeSpace(file, first, info);
    }

    /// <summary>
    /// An open file of the store as it is now, and its state: the file the engine means, a regular file, with a state
    /// that can be read, and of the size and time the engine synced it at. Called holding the file's state lock.
    /// </summary>
    private (OnDemandState State, NodeStat Seen) LookAt(SafeFd file, NodeInfo<long> info)
    {
        var raw = Describe(file, info.Id);
        ThrowIfNot(NodeKind.File, raw, info.Id);
        ThrowIfIdentityMismatch(raw.Id, info.Id);
        if (!OnDemandState.TryRead(file.Value, out var state))
        {
            throw new FileSystemClientException<long>("What DA Drive knows of the file cannot be read", FileSystemErrorCode.IntegrityFailure, info.Id);
        }

        var seen = OnDemandView.Of(raw, readable: true, state);
        ThrowIfMetadataMismatch(seen, info);

        return (state, seen);
    }

    /// <summary>Proves the bytes are on Drive, then takes the file lock. Recheck the change time under the state lock.</summary>
    private (long Seconds, uint Nanoseconds) LockSyncedContent(SafeFd file, NodeStat first, CancellationToken cancellationToken)
    {
        var id = first.Id;
        _onDemand!.BeforeLettingGo?.Invoke(id);

        // What it holds is read and compared with the version the Drive has before it is let go of: its size and time
        // say so only until a program puts them back after an edit, and that edit was emptied as if it were the synced
        // version (see SyncedContent). Read before the locks, so that a program opening it meanwhile does not wait
        // behind a large file; any change since is told by its change time, asked again under them.
        var read = SyncedContent.ChangeTime(file);
        var witness = _onDemand.ContentWitness ?? _contentWitness;
        var recorded = witness?.RecordedContent(id, first.Size, first.LastWriteTimeUtc)?.RecordedTicks;

        // Found not as recorded at an earlier try, and neither the file nor its record changed since: not read again.
        if (_onDemand.KnownNotAsRecorded(id, read, recorded) || !SyncedContent.IsAsRecorded(witness, file, first, cancellationToken))
        {
            _onDemand.NotAsRecorded(id, read, recorded);

            // The engine reports a sharing violation as a completed operation with a warning. A missing
            // proof of upload must keep this item visibly held until the user can resolve it.
            throw DADrive.Sync.Safety.Refusal.Of(OnDemandStore.NotAsSyncedRefusal, FileSystemErrorCode.UnauthorizedAccess, id);
        }

        _onDemand.AsRecorded(id);

        if (Libc.Flock(file.Value, Libc.LOCK_EX | Libc.LOCK_NB) != 0)
        {
            throw new FileSystemClientException<long>("A program has the file open", FileSystemErrorCode.SharingViolation, id);
        }

        return read;
    }

    /// <summary>
    /// Empties a file whose content is here, as it was synced: it is on the Drive only from then on. Refused while a
    /// program has it open through the mount (the mount holds a shared lock on every file it has open).
    /// </summary>
    /// <remarks>
    /// The order every change of a file's content and state keeps (see <see cref="OnDemandStore.StateLock"/>): the
    /// file's own lock first (exclusive here, without waiting; shared for a program's open in the mount), then the
    /// state lock, under which the file is looked at again before anything of it is changed. It was looked at only
    /// before its lock was taken: a program that opened, wrote and closed the file in between had its edit emptied
    /// as if it were the synced content (review of 12 December).
    /// </remarks>
    private void FreeSpace(SafeFd file, NodeStat first, NodeInfo<long> info)
    {
        var id = info.Id;
        var read = LockSyncedContent(file, first, cancellationToken: CancellationToken.None);
        try
        {
            using (_onDemand!.Hold(id))
            {
                lock (_onDemand.StateLockOf(id))
                {
                    // No program has it open now, and none can change it unseen: looked at again, as it is now.
                    var (state, seen) = LookAt(file, info);
                    if (!state.Free || state.Keep || state.IsPlaceholder)
                    {
                        // No longer to be freed (the user chose otherwise meanwhile), or away already.
                        return;
                    }

                    if (seen.Size != first.Size || seen.LastWriteTimeUtc != first.LastWriteTimeUtc || !SyncedContent.Unchanged(file, read))
                    {
                        throw new FileSystemClientException<long>("The file was changed while its space was to be freed", FileSystemErrorCode.SharingViolation, id);
                    }

                    if (_onDemand.IsLeaving(id))
                    {
                        // Being renamed out of sync, as it was found here: it stays here (see OnDemandStore.KeepForLeaving).
                        throw new FileSystemClientException<long>("The file is being moved out of sync", FileSystemErrorCode.SharingViolation, id);
                    }

                    // The state first: from that moment the mount takes the file for one on the Drive only, and waits for it.
                    ReturnToPlaceholder(file, state, seen);
                }

                OnDemandStore.Check(Libc.FSync(file.Value), "fsync", id);
            }

            // One report of it as it now is.
            Poke(file, id);
            _onDemand.OnChanged(0, string.Empty, id, gone: false);
        }
        finally
        {
            _ = Libc.Flock(file.Value, Libc.LOCK_UN);
        }
    }

    /// <summary>Writes a file's state again as it is: the watcher sees a change of attributes, and reports the file.</summary>
    private void Poke(SafeFd file, long id)
    {
        lock (_onDemand!.StateLockOf(id))
        {
            if (OnDemandState.TryRead(file.Value, out var now))
            {
                now.Write(file, id);
            }
        }
    }

    // Called with the exclusive file lock and the store state lock. Mark it away before dropping any bytes.
    internal static void ReturnToPlaceholder(SafeFd file, OnDemandState state, NodeStat seen)
    {
        var away = (state with { Free = false }).Placeholder(seen.Size, seen.LastWriteTimeUtc).InSyncAt(seen.Size, seen.LastWriteTimeUtc);
        away.Write(file, seen.Id);
        DownloadCache.NoteDownload(file, null);
        OnDemandStore.Check(Libc.FTruncate(file.Value, 0), "truncate", seen.Id);
        SetTime(file, seen.LastWriteTimeUtc, seen.Id);
    }

    private static unsafe void SetTime(SafeFd file, DateTime time, long id)
    {
        var times = stackalloc Libc.Timespec[2];
        times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
        times[1] = LinuxFs.ToTimespec(time);
        OnDemandStore.Check(Libc.FUtimeNs(file.Value, times), "futimens", id);
    }

    /// <summary>
    /// Makes a placeholder for a file that arrives from the Drive: under a download's name first, with its state and
    /// time, and only then under its own name, so that neither the mount nor the watcher ever sees it without them.
    /// </summary>
    private sealed class PlaceholderCreation(LinuxFileSystemClient client, SafeFd parent, NodeStat parentStat, NodeInfo<long> info, string name, string tempName) : IDestinationRevision<long>
    {
        public NodeInfo<long> FileInfo => info;

        public NodeInfo<long> BackupInfo { get; set; } = NodeInfo<long>.Empty();

        public bool ImmediateHydrationRequired => false;

        public bool ChecksumVerificationEnabled => false;

        public bool CanGetContentStream => false;

        public Stream GetContentStream() => throw new NotSupportedException();

        public Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<NodeInfo<long>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var time = info.LastWriteTimeUtc == DateTime.MinValue ? DateTime.UtcNow : info.LastWriteTimeUtc;

            // 0666 less the user's umask, as any new file.
            using var file = Errors.Mapped(() => LinuxFs.Open(parent.Value, tempName, Libc.O_RDWR | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "create", 0x1B6), 0);
            try
            {
                _ = StaleTemporaries.Mark(file);
                var state = new OnDemandState(Keep: FolderState(parent).Keep).Placeholder(info.Size, time).InSyncAt(info.Size, time);
                state.Write(file, 0);
                SetTime(file, time, 0);
                if (!StaleTemporaries.Unmark(file))
                {
                    throw new FileSystemClientException<long>("The placeholder could not be made ready to take its name", FileSystemErrorCode.Unknown, 0);
                }

                if (Libc.RenameAt2(parent.Value, tempName, parent.Value, name, Libc.RENAME_NOREPLACE) != 0)
                {
                    throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "rename"), 0);
                }
            }
            catch
            {
                _ = Libc.UnlinkAt(parent.Value, tempName, 0);
                throw;
            }

            client.WriteThrough(parent);
            var stat = OnDemandView.Of(file, LinuxFs.Describe(file));
            client.Changed(parentStat.Id, name, stat.Id, gone: false);

            return Task.FromResult(ToNodeInfo(stat, name).WithParentId(parentStat.Id));
        }

        public void Dispose() => parent.Dispose();

        public ValueTask DisposeAsync()
        {
            Dispose();

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A newer version of a file whose content is not to be fetched: the file (a placeholder, or one emptied now, as its
    /// space was to be freed) takes the newer version's size and time, in its own inode.
    /// </summary>
    private sealed class PlaceholderUpdate(LinuxFileSystemClient client, SafeFd parent, NodeInfo<long> info, string name, long size, DateTime lastWriteTime) : IDestinationRevision<long>
    {
        public NodeInfo<long> FileInfo => info;

        public NodeInfo<long> BackupInfo { get; set; } = NodeInfo<long>.Empty();

        public bool ImmediateHydrationRequired => false;

        public bool ChecksumVerificationEnabled => false;

        public bool CanGetContentStream => false;

        public Stream GetContentStream() => throw new NotSupportedException();

        public Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<NodeInfo<long>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = info.Id;
            var store = client._onDemand!;
            using var file = Errors.Mapped(() => LinuxFs.Open(parent.Value, name, Libc.O_RDWR | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open"), id);
            NodeStat first;
            bool here;
            lock (store.StateLockOf(id))
            {
                (var state, first) = client.LookAt(file, info);
                here = !state.IsPlaceholder;
            }

            var time = lastWriteTime == DateTime.MinValue ? DateTime.UtcNow : lastWriteTime;

            // Content that is here (its space was to be freed) is let go of only while no program has it open: the
            // file's own lock first, then its state lock, and the file looked at again under both (as FreeSpace).
            ThrowIfHeld(client._watchingState, id, info.Path);
            var read = here ? client.LockSyncedContent(file, first, cancellationToken) : default;
            try
            {
                using (store.Hold(id))
                {
                    lock (store.StateLockOf(id))
                    {
                        // A fetch writes into the file with no lock of its own: its content is not cut from under it.
                        if (store.IsFetching(id))
                        {
                            throw new FileSystemClientException<long>("The file is being fetched", FileSystemErrorCode.SharingViolation, id);
                        }

                        var (state, seen) = client.LookAt(file, info);
                        if (state.IsPlaceholder == here || seen.Size != first.Size || seen.LastWriteTimeUtc != first.LastWriteTimeUtc
                            || (here && (!state.Free || state.Keep || !SyncedContent.Unchanged(file, read))))
                        {
                            // Fetched, or changed, since it was first looked at: not emptied unseen.
                            throw new FileSystemClientException<long>("The file was changed while its newer version arrived", FileSystemErrorCode.SharingViolation, id);
                        }

                        if (!state.IsPlaceholder && store.IsLeaving(id))
                        {
                            // Being renamed out of sync, as it was found here: it stays here (see OnDemandStore.KeepForLeaving).
                            throw new FileSystemClientException<long>("The file is being moved out of sync", FileSystemErrorCode.SharingViolation, id);
                        }

                        (state with { Free = false }).Placeholder(size, time).InSyncAt(size, time).Write(file, id);
                        OnDemandStore.Check(Libc.FTruncate(file.Value, 0), "truncate", id);
                        SetTime(file, time, id);
                    }
                }

                client.Poke(file, id);
            }
            finally
            {
                if (here)
                {
                    _ = Libc.Flock(file.Value, Libc.LOCK_UN);
                }
            }

            store.OnChanged(0, string.Empty, id, gone: false);
            var stat = OnDemandView.Of(file, LinuxFs.Describe(file));

            return Task.FromResult(ToNodeInfo(stat, name).WithParentId(info.ParentId));
        }

        public void Dispose() => parent.Dispose();

        public ValueTask DisposeAsync()
        {
            Dispose();

            return ValueTask.CompletedTask;
        }
    }
}
