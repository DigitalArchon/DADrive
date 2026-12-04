// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// The empty files that stand for Proton Docs and Sheets in a sync folder: Proton's engine names them by adding one
/// of two endings to the document's name. A file with such a name is only taken for a placeholder while it is empty,
/// and what opens a document is decided by what the Drive says the item is, never by the file's name.
/// </summary>
public static class DocumentPlaceholders
{
    public const string DocEnding = ".protondoc";
    public const string SheetEnding = ".protonsheet";

    /// <summary>Whether a file name is one the engine gives a document's placeholder.</summary>
    public static bool HasEnding(string name) =>
        name.EndsWith(DocEnding, StringComparison.OrdinalIgnoreCase) || name.EndsWith(SheetEnding, StringComparison.OrdinalIgnoreCase);
}
