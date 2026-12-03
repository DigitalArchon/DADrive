// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Encrypted;

/// <summary>
/// Marks a reading of the Drive that goes through whole trees and changes nothing: "Check my Drive", and the download
/// of a folder. What such a reading lists inside encrypted folders is not remembered by the Drive page
/// (<see cref="BrowsingEncryptedFolders"/>), whose memory of what was listed is there for the changes a user makes to
/// what they have opened, and has a limit. One check of a large Drive filled it: from then on, until the service was
/// started again, every change in a plain place was refused ("Where this folder is on the Drive could not be made out
/// for sure"), and no plain sync folder could be added.
/// </summary>
internal static class BulkListing
{
    private static readonly AsyncLocal<int> Depth = new();

    /// <summary>Whether the code running now is part of such a reading.</summary>
    public static bool IsUnderWay => Depth.Value > 0;

    /// <summary>From here until what it gives is disposed of, in this flow of work and what it starts.</summary>
    public static IDisposable Begin()
    {
        Depth.Value++;

        return new Ending();
    }

    private sealed class Ending : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                Depth.Value--;
            }
        }
    }
}
