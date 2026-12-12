// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.OnDemand;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A folder with files on demand as a program sees it: the store, synced by Proton's engine with the stand-in Drive, shown
/// through the real mount (dadrive-mount, through FUSE). Skipped where FUSE cannot be mounted by a user.
/// </summary>
public sealed class OnDemandMountTests
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    private static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    [Fact]
    public async Task A_file_opened_on_the_mount_is_fetched_whole_and_nothing_goes_up()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        var content = new byte[3 * 1024 * 1024 + 17];
        new Random(5).NextBytes(content);
        await using var h = await EngineHarness.StartAsync(prepare: harness =>
        {
            harness.Drive.CreateFolder("docs");
            harness.Drive.PutFile("docs/big.bin", content, SomeTime);
            harness.Drive.PutFile("small.txt", "small", SomeTime);
        }, onDemand: true);
        await h.WaitUntilAsync(() => OnDemandTests.IsPlaceholder(h, "docs/big.bin") && OnDemandTests.IsPlaceholder(h, "small.txt"), "the placeholders");

        using var place = new TestFolder();
        var shown = place.Combine("Drive");
        var opened = new List<MountOpen>();
        await using var mount = new OnDemandMount(h.OnDemand!, shown, new Microsoft.Extensions.Logging.Abstractions.NullLogger<OnDemandMount>());
        mount.Opened += (open, _) =>
        {
            lock (opened)
            {
                opened.Add(open);
            }
        };
        await mount.StartAsync(TestContext.Current.CancellationToken);

        // Listed as on the Drive: sizes and times the Drive's, nothing on disk yet.
        var big = new FileInfo(Path.Combine(shown, "docs", "big.bin"));
        Assert.Equal(content.Length, big.Length);
        Assert.Equal(SomeTime, big.LastWriteTimeUtc);
        Assert.Equal(["docs", "small.txt"], Directory.EnumerateFileSystemEntries(shown).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray());

        // Read by a program of its own (cmp), as any program would.
        Assert.True(await RunAsync("cmp", Path.Combine(shown, "docs", "big.bin"), WriteTemp(place, content)), "the content read through the mount is the Drive's");
        Assert.Equal(content, File.ReadAllBytes(h.Local("docs", "big.bin")));
        Assert.Contains(opened, o => o.Path == "docs/big.bin" && o.Program == "cmp");

        // Not fetched: still on the Drive only.
        Assert.True(OnDemandTests.IsPlaceholder(h, "small.txt"));

        // Written through the mount: goes up.
        await File.WriteAllTextAsync(Path.Combine(shown, "docs", "made.txt"), "made on the mount", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(Path.Combine(shown, "docs", "made.txt"), DateTime.UtcNow.AddSeconds(-30));
        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("docs/made.txt") == "made on the mount", "the file made on the mount on the Drive");

        await h.SettleAsync();
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal) && a.Contains("big.bin", StringComparison.Ordinal));

        await mount.StopAsync();
        Assert.Empty(Directory.EnumerateFileSystemEntries(shown));
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(shown, "beside.txt"), "x"));
    }

    [Fact]
    public async Task A_program_killed_while_it_waits_gives_its_fetch_up_and_the_file_stays_on_the_Drive_only()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "content", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => OnDemandTests.IsPlaceholder(h, "a.txt"), "the placeholder");

        using var place = new TestFolder();
        var shown = place.Combine("Drive");
        await using var mount = new OnDemandMount(h.OnDemand!, shown, new Microsoft.Extensions.Logging.Abstractions.NullLogger<OnDemandMount>());
        await mount.StartAsync(TestContext.Current.CancellationToken);

        // The Drive holds the download back until the program has been killed.
        var released = new TaskCompletionSource();
        var asked = new TaskCompletionSource();
        h.Drive.DownloadGate = _ =>
        {
            asked.TrySetResult();

            return released.Task;
        };

        using var cat = Process.Start(new ProcessStartInfo("cat", Path.Combine(shown, "a.txt")) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(cat.HasExited);
        cat.Kill();
        await cat.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Given up (once the mount's word has reached the service: a download that ends first is simply kept): the
        // download is let go of, and the file is as it was.
        var id = OnDemandTests.FileIdOf(h, "a.txt");
        await h.WaitUntilAsync(() => h.OnDemand!.IsGivenUp(id), "the program's giving up told", 30);
        released.SetResult();
        await h.WaitUntilAsync(() => !h.OnDemand!.IsFetching(id), "the fetch given up", 30);
        Assert.True(OnDemandTests.IsPlaceholder(h, "a.txt"));
        await mount.StopAsync();
    }

    [Fact]
    public async Task A_file_replaced_on_the_mount_is_not_downloaded_first_and_goes_up_once_it_is_closed()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "the Drive's version", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => OnDemandTests.IsPlaceholder(h, "a.txt"), "the placeholder");
        var downloads = 0;
        h.Drive.DownloadGate = _ =>
        {
            Interlocked.Increment(ref downloads);

            return Task.CompletedTask;
        };

        using var place = new TestFolder();
        var shown = place.Combine("Drive");
        await using var mount = new OnDemandMount(h.OnDemand!, shown, new Microsoft.Extensions.Logging.Abstractions.NullLogger<OnDemandMount>());
        await mount.StartAsync(TestContext.Current.CancellationToken);

        // Opened to be replaced, as a shell's ">" does (O_TRUNC), written, and kept open past the engine's wait before
        // uploading: nothing goes up while it is open.
        var start = new ProcessStartInfo("sh", ["-c", "exec 3>\"$1\"; printf 'written on the mount, ' >&3; read _; printf 'in two goes' >&3", "sh", Path.Combine(shown, "a.txt")])
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        using (var writer = Process.Start(start)!)
        {
            await h.WaitUntilAsync(() => File.ReadAllText(h.Local("a.txt")) == "written on the mount, ", "the first part written");
            await h.SettleAsync();
            Assert.Equal("the Drive's version", h.Drive.Snapshot()["a.txt"]);
            await writer.StandardInput.WriteLineAsync();
            await writer.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
            await writer.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, writer.ExitCode);
        }

        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("a.txt") == "written on the mount, in two goes", "the whole file on the Drive, once closed");
        Assert.True(downloads == 0, "downloaded first:\n" + h.LogTail(200));
        Assert.Equal(2, h.Drive.RevisionCountOf("a.txt"));
    }

    /// <summary>
    /// A file whose content is here is opened on the mount to be replaced (O_TRUNC) while DA Drive holds the file's
    /// lock, as it does while it frees the file's space. The open fails as busy, and the file is as it was: it is cut
    /// to nothing only once its lock is held. (The open itself cut it, before the lock: an open that failed had
    /// emptied the file all the same.)
    /// </summary>
    [Fact]
    public async Task An_open_to_replace_a_file_that_fails_as_busy_leaves_its_content_as_it_was()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("a.txt", "the Drive's version", SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => OnDemandTests.IsPlaceholder(h, "a.txt"), "the placeholder");
        await h.OnDemand!.FetchAsync("a.txt", OnDemandTests.IdOf(h, "a.txt"), null, TestContext.Current.CancellationToken);

        using var place = new TestFolder();
        var shown = place.Combine("Drive");
        await using var mount = new OnDemandMount(h.OnDemand!, shown, new Microsoft.Extensions.Logging.Abstractions.NullLogger<OnDemandMount>());
        await mount.StartAsync(TestContext.Current.CancellationToken);

        // Held alone, as DA Drive holds it (.NET takes the file's lock exclusively for a file shared with no one).
        using (new FileStream(h.Local("a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(await RunAsync("sh", "-c", ": > \"$1\"", "sh", Path.Combine(shown, "a.txt")), "the open went through a file held alone");
        }

        Assert.Equal("the Drive's version", File.ReadAllText(h.Local("a.txt")));
        Assert.False(OnDemandTests.IsPlaceholder(h, "a.txt"));

        // Free again: replaced as asked, and the empty file goes up as the edit it is.
        Assert.True(await RunAsync("sh", "-c", ": > \"$1\"", "sh", Path.Combine(shown, "a.txt")));
        Assert.Equal(0, new FileInfo(h.Local("a.txt")).Length);
        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("a.txt") == string.Empty, "the emptied file on the Drive");
        await mount.StopAsync();
    }

    [Fact]
    public async Task The_mount_program_has_the_kernel_ask_anew_about_everything_when_told_more_changed_than_was_said()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        using var place = new TestFolder();
        var store = Directory.CreateDirectory(place.Combine("store")).FullName;
        var shown = Directory.CreateDirectory(place.Combine("shown")).FullName;
        Directory.CreateDirectory(Path.Combine(store, "sub"));
        File.WriteAllText(Path.Combine(store, "a.txt"), "as it was");
        File.WriteAllText(Path.Combine(store, "sub", "b.txt"), "b");

        // The program itself, spoken to as the service speaks to it.
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"), [store, shown])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var helper = Process.Start(start)!;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal("""{"mounted":true}""", await helper.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(OnDemandMount.StartLimit, ct));
            Assert.Equal("as it was", File.ReadAllText(Path.Combine(shown, "a.txt")));
            Assert.Equal("b", File.ReadAllText(Path.Combine(shown, "sub", "b.txt")));

            // Changed behind the mount, with no word of what: only that everything may have.
            File.WriteAllText(Path.Combine(store, "a.txt"), "changed behind the mount, and longer");
            await helper.StandardInput.WriteAsync("{\"refresh\":true}\n".AsMemory(), ct);
            await helper.StandardInput.FlushAsync(ct);

            // It says what it did (the top, the folder and the two files it was asked about), and goes on answering.
            var said = await helper.StandardError.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal("dadrive-mount: more changed behind the mount than was said one by one: 4 items are asked about anew", said);
            Assert.Equal("changed behind the mount, and longer", File.ReadAllText(Path.Combine(shown, "a.txt")));

            await helper.StandardInput.WriteAsync("{\"quit\":true}\n".AsMemory(), ct);
            await helper.StandardInput.FlushAsync(ct);
            await helper.WaitForExitAsync(ct).WaitAsync(OnDemandMount.StopLimit, ct);
            Assert.Equal(0, helper.ExitCode);
            Assert.Empty(Directory.EnumerateFileSystemEntries(shown));
        }
        finally
        {
            if (!helper.HasExited)
            {
                helper.Kill(entireProcessTree: true);
                await MountTable.ClearLeftOverAsync(shown, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task A_mount_program_that_takes_nothing_said_to_it_is_ended_and_what_was_to_be_said_stays_within_its_limit()
    {
        Assert.SkipUnless(MountTable.FindFuse3() is not null, "Needs fusermount3 (the mount looks for it before it starts its program)");
        await using var h = await EngineHarness.StartAsync(onDemand: true);
        using var place = new TestFolder();

        // In the mount program's place, one that says it has mounted and then reads nothing: its pipe fills.
        var deaf = place.Combine("deaf");
        File.WriteAllText(deaf, "#!/bin/sh\necho '{\"mounted\":true}'\nexec sleep 600\n");
        File.SetUnixFileMode(deaf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var mount = new OnDemandMount(h.OnDemand!, place.Combine("Drive"), new Microsoft.Extensions.Logging.Abstractions.NullLogger<OnDemandMount>(), deaf)
        {
            NoProgressLimit = TimeSpan.FromMilliseconds(500),
        };
        await mount.StartAsync(TestContext.Current.CancellationToken);

        // Far more changes than a pipe holds, or the line: each is taken at once, whatever becomes of it.
        var name = new string('n', 200);
        var began = Stopwatch.GetTimestamp();
        for (var i = 0; i < 100_000; i++)
        {
            h.OnDemand!.OnChanged(0, name + i, 0, false);
        }

        Assert.True(Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(5), "saying a change never waits for the mount program");
        Assert.True(mount.Refreshes >= 1, "what was held was dropped for one word, rather than a hundred thousand lines kept");

        // Nothing of the write was taken within the limit: the program is ended, as one that ended by itself (the
        // keeper mounts again). Changes go on being said until it is: the burst may have come down to one word that
        // everything changed before the line's writer began (it did, under load on Omarchy), which a pipe holds, and
        // then nothing filled the pipe. Each change said after that is written, and the pipe fills.
        var more = 0;
        var ending = Stopwatch.GetTimestamp();
        while (!mount.Ended.IsCompleted && Stopwatch.GetElapsedTime(ending) < TimeSpan.FromSeconds(30))
        {
            h.OnDemand!.OnChanged(0, name + "-more-" + more++, 0, false);
            if (more % 64 == 0)
            {
                await Task.Yield();
            }
        }

        await mount.Ended.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(mount.EndedByItself);
        Assert.False(mount.Ejected);
    }

    private static string WriteTemp(TestFolder place, byte[] content)
    {
        var path = place.Combine("expected.bin");
        File.WriteAllBytes(path, content);

        return path;
    }

    private static async Task<bool> RunAsync(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        try
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            process.Kill();
            throw;
        }

        return process.ExitCode == 0;
    }
}
