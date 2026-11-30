// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Integrity;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>Silent corruption of synced files (docs/integrity-plan.md).</summary>
public sealed class IntegrityTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();
    private readonly TimeSpan _saveDelay = ContentRecords.SaveDelay;

    public IntegrityTests()
    {
        ContentRecords.SaveDelay = TimeSpan.FromMilliseconds(100);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        ContentRecords.SaveDelay = _saveDelay;
        _drive.Dispose();
    }

    [Fact]
    public async Task Every_synced_file_has_its_content_recorded_and_the_record_survives_a_restart()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var here = RandomNumberGenerator.GetBytes(100_000);
        var there = RandomNumberGenerator.GetBytes(120_000);
        int folderId;

        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made here.bin"), here);
            folderId = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;

            var source = Path.Combine(Directory.CreateDirectory(_drive.Folder.Combine("elsewhere")).FullName, "made there.bin");
            await ProtonDriveHarness.WriteOldAsync(source, there);
            service.StartUpload(source, remote);

            await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "made there.bin")), "the Drive's file downloaded");
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "made here.bin"), "the local file uploaded");
            await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

            var records = service.ContentRecordsOf(folderId)!;
            AssertRecorded(records, Path.Combine(local, "made here.bin"), here);
            AssertRecorded(records, Path.Combine(local, "made there.bin"), there);
        }

        // Saved in the vault, encrypted, and with no names in it even once decrypted.
        var vault = await SecretVault.OpenAsync(_drive.Keyring, _drive.Paths.VaultDirectory, NullLogger.Instance, Ct);
        var saved = vault.Read(ContentRecords.ItemName(folderId))!;
        Assert.DoesNotContain("made", Encoding.Latin1.GetString(saved), StringComparison.Ordinal);
        var hash = SHA256.HashData(here);
        Assert.Contains(Chunks(saved), c => c.AsSpan().SequenceEqual(hash));
        Assert.All(Directory.GetFiles(_drive.Paths.VaultDirectory), f => Assert.DoesNotContain(Chunks(File.ReadAllBytes(f)), c => c.AsSpan().SequenceEqual(hash)));

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.ContentRecordsOf(folderId) is not null, "the folder's engine started");
            var records = service.ContentRecordsOf(folderId)!;
            AssertRecorded(records, Path.Combine(local, "made here.bin"), here);
            AssertRecorded(records, Path.Combine(local, "made there.bin"), there);
        }
    }

    private static void AssertRecorded(ContentRecords records, string path, byte[] content)
    {
        Assert.True(records.TryGet(TestFolder.IdOf(path), out var record), $"no record for {Path.GetFileName(path)}");
        Assert.Equal(content.Length, record.Size);
        Assert.Equal(File.GetLastWriteTimeUtc(path), record.LastWriteTimeUtc);
        Assert.Equal(SHA256.HashData(content), record.Sha256);
        Assert.Equal(SHA1.HashData(content), record.Sha1);
    }

    /// <summary>Every 32-byte window of a file, to look for a hash stored in the clear.</summary>
    private static IEnumerable<byte[]> Chunks(byte[] bytes) =>
        Enumerable.Range(0, Math.Max(0, bytes.Length - 31)).Select(i => bytes[i..(i + 32)]);
}
