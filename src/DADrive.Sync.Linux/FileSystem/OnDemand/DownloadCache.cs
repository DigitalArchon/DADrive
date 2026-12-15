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

    private static unsafe bool Eligible(OnDemandStore store, SafeFd file, NodeStat stat, out OnDemandState state,
        out (long RecordedTicks, byte[] Sha256) record)
    {
        state = default;
        record = default;
        if (stat is not { Kind: NodeKind.File, LinkCount: 1, Size: > 0, MountRoot: false } ||
            !OnDemandState.TryRead(file.Value, out state) || state.IsPlaceholder || state.Keep || state.Free ||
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
    {
        if (budget <= 0 || !stillCurrent()) return 0;
        using var root = LinuxFs.Open(Libc.AT_FDCWD, store.StorePath, Directory, "open");
        var identity = LinuxFs.Describe(root);
        if (identity.Id != rootId || identity.MountRoot) return 0;
        // Keep only the oldest candidates in memory. Subsequent passes can free the rest.
        const int maxCandidates = 16384;
        var candidates = new PriorityQueue<Candidate, long>();
        var visited = 0;
        long total = 0;
        long freed = 0;
        Collect(root, string.Empty, 0);
        if (total <= budget) return 0;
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

        return freed;

        void Collect(SafeFd parent, string relative, int depth)
        {
            if (depth >= 128) return;
            foreach (var name in LinuxFs.ReadNames(parent, cancellationToken: token))
            {
                token.ThrowIfCancellationRequested();
                if (++visited % 256 == 0 && !stillCurrent()) return;
                try
                {
                    if (!LinuxFs.TryDescribeAt(parent.Value, name, out var entry, identity.Device) ||
                        entry.Device != identity.Device || entry.MountRoot || entry.Kind == NodeKind.Other) continue;
                    if (entry.Kind == NodeKind.File && entry.Size == 0) continue;
                    using var child = LinuxFs.Open(parent.Value, name, entry.Kind == NodeKind.Directory ? Directory : Libc.O_RDONLY | FileFlags, "open");
                    var stat = LinuxFs.Describe(child);
                    if (stat.Device != identity.Device || stat.MountRoot || stat.Id != entry.Id) continue;
                    if (stat.Kind == NodeKind.Directory) Collect(child, Path.Combine(relative, name), depth + 1);
                    else if (Eligible(store, child, stat, out _, out var record))
                    {
                        total += stat.Size;
                        var item = new Candidate(Path.Combine(relative, name), stat, LastUse(child), record.RecordedTicks);
                        if (candidates.Count < maxCandidates) candidates.Enqueue(item, -item.Accessed);
                        else candidates.EnqueueDequeue(item, -item.Accessed);
                    }
                }
                catch (Exception ex) when (ex is LinuxIoException or FileSystemClientException) { /* Leave uncertain entries alone. */ }
            }
        }
    }

    private static bool TryFree(OnDemandStore store, SafeFd root, Candidate item, Func<bool> stillCurrent, CancellationToken token)
    {
        var parts = item.Relative.Split('/');
        using var file = OpenAt(root, 0);
        if (file is null) return false;
        var stat = LinuxFs.Describe(file);
        if (stat != item.Stat || LastUse(file) != item.Accessed || store.IsBeingWritten(stat.Id) || store.IsFetching(stat.Id)) return false;

        // Hash outside both locks. A reader does not have to wait behind a large file. Recheck ctime with
        // nanosecond precision under the locks, including a save which put the original size and mtime back.
        var changed = LinuxFs.ChangeTime(file.Value);
        if (!Eligible(store, file, stat, out _, out var record) || record.RecordedTicks != item.RecordedTicks) return false;
        var hashes = LinuxFileRevision.ComputeHashes(file, stat.Id, token);
        if (!hashes.Sha256.AsSpan().SequenceEqual(record.Sha256)) return false;
        store.BeforeLettingGo?.Invoke(stat.Id);
        if (!stillCurrent() ||
            Libc.Flock(file.Value, Libc.LOCK_EX | Libc.LOCK_NB) != 0) return false;
        IDisposable? hold = null;
        try
        {
            lock (store.StateLockOf(stat.Id))
            {
                token.ThrowIfCancellationRequested();
                if (LinuxFs.ChangeTime(file.Value) != changed || LinuxFs.Describe(file) != stat ||
                    !Eligible(store, file, stat, out var state, out var latest) || latest.RecordedTicks != item.RecordedTicks ||
                    !hashes.Sha256.AsSpan().SequenceEqual(latest.Sha256) ||
                    store.IsFetching(stat.Id) || store.IsBeingWritten(stat.Id)) return false;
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
