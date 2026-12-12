// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;

namespace DADrive.Core.Restore;

/// <summary>
/// One item that putting a folder back, or making a copy of it as it was, did not do as it was asked, or did
/// otherwise: a file left out, given another version, not fetched, left as it is. The panel shows the first of them;
/// the full list is saved on the user's word (<see cref="RestoreReport"/>).
/// </summary>
/// <param name="Path">Where the item is (or was) in the sync folder, or in the copy.</param>
/// <param name="What">What happened to it, in a few words that sort together (see <see cref="RestoreReport"/>'s kinds).</param>
/// <param name="Why">Why, or what more there is to say of it (the version given, for one).</param>
internal sealed record ReportEntry(string Path, string What, string Why)
{
    /// <summary>As the panel lists it.</summary>
    public string Line => $"{Path}: {Why}";
}

/// <summary>
/// The full list of what a put-back or a copy did not do as it was asked, as a file the user saves: CSV, one item a
/// row, to be read in a spreadsheet and sorted. The panel lists at most <see cref="DADrive.Ipc.ServiceState.ListedAtMost"/>
/// lines; a large recovery has thousands.
/// </summary>
internal static class RestoreReport
{
    public const string GivenOldest = "Given the oldest version kept";

    public const string NotInCopy = "Not in the copy";

    public const string LeftOut = "Left out";

    public const string NotDownloaded = "Not downloaded";

    public const string FolderNotMade = "Folder not made";

    public const string KeptFromEarlier = "Kept from before";

    public const string MovedToTrash = "Moved to the Trash";

    public const string NotPutBack = "Not put back";

    public const string LeftAsItIs = "Left as it is";

    public const string DeletedForGood = "Deleted for good";

    public const string MayHaveIt = "May have been put back";

    /// <summary>Show the same items as the CSV, reserving room for failures after a long list of version choices.</summary>
    public static IReadOnlyList<string> Panel(IReadOnlyList<ReportEntry> entries, int versions)
    {
        const int limit = DADrive.Ipc.ServiceState.ListedAtMost;
        if (entries.Count <= limit)
        {
            return [.. entries.Select(e => e.Line)];
        }

        var others = Math.Min(entries.Count - versions, limit / 2);
        var first = Math.Min(versions, limit - 1 - others);
        return [
            .. entries.Take(first).Select(e => e.Line),
            .. entries.Skip(versions).Take(limit - 1 - first).Select(e => e.Line),
            $"And {entries.Count - (limit - 1):N0} more: save the full list to see them all",
        ];
    }

    /// <summary>
    /// The list as CSV (RFC 4180, UTF-8): a row of column names, a row with what was said of the whole, then each item.
    /// Every cell is quoted, so a name with commas, quotes or line breaks in it stays one cell.
    /// </summary>
    /// <remarks>
    /// A cell that begins with what a spreadsheet takes for a formula ("=", "+", "-", "@", or a tab or line break before
    /// one) gets an apostrophe in front: a file name is anyone's who can name a file in the folder (an editor of a folder
    /// shared with the user, for one), and opened in a spreadsheet it would be run.
    /// </remarks>
    public static void WriteCsv(Stream destination, string summary, IEnumerable<ReportEntry> entries, CancellationToken cancellationToken)
    {
        // A recovery can have hundreds of thousands of long paths. Keep only a buffer of the encoded
        // list and stop producing rows as soon as the save is abandoned.
        using var text = new StreamWriter(destination, new UTF8Encoding(false), 16 * 1024, leaveOpen: true);
        Row(text, "Path", "What", "Why");
        Row(text, string.Empty, "Summary", summary);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Row(text, entry.Path, entry.What, entry.Why);
        }
    }

    private static void Row(TextWriter text, params ReadOnlySpan<string> cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0)
            {
                text.Write(',');
            }

            text.Write('"');
            text.Write(Guarded(cells[i]).Replace("\"", "\"\"", StringComparison.Ordinal));
            text.Write('"');
        }

        text.Write("\r\n");
    }

    private static string Guarded(string cell) =>
        cell.Length > 0 && cell[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' ? "'" + cell : cell;
}
