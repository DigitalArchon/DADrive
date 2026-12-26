// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>How far a transfer is, in words: the same on the Drive page, the Archive page and in the activity list.</summary>
internal static class TransferText
{
    /// <summary>A smaller file is through before it could be read.</summary>
    internal const long SaidFrom = 262_144;

    /// <summary>One file under way: "Uploading 3 GB of 20 GB · 11 MB/s · ~25 min left".</summary>
    public static string File(TransferDirection direction, double progress, FileProgress file)
    {
        var uploading = direction == TransferDirection.Upload;
        if (progress >= 1 && !file.Checking)
        {
            return uploading ? "Finishing upload…" : "Saving to disk…";
        }

        var action = file.Checking ? "Checking" : uploading ? "Uploading" : "Downloading";
        var done = (long)(progress * file.TotalBytes);

        return $"{action} {Desktop.Bytes(done)} of {Desktop.Bytes(file.TotalBytes)}" + Speed(file.TotalBytes - done, file.BytesPerSecond);
    }

    /// <summary>A folder under way: "7 of 20 files are on your Drive · 5.2 GB of 21 GB · 11 MB/s · ~24 min left".</summary>
    public static string Folder(TransferDirection direction, FolderProgress folder) =>
        $"{folder.Done:N0} of {Counted(folder.Files)} {(folder.Files == 1 ? "is" : "are")} {(direction == TransferDirection.Upload ? "on your Drive" : "here")}"
        + (folder.TotalBytes >= SaidFrom ? $" · {Desktop.Bytes(folder.DoneBytes)} of {Desktop.Bytes(folder.TotalBytes)}" + Speed(folder.TotalBytes - folder.DoneBytes, folder.BytesPerSecond, sayLeft: !folder.OfSmallFiles) : string.Empty);

    /// <summary>
    /// The large file on its way in a folder: "Uploading 4.1 GB of 20 GB (20%): film.mkv". None, nothing. Its name comes
    /// last, as the end of the line is what goes where there is no room.
    /// </summary>
    public static string FileOf(TransferDirection direction, FolderProgress? folder) => folder?.File is { TotalBytes: > 0 } file
        ? $"{(file.Checking ? "Checking" : direction == TransferDirection.Upload ? "Uploading" : "Downloading")} {Desktop.Bytes(file.DoneBytes)} of {Desktop.Bytes(file.TotalBytes)} ({Math.Clamp(100 * (double)file.DoneBytes / file.TotalBytes, 0, 100):0}%): {DisplayText.Name(file.Name)}"
        : string.Empty;

    private static string Counted(int files) => files == 1 ? "1 file" : $"{files:N0} files";

    private static string Speed(long left, long bytesPerSecond, bool sayLeft = true)
    {
        if (bytesPerSecond <= 0)
        {
            return string.Empty;
        }

        var seconds = left / bytesPerSecond;
        var time = seconds >= 3600 ? $"{seconds / 3600} h {seconds / 60 % 60} min" : seconds >= 60 ? $"{seconds / 60} min" : $"{seconds} s";

        return $" · {Desktop.Bytes(bytesPerSecond)}/s" + (sayLeft && seconds > 0 ? $" · ~{time} left" : string.Empty);
    }
}
