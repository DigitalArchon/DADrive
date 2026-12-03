// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core;

/// <summary>
/// What to remind the user of when nothing has been syncing for days by their own doing (a folder left paused, the
/// account signed out with folders set up): nothing is wrong, so nothing else says anything, and that is how a
/// backup is found to have stopped months ago.
/// </summary>
internal static class Reminders
{
    /// <summary>After how long it is first said.</summary>
    public static readonly TimeSpan After = TimeSpan.FromDays(3);

    /// <summary>
    /// The reminder, or null. Its words change only at three days and then at each full week, so that whoever shows it
    /// once per wording (a desktop notification) does so then and not every day.
    /// </summary>
    /// <param name="paused">The paused sync folders: what each is called, and since when it has been paused (null if not known).</param>
    public static string? Describe(DateTime nowUtc, DateTime? signedOutSinceUtc, int foldersSetUp, IReadOnlyList<(string Name, DateTime? SinceUtc)> paused)
    {
        if (signedOutSinceUtc is { } signedOut && foldersSetUp > 0 && Mark(nowUtc - signedOut) is { } days)
        {
            return foldersSetUp == 1
                ? $"DA Drive has been signed out for {days} days: the sync folder set up here is not being synced. Sign in to go on."
                : $"DA Drive has been signed out for {days} days: the {foldersSetUp} sync folders set up here are not being synced. Sign in to go on.";
        }

        var stale = paused
            .Select(p => (p.Name, Days: p.SinceUtc is { } since ? Mark(nowUtc - since) : null))
            .Where(p => p.Days is not null)
            .OrderByDescending(p => p.Days)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        return stale.Count switch
        {
            0 => null,
            1 => $"\"{stale[0].Name}\" has been paused for {stale[0].Days} days: nothing in it is being synced. Resume it on the Folders page.",
            _ => $"{stale.Count} sync folders have been paused for days (\"{stale[0].Name}\" for {stale[0].Days}): nothing in them is being synced. Resume them on the Folders page.",
        };
    }

    /// <summary>Three days, then each full week reached; null before three days.</summary>
    private static int? Mark(TimeSpan elapsed) =>
        elapsed < After ? null : elapsed < TimeSpan.FromDays(7) ? 3 : (int)(elapsed.TotalDays / 7) * 7;
}
