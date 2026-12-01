// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Integrity;

/// <summary>
/// When a record written whole (encrypted, to the vault) is saved after it changes. It is written whole each time, so a
/// large one is saved less often: at a steady rate of change, what is written in all stays about the same at any size.
/// </summary>
internal static class RecordSaves
{
    /// <summary>How many entries add another <see cref="Step"/> before a save.</summary>
    private const int EntriesPerStep = 50_000;

    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    /// <summary>What is added to the usual delay before a record of <paramref name="entries"/> entries is saved.</summary>
    public static TimeSpan Growth(int entries) => Step * (entries / EntriesPerStep);
}
