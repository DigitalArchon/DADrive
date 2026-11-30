// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Secrets;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// The attacks of the hostile-server plan (docs/hostile-server-plan.md), each named by its row in the plan's test
/// table. The server here is the stand-in Drive, changed the way a malicious or compromised Proton could change it:
/// with what it stores and keys of its own, never with the user's.
/// </summary>
/// <remarks>
/// A test marked <c>Explicit</c> describes what DA Drive must do but does not do yet; it runs only when asked for
/// (<c>--explicit only</c>). The phase that makes it pass removes the mark.
/// </remarks>
public sealed class HostileServerTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly FakeProton _proton = new() { HasVolume = false };
    private readonly RecordingLogger _log = new();
    private readonly TimeSpan _pollInterval = ForkSignIn.PollInterval;

    public HostileServerTests()
    {
        ForkSignIn.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        ForkSignIn.PollInterval = _pollInterval;
        _folder.Dispose();
    }

    [Fact(Explicit = true)]
    [Trait("Attack", "C1")]
    public async Task C1_blocks_put_in_another_order_are_refused()
    {
        await using var backend = await SignInAsync();
        var (file, original) = await UploadAsync(backend, "Ledger.bin", blocks: 3);

        // Every block decrypts on its own (they share one key); only the signed list of their hashes says the order.
        var blocks = _proton.Drive.Find(file)!.Active!.Blocks;
        (blocks[1].BlobId, blocks[2].BlobId) = (blocks[2].BlobId, blocks[1].BlobId);

        await AssertDownloadRefusedAsync(backend, file, original);
    }

    [Fact(Explicit = true)]
    [Trait("Attack", "C1")]
    public async Task C1_a_cut_off_last_block_is_refused()
    {
        await using var backend = await SignInAsync();
        var (file, original) = await UploadAsync(backend, "Ledger.bin", blocks: 3);

        _proton.Drive.Find(file)!.Active!.Blocks.Remove(3);

        await AssertDownloadRefusedAsync(backend, file, original);
    }

    [Fact(Explicit = true)]
    [Trait("Attack", "C2")]
    public async Task C2_a_file_without_its_manifest_signature_is_refused()
    {
        await using var backend = await SignInAsync();
        var (file, original) = await UploadAsync(backend, "Ledger.bin", blocks: 2);

        _proton.Drive.Find(file)!.Active!.ManifestSignature = null;

        await AssertDownloadRefusedAsync(backend, file, original);
    }

    /// <summary>
    /// The download fails, and leaves nothing where the file was to go: no file of that name, no partly written
    /// one, no temporary file.
    /// </summary>
    private async Task AssertDownloadRefusedAsync(IDriveBackend backend, string file, byte[] original)
    {
        var target = Directory.CreateDirectory(_folder.Combine("downloads")).FullName;
        var error = await Record.ExceptionAsync(() => backend.Browser.DownloadAsync(file, Path.Combine(target, "Ledger.bin"), null, Ct));

        Assert.NotNull(error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.NotNull(original);
    }

    private async Task<(string Id, byte[] Content)> UploadAsync(IDriveBackend backend, string name, int blocks)
    {
        var content = RandomNumberGenerator.GetBytes(((blocks - 1) * 4 * 1024 * 1024) + 1000);
        var source = Path.Combine(Directory.CreateDirectory(_folder.Combine("sources")).FullName, name);
        await File.WriteAllBytesAsync(source, content, Ct);
        await backend.Browser.UploadAsync(source, backend.RootFolderId, null, Ct);

        var item = (await backend.Browser.ListAsync(backend.RootFolderId, Ct)).Single(i => i.Name == name);
        Assert.Equal(blocks, _proton.Drive.Find(item.Id)!.Active!.Blocks.Count);

        return (item.Id, content);
    }

    private async Task<IDriveBackend> SignInAsync()
    {
        var vault = await SecretVault.OpenAsync(new MemoryKeyring(), _folder.Combine("vault"), NullLogger.Instance, Ct);
        var provider = new ProtonBackendProvider(_log.Factory(), new ProtonApiSettings { TestNetwork = () => new Forwarder(_proton) });
        var start = await provider.BeginSignInAsync(vault, Ct);
        _proton.SignInInBrowser(start.Url!);

        return await start.Completion.WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }
}
