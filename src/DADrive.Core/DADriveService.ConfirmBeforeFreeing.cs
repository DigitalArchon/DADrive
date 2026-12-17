// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using DADrive.Core.Configuration;
using DADrive.Core.Integrity;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// Before space is freed: files whose content records do not say that a transfer confirmed them are compared with the
/// Drive. Space is freed only for a file whose content is known to be on the Drive: its record must come from an upload
/// or a download, which say so (live-testing review of 17 December, finding 3). A record from a version before 1.3 does
/// not say where it came from, nor does one a damage check made from the file alone; with nothing to confirm them, every
/// file downloaded before the upgrade was refused for good, the engine asking again every ten seconds. The Drive is
/// asked here, as adding a folder asks it: the checksum it holds for the file, signed by whoever uploaded it, against
/// the one recorded. Freeing then reads the file again and lets go of it only if it is still what was recorded.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The most files compared with the Drive at one asking: any more are freed as before, if confirmed.</summary>
    private const int ConfirmedAtMost = 20_000;

    /// <summary>How long the comparison may take, out of the time marking has: the rest is marked all the same.</summary>
    private static readonly TimeSpan ConfirmLimit = TimeSpan.FromSeconds(60);

    private async Task ConfirmBeforeFreeingAsync(IReadOnlyList<(string Path, SyncFolder Folder)> targets, CancellationToken cancellationToken)
    {
        if (_backend is not { } backend)
        {
            return;
        }

        foreach (var group in targets.GroupBy(t => t.Folder.Id))
        {
            var folder = group.First().Folder;
            if (folder.Encrypted || ContentRecordsOf(folder.Id) is not { } records)
            {
                continue;
            }

            var waiting = await Task.Run(() => Unconfirmed(folder.LocalPath, [.. group.Select(t => t.Path)], records, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (waiting.Count == 0 || await EngineOnceStartedAsync(folder, cancellationToken).ConfigureAwait(false) is not { } engine)
            {
                continue;
            }

            var onDrive = backend.FileSystemClients.CreateClient(new FileSystemClientParameters(backend.VolumeId, folder.ComputerShare ?? backend.ShareId));
            int asked = 0, confirmed = 0;
            foreach (var (directory, files) in waiting)
            {
                var directoryId = directory == folder.LocalPath
                    ? folder.RemoteFolderId
                    : await engine.RemoteIdOfPathAsync(directory, cancellationToken).ConfigureAwait(false);
                if (directoryId is null)
                {
                    continue;
                }

                var listed = new Dictionary<string, NodeInfo<string>>(StringComparer.Ordinal);
                await foreach (var item in onDrive.EnumerateAsync(NodeInfo<string>.Directory().WithId(directoryId), cancellationToken).ConfigureAwait(false))
                {
                    if (item.Id is { } id)
                    {
                        listed[id] = item;
                    }
                }

                foreach (var (name, fileId, record) in files)
                {
                    asked++;

                    // The Drive item the engine synced this file with, not one that only has its name.
                    var remoteId = await engine.RemoteIdOfPathAsync(Path.Combine(directory, name), cancellationToken).ConfigureAwait(false);
                    if (remoteId is not null && listed.TryGetValue(remoteId, out var remote) && !remote.IsHeld && remote.Size == record.Size
                        && remote.Sha1Digest is { Length: > 0 } digest && string.Equals(Convert.ToHexString(record.Sha1), digest, StringComparison.OrdinalIgnoreCase))
                    {
                        records.Saw(fileId, record.Size, record.LastWriteTimeUtc, new ContentHashes(record.Sha256, record.Sha1));
                        confirmed++;
                    }
                }
            }

            _logger.LogInformation(
                "Sync folder {FolderId}: {Confirmed} of {Asked} files with unconfirmed content records were found the same as on the Drive before their space was freed",
                folder.Id, confirmed, asked);
        }
    }

    /// <summary>
    /// The files at or under the paths whose content records are as the files are now and say nothing of a transfer, by
    /// the folder they are in: found as sync finds files (not through links, not onto another file system). At most
    /// <see cref="ConfirmedAtMost"/>; an entry that cannot be looked at is passed over.
    /// </summary>
    private static List<(string Directory, List<(string Name, long Id, ContentRecord Record)> Files)> Unconfirmed(
        string root, IReadOnlyList<string> paths, ContentRecords records, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, List<(string Name, long Id, ContentRecord Record)>>(StringComparer.Ordinal);
        var count = 0;
        ulong device;
        try
        {
            using var top = LinuxFs.OpenPath(Libc.AT_FDCWD, root);
            device = LinuxFs.Describe(top).Device;
        }
        catch (IOException)
        {
            return [];
        }

        var folders = new Stack<string>();
        foreach (var path in paths)
        {
            if (path == root)
            {
                folders.Push(root);

                continue;
            }

            try
            {
                using var parent = LinuxFs.OpenDirectory(Libc.AT_FDCWD, Path.GetDirectoryName(path)!);
                Consider(Path.GetDirectoryName(path)!, parent, Path.GetFileName(path));
            }
            catch (IOException)
            {
                // Gone, or not to be looked at: marked as asked, and freed only if confirmed otherwise.
            }
        }

        while (folders.TryPop(out var folder) && count < ConfirmedAtMost)
        {
            try
            {
                using var open = LinuxFs.OpenDirectory(Libc.AT_FDCWD, folder);
                foreach (var name in LinuxFs.ReadNames(open, cancellationToken: cancellationToken))
                {
                    Consider(folder, open, name);
                }
            }
            catch (IOException)
            {
                // Passed over, as sync passes over what it cannot list.
            }
        }

        return [.. found.Select(f => (f.Key, f.Value))];

        void Consider(string folder, SafeFd open, string name)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NodeStat stat;
            try
            {
                if (count >= ConfirmedAtMost || !LinuxFs.TryDescribeAt(open.Value, name, out stat))
                {
                    return;
                }
            }
            catch (IOException)
            {
                return;
            }

            if (!SyncExclusions.IsSyncable(name, stat, device, folder == root) || NeverSynced.IsLeftOutByTheEngine(name, stat.Kind == NodeKind.Directory))
            {
                return;
            }

            if (stat.Kind == NodeKind.Directory)
            {
                folders.Push(Path.Combine(folder, name));
            }
            else if (stat.Kind == NodeKind.File && records.TryGet(stat.Id, out var record) && !record.Verified
                && record.Size == stat.Size && record.LastWriteTimeUtc == stat.LastWriteTimeUtc)
            {
                if (!found.TryGetValue(folder, out var files))
                {
                    found[folder] = files = [];
                }

                files.Add((name, stat.Id, record));
                count++;
            }
        }
    }
}
