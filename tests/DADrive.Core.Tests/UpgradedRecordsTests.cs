// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using DADrive.Core.Integrity;
using DADrive.Ipc;
using DADrive.Secrets;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// A computer that comes to this version from an earlier one has content records in an earlier format, which do not say
/// whether a record was confirmed by a transfer: they are kept for damage checks, and are not taken as proof that the
/// Drive has the file. What sync does with a file that is as it was synced must not hang on that proof.
/// </summary>
public sealed class UpgradedRecordsTests : HostileServerTestsBase
{
    [Fact]
    public async Task A_folder_removed_on_the_Drive_goes_here_too_with_records_from_an_earlier_version()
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

        await WriteAsEarlierVersionAsync(folderId);

        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => resumed.GetState().Status == OverallStatus.UpToDate, "up to date after the upgrade");
        var onDrive = Assert.Single(await resumed.ListDriveAsync(remote, Ct), i => i.Name == "sub");
        await resumed.TrashDriveItemAsync(onDrive.Id, Ct);

        await Drive.WaitUntilAsync(
            () => !Directory.Exists(sub) || resumed.GetState().Folders.Single().NotSynced is { Length: > 0 },
            "the removal taken in, or refused");
        Assert.False(Directory.Exists(sub), $"Left here: {resumed.GetState().Folders.Single().NotSynced}");
    }

    [Fact]
    public async Task Space_is_freed_for_a_file_downloaded_by_an_earlier_version()
    {
        var source = Drive.Folder.Combine("note.txt");
        await ProtonDriveHarness.WriteOldAsync(source, "data");
        var shown = Directory.CreateDirectory(Drive.Folder.Combine("Shown")).FullName;
        var at = Path.Combine(shown, "note.txt");
        int folderId;
        string stored;
        await using (var service = await Drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            var transfer = service.StartUpload(source, remote);
            await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status == ActivityStatus.Done), "file uploaded");
            folderId = (await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct)).Id;
            stored = Path.Combine(Drive.Paths.OnDemandStoreOf(folderId), "note.txt");
            await Drive.WaitUntilAsync(() => File.Exists(stored), "file listed");
            await service.SetAvailabilityAsync([at], "keep", Ct);
            await Drive.WaitUntilAsync(() => File.ReadAllText(stored) == "data" && service.ContentRecordsOf(folderId)?.Count == 1
                && service.GetState().Status == OverallStatus.UpToDate, "downloaded, with its content record");
        }

        await WriteAsEarlierVersionAsync(folderId);

        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => resumed.GetState().Status == OverallStatus.UpToDate, "up to date after the upgrade");
        await resumed.SetAvailabilityAsync([at], "free", Ct);
        await Drive.WaitUntilAsync(
            () => State(stored).IsPlaceholder || resumed.GetState().Folders.Single().NotSynced is { Length: > 0 },
            "space freed, or refused");
        Assert.True(State(stored).IsPlaceholder, $"Kept: {resumed.GetState().Folders.Single().NotSynced}");

        // Opened as DA Drive opens it: File.OpenHandle takes a shared flock, which fails at once while freeing space holds
        // the file's exclusive one (an IOException on Fedora, 19 December).
        static DADrive.Sync.Linux.FileSystem.OnDemand.OnDemandState State(string path)
        {
            using var file = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path, DADrive.Sync.Linux.Interop.Libc.O_RDONLY | DADrive.Sync.Linux.Interop.Libc.O_NONBLOCK, "open");
            Assert.True(DADrive.Sync.Linux.FileSystem.OnDemand.OnDemandState.TryRead(file.Value, out var state));
            return state;
        }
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
