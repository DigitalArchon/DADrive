// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class MountedVideoTests : OnDemandAttackTestsBase
{
    private const int Block = 4 * 1024 * 1024;
    private const string Name = "movie.mp4";

    private sealed record Movie(string Path, string Stored, int Folder, string Id, byte[] Bytes);

    private int Blobs => Drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal));

    private async Task<Movie> MountAsync(DADriveService service, byte[]? content = null, string name = Name)
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var source = Drive.Folder.Combine(name);
        if (content is null)
        {
            content = RandomNumberGenerator.GetBytes(3 * Block + 77);
            "\0\0\0\u0018ftypisom"u8.CopyTo(content);
        }
        await ProtonDriveHarness.WriteOldAsync(source, content);
        var transfer = service.StartUpload(source, remote);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status == ActivityStatus.Done), "video uploaded");
        var id = Assert.Single(await service.ListDriveAsync(remote, Ct)).Id;
        var (shown, store) = await ShowAsync(service, remote, name);
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "video placeholder synced");
        var path = Path.Combine(shown, name);
        var stored = Path.Combine(store, name);
        Assert.Equal(0, new FileInfo(stored).Length);
        return new Movie(path, stored, service.GetState().Folders.Single().Id, id, content);
    }

    [Fact]
    public async Task Seek_skips_the_middle_and_does_not_hydrate_the_placeholder()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        var before = Blobs;
        using var handle = File.OpenHandle(movie.Path);
        Assert.Equal(before + 1, Blobs);
        var bytes = new byte[128];
        Assert.Equal(bytes.Length, await RandomAccess.ReadAsync(handle, bytes, 0, Ct));
        Assert.Equal(movie.Bytes[..bytes.Length], bytes);
        Assert.Equal(77, await RandomAccess.ReadAsync(handle, bytes, 3 * Block, Ct));
        Assert.Equal(movie.Bytes[^77..], bytes[..77]);
        Assert.Equal(0, await RandomAccess.ReadAsync(handle, bytes, movie.Bytes.Length, Ct));
        Assert.Equal(before + 2, Blobs);
        Assert.Equal(128, await RandomAccess.ReadAsync(handle, bytes, Block - 64, Ct));
        Assert.Equal(movie.Bytes[(Block - 64)..(Block + 64)], bytes);
        Assert.Equal(before + 3, Blobs);
        Assert.Equal(0, new FileInfo(movie.Stored).Length);
        Assert.Equal("away", (await service.ItemStatesAsync(Path.GetDirectoryName(movie.Path)!, Ct)).Items[Name].Availability);
        await service.SetFolderPausedAsync(movie.Folder, true, Ct);
        await Assert.ThrowsAsync<IOException>(() => RandomAccess.ReadAsync(handle, bytes, Block, Ct).AsTask());
    }

    [Fact]
    public async Task A_sequential_copy_reads_each_blob_once_and_keeping_the_file_makes_a_whole_local_copy()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        var before = Blobs;
        Assert.Equal(movie.Bytes, await File.ReadAllBytesAsync(movie.Path, Ct));
        Assert.Equal(before + 4, Blobs);
        Assert.Equal(0, new FileInfo(movie.Stored).Length);

        using var streaming = File.OpenHandle(movie.Path);
        await service.SetAvailabilityAsync([movie.Path], "keep", Ct);
        await Drive.WaitUntilAsync(() => !StateOf(movie.Stored).IsPlaceholder, "kept for offline use");
        Assert.Equal(movie.Bytes, await File.ReadAllBytesAsync(movie.Stored, Ct));
        await Assert.ThrowsAsync<IOException>(() => RandomAccess.ReadAsync(streaming, new byte[32], 0, Ct).AsTask());
        var fetched = Blobs;
        Assert.Equal(movie.Bytes, await File.ReadAllBytesAsync(movie.Path, Ct));
        Assert.Equal(fetched, Blobs);
    }

    [Fact]
    public async Task Bad_manifest_fails_open_before_the_first_blob()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        SwapFirstTwoBlocks(Server.Find(movie.Id)!.Active!);
        var before = Blobs;
        Assert.Throws<IOException>(() => File.OpenHandle(movie.Path));
        Assert.Equal(before, Blobs);
        Assert.Equal(0, new FileInfo(movie.Stored).Length);
    }

    [Fact]
    public async Task Replaced_block_ends_even_cached_reads()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        using var handle = File.OpenHandle(movie.Path);
        var blocks = Server.Find(movie.Id)!.Active!.Blocks;
        Server.ReplaceBlob(blocks[2].BlobId, Server.Blob(blocks[1].BlobId));
        var bytes = new byte[256];
        await Assert.ThrowsAsync<IOException>(() => RandomAccess.ReadAsync(handle, bytes, Block - 32, Ct).AsTask());
        Assert.All(bytes, b => Assert.Equal(0, b));
        await Assert.ThrowsAsync<IOException>(() => RandomAccess.ReadAsync(handle, bytes, 0, Ct).AsTask());
        Assert.Equal(0, new FileInfo(movie.Stored).Length);
    }

    [Fact]
    public async Task Archive_can_start_at_the_end_and_reuse_only_authenticated_blocks()
    {
        await using var service = await Drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { SealedCache = true }, Ct);
        var archive = await MountAsync(service, RandomNumberGenerator.GetBytes(4 * Block + 77), "sample.zip");
        var before = Blobs;
        for (var pass = 0; pass < 2; pass++)
        {
            using var file = File.OpenHandle(archive.Path);
            var buffer = new byte[132];
            Assert.Equal(132, await RandomAccess.ReadAsync(file, buffer, archive.Bytes.Length - 132, Ct));
            Assert.Equal(archive.Bytes[^132..], buffer);
            Assert.Equal(0, new FileInfo(archive.Stored).Length);
            Assert.Equal(2, Blobs - before);
        }
        var entries = Directory.GetFiles(Drive.Paths.VaultDirectory, "verified-cache-blocks-*.bin");
        Assert.Equal(2, entries.Length);
        foreach (var entry in entries)
        {
            var bytes = await File.ReadAllBytesAsync(entry, Ct);
            bytes[^1] ^= 0x10;
            await File.WriteAllBytesAsync(entry, bytes, Ct);
        }
        using (var reopened = File.OpenHandle(archive.Path))
        {
            var buffer = new byte[132];
            Assert.Equal(132, await RandomAccess.ReadAsync(reopened, buffer, archive.Bytes.Length - 132, Ct));
            Assert.Equal(archive.Bytes[^132..], buffer);
            Assert.Equal(4, Blobs - before);
        }
        await service.UpdateSettingsAsync(service.GetState().Settings with { SealedCache = false }, Ct);
        Assert.Empty(Directory.GetFiles(Drive.Paths.VaultDirectory, "verified-cache-*.bin"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Writable_opens_hydrate_and_read_only_handles_are_independent_of_the_extension(bool writable)
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service, writable ? null : new byte[Block + 7]);
        using var handle = File.OpenHandle(movie.Path, access: writable ? FileAccess.ReadWrite : FileAccess.Read);
        if (writable) Assert.Equal(movie.Bytes, await File.ReadAllBytesAsync(movie.Stored, Ct));
        else Assert.Equal(0, new FileInfo(movie.Stored).Length);
    }

    [Theory]
    [InlineData("/usr/bin/mpv")]
    [InlineData("/usr/bin/ffmpeg")]
    public async Task External_decoder_can_seek_and_decode_an_MP4_from_the_mount(string executable)
    {
        var path = Environment.GetEnvironmentVariable("DADRIVE_TEST_VIDEO");
        Assert.SkipUnless(File.Exists(path) && File.Exists(executable), "Needs the decoder and DADRIVE_TEST_VIDEO set to a seekable MP4 larger than 4 MiB");
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service, await File.ReadAllBytesAsync(path, Ct));
        var player = executable.EndsWith("/mpv", StringComparison.Ordinal);
        string[] arguments = player
            ? ["--no-config", "--load-scripts=no", "--no-ytdl", "--vo=null", "--ao=null", "--no-sub-auto", "--no-audio-file-auto",
                "--no-resume-playback", "--start=2", "--frames=4", "--", movie.Path]
            : ["-v", "error", "-nostdin", "-protocol_whitelist", "file", "-ss", "2", "-f", "mov", "-i", movie.Path,
                "-frames:v", "1", "-f", "framemd5", "-"];
        using var decoder = Process.Start(new ProcessStartInfo(executable, arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        try
        {
            var output = decoder.StandardOutput.ReadToEndAsync(Ct);
            await decoder.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            var text = await output.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.True(decoder.ExitCode == 0, text);
            if (player) Assert.Contains("VO: [null]", text, StringComparison.Ordinal);
            else Assert.Contains(text.Split('\n'), line => line.StartsWith("0,", StringComparison.Ordinal));
            Assert.Equal(0, new FileInfo(movie.Stored).Length);
        }
        finally
        {
            if (!decoder.HasExited) decoder.Kill();
        }
    }
}
