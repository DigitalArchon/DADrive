// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using DADrive.Core.Integrity;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// A file the damage check found changed when DA Drive started (edited while it was not running, its size and time put
/// back) is not taken to the Trash with its folder when the folder is removed on the Drive, whether its record came
/// from this version or an earlier one (review of 18dedea, finding 1, whose test this is).
/// </summary>
public sealed class RemovedFolderDamageTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_file_found_changed_at_the_start_stays_when_its_folder_is_removed_on_the_Drive(bool upgrade, bool editBeforeConfirmation)
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(local, "sub")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sub, "a.txt"), "synced before the upgrade");
        int folderId;
        string remote;
        await using (var service = await Drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            folderId = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate
                && service.ContentRecordsOf(folderId)?.Count == 1
                && (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "sub"), "synced, with its content record");
        }

        if (upgrade) await WriteAsEarlierVersionAsync(folderId);
        var path = Path.Combine(sub, "a.txt");
        var before = File.GetLastWriteTimeUtc(path);
        void Edit()
        {
            File.WriteAllText(path, "edited before the upgrade");
            File.SetLastWriteTimeUtc(path, before);
        }

        if (editBeforeConfirmation)
        {
            // Drive has the original bytes. Replay the read and its acknowledgement in a fixed order
            // without racing the file watcher, which can also cancel a transfer when it notices the edit.
            var vault = await SecretVault.OpenAsync(Drive.Keyring, Drive.Paths.VaultDirectory, NullLogger.Instance, Ct);
            await using var records = ContentRecords.Open(vault, folderId, NullLogger.Instance);
            var nothing = new Sync.FolderSync.NoFileExtras();
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NOFOLLOW, "open");
            using var revision = new LinuxFileRevision(fd, LinuxFs.Describe(fd), path, nothing, nothing, nothing, records);
            await revision.CopyContentToAsync(Stream.Null, Ct);
            Edit();
            revision.OnTransferCompleted();
        }
        else
        {
            Edit();
        }

        Assert.Equal("synced before the upgrade".Length, File.ReadAllText(path).Length);

        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => resumed.GetState().Status == OverallStatus.UpToDate || resumed.GetState().DamagedFileCount > 0, "up to date after the upgrade, or flagged");
        var damage = resumed.GetState().DamagedFileCount;
        Assert.Equal(1, damage);
        var onDrive = Assert.Single(await resumed.ListDriveAsync(remote, Ct), i => i.Name == "sub");
        await resumed.TrashDriveItemAsync(onDrive.Id, Ct);

        await Drive.WaitUntilAsync(
            () => !Directory.Exists(sub) || resumed.GetState().Folders.Single().NotSynced is { Length: > 0 },
            "the removal taken in, or refused");
        Assert.Contains(Drive.Log.Lines, line => line.Contains("contains a file held for damage", StringComparison.Ordinal));
        var trash = Directory.Exists(Drive.TrashPath) ? string.Join(",", Directory.GetFiles(Drive.TrashPath, "a.txt", SearchOption.AllDirectories).Select(File.ReadAllText)) : "absent";
        Assert.True(File.Exists(path), $"local gone after startup detected {damage} damage, Trash={trash}, status={resumed.GetState().Status}, problem={resumed.GetState().Folders.Single().NotSynced}");
    }

    /// <summary>The folder's content records as version 3 wrote them: each entry without its last byte, which says whether it was confirmed.</summary>
    private async Task WriteAsEarlierVersionAsync(int folderId)
    {
        var vault = await SecretVault.OpenAsync(Drive.Keyring, Drive.Paths.VaultDirectory, NullLogger.Instance, Ct);
        var now = vault.Read(ContentRecords.ItemName(folderId))!;
        const int header = 1 + 8 + 8 + 4 + 8 + 4, entry = (8 * 5) + 32 + 20;
        var count = BinaryPrimitives.ReadInt32LittleEndian(now.AsSpan(17));
        Assert.Equal(4, now[0]);
        Assert.Equal(header + (count * (entry + 1)), now.Length);
        var earlier = new byte[header + (count * entry)];
        now.AsSpan(0, header).CopyTo(earlier);
        earlier[0] = 3;
        for (var i = 0; i < count; i++)
        {
            now.AsSpan(header + (i * (entry + 1)), entry).CopyTo(earlier.AsSpan(header + (i * entry)));
        }

        vault.Write(ContentRecords.ItemName(folderId), earlier);
    }
}
