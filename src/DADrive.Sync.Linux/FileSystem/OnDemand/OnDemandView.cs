// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// How an item of a folder with files on demand looks to the engine: a file whose content is not here has the Drive's
/// size and time, as when it was made, and is "partial"; every file is a placeholder, in sync while it is as it was
/// when it last was; folders are always in sync. The engine takes a change of size or time for an edit, and a change of
/// state for nothing more than a state: so a placeholder must look exactly as it did, whatever its inode holds.
/// </summary>
internal static class OnDemandView
{
    private const PlaceholderState Away = PlaceholderState.Placeholder | PlaceholderState.Partial | PlaceholderState.PartiallyOnDisk;

    /// <summary>The item as the engine sees it, given what its inode says and the state it carries.</summary>
    public static NodeStat Of(NodeStat stat, bool readable, OnDemandState state)
    {
        if (!readable)
        {
            // Never an ordinary file: an empty placeholder taken for one would be uploaded in place of the Drive's file.
            return stat with { Placeholder = PlaceholderState.Invalid };
        }

        switch (stat.Kind)
        {
            case NodeKind.Directory:
                return stat with { Placeholder = PlaceholderState.Placeholder | PlaceholderState.InSync, Marks = state.Marks };

            case NodeKind.File:
                var placeholder = PlaceholderState.Placeholder;
                if (state.IsPlaceholder)
                {
                    stat = stat with { Size = state.DriveSize!.Value, LastWriteTimeUtc = state.DriveTimeUtc };
                    placeholder |= Away;
                }

                if (state.IsInSyncAt(stat.Size, stat.LastWriteTimeUtc))
                {
                    placeholder |= PlaceholderState.InSync;
                }

                return stat with { Placeholder = placeholder, Marks = state.Marks };

            default:
                return stat;
        }
    }

    /// <summary>Applies the view to an open item.</summary>
    public static NodeStat Of(SafeFd fd, NodeStat stat)
    {
        if (stat.Kind is not (NodeKind.File or NodeKind.Directory))
        {
            return stat;
        }

        var readable = OnDemandState.TryRead(fd.Value, out var state);

        return Of(stat, readable, state);
    }

    /// <summary>Applies the view to the entry <paramref name="name"/> of an open folder, found as <paramref name="stat"/>.</summary>
    public static NodeStat Of(int directoryFd, string name, NodeStat stat)
    {
        if (stat.Kind is not (NodeKind.File or NodeKind.Directory))
        {
            return stat;
        }

        // Opened for reading its attributes only: in the store, nothing waits on an open, and a pipe is not a file.
        var flags = Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | Libc.O_CLOEXEC | (stat.Kind == NodeKind.Directory ? Libc.O_DIRECTORY : 0);
        var fd = Libc.OpenAt(directoryFd, name, flags, 0);
        if (fd < 0)
        {
            return stat with { Placeholder = PlaceholderState.Invalid };
        }

        using var item = new SafeFd(fd);

        // Still the item that was found; if not, what is there now is reported by whoever looks next.
        if (!LinuxFs.TryGetId(item.Value, out var id, out _) || id != stat.Id)
        {
            return stat with { Placeholder = PlaceholderState.Invalid };
        }

        return Of(item, stat);
    }
}
