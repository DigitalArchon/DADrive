// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;

namespace DADrive.App.ViewModels;

/// <summary>
/// Brings a list on screen up to date with what the service now says, touching only the rows that changed.
/// </summary>
/// <remarks>
/// The service sends its whole state up to five times a second while it syncs. Emptying a list and filling it again
/// each time has every row's controls made anew, changed or not: during a sync that kept the window as busy as the
/// sync itself, and put a new button under the pointer several times a second.
/// </remarks>
internal static class ListSync
{
    /// <param name="target">The rows on screen, one per item of <paramref name="wanted"/> once this returns, in its order.</param>
    /// <param name="wanted">What the service says now.</param>
    /// <param name="sourceOf">What a row was made from. A row whose source is in <paramref name="wanted"/> unchanged is kept as it is.</param>
    /// <param name="make">Makes the row for a new or changed item.</param>
    public static void Update<TRow, TSource>(ObservableCollection<TRow> target, IReadOnlyList<TSource> wanted, Func<TRow, TSource> sourceOf, Func<TSource, TRow> make)
        where TSource : notnull
    {
        var comparer = EqualityComparer<TSource>.Default;
        HashSet<TSource>? stillWanted = null;

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < target.Count && comparer.Equals(sourceOf(target[i]), wanted[i]))
            {
                continue;
            }

            // Further down: the rows in between have gone.
            var at = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (comparer.Equals(sourceOf(target[j]), wanted[i]))
                {
                    at = j;
                    break;
                }
            }

            if (at >= 0)
            {
                for (var k = at - 1; k >= i; k--)
                {
                    target.RemoveAt(k);
                }

                continue;
            }

            // New, or changed. A row that is not wanted any more gives its place to it; otherwise it goes in before.
            stillWanted ??= new HashSet<TSource>(wanted, comparer);
            if (i < target.Count && !stillWanted.Contains(sourceOf(target[i])))
            {
                target[i] = make(wanted[i]);
            }
            else
            {
                target.Insert(i, make(wanted[i]));
            }
        }

        while (target.Count > wanted.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }
}
