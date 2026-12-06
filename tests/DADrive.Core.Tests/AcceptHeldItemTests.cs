// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Items whose signatures do not check out (old uploads, signed with keys the user no longer has; or a server's) are held,
/// and the user can take one as it is, on their word: exactly the parts that failed, as they are then. Proton's own apps
/// use such items with a warning; DA Drive asks first, and holds the item again if anything in those parts changes.
/// </summary>
public sealed class AcceptHeldItemTests : HostileServerTestsBase
{
    [Fact]
    public async Task A_file_signed_with_a_key_the_user_no_longer_has_syncs_once_accepted_and_takes_new_versions()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;

        // Signed "by you", with a key of yours this account no longer has: its key, name, content key and details fail.
        using var oldKey = ServerCrypto.NewKey(FakeProton.Email);
        var content = RandomNumberGenerator.GetBytes(3000);
        var file = ServerCrypto.PlantFile(Server, remote, "Old invoice.pdf", content, oldKey, FakeProton.Email);
        var copy = Path.Combine(local, "Old invoice.pdf");

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == file.Id) == true, "the file held");
        var held = service.GetState().HeldDriveItems!.Single(i => i.Id == file.Id);
        Assert.Equal("unverified", held.Reason);
        Assert.True(held.CanAccept);
        Assert.Contains("If you know where it came from, you can use it anyway", held.Problem, StringComparison.Ordinal);
        Assert.False(File.Exists(copy));

        service.AcceptHeldDriveItem(file.Id);
        await Drive.WaitUntilAsync(
            async () => File.Exists(copy) && (await File.ReadAllBytesAsync(copy, Ct)).AsSpan().SequenceEqual(content) && service.GetState().HeldDriveItems is not { Count: > 0 },
            "the accepted file downloaded");

        // A new version goes up through the same reading of the item (Proton's SDK), which takes it as accepted too.
        var versions = file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
        await ProtonDriveHarness.WriteOldAsync(copy, "a new version, made here");
        await Drive.WaitUntilAsync(
            () => file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) > versions && service.GetState().Status == OverallStatus.UpToDate,
            "the new version uploaded");
        Assert.Empty(service.GetState().HeldDriveItems ?? []);
    }

    [Fact]
    public async Task An_accepted_file_whose_name_the_server_then_changes_is_held_again_and_kept_here_as_it_was()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        using var oldKey = ServerCrypto.NewKey(FakeProton.Email);
        var content = RandomNumberGenerator.GetBytes(2000);
        var file = ServerCrypto.PlantFile(Server, remote, "Contract.pdf", content, oldKey, FakeProton.Email);
        var copy = Path.Combine(local, "Contract.pdf");
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == file.Id) == true, "the file held");
        service.AcceptHeldDriveItem(file.Id);
        await Drive.WaitUntilAsync(() => File.Exists(copy) && service.GetState().Status == OverallStatus.UpToDate, "the accepted file synced");

        // The server puts another name on it, signed with a key that is not the user's: not what was accepted.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        file.Name = ServerCrypto.EncryptToLocked(Server.Find(remote)!.NodeKey, Encoding.UTF8.GetBytes("Contract (signed).pdf"), serverKey);
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == file.Id) == true, "the renamed file held again");
        var held = service.GetState().HeldDriveItems!.Single(i => i.Id == file.Id);
        Assert.True(held.CanAccept);
        await Drive.WaitUntilAsync(() => service.GetState().Status is OverallStatus.UpToDate or OverallStatus.NeedsAttention, "the change taken in");
        Assert.True(File.Exists(copy));
        Assert.False(File.Exists(Path.Combine(local, "Contract (signed).pdf")));
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));
    }

    [Fact]
    public async Task What_the_user_accepted_is_still_accepted_after_a_restart()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        using var oldKey = ServerCrypto.NewKey(FakeProton.Email);
        var file = ServerCrypto.PlantFile(Server, remote, "Notes.txt", Encoding.UTF8.GetBytes("old notes"), oldKey, FakeProton.Email);
        var copy = Path.Combine(local, "Notes.txt");
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == file.Id) == true, "the file held");
        service.AcceptHeldDriveItem(file.Id);
        await Drive.WaitUntilAsync(() => File.Exists(copy) && service.GetState().Status == OverallStatus.UpToDate, "the accepted file synced");

        await using var restarted = await RestartAsync(service);
        Drive.Proton.RefreshOnce = true;
        await Drive.WaitUntilAsync(() => Drive.Proton.RefreshOnce == false && restarted.GetState().Status == OverallStatus.UpToDate, "everything read again after the restart");
        Assert.Empty(restarted.GetState().HeldDriveItems ?? []);

        await ProtonDriveHarness.WriteOldAsync(copy, "new notes");
        var versions = file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
        await Drive.WaitUntilAsync(
            () => file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) > versions && restarted.GetState().Status == OverallStatus.UpToDate,
            "the new version uploaded after the restart");
    }

    [Fact]
    public async Task A_folder_accepted_as_it_is_syncs_and_what_is_made_in_it_goes_into_it()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        using var oldKey = ServerCrypto.NewKey(FakeProton.Email);
        var planted = ServerCrypto.PlantFolder(Server, remote, "Archive", oldKey, FakeProton.Email, out var folderKey);
        using var __ = folderKey;
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == planted.Id) == true, "the folder held");
        Assert.True(service.GetState().HeldDriveItems!.Single(i => i.Id == planted.Id).CanAccept);

        service.AcceptHeldDriveItem(planted.Id);
        var archive = Path.Combine(local, "Archive");
        await Drive.WaitUntilAsync(() => Directory.Exists(archive) && service.GetState().Status == OverallStatus.UpToDate, "the accepted folder synced");

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(archive, "2019.txt"), "filed away");
        await Drive.WaitUntilAsync(() => Server.Nodes.Any(n => n.ParentId == planted.Id && n.State == FakeDrive.LinkState.Active), "the file uploaded into the folder");
    }

    [Fact]
    public async Task An_item_that_cannot_be_decrypted_cannot_be_accepted()
    {
        var (service, _, remote) = await SyncedEmptyFolderAsync();
        await using var __ = service;
        var (fileId, _) = await UploadAsync(service, remote, "kept.txt", blocks: 1);
        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var spoiled = Server.Find(fileId)!;
        spoiled.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));
        Server.Changed(spoiled, FakeDrive.EventType.UpdateMetadata);

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the item held");
        Assert.False(service.GetState().HeldDriveItems!.Single(i => i.Id == fileId).CanAccept);
        Assert.Throws<ServiceException>(() => service.AcceptHeldDriveItem(fileId));
    }
}
