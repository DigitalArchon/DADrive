// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Tests;

/// <summary>What a folder holds, read while sync may still be at work in it.</summary>
internal static class FolderContent
{
    /// <summary>
    /// Each file's text by its path within <paramref name="root"/>. A file gone between being listed and being read
    /// (the engine's temporary download, renamed into place meanwhile) is left out: what the folder holds is not settled
    /// yet, and a wait looks again. The engine's temporaries are not left out otherwise: one still there once sync is
    /// done is a fault for the test to see.
    /// </summary>
    public static SortedDictionary<string, string> Of(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                files[Path.GetRelativePath(root, path)] = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
            }
        }

        return files;
    }
}
