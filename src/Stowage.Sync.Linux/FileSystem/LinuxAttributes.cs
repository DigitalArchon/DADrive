// SPDX-License-Identifier: GPL-3.0-or-later

namespace Stowage.Sync.Linux.FileSystem;

/// <summary>
/// The engine describes files with Windows attribute flags. Only one of them means something here:
/// whether the entry is a folder. Hidden, read-only and system are deliberately never reported, so a
/// dot file or a file without write permission is synced like any other.
/// </summary>
internal static class LinuxAttributes
{
    public static FileAttributes Of(bool isDirectory) => isDirectory ? FileAttributes.Directory : FileAttributes.Normal;

    public static FileAttributes Of(NodeKind kind) => Of(kind == NodeKind.Directory);
}
