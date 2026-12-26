// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>How far a transfer is, in words.</summary>
public sealed class TransferTextTests
{
    private const long Giga = 1_000_000_000;

    [Fact]
    public void A_folder_says_its_files_how_much_of_them_how_fast_and_how_long_still()
    {
        var folder = new FolderProgress(19, 20, 5 * Giga, 21 * Giga, 10_000_000, new FileOnItsWay("film.mkv", 4 * Giga, 20 * Giga, Checking: false));
        Assert.Equal("19 of 20 files are on your Drive · 5 GB of 21 GB · 10 MB/s · ~26 min left", TransferText.Folder(TransferDirection.Upload, folder));
        Assert.Equal("Uploading 4 GB of 20 GB (20%): film.mkv", TransferText.FileOf(TransferDirection.Upload, folder));
        Assert.Equal("19 of 20 files are here · 5 GB of 21 GB · 10 MB/s · ~26 min left", TransferText.Folder(TransferDirection.Download, folder));
        Assert.Equal("Downloading 4 GB of 20 GB (20%): film.mkv", TransferText.FileOf(TransferDirection.Download, folder));

        // Read for its checksum, before anything of it is sent: no speed can be said, and none is.
        var checking = folder with { BytesPerSecond = 0, File = folder.File! with { Checking = true } };
        Assert.Equal("19 of 20 files are on your Drive · 5 GB of 21 GB", TransferText.Folder(TransferDirection.Upload, checking));
        Assert.Equal("Checking 4 GB of 20 GB (20%): film.mkv", TransferText.FileOf(TransferDirection.Upload, checking));
    }

    [Fact]
    public void While_small_files_go_before_the_large_ones_no_time_left_is_made_of_their_speed()
    {
        var small = new FolderProgress(5, 20, 100_000, 20 * Giga, 40_000, OfSmallFiles: true);
        Assert.Equal("5 of 20 files are on your Drive · 100 KB of 20 GB · 40 KB/s", TransferText.Folder(TransferDirection.Upload, small));
        Assert.Contains(" left", TransferText.Folder(TransferDirection.Upload, small with { OfSmallFiles = false }), StringComparison.Ordinal);
    }

    [Fact]
    public void What_there_is_nothing_to_say_of_is_not_said()
    {
        Assert.Equal("0 of 1 file is on your Drive", TransferText.Folder(TransferDirection.Upload, new FolderProgress(0, 1, 0, 300, 0)));
        Assert.Equal("120 of 3,400 files are on your Drive", TransferText.Folder(TransferDirection.Upload, new FolderProgress(120, 3400, 90, 3000, 40)));
        Assert.Equal(string.Empty, TransferText.FileOf(TransferDirection.Upload, new FolderProgress(0, 1, 0, 300, 0)));
        Assert.Equal(string.Empty, TransferText.FileOf(TransferDirection.Upload, null));

        // All of it sent, and no time left to say.
        Assert.EndsWith("1 GB of 1 GB · 10 MB/s", TransferText.Folder(TransferDirection.Upload, new FolderProgress(1, 2, Giga, Giga, 10_000_000)), StringComparison.Ordinal);
    }
}
