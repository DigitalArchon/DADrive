// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Puts good content back into a damaged local file, keeping a copy of the damaged one in the Trash.</summary>
internal static class ContentRestorer
{
    /// <summary>
    /// Copies the damaged file to the Trash (recorded under its own path, so it can be put back), then writes
    /// <paramref name="goodContent"/> into the same file, not a new one, and gives it <paramref name="lastWriteTimeUtc"/>.
    /// </summary>
    /// <remarks>
    /// The same file, so that the sync engine, which knows files by their file ID, sees the file it knew, with the size
    /// and time it knew: nothing to sync. A new file in its place would look to the engine like a deletion and a new
    /// file. Call it only while the folder's engine is stopped.
    /// </remarks>
    /// <param name="expectedId">The damaged file's ID: nothing is done if the path now names another file.</param>
    public static void Restore(string path, long expectedId, string goodContent, DateTime lastWriteTimeUtc, DesktopTrash trash)
    {
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);

        using var parent = LinuxFs.OpenDirectory(Libc.AT_FDCWD, directory);
        if (!LinuxFs.TryDescribeAt(parent.Value, name, out var stat) || stat.Kind != NodeKind.File || stat.Id != expectedId)
        {
            throw new IOException("The file is no longer the one found damaged");
        }

        // The damaged copy goes to the Trash first: if anything below fails, it is still there to look at.
        var copyName = $".~{name}.damaged-{Guid.NewGuid():N}";
        var copyPath = Path.Combine(directory, copyName);
        File.Copy(path, copyPath);
        try
        {
            trash.MoveToTrash(parent, copyName, path, stat.Device);
        }
        catch
        {
            File.Delete(copyPath);
            throw;
        }

        // Into the same file: opened without truncating, written whole, cut to length, flushed to disk.
        using (var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Write, Share = FileShare.None }))
        {
            using var source = File.OpenRead(goodContent);
            source.CopyTo(file);
            file.SetLength(source.Length);
            file.Flush(flushToDisk: true);
        }

        File.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
    }
}
