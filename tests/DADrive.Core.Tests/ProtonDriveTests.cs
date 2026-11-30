// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Core.Sync;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// DA Drive on a stand-in Drive with real cryptography, through Proton's own client code (both its Windows sync
/// client and its SDK). The account is new, so the client makes the volume with keys of its own, and everything
/// after that is kept exactly as the client sent it. This is the ground the attack tests stand on.
/// </summary>
public sealed class ProtonDriveTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly FakeProton _proton = new() { HasVolume = false };
    private readonly RecordingLogger _log = new();
    private readonly TimeSpan _pollInterval = ForkSignIn.PollInterval;

    // A socket path must be short (108 bytes), so the service's runtime folder goes in /tmp.
    private readonly string _runtime = Path.Combine(Path.GetTempPath(), "dad-" + Guid.NewGuid().ToString("N")[..10]);

    public ProtonDriveTests()
    {
        ForkSignIn.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        ForkSignIn.PollInterval = _pollInterval;
        _folder.Dispose();
        if (Directory.Exists(_runtime))
        {
            Directory.Delete(_runtime, recursive: true);
        }
    }

    [Fact]
    public async Task A_file_uploaded_through_Protons_SDK_comes_back_exactly_as_it_was()
    {
        await using var backend = await SignInAsync();
        var browser = backend.Browser;
        Assert.True(_proton.Drive.HasVolume);
        Assert.Empty(await browser.ListAsync(backend.RootFolderId, Ct));

        var folder = await browser.CreateFolderAsync(backend.RootFolderId, "Documents ü", Ct);
        Assert.Equal("Documents ü", Assert.Single(await browser.ListAsync(backend.RootFolderId, Ct)).Name);

        // More than two of Proton's 4 MiB blocks.
        var original = RandomNumberGenerator.GetBytes((9 * 1024 * 1024) + 123);
        var source = _folder.Combine("Tax return 2025.bin");
        await File.WriteAllBytesAsync(source, original, Ct);
        await browser.UploadAsync(source, folder, null, Ct);

        var item = Assert.Single(await browser.ListAsync(folder, Ct));
        Assert.Equal("Tax return 2025.bin", item.Name);
        Assert.Equal(original.Length, item.Size);
        Assert.Equal(3, _proton.Drive.Find(item.Id)!.Active!.Blocks.Count);

        var copy = _folder.Combine("copy.bin");
        await browser.DownloadAsync(item.Id, copy, null, Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Ct));

        // Nothing the client asked for was missing from the stand-in, and the server never saw a name.
        Assert.Empty(_proton.Unexpected);
        Assert.DoesNotContain(_proton.Requests, r => r.Body?.Contains("Tax return", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_sync_folder_goes_both_ways_through_Protons_engine()
    {
        await using var service = await StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);

        var local = Directory.CreateDirectory(_folder.Combine("Sync here")).FullName;
        await WriteOldAsync(Path.Combine(local, "from here.txt"), "made here");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "from here.txt"), "the local file uploaded");

        // Added on the Drive, as from another device: it reaches the folder through the change feed.
        var elsewhere = _folder.Combine("from there.txt");
        await WriteOldAsync(elsewhere, "made elsewhere");
        service.StartUpload(elsewhere, remote);
        await WaitUntilAsync(() => Task.FromResult(File.Exists(Path.Combine(local, "from there.txt"))), "the Drive's file downloaded");
        Assert.Equal("made elsewhere", await File.ReadAllTextAsync(Path.Combine(local, "from there.txt"), Ct));

        await WaitUntilAsync(() => Task.FromResult(service.GetState().Status == OverallStatus.UpToDate), "up to date");
        Assert.Empty(_proton.Unexpected);
    }

    private static async Task WriteOldAsync(string path, string text)
    {
        await File.WriteAllTextAsync(path, text, Ct);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
    }

    private async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for {what}. Unexpected requests: {string.Join(", ", _proton.Unexpected)}\n{string.Join("\n", _log.Lines.Where(l => l.Contains("Warning", StringComparison.Ordinal) || l.Contains("Error", StringComparison.Ordinal)).TakeLast(30))}");
            }

            await Task.Delay(100, Ct);
        }
    }

    /// <summary>The whole service, signed in to the stand-in, with Proton's timings shortened.</summary>
    private async Task<DADriveService> StartServiceAsync()
    {
        var paths = new DADrivePaths(_folder.Combine("config"), _folder.Combine("data"), _runtime);
        var service = new DADriveService(
            paths,
            new ProtonBackendProvider(_log.Factory(), Settings()),
            new MemoryKeyring(),
            _log.Factory(),
            new FolderSyncOptions
            {
                Trash = new DesktopTrash(_folder.Combine("Trash")),
                MinDelayBeforeFileUpload = TimeSpan.FromSeconds(1),
                EventsPollingInterval = TimeSpan.FromSeconds(1),
            });

        await service.StartAsync(Ct);
        await service.BeginSignInAsync();
        await WaitUntilAsync(() => Task.FromResult(service.GetState().Account.SignInUrl is not null), "the sign-in link");
        _proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await WaitUntilAsync(() => Task.FromResult(service.GetState().Account.SignedIn), "signed in");

        return service;
    }

    private ProtonApiSettings Settings() => new()
    {
        TestNetwork = () => new Forwarder(_proton),

        // Proton's client waits at least 20 seconds between two looks at the change feed.
        TestConfiguration = new Dictionary<string, string?> { ["DriveApi:EventsThrottleInterval"] = "00:00:00.1" },
    };

    private async Task<IDriveBackend> SignInAsync()
    {
        var vault = await SecretVault.OpenAsync(new MemoryKeyring(), _folder.Combine("vault"), NullLogger.Instance, Ct);
        var provider = new ProtonBackendProvider(_log.Factory(), Settings());
        var start = await provider.BeginSignInAsync(vault, Ct);
        _proton.SignInInBrowser(start.Url!);

        return await start.Completion.WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }
}
