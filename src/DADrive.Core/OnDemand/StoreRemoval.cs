// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Core.OnDemand;

/// <summary>Something in a store is not the store's own: another file system is mounted inside it.</summary>
internal sealed class StoreNotOwnException() : IOException("Something is mounted inside the store");

/// <summary>A file cannot be kept where the folder was shown: something else of its name is there.</summary>
internal sealed class KeptPlaceTakenException(string name) : IOException("The destination is occupied")
{
    public string Name { get; } = name;
}

/// <summary>
/// Taking apart the store of a folder with files on demand that is removed: what is to stay goes to the place the
/// folder was shown, as ordinary files, and the rest is deleted. Every step goes down from an open folder, one name at
/// a time, never through a link and never onto another file system: a mount inside the store is not the store's, and
/// nothing in it is moved or deleted. Each step can be done again after it was interrupted (the service keeps a folder
/// whose removal began off the sync engine until it has ended, see <see cref="Configuration.SyncFolder.Removing"/>).
/// </summary>
internal static class StoreRemoval
{
    private const int ReadOnly = Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY;

    /// <summary>What a store holds, counted before anything of it is touched.</summary>
    /// <param name="Here">Files whose content is here.</param>
    /// <param name="Unsynced">Those of them that are not as they were last synced: changed or made here, and not on the Drive (yet).</param>
    /// <param name="Unnamed">Items whose names are not text, which DA Drive can neither move nor delete by name.</param>
    /// <param name="ExcludedPlaceholder">First online-only file stranded outside sync by an earlier move.</param>
    /// <param name="EmptyFolders">Folders with nothing in them: kept, as they may have been made here (see Keep).</param>
    public readonly record struct Found(int Here, int Unsynced, int Unnamed, string? ExcludedPlaceholder = null, int EmptyFolders = 0);

    private enum Content
    {
        /// <summary>On the Drive only (a placeholder), or a download that never ended: nothing of the user's.</summary>
        None,

        /// <summary>Here, and as it was last synced: the Drive has it.</summary>
        Synced,

        /// <summary>Here, and not known to be on the Drive as it is: an edit, a new file, or a state that cannot be read.</summary>
        Unsynced,
    }

    /// <summary>Looks through a store without changing anything.</summary>
    /// <exception cref="StoreNotOwnException">Something is mounted inside it.</exception>
    public static Found Survey(string store, CancellationToken cancellationToken, Func<string, bool, bool>? excluded = null)
    {
        using var top = LinuxFs.OpenDirectory(Libc.AT_FDCWD, store);
        var device = Own(top, null);
        var found = default(Found);
        Look(top, string.Empty);

        return found;

        void Look(SafeFd folder, string relative)
        {
            LinuxFs.VisitNames(folder, name =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!LinuxFs.TryDescribeAt(folder.Value, name, out var entry, idOnlyOnDevice: device))
                {
                    return;
                }

                ThrowIfNotOwn(entry, device);
                if (entry.Kind == NodeKind.Directory)
                {
                    using var inner = LinuxFs.OpenDirectory(folder.Value, name);
                    Own(inner, device);

                    // Counted, so that a store holding nothing else of the user's is not deleted without them (review
                    // of c844157, finding 3). A name that is not text is something in it all the same, and counted as
                    // such below (review of 01a6a8d, finding 8).
                    if (IsEmpty(inner, cancellationToken))
                    {
                        found = found with { EmptyFolders = found.EmptyFolders + 1 };
                    }
                    else
                    {
                        Look(inner, Path.Combine(relative, name));
                    }
                }
                else if (entry.Kind == NodeKind.File)
                {
                    using var file = LinuxFs.Open(folder.Value, name, ReadOnly, "open");
                    var path = Path.Combine(relative, name);
                    var outside = excluded?.Invoke(path, false) == true;
                    var content = ContentOf(file, outside);
                    if (outside && content == Content.None && found.ExcludedPlaceholder is null &&
                        OnDemandState.TryRead(file.Value, out var state) && state.IsPlaceholder)
                        found = found with { ExcludedPlaceholder = path };
                    found = found with
                    {
                        Here = found.Here + (content == Content.None ? 0 : 1),
                        Unsynced = found.Unsynced + (content == Content.Unsynced ? 1 : 0),
                    };
                }
                else if ((entry.Mode & Libc.S_IFMT) == Libc.S_IFLNK)
                {
                    // Never synced, so only here: kept, as Keep keeps it.
                    found = found with { Here = found.Here + 1, Unsynced = found.Unsynced + 1 };
                }
            }, () => found = found with { Unnamed = found.Unnamed + 1 }, cancellationToken);
        }
    }

    /// <summary>
    /// Moves files whose content is here from the store to the place the folder was shown, with the folders that hold
    /// them: all of them, or only those not as last synced. Nothing there is ever written over: a file of the same name
    /// with the same content is one kept in an earlier go (the store's copy is then let go of), and any other stops it.
    /// </summary>
    /// <param name="afterEach">For tests: called with each file's name once it is kept.</param>
    /// <returns>How many files were kept.</returns>
    /// <exception cref="KeptPlaceTakenException">Something else is where a file or folder was to go.</exception>
    /// <exception cref="StoreNotOwnException">Something is mounted inside the store.</exception>
    /// <param name="beforeDirectorySync">
    /// For tests: called before the folder a file was kept in is written to its disk, and gives the error the disk is
    /// to have answered with (0: none, the disk is asked), or throws.
    /// </param>
    /// <param name="renameAnswered">
    /// For tests: the error the disk is to have answered with when a copied file is given its name by a rename that
    /// writes over nothing (0: none, the disk is asked).
    /// </param>
    /// <param name="witness">
    /// What the Drive has of each file: one whose size and time are as synced is deleted only once its content has been
    /// read and found to be that, else kept (see SyncedContent). Asked only when not all are kept.
    /// </param>
    public static int Keep(string store, string shown, bool all, Action<string>? afterEach, CancellationToken cancellationToken, Func<int>? beforeDirectorySync = null, Func<int>? renameAnswered = null, Func<string, bool, bool>? excluded = null, IContentWitness? witness = null)
    {
        using var from = LinuxFs.OpenDirectory(Libc.AT_FDCWD, store);
        using var to = LinuxFs.OpenDirectory(Libc.AT_FDCWD, shown);
        var device = Own(from, null);

        // One copy runs at a time in this walk. Allocate a buffer only when crossing file systems.
        byte[]? copyBuffer = null;

        return KeepIn(from, to, string.Empty);

        int KeepIn(SafeFd folder, SafeFd target, string relative)
        {
            var parentsSynced = false;
            var count = 0;
            foreach (var name in LinuxFs.ReadNames(folder, cancellationToken: cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!LinuxFs.TryDescribeAt(folder.Value, name, out var entry, idOnlyOnDevice: device))
                {
                    continue;
                }

                ThrowIfNotOwn(entry, device);
                if (entry.Kind == NodeKind.Directory)
                {
                    using var inner = LinuxFs.OpenDirectory(folder.Value, name);
                    Own(inner, device);

                    // A folder with nothing in it may be one made here and not yet on the Drive: kept, as it costs
                    // nothing (review of 2e7d00a, finding 3). One whose files are all on the Drive goes, as before.
                    var empty = IsEmpty(inner, cancellationToken);
                    var made = Libc.MkdirAt(target.Value, name, 0x1C0) == 0;
                    if (!made && Marshal.GetLastPInvokeError() != Libc.EEXIST)
                    {
                        throw new LinuxIoException(Marshal.GetLastPInvokeError(), "mkdir");
                    }

                    SafeFd innerTarget;
                    try
                    {
                        innerTarget = LinuxFs.OpenDirectory(target.Value, name);
                    }
                    catch (LinuxIoException ex) when (ex.Errno is Libc.ENOTDIR or Libc.ELOOP)
                    {
                        throw new KeptPlaceTakenException(name);
                    }

                    int kept;
                    using (innerTarget)
                    {
                        kept = KeepIn(inner, innerTarget, Path.Combine(relative, name));
                    }

                    count += kept;
                    if (empty)
                    {
                        // On the disk before the store's is deleted, as a file moved to another disk is.
                        SyncFolder(target, beforeDirectorySync?.Invoke() ?? 0);
                        if (!parentsSynced)
                        {
                            SyncParents(target);
                            parentsSynced = true;
                        }

                        count++;
                    }
                    else if (kept == 0)
                    {
                        // Nothing of it stays: neither does the folder, unless it was there with something in it.
                        _ = Libc.UnlinkAt(target.Value, name, Libc.AT_REMOVEDIR);
                    }
                }
                else if (entry.Kind == NodeKind.File)
                {
                    using var file = LinuxFs.Open(folder.Value, name, ReadOnly, "open");
                    var content = ContentOf(file, excluded?.Invoke(Path.Combine(relative, name), false) == true);
                    if (content == Content.Synced && !all && !SyncedContent.IsAsRecorded(witness, file, LinuxFs.Describe(file), cancellationToken))
                    {
                        // As synced by its size and time only: an edit whose size and time were put back. Kept.
                        content = Content.Unsynced;
                    }

                    if (content == Content.None || (content == Content.Synced && !all))
                    {
                        continue;
                    }

                    Move(folder, name, file, target, ref copyBuffer, ref parentsSynced, cancellationToken, beforeDirectorySync, renameAnswered);
                    count++;
                    afterEach?.Invoke(name);
                }
                else if ((entry.Mode & Libc.S_IFMT) == Libc.S_IFLNK)
                {
                    // A symbolic link is never synced, so it is only here: kept, whatever else is (review of 2e7d00a,
                    // finding 3). It was deleted with the store.
                    KeepLink(folder, name, target, ref parentsSynced, beforeDirectorySync);
                    count++;
                    afterEach?.Invoke(name);
                }
            }

            return count;
        }
    }

    /// <summary>
    /// Deletes a store's folder (the folder a store is in, with all of it). A folder on another file system, or one
    /// something is mounted on, stops it: nothing in a mount is deleted.
    /// </summary>
    /// <param name="afterEach">For tests: called with each item's name once it is deleted.</param>
    public static void Delete(string top, Action<string>? afterEach, CancellationToken cancellationToken)
    {
        SafeFd folder;
        try
        {
            folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, top);
        }
        catch (LinuxIoException ex) when (ex.Errno == Libc.ENOENT)
        {
            return;
        }

        using (folder)
        {
            var device = Own(folder, null);
            DeleteIn(folder);

            void DeleteIn(SafeFd from)
            {
                foreach (var name in LinuxFs.ReadNames(from, cancellationToken: cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!LinuxFs.TryDescribeAt(from.Value, name, out var entry, idOnlyOnDevice: device))
                    {
                        continue;
                    }

                    ThrowIfNotOwn(entry, device);
                    if (entry.Kind == NodeKind.Directory)
                    {
                        using (var inner = LinuxFs.OpenDirectory(from.Value, name))
                        {
                            Own(inner, device);
                            DeleteIn(inner);
                        }

                        Unlink(from, name, Libc.AT_REMOVEDIR);
                    }
                    else
                    {
                        Unlink(from, name, 0);
                    }

                    afterEach?.Invoke(name);
                }
            }
        }

        try
        {
            Directory.Delete(top);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static void Unlink(SafeFd folder, string name, int flags)
    {
        if (Libc.UnlinkAt(folder.Value, name, flags) != 0 && Marshal.GetLastPInvokeError() != Libc.ENOENT)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "unlink");
        }
    }

    /// <summary>The file system an open folder of the store is on; it must be the store's, and no mount.</summary>
    private static ulong Own(SafeFd folder, ulong? device)
    {
        // No file ID is asked of what is on another file system: a mount (FUSE, a network share) may give none.
        var stat = LinuxFs.Describe(folder.Value, idOnlyOnDevice: device);
        if (stat.Kind != NodeKind.Directory || (device is { } expected && (stat.Device != expected || stat.MountRoot)))
        {
            throw new StoreNotOwnException();
        }

        return stat.Device;
    }

    /// <summary>Whether a folder holds nothing: no name, whether text or not.</summary>
    private static bool IsEmpty(SafeFd folder, CancellationToken cancellationToken)
    {
        var any = false;
        LinuxFs.VisitNames(folder, _ => any = true, () => any = true, cancellationToken, stop: () => any);

        return !any;
    }

    private static void ThrowIfNotOwn(NodeStat entry, ulong device)
    {
        if (entry.MountRoot || entry.Device != device)
        {
            throw new StoreNotOwnException();
        }
    }

    private static Content ContentOf(SafeFd file, bool excluded)
    {
        if (StaleTemporaries.IsMarked(file))
        {
            return Content.None;
        }

        if (!OnDemandState.TryRead(file.Value, out var state))
        {
            // Not known to be empty: kept, as anything that may be the user's is.
            return Content.Unsynced;
        }

        if (state.IsPlaceholder)
        {
            // A stale placeholder mark must never discard real local bytes.
            return excluded && LinuxFs.Describe(file).Size > 0 ? Content.Unsynced : Content.None;
        }

        // The inode can still carry a valid receipt for its old name.
        if (excluded) return Content.Unsynced;

        var stat = LinuxFs.Describe(file);

        return state.IsInSyncAt(stat.Size, stat.LastWriteTimeUtc) ? Content.Synced : Content.Unsynced;
    }

    /// <summary>
    /// Moves a symbolic link to where the folder was shown, or (on another disk) makes it there anew with what it holds.
    /// Nothing is written over: a link there already that holds the same is one kept in an earlier go, anything else
    /// stops it.
    /// </summary>
    private static unsafe void KeepLink(SafeFd folder, string name, SafeFd target, ref bool parentsSynced, Func<int>? beforeDirectorySync)
    {
        if (Libc.RenameAt2(folder.Value, name, target.Value, name, Libc.RENAME_NOREPLACE) == 0)
        {
            return;
        }

        var errno = Marshal.GetLastPInvokeError();
        if (errno == Libc.EEXIST)
        {
            if (LinkHolds(target, name) is { } there && LinkHolds(folder, name) is { } here && there.AsSpan().SequenceEqual(here))
            {
                return;
            }

            throw new KeptPlaceTakenException(name);
        }

        if (errno != Libc.EXDEV)
        {
            throw new LinuxIoException(errno, "rename");
        }

        var holds = LinkHolds(folder, name) ?? throw new LinuxIoException(Marshal.GetLastPInvokeError(), "readlink");
        var terminated = new byte[holds.Length + 1];
        holds.CopyTo(terminated, 0);
        fixed (byte* value = terminated)
        {
            if (Libc.SymlinkAt(value, target.Value, name) != 0)
            {
                var made = Marshal.GetLastPInvokeError();
                if (!(made == Libc.EEXIST && LinkHolds(target, name) is { } there && there.AsSpan().SequenceEqual(holds)))
                {
                    throw made == Libc.EEXIST ? new KeptPlaceTakenException(name) : new LinuxIoException(made, "symlink");
                }
            }
        }

        // Made anew on another disk: on that disk, with every folder leading to it, before the store's is deleted, as a
        // file copied there is (review of c844157, finding 3). An earlier go may have made it, so this is done then too.
        SyncFolder(target, beforeDirectorySync?.Invoke() ?? 0);
        if (!parentsSynced)
        {
            SyncParents(target);
            parentsSynced = true;
        }
    }

    /// <summary>What the symbolic link <paramref name="name"/> holds, or null if it is not one (or is gone).</summary>
    private static unsafe byte[]? LinkHolds(SafeFd folder, string name)
    {
        var buffer = new byte[4096];
        fixed (byte* value = buffer)
        {
            var length = Libc.ReadLinkAt(folder.Value, name, value, (nuint)buffer.Length);

            return length < 0 ? null : buffer[..(int)length];
        }
    }

    private static void Move(SafeFd folder, string name, SafeFd file, SafeFd target, ref byte[]? copyBuffer, ref bool parentsSynced, CancellationToken cancellationToken, Func<int>? beforeDirectorySync, Func<int>? renameAnswered)
    {
        if (Libc.RenameAt2(folder.Value, name, target.Value, name, Libc.RENAME_NOREPLACE) == 0)
        {
            // Now an ordinary file: DA Drive's state of it means nothing where it is.
            _ = Libc.FRemoveXAttr(file.Value, OnDemandState.Name);

            return;
        }

        var errno = Marshal.GetLastPInvokeError();
        if (errno == Libc.EXDEV)
        {
            errno = Copy(file, target, name, copyBuffer ??= new byte[1 << 20], cancellationToken, renameAnswered);
        }

        if (errno == Libc.EEXIST && !IsSame(file, target, name, cancellationToken))
        {
            throw new KeptPlaceTakenException(name);
        }

        if (errno is not (0 or Libc.EEXIST))
        {
            throw new LinuxIoException(errno, "rename");
        }

        // A flushed file alone is not enough on another disk. The final name and every folder
        // leading to it must survive a power failure before the store gives up its copy. A previous
        // attempt may have stopped just after rename, so the matching-file path needs this too.
        SyncFolder(target, beforeDirectorySync?.Invoke() ?? 0);
        if (!parentsSynced)
        {
            SyncParents(target);
            parentsSynced = true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        Unlink(folder, name, 0);
    }

    private static void Sync(SafeFd file)
    {
        if (Libc.FSync(file.Value) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fsync");
        }
    }

    /// <summary>
    /// Has a folder's names written to its disk. A file system that has no such thing for a folder (it says so: not
    /// valid, not supported, no such call) keeps names no other way, and is not a failure: taken for one, a folder
    /// kept on such a disk could never be removed, each go copying its files again and stopping here. What the disk
    /// itself refuses (an error writing, no room) still stops it, with the store's copy kept.
    /// </summary>
    /// <param name="answered">For tests: the error the disk is taken to have answered with, in place of asking it.</param>
    private static void SyncFolder(SafeFd folder, int answered = 0)
    {
        var errno = answered != 0 ? answered : Libc.FSync(folder.Value) != 0 ? Marshal.GetLastPInvokeError() : 0;
        if (errno is not (0 or Libc.EINVAL or Libc.EOPNOTSUPP or Libc.ENOSYS))
        {
            throw new LinuxIoException(errno, "fsync");
        }
    }

    // Prepare may have created several enclosing folders. Walk up from the open destination,
    // stopping at the root of this file system. No per-file walk for siblings.
    private static void SyncParents(SafeFd target)
    {
        var here = LinuxFs.StatRaw(target);
        SafeFd? current = null;
        try
        {
            while (true)
            {
                SafeFd parent;
                try
                {
                    parent = LinuxFs.OpenDirectory((current ?? target).Value, "..");
                }
                catch (LinuxIoException ex) when (ex.Errno is Libc.EACCES or Libc.EPERM)
                {
                    // A folder above that the user may pass through and not read (a /home others cannot list, the
                    // top of a disk someone else owns) cannot be opened, so it cannot be asked, and the walk ends
                    // there. The folders DA Drive made on the way down are the user's own, and were opened. (It
                    // stopped the removal, at every go: the files were copied again each time and never let go of.)
                    return;
                }

                current?.Dispose();
                current = parent;
                var above = LinuxFs.StatRaw(parent);
                if (above.Device != here.Device || above.Inode == here.Inode)
                {
                    return;
                }

                SyncFolder(parent);
                here = above;
            }
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>Copies under a fresh name and publishes the completed file without replacing anything.</summary>
    private static unsafe int Copy(SafeFd file, SafeFd target, string name, byte[] buffer, CancellationToken cancellationToken, Func<int>? renameAnswered)
    {
        var stat = LinuxFs.Describe(file);
        // A file found after a restart might be the user's only copy, even if its name looks
        // like one of ours. Only this call knows which temporary file it created.
        var temporary = $".dadrive-keeping-{Guid.NewGuid():N}.tmp";
        using var copy = LinuxFs.Open(target.Value, temporary, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "create", 0x180);
        var published = false;
        try
        {
            fixed (byte* bytes = buffer)
            {
                long at = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = Libc.PRead(file.Value, bytes, (nuint)buffer.Length, at);
                    if (read < 0)
                    {
                        throw new LinuxIoException(Marshal.GetLastPInvokeError(), "read");
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    nint written = 0;
                    while (written < read)
                    {
                        var wrote = Libc.PWrite(copy.Value, bytes + written, (nuint)(read - written), at + written);
                        if (wrote <= 0)
                        {
                            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "write");
                        }

                        written += wrote;
                    }

                    at += read;
                }
            }

            var times = stackalloc Libc.Timespec[2];
            times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
            times[1] = LinuxFs.ToTimespec(stat.LastWriteTimeUtc);
            if (Libc.FUtimeNs(copy.Value, times) != 0 || Libc.FChmod(copy.Value, stat.Mode & 0x1FF) != 0)
            {
                throw new LinuxIoException(Marshal.GetLastPInvokeError(), "copy");
            }

            Sync(copy);
            cancellationToken.ThrowIfCancellationRequested();
            if (!StillOurCopy())
            {
                throw new KeptPlaceTakenException(temporary);
            }

            var errno = renameAnswered?.Invoke() ?? 0;
            if (errno == 0)
            {
                published = Libc.RenameAt2(target.Value, temporary, target.Value, name, Libc.RENAME_NOREPLACE) == 0;
                errno = published ? 0 : Marshal.GetLastPInvokeError();
            }

            if (errno is Libc.EINVAL or Libc.ENOSYS or Libc.EOPNOTSUPP)
            {
                // The disk has no rename that writes over nothing (NFS has none, nor NTFS, sshfs and others that
                // are FUSE programs). A second name for the file is as sure: no disk makes one over a name that is
                // taken. The first name then goes, below. (It was a failure, and at every go: the files were copied
                // again each time and never let go of, so a folder kept on such a disk could not be removed.)
                errno = Libc.LinkAt(target.Value, temporary, target.Value, name, 0) == 0 ? 0 : Marshal.GetLastPInvokeError();
            }

            return errno;
        }
        finally
        {
            if (!published && StillOurCopy())
            {
                _ = Libc.UnlinkAt(target.Value, temporary, 0);
            }
        }

        bool StillOurCopy()
        {
            try
            {
                using var atName = LinuxFs.OpenPath(target.Value, temporary);
                var actual = LinuxFs.StatRaw(atName);
                var created = LinuxFs.StatRaw(copy);

                return actual.Device == created.Device && actual.Inode == created.Inode;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Whether what has a file's name at the target is a file with the same content.</summary>
    private static unsafe bool IsSame(SafeFd file, SafeFd target, string name, CancellationToken cancellationToken)
    {
        SafeFd other;
        try
        {
            other = LinuxFs.Open(target.Value, name, ReadOnly, "open");
        }
        catch (LinuxIoException)
        {
            return false;
        }

        using (other)
        {
            var (one, two) = (LinuxFs.Describe(file), LinuxFs.Describe(other));
            if (two.Kind != NodeKind.File || one.Size != two.Size)
            {
                return false;
            }

            var first = new byte[1 << 16];
            var second = new byte[1 << 16];
            fixed (byte* a = first, b = second)
            {
                for (long at = 0; at < one.Size;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var want = (nuint)Math.Min(first.Length, one.Size - at);
                    var readA = Libc.PRead(file.Value, a, want, at);
                    var readB = Libc.PRead(other.Value, b, want, at);
                    if (readA <= 0 || readA != readB || !first.AsSpan(0, (int)readA).SequenceEqual(second.AsSpan(0, (int)readB)))
                    {
                        return false;
                    }

                    at += readA;
                }
            }

            Sync(other);

            return true;
        }
    }
}
