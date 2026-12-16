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

    private async Task<Movie> MountAsync(DADriveService service, byte[]? content = null, string name = Name, string? rules = null)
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
        var (shown, store) = await ShowWithRulesAsync(service, remote, rules, name);
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "video placeholder synced");
        var path = Path.Combine(shown, name);
        var stored = Path.Combine(store, name);
        Assert.Equal(0, new FileInfo(stored).Length);
        return new Movie(path, stored, service.GetState().Folders.Single().Id, id, content);
    }

    [Fact]
    public async Task Moving_a_placeholder_into_an_excluded_place_is_refused_before_anything_changes()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service, "data"u8.ToArray(), "file.txt", "*.log\n/private/\n/after/inner/note.txt");
        var top = Path.GetDirectoryName(movie.Path)!;
        var excluded = Directory.CreateDirectory(Path.Combine(top, "private")).FullName;
        Assert.Throws<IOException>(() => DADrive.Sync.Linux.Tests.TestFolder.HardLink(movie.Path, Path.Combine(top, "link.log")));
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(movie.Path, Path.Combine(top, "file.log"), overwrite: true));
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(movie.Path, Path.Combine(excluded, "file.txt"), overwrite: true));
        Assert.Equal(0, new FileInfo(movie.Stored).Length);
        Assert.Equal(movie.Bytes, await File.ReadAllBytesAsync(movie.Path, Ct));
        var local = Path.Combine(excluded, "one");
        await File.WriteAllTextAsync(local, "local", Ct);
        File.Move(local, Path.Combine(excluded, "two"));
        Assert.Equal("local", await File.ReadAllTextAsync(Path.Combine(excluded, "two"), Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.SetAvailabilityAsync([excluded], "free", Ct));
        var before = Path.Combine(top, "before");
        var inner = Directory.CreateDirectory(Path.Combine(before, "inner")).FullName;
        await File.WriteAllTextAsync(Path.Combine(inner, "note.txt"), "keep", Ct);
        Assert.Throws<IOException>(() => Directory.Move(before, Path.Combine(top, "after")));
        Directory.Move(before, Path.Combine(top, "allowed"));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(top, "allowed", "inner", "note.txt"), Ct));
    }

    /// <summary>
    /// Review of 16 December: with rules, a rename from a name that is not valid text failed, though sync never held it
    /// and the rules say nothing of it, and DA Drive itself tells the user to make that rename to have it synced; so did
    /// every save in a folder so named, and a folder holding such a name could not be moved at all. They go as they do
    /// without rules. A synced item given such a name leaves sync, and is refused as it is going into an excluded place.
    /// </summary>
    [Fact]
    public async Task Names_that_are_not_valid_text_are_renamed_and_moved_as_without_rules()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service, "data"u8.ToArray(), "file.txt", "*.log\n/private/\n/after/inner/note.txt");
        var top = Path.GetDirectoryName(movie.Path)!;

        // Made and renamed by a program of its own, as an old archive unpacked there would be: .NET's names are text.
        static async Task<(int Code, string Error)> BashAsync(string script, string folder)
        {
            using var bash = Process.Start(new ProcessStartInfo("bash", ["-c", script, "bash", folder]) { RedirectStandardError = true })!;
            var error = bash.StandardError.ReadToEndAsync(Ct);
            await bash.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

            return (bash.ExitCode, await error);
        }

        var renamed = await BashAsync("cd \"$1\" && printf x > $'caf\\xe9.txt' && mv $'caf\\xe9.txt' cafe.txt", top);
        Assert.True(renamed.Code == 0, renamed.Error);
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(top, "cafe.txt"), Ct));

        var saved = await BashAsync("cd \"$1\" && mkdir $'d\\xe9j\\xe0' && printf z > $'d\\xe9j\\xe0/.note.tmp' && mv $'d\\xe9j\\xe0/.note.tmp' $'d\\xe9j\\xe0/note.txt'", top);
        Assert.True(saved.Code == 0, saved.Error);

        var moved = await BashAsync("cd \"$1\" && mkdir held && printf y > $'held/r\\xe9sum\\xe9' && mv held kept", top);
        Assert.True(moved.Code == 0, moved.Error);
        Assert.Single(Directory.GetFiles(Path.Combine(top, "kept")));

        // Excluded already, an item can take such a name too; a synced one cannot, by a rename or a link.
        var excluded = await BashAsync("cd \"$1\" && printf l > notes.log && mv notes.log $'n\\xf6tes.log'", top);
        Assert.True(excluded.Code == 0, excluded.Error);
        var leaving = await BashAsync("cd \"$1\" && mv file.txt $'fil\\xe9.txt'", top);
        Assert.NotEqual(0, leaving.Code);
        Assert.Contains("Permission denied", leaving.Error, StringComparison.Ordinal);
        var linked = await BashAsync("cd \"$1\" && ln file.txt $'fil\\xe9.txt'", top);
        Assert.NotEqual(0, linked.Code);
        Assert.Contains("Permission denied", linked.Error, StringComparison.Ordinal);
        Assert.Equal("data", await File.ReadAllTextAsync(movie.Path, Ct));

        // The rules still hold for what they are about.
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(movie.Path, Path.Combine(top, "file.log"), overwrite: true));
    }

    [Fact]
    public async Task Seek_skips_the_middle_and_does_not_hydrate_the_placeholder()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        var before = Blobs;
        using var handle = File.OpenHandle(movie.Path);
        Assert.Equal(before + 1, Blobs);
        var pid = Assert.Single(service.MountsReport()).ProcessId;
        Assert.NotNull(pid);
        bool HasVideoWorker()
        {
            foreach (var task in Directory.EnumerateDirectories($"/proc/{pid}/task"))
            {
                try { if (File.ReadAllText(Path.Combine(task, "comm")).Trim() == "video") return true; }
                catch (IOException) { /* Thread exited between listing and reading. */ }
            }
            return false;
        }

        Assert.False(HasVideoWorker());
        var bytes = new byte[128];
        Assert.Equal(bytes.Length, await RandomAccess.ReadAsync(handle, bytes, 0, Ct));
        Assert.Equal(movie.Bytes[..bytes.Length], bytes);
        Assert.True(HasVideoWorker());
        await Drive.WaitUntilAsync(() => !HasVideoWorker(), "paused stream gave back its thread");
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

    /// <summary>
    /// A seek past a read-ahead still on its way stops that request and plays on from the new place. Proton's own code
    /// has to report the stop as a cancellation for that, or the playback ends: the read-ahead's first test (16 December)
    /// used a stand-in for it, so the review of that day could not tell.
    /// </summary>
    [Fact]
    public async Task A_seek_past_a_read_ahead_still_on_its_way_stops_it_and_plays_on()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        using var handle = File.OpenHandle(movie.Path);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        try
        {
            Drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal)
                && Interlocked.Exchange(ref held, 1) == 0 ? never.Task : null;
            var bytes = new byte[64 * 1024];
            for (long at = 0; at <= Block / 2; at += bytes.Length)
            {
                Assert.Equal(bytes.Length, await RandomAccess.ReadAsync(handle, bytes, at, Ct));
            }
            await Drive.WaitUntilAsync(() => Volatile.Read(ref held) == 1, "the read-ahead on its way");

            Assert.Equal(bytes.Length, await RandomAccess.ReadAsync(handle, bytes, 2 * Block + 5, Ct));
            Assert.Equal(movie.Bytes.AsSpan(2 * Block + 5, bytes.Length).ToArray(), bytes);
            Assert.Contains(Drive.Proton.StoppedWhileHeld, path => path.StartsWith("/storage/blobs/", StringComparison.Ordinal));
            Assert.Equal(bytes.Length, await RandomAccess.ReadAsync(handle, bytes, Block + 5, Ct));
            Assert.Equal(movie.Bytes.AsSpan(Block + 5, bytes.Length).ToArray(), bytes);
        }
        finally
        {
            Drive.Proton.HoldAnswer = null;
            never.TrySetResult();
        }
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
    public async Task Parts_read_before_are_reused_from_the_sealed_cache_and_only_those_that_authenticate()
    {
        await using var service = await Drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { SealedCache = true }, Ct);
        var movie = await MountAsync(service);
        var before = Blobs;
        for (var pass = 0; pass < 2; pass++)
        {
            // The first part at the open, and the two the end lies across: fetched once, then read from the cache.
            using var file = File.OpenHandle(movie.Path);
            var buffer = new byte[132];
            Assert.Equal(132, await RandomAccess.ReadAsync(file, buffer, movie.Bytes.Length - 132, Ct));
            Assert.Equal(movie.Bytes[^132..], buffer);
            Assert.Equal(0, new FileInfo(movie.Stored).Length);
            Assert.Equal(3, Blobs - before);
        }
        var entries = Directory.GetFiles(Drive.Paths.VaultDirectory, "verified-cache-blocks-*.bin");
        Assert.Equal(3, entries.Length);
        foreach (var entry in entries)
        {
            var bytes = await File.ReadAllBytesAsync(entry, Ct);
            bytes[^1] ^= 0x10;
            await File.WriteAllBytesAsync(entry, bytes, Ct);
        }
        using (var reopened = File.OpenHandle(movie.Path))
        {
            var buffer = new byte[132];
            Assert.Equal(132, await RandomAccess.ReadAsync(reopened, buffer, movie.Bytes.Length - 132, Ct));
            Assert.Equal(movie.Bytes[^132..], buffer);
            Assert.Equal(6, Blobs - before);
        }
        await service.UpdateSettingsAsync(service.GetState().Settings with { SealedCache = false }, Ct);
        Assert.Empty(Directory.GetFiles(Drive.Paths.VaultDirectory, "verified-cache-*.bin"));
    }

    /// <summary>
    /// Only a video is read from the Drive in parts. Every large file was, whatever it was: a program that opens many
    /// at once, or maps one, then failed where it had worked (review of 15 December). Any other file is downloaded when
    /// it is opened, as before there were streams.
    /// </summary>
    [Fact]
    public async Task A_large_file_that_is_not_a_video_is_downloaded_when_it_is_opened_as_it_always_was()
    {
        await using var service = await Drive.StartServiceAsync();
        var archive = await MountAsync(service, RandomNumberGenerator.GetBytes(Block + 77), "sample.zip");
        using var handle = File.OpenHandle(archive.Path);
        var buffer = new byte[132];
        Assert.Equal(132, await RandomAccess.ReadAsync(handle, buffer, archive.Bytes.Length - 132, Ct));
        Assert.Equal(archive.Bytes[^132..], buffer);
        Assert.Equal(archive.Bytes, await File.ReadAllBytesAsync(archive.Stored, Ct));
        await Drive.WaitUntilAsync(
            async () => (await service.ItemStatesAsync(Path.GetDirectoryName(archive.Path)!, Ct)).Items["sample.zip"].Availability == "here",
            "the file marked as on this computer");
    }

    /// <summary>
    /// A stream's handle is direct I/O, of which the kernel refuses a shared mapping unless the mount has agreed to it:
    /// a program that maps the video it opened got "no such device", and opening it again got the same.
    /// </summary>
    [Fact]
    public async Task A_streamed_video_can_be_mapped_into_memory()
    {
        // In a process of its own, as a program that maps a file is: a read of a mapping that fails is a signal that
        // ends the process (in this one, it ended every test with it). Python's mmap, the reviewer's own example.
        Assert.SkipUnless(File.Exists("/usr/bin/python3"), "Needs python3");
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        const string Script = "import mmap,sys,hashlib\nf=open(sys.argv[1],'rb')\nm=mmap.mmap(f.fileno(),0,mmap.MAP_SHARED,mmap.PROT_READ)\no=int(sys.argv[2])\nprint(hashlib.sha256(m[o:o+128]).hexdigest())\n";
        using var mapper = Process.Start(new ProcessStartInfo("/usr/bin/python3", ["-I", "-c", Script, movie.Path, (Block - 64).ToString(System.Globalization.CultureInfo.InvariantCulture)])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = mapper.StandardOutput.ReadToEndAsync(Ct);
        var errors = mapper.StandardError.ReadToEndAsync(Ct);
        await mapper.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        if (mapper.ExitCode != 0)
        {
            Assert.Fail($"The mapping could not be read (exit {mapper.ExitCode}): {await errors}\nService log: {await Drive.KeepLogAsync()}");
        }

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(movie.Bytes.AsSpan(Block - 64, 128))), (await output).Trim());
        Assert.Equal(0, new FileInfo(movie.Stored).Length);
    }

    /// <summary>With every stream in use, one more video is downloaded like any other file: it was refused with an I/O error.</summary>
    [Fact]
    public async Task With_every_stream_in_use_one_more_open_downloads_the_video_instead_of_failing()
    {
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        var streams = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                streams.Add(File.OpenHandle(movie.Path));
            }

            Assert.Equal(0, new FileInfo(movie.Stored).Length);
            using var ninth = File.OpenHandle(movie.Path);
            var bytes = new byte[128];
            Assert.Equal(128, await RandomAccess.ReadAsync(ninth, bytes, 2 * Block - 64, Ct));
            Assert.Equal(movie.Bytes[(2 * Block - 64)..(2 * Block + 64)], bytes);
            Assert.Equal(movie.Bytes, await File.ReadAllBytesAsync(movie.Stored, Ct));
        }
        finally
        {
            streams.ForEach(stream => stream.Dispose());
        }
    }

    /// <summary>
    /// A part that does not come within the stream's limit ends the open, or the read, with an error for the program.
    /// The user is told what the matter is: it said "could not be downloaded", or that a part "could not be read and
    /// verified", which is not so (review of 15 December).
    /// </summary>
    [Fact]
    public async Task A_video_whose_parts_come_too_slowly_fails_and_the_user_is_told_that_it_is_too_slow()
    {
        Drive.Options = options => options with { StreamLimit = TimeSpan.FromSeconds(2) };
        await using var service = await Drive.StartServiceAsync();
        var movie = await MountAsync(service);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? Hold(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal) ? never.Task : null;
        const string TooSlow = "the Drive did not send a part of it within 2 seconds, which is too slow to play it from there. Check the connection, or choose Keep on this computer to download the whole file first.";
        try
        {
            // The first part, at the open.
            Drive.Proton.HoldAnswer = Hold;
            Assert.Throws<IOException>(() => File.OpenHandle(movie.Path));
            await Drive.WaitUntilAsync(() => service.GetState().OpenFailures?.Any(f => f.Path == movie.Path) == true, "the user told why it did not open");
            var atOpen = service.GetState().OpenFailures!.First(f => f.Path == movie.Path);
            Assert.Equal(TooSlow, atOpen.Why);

            // A later part, while it plays. With the user's own limit on downloads, that is named.
            Drive.Proton.HoldAnswer = null;
            await service.UpdateSettingsAsync(service.GetState().Settings with { DownloadKiB = 1048576 }, Ct);
            using var handle = File.OpenHandle(movie.Path);
            Drive.Proton.HoldAnswer = Hold;
            await Assert.ThrowsAsync<IOException>(() => RandomAccess.ReadAsync(handle, new byte[64], 2 * Block, Ct).AsTask());
            await Drive.WaitUntilAsync(() => service.GetState().OpenFailures?.Any(f => f.Path == movie.Path && f.AtUtc > atOpen.AtUtc) == true, "the user told why it stopped");
            Assert.Contains(
                "too slow to play it from there. Your download limit is 1,048,576 KiB/s (Settings): raise it, or choose Keep on this computer",
                service.GetState().OpenFailures!.First(f => f.Path == movie.Path).Why,
                StringComparison.Ordinal);
            Assert.Equal(0, new FileInfo(movie.Stored).Length);
        }
        finally
        {
            Drive.Proton.HoldAnswer = null;
            never.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_video_opened_for_writing_is_downloaded_and_one_opened_for_reading_is_streamed_whatever_it_holds(bool writable)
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
