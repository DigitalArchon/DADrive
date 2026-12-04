// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// The files that stand for Proton Docs and Sheets in a sync folder: Proton's engine names them by adding one of two
/// endings to the document's name, and DA Drive gives each a line that says what it is. A file with such a name is
/// only taken for a placeholder while it holds exactly that line, and what opens a document is decided by what the
/// Drive says the item is, never by the file's name or content.
/// </summary>
public static class DocumentPlaceholders
{
    public const string DocEnding = ".protondoc";
    public const string SheetEnding = ".protonsheet";

    /// <summary>
    /// What a placeholder holds on this computer: a line for whoever opens it in an editor. It is there because the
    /// GNOME and Cinnamon desktops take every empty file for "an empty file" whatever its name, and would never hand
    /// one to DA Drive to open; with something in it, the file is taken by its ending. Nothing reads it for anything.
    /// </summary>
    public const string Note = "This file stands for a Proton Doc or Sheet on your Drive. It holds nothing of the document: open it with DA Drive, or in Proton's web app. Nothing written here is uploaded.\n";

    /// <summary>
    /// Said when the Drive calls a file a document that holds content here: what a file is called on the Drive is the
    /// server's word, and a file of the user's is not made to look like a placeholder on it.
    /// </summary>
    public const string HoldsContentRefusal = "The Drive now calls this file a Proton Doc or Sheet, but it holds content here: it keeps its name on this computer and is left as it is";

    /// <summary>Whether a file of this size can be a placeholder: empty, or holding the line and nothing else.</summary>
    public static bool HasPlaceholderSize(long size) => size == 0 || size == System.Text.Encoding.UTF8.GetByteCount(Note);

    /// <summary>Whether a file name is one the engine gives a document's placeholder.</summary>
    public static bool HasEnding(string name) =>
        name.EndsWith(DocEnding, StringComparison.OrdinalIgnoreCase) || name.EndsWith(SheetEnding, StringComparison.OrdinalIgnoreCase);
}
