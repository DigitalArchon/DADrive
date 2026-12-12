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
