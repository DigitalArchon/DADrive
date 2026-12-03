// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>How what a folder has left to sync is put in words, and as a part of the whole.</summary>
internal static class SyncProgress
{
    /// <summary>"about 2,340 items left"; the service counts up to a number, which then means "more than".</summary>
    public static string Left(int left, bool capital = false)
    {
        var text = left >= FolderInfo.MostItemsCounted
            ? $"more than {FolderInfo.MostItemsCounted:N0} items left"
            : left == 1 ? "1 item left" : $"about {left:N0} items left";

        return capital ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }

    /// <summary>Whether the numbers say how far the sync is: something is left, less than the most that is counted.</summary>
    public static bool IsCounted(int? left, int? toSync) => left is > 0 and < FolderInfo.MostItemsCounted && toSync is { } of && of >= left;

    /// <summary>How much of what there was to sync is done, in percent; nothing while that cannot be said.</summary>
    public static double Percent(int? left, int? toSync) =>
        IsCounted(left, toSync) ? Math.Clamp(100.0 * (toSync!.Value - left!.Value) / toSync.Value, 0, 100) : 0;
}
