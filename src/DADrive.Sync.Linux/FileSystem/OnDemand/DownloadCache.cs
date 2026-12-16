// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// A soft budget for verified downloads, never for arbitrary files in the store. A receipt belongs to the inode,
/// survives a rename or restart and is never inferred from size or date. No receipt means keep the file.
/// </summary>
internal static class DownloadCache
{
    private const string Receipt = "user.dadrive.download";
    private const int Directory = Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_NOFOLLOW;
    private const int FileFlags = Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY;

    private sealed record Candidate(string Relative, NodeStat Stat, long Accessed, long RecordedTicks);

    // Keep only the time of the download's content record on disk. Its checksum stays in the vault.
    // A later upload, a missing record or a rebuilt baseline all invalidate this receipt.
    internal static unsafe void NoteDownload(SafeFd file, long? recordedTicks)
    {
        if (recordedTicks is { } ticks && Libc.FSetXAttr(file.Value, Receipt, (byte*)&ticks, sizeof(long), 0) == 0) return;
        _ = Libc.FRemoveXAttr(file.Value, Receipt);
    }

    private static unsafe bool Eligible(OnDemandStore store, SafeFd file, NodeStat stat, OnDemandState state,
        out (long RecordedTicks, byte[] Sha256) record)
    {
        record = default;
        if (stat is not { Kind: NodeKind.File, LinkCount: 1, Size: > 0, MountRoot: false } ||
            state.IsPlaceholder || state.Keep || state.Free ||
            !state.IsInSyncAt(stat.Size, stat.LastWriteTimeUtc)) return false;
        long ticks;
        if (Libc.FGetXAttr(file.Value, Receipt, (byte*)&ticks, sizeof(long)) != sizeof(long) ||
            store.ContentWitness?.RecordedContent(stat.Id, stat.Size, stat.LastWriteTimeUtc) is not { } known ||
            known.RecordedTicks != ticks) return false;
        record = known;
        return true;
    }

    private static unsafe long LastUse(SafeFd file)
    {
        Libc.StatxBuffer raw;
        byte empty = 0;
        return Libc.Statx(file.Value, &empty, Libc.AT_EMPTY_PATH, Libc.STATX_BASIC_STATS, &raw) == 0
            ? Math.Max(raw.AccessTimeSeconds, raw.StatusChangeTimeSeconds) : long.MaxValue;
    }

    internal static long Trim(OnDemandStore store, long rootId, long budget, Func<bool> stillCurrent, CancellationToken token)
        => budget <= 0 ? 0 : Scan(store, rootId, budget, stillCurrent, token, inventory: false)?.Freed ?? 0;

    internal sealed record Usage(long Local, long Kept, long Online, long Managed, long Freed, bool Partial);

    // With no target this is a read-only inventory. Automatic trims skip placeholders as before.
    internal static Usage? Scan(OnDemandStore store, long rootId, long? target, Func<bool> stillCurrent,
        CancellationToken token, bool inventory)
    {
        if (!stillCurrent()) return null;
        using var root = LinuxFs.Open(Libc.AT_FDCWD, store.StorePath, Directory, "open");
        var identity = LinuxFs.Describe(root);
        if (identity.Id != rootId || identity.MountRoot) return null;
        // Keep only the oldest candidates in memory. Subsequent passes can free the rest.
        const int maxCandidates = 16384;
        var candidates = new PriorityQueue<Candidate, long>();
        var visited = 0;
        long local = 0, kept = 0, online = 0;
        var partial = false;
        var stopped = false;
        long total = 0;
        long freed = 0;
        Collect(root, string.Empty, 0);
        if (stopped || !stillCurrent()) return null;
        if (target is not > 0 || total <= target.Value) return new(local, kept, online, total, 0, partial);
        var budget = target.Value;
        foreach (var item in candidates.UnorderedItems.Select(c => c.Element).OrderBy(c => c.Accessed))
        {
            token.ThrowIfCancellationRequested();
            if (total - freed <= budget || !stillCurrent()) break;
            try
            {
                if (TryFree(store, root, item, stillCurrent, token)) freed += item.Stat.Size;
            }
            catch (Exception ex) when (ex is LinuxIoException or FileSystemClientException) { /* Gone or busy. */ }
        }

        return new(inventory ? local - freed : 0, kept, inventory ? Add(online, freed) : 0, total - freed, freed, partial);

        static long Add(long sum, long size) => sum + Math.Clamp(size, 0, long.MaxValue - sum);

        void Collect(SafeFd parent, string relative, int depth)
        {
            if (depth >= 128) { partial = true; return; }
            LinuxFs.VisitNames(parent, name =>
            {
                if (stopped || (++visited % 256 == 0 && !stillCurrent())) { stopped = true; return; }
                try
                {
                    if (!LinuxFs.TryDescribeAt(parent.Value, name, out var entry, identity.Device) ||
                        entry.Device != identity.Device || entry.MountRoot || entry.Kind == NodeKind.Other) { partial = true; return; }
                    if (!inventory && entry.Kind == NodeKind.File && entry.Size == 0) return;
                    using var child = LinuxFs.Open(parent.Value, name, entry.Kind == NodeKind.Directory ? Directory : Libc.O_RDONLY | FileFlags, "open");
                    var stat = LinuxFs.Describe(child);
                    if (stat.Device != identity.Device || stat.MountRoot || stat.Id != entry.Id) { partial = true; return; }
                    if (stat.Kind == NodeKind.Directory)
                    {
                        var path = Path.Combine(relative, name);
                        if (inventory || store.IsExcluded?.Invoke(path, true) != true) Collect(child, path, depth + 1);
                        return;
                    }
                    if (!OnDemandState.TryRead(child.Value, out var state)) { partial = true; return; }
                    if (inventory)
                    {
                        if (state.DriveSize is { } size)
                        {
                            online = Add(online, size);
                            return;
                        }
                        local = Add(local, stat.Size);
                        if (state.Keep) kept = Add(kept, stat.Size);
                    }
                    if (Eligible(store, child, stat, state, out var record))
                    {
                        var path = Path.Combine(relative, name);
                        if (store.IsExcluded?.Invoke(path, false) == true) return;
                        total = Add(total, stat.Size);
                        if (target is not > 0) return;
                        var item = new Candidate(path, stat, LastUse(child), record.RecordedTicks);
                        if (candidates.Count < maxCandidates) candidates.Enqueue(item, -item.Accessed);
                        else candidates.EnqueueDequeue(item, -item.Accessed);
                    }
                }
                catch (Exception ex) when (ex is LinuxIoException or FileSystemClientException) { partial = true; }
            }, () => partial = true, token, () => stopped);
        }
    }

    private static bool TryFree(OnDemandStore store, SafeFd root, Candidate item, Func<bool> stillCurrent, CancellationToken token)
    {
        if (store.IsExcluded?.Invoke(item.Relative, false) == true) return false;
        var parts = item.Relative.Split('/');
        using var file = OpenAt(root, 0);
        if (file is null) return false;
        var stat = LinuxFs.Describe(file);
        if (stat != item.Stat || LastUse(file) != item.Accessed || store.IsBeingWritten(stat.Id) || store.IsFetching(stat.Id)) return false;

        // Hash outside both locks. A reader does not have to wait behind a large file. Recheck ctime with
        // nanosecond precision under the locks, including a save which put the original size and mtime back.
        var changed = LinuxFs.ChangeTime(file.Value);
        if (!OnDemandState.TryRead(file.Value, out var before) ||
            !Eligible(store, file, stat, before, out var record) || record.RecordedTicks != item.RecordedTicks) return false;
        var hashes = LinuxFileRevision.ComputeHashes(file, stat.Id, token);
        if (!hashes.Sha256.AsSpan().SequenceEqual(record.Sha256)) return false;
        store.BeforeLettingGo?.Invoke(stat.Id);
        // A parent may have moved during hashing without changing the file's own ctime.
        if (store.IsExcluded is not null)
        {
            using var current = OpenAt(root, 0);
            if (current is null || LinuxFs.Describe(current) != stat) return false;
        }
        if (!stillCurrent() ||
            Libc.Flock(file.Value, Libc.LOCK_EX | Libc.LOCK_NB) != 0) return false;
        IDisposable? hold = null;
        try
        {
            lock (store.StateLockOf(stat.Id))
            {
                token.ThrowIfCancellationRequested();
                if (LinuxFs.ChangeTime(file.Value) != changed || LinuxFs.Describe(file) != stat ||
                    !OnDemandState.TryRead(file.Value, out var state) ||
                    !Eligible(store, file, stat, state, out var latest) || latest.RecordedTicks != item.RecordedTicks ||
                    !hashes.Sha256.AsSpan().SequenceEqual(latest.Sha256) ||
                    store.IsFetching(stat.Id) || store.IsBeingWritten(stat.Id) || store.IsLeaving(stat.Id)) return false;
                hold = store.Hold(stat.Id);
                LinuxFileSystemClient.ReturnToPlaceholder(file, state, stat);
            }
            OnDemandStore.Check(Libc.FSync(file.Value), "fsync", stat.Id);
        }
        finally
        {
            hold?.Dispose();
        }

        lock (store.StateLockOf(stat.Id))
        {
            if (OnDemandState.TryRead(file.Value, out var current)) current.Write(file, stat.Id);
        }
        store.OnChanged(0, string.Empty, stat.Id, gone: false);
        return true;

        SafeFd? OpenAt(SafeFd parent, int index)
        {
            if (index == parts.Length - 1) return LinuxFs.Open(parent.Value, parts[index], Libc.O_RDWR | FileFlags, "open");
            using var next = LinuxFs.Open(parent.Value, parts[index], Directory, "open");
            var directory = LinuxFs.Describe(next);
            return directory.Device == item.Stat.Device && !directory.MountRoot ? OpenAt(next, index + 1) : null;
        }
    }
}
