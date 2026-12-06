// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Cryptography.Pgp;
using Proton.Cryptography.Srp;

namespace DADrive.Core.Tests;

/// <summary>
/// Public links from the Drive page, on the stand-in Drive, which keeps what the client sent: each link is opened as a
/// visitor of Proton's site would open it, with nothing but the address, to see that it gives the item, and that
/// nothing on the server (which never sees the part after <c>#</c>) gives it without the address.
/// </summary>
public sealed class SharingTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private async Task<(DADriveService Service, string FileId, string FolderId)> FileOnDriveAsync()
    {
        var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Plans", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sources, "plan.txt"), "the plan, to be shared", Ct);
        var upload = service.StartUpload(Path.Combine(sources, "plan.txt"), folder);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == upload).Status == ActivityStatus.Done, "uploaded");
        var file = (await service.ListDriveAsync(folder, Ct)).Single(i => i.Name == "plan.txt");

        return (service, file.Id, folder);
    }

    /// <summary>
    /// What a visitor of the link gets, knowing nothing but the address (and the user's password, if the link has one):
    /// the item's name and content, through the share's passphrase opened with the password.
    /// </summary>
    private (string Name, string Content) OpenAsVisitor(string fileId, string address, string? password = null)
    {
        var drive = _drive.Proton.Drive;
        var share = drive.ItemShares.Values.Single(s => s.RootLinkId == fileId);
        var url = share.Urls.Values.Single();
        var full = address[(address.IndexOf('#', StringComparison.Ordinal) + 1)..] + password;

        // What Proton's site checks the visitor's password with: made from that password alone.
        using (var srp = SrpClient.Create("link", Encoding.UTF8.GetBytes(full), Convert.FromBase64String(url["UrlPasswordSalt"]!.GetValue<string>()), FakeProton.SignedModulus))
        {
            Assert.Equal(url["SRPVerifier"]!.GetValue<string>(), Convert.ToBase64String(srp.DeriveVerifier(2048)));
        }

        // The share's passphrase, opened with the key made from the password.
        var keyPassword = SrpClient.HashPassword(Encoding.UTF8.GetBytes(full), Convert.FromBase64String(url["SharePasswordSalt"]!.GetValue<string>())).AsSpan(29).ToArray();
        var sharePassphraseMessage = OpenPgpPackets.Dearmor(share.Made["SharePassphrase"]!.GetValue<string>());
        var passphrase = PgpDecrypter.Decrypt(
            [.. Convert.FromBase64String(url["SharePassphraseKeyPacket"]!.GetValue<string>()), .. AfterKeyPackets(sharePassphraseMessage)],
            new DecryptionSecrets(keyPassword));
        using var shareKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(share.Made["ShareKey"]!.GetValue<string>()), passphrase, PgpEncoding.AsciiArmor);

        // The item's own passphrase and name, through the key packets made for the share's key.
        var node = drive.Find(fileId)!;
        var nodePassphrase = PgpDecrypter.Decrypt(
            [.. Convert.FromBase64String(share.Made["PassphraseKeyPacket"]!.GetValue<string>()), .. AfterKeyPackets(OpenPgpPackets.Dearmor(node.NodePassphrase))],
            new PgpPrivateKeyRing([shareKey]));
        var name = Encoding.UTF8.GetString(PgpDecrypter.Decrypt(
            [.. Convert.FromBase64String(share.Made["NameKeyPacket"]!.GetValue<string>()), .. AfterKeyPackets(OpenPgpPackets.Dearmor(node.Name))],
            new PgpPrivateKeyRing([shareKey])));

        // Its content, with its own key.
        using var nodeKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(node.NodeKey), nodePassphrase, PgpEncoding.AsciiArmor);
        using var contentKey = PgpDecrypter.DecryptSessionKey(Convert.FromBase64String(node.ContentKeyPacket!), new PgpPrivateKeyRing([nodeKey]));
        var content = string.Concat(node.Active!.Blocks.Values.Select(block => Encoding.UTF8.GetString(PgpDecrypter.Decrypt(drive.Blob(block.BlobId), contentKey))));

        return (name, content);
    }

    /// <summary>A binary message with the key packets at its start left out: what is encrypted, for another key packet to open.</summary>
    private static byte[] AfterKeyPackets(byte[] message) => message[OpenPgpPackets.KeyPackets(message).Length..];

    [Fact]
    public async Task A_link_gives_the_item_to_whoever_has_the_address_and_is_removed_again()
    {
        var (service, fileId, _) = await FileOnDriveAsync();
        await using var _s = service;
        Assert.Null(await service.GetDriveLinkAsync(fileId, Ct));

        var expires = DateTime.UtcNow.AddDays(7);
        var link = await service.CreateDriveLinkAsync(fileId, expires, null, Ct);

        Assert.Matches("^https://drive\\.proton\\.me/urls/TOKEN[0-9]+#[A-Za-z0-9]{12}$", link.Url);
        Assert.False(link.HasPassword);
        Assert.Equal(new DateTimeOffset(expires).ToUnixTimeSeconds(), new DateTimeOffset(link.ExpiresUtc!.Value).ToUnixTimeSeconds());

        // Opened as a visitor would, with the address alone.
        Assert.Equal(("plan.txt", "the plan, to be shared"), OpenAsVisitor(fileId, link.Url));

        // Read: read only, the password kept for the user's own devices (to their key), and the same address shown again.
        var url = _drive.Proton.Drive.ItemShares.Values.Single().Urls.Values.Single();
        Assert.Equal(4, url["Permissions"]!.GetValue<int>());
        Assert.DoesNotContain(link.Url[(link.Url.IndexOf('#', StringComparison.Ordinal) + 1)..], url.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(link.Url, (await service.GetDriveLinkAsync(fileId, Ct))!.Url);

        // Shared by me.
        Assert.Equal([fileId], (await service.ListSharedAsync(Ct)).Select(i => i.Id));

        // Removed: no link, and no share left of it (nobody else is in it).
        await service.RemoveDriveLinkAsync(fileId, Ct);
        Assert.Null(await service.GetDriveLinkAsync(fileId, Ct));
        Assert.Empty(_drive.Proton.Drive.ItemShares);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_link_with_a_password_of_the_users_needs_it_besides_the_address_and_can_be_changed()
    {
        var (service, fileId, _) = await FileOnDriveAsync();
        await using var _s = service;

        var link = await service.CreateDriveLinkAsync(fileId, null, "hunter2 é", Ct);
        Assert.True(link.HasPassword);
        Assert.Null(link.ExpiresUtc);
        Assert.Equal(("plan.txt", "the plan, to be shared"), OpenAsVisitor(fileId, link.Url, "hunter2 é"));
        Assert.ThrowsAny<Exception>(() => OpenAsVisitor(fileId, link.Url));

        // Another password and an expiry: the same address, the new password needed.
        var changed = await service.UpdateDriveLinkAsync(fileId, DateTime.UtcNow.AddDays(1), "another one", Ct);
        Assert.Equal(link.Url, changed.Url);
        Assert.NotNull(changed.ExpiresUtc);
        Assert.Equal(("plan.txt", "the plan, to be shared"), OpenAsVisitor(fileId, changed.Url, "another one"));
        Assert.ThrowsAny<Exception>(() => OpenAsVisitor(fileId, changed.Url, "hunter2 é"));

        // No password any more: the address alone.
        await service.UpdateDriveLinkAsync(fileId, null, null, Ct);
        Assert.Equal(("plan.txt", "the plan, to be shared"), OpenAsVisitor(fileId, link.Url));

        // What is not taken.
        Assert.Contains("past", (await Assert.ThrowsAsync<ServiceException>(() => service.UpdateDriveLinkAsync(fileId, DateTime.UtcNow.AddMinutes(-1), null, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("50", (await Assert.ThrowsAsync<ServiceException>(() => service.UpdateDriveLinkAsync(fileId, null, new string('x', 51), Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("already", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveLinkAsync(fileId, null, null, Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changing_one_of_a_links_settings_keeps_the_other_as_it_was()
    {
        // Found by the review of 6 December (finding 5): a change sent both settings, and one not given was dropped, so
        // that a link already sent worked for ever, or without its password.
        var (service, fileId, _) = await FileOnDriveAsync();
        await using var _s = service;
        var expires = DateTime.UtcNow.AddDays(7);
        var link = await service.CreateDriveLinkAsync(fileId, expires, "hunter2", Ct);

        // The expiry changed, the password kept.
        var later = DateTime.UtcNow.AddDays(30);
        var changed = await service.UpdateDriveLinkAsync(fileId, later, null, Ct, keepPassword: true);
        Assert.True(changed.HasPassword);
        Assert.Equal(("plan.txt", "the plan, to be shared"), OpenAsVisitor(fileId, link.Url, "hunter2"));
        Assert.ThrowsAny<Exception>(() => OpenAsVisitor(fileId, link.Url));

        // The password changed, the expiry kept.
        changed = await service.UpdateDriveLinkAsync(fileId, null, "another one", Ct, keepExpiry: true);
        Assert.Equal(new DateTimeOffset(later).ToUnixTimeSeconds(), new DateTimeOffset(changed.ExpiresUtc!.Value).ToUnixTimeSeconds());
        Assert.Equal(new DateTimeOffset(later).ToUnixTimeSeconds(), _drive.Proton.Drive.ItemShares.Values.Single().Urls.Values.Single()["ExpirationTime"]!.GetValue<long>());
        Assert.Equal(("plan.txt", "the plan, to be shared"), OpenAsVisitor(fileId, link.Url, "another one"));
    }

    [Fact]
    public async Task A_links_password_of_the_users_is_never_put_in_its_address_whatever_the_server_says_of_it()
    {
        // Found by the review of 6 December (finding 2): flags that said "legacy" put the whole of what was kept, the
        // user's own password after the generated one, into the address for the clipboard.
        var (service, fileId, folderId) = await FileOnDriveAsync();
        await using var _s = service;
        var protectedLink = await service.CreateDriveLinkAsync(fileId, null, "hunter2", Ct);
        var plainLink = await service.CreateDriveLinkAsync(folderId, null, null, Ct);
        var drive = _drive.Proton.Drive;

        foreach (var flags in new JsonNode?[] { 0, 1, 2, 7, -1, null, "3" })
        {
            drive.ShowUrlOtherwise = url => url["Flags"] = flags?.DeepClone();
            try
            {
                var shown = await service.GetDriveLinkAsync(fileId, Ct);
                Assert.DoesNotContain("hunter2", shown!.Url, StringComparison.Ordinal);
            }
            catch (ServiceException ex)
            {
                Assert.Contains("do not fit together", ex.Message, StringComparison.Ordinal);
            }
        }

        // What the generated password alone fits: a link without one of the user's, said to be of the older kind, is
        // shown as it is (nothing past the generated part is there to show).
        drive.ShowUrlOtherwise = url => url["Flags"] = 0;
        Assert.Equal(plainLink.Url, (await service.GetDriveLinkAsync(folderId, Ct))!.Url);
        drive.ShowUrlOtherwise = null;
        Assert.Equal(protectedLink.Url, (await service.GetDriveLinkAsync(fileId, Ct))!.Url);
    }

    [Fact]
    public async Task A_file_at_the_top_of_the_Drive_is_shared_too()
    {
        // Seen on the test account: the check for an encrypted folder asked the file itself for a header, and was refused.
        await using var service = await _drive.StartServiceAsync();
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sources, "top.txt"), "at the top", Ct);
        var upload = service.StartUpload(Path.Combine(sources, "top.txt"), service.DriveRoot()!);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == upload).Status == ActivityStatus.Done, "uploaded");
        var file = (await service.ListDriveAsync(service.DriveRoot()!, Ct)).Single(i => i.Name == "top.txt");

        var link = await service.CreateDriveLinkAsync(file.Id, null, null, Ct);
        Assert.Equal(("top.txt", "at the top"), OpenAsVisitor(file.Id, link.Url));
    }

    [Fact]
    public async Task Stopping_sharing_takes_the_link_and_the_share_away()
    {
        var (service, fileId, folderId) = await FileOnDriveAsync();
        await using var _s = service;

        // A folder, too.
        var link = await service.CreateDriveLinkAsync(folderId, null, null, Ct);
        Assert.Equal("Plans", OpenFolderNameAsVisitor(folderId, link.Url));
        await service.StopSharingAsync(folderId, Ct);
        Assert.Null(await service.GetDriveLinkAsync(folderId, Ct));
        Assert.Empty(_drive.Proton.Drive.ItemShares);
        Assert.Empty(await service.ListSharedAsync(Ct));
        Assert.NotNull(fileId);
    }

    private string OpenFolderNameAsVisitor(string folderId, string address)
    {
        var drive = _drive.Proton.Drive;
        var share = drive.ItemShares.Values.Single(s => s.RootLinkId == folderId);
        var url = share.Urls.Values.Single();
        var full = address[(address.IndexOf('#', StringComparison.Ordinal) + 1)..];
        var keyPassword = SrpClient.HashPassword(Encoding.UTF8.GetBytes(full), Convert.FromBase64String(url["SharePasswordSalt"]!.GetValue<string>())).AsSpan(29).ToArray();
        var passphrase = PgpDecrypter.Decrypt(
            [.. Convert.FromBase64String(url["SharePassphraseKeyPacket"]!.GetValue<string>()), .. AfterKeyPackets(OpenPgpPackets.Dearmor(share.Made["SharePassphrase"]!.GetValue<string>()))],
            new DecryptionSecrets(keyPassword));
        using var shareKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(share.Made["ShareKey"]!.GetValue<string>()), passphrase, PgpEncoding.AsciiArmor);
        var node = drive.Find(folderId)!;

        return Encoding.UTF8.GetString(PgpDecrypter.Decrypt(
            [.. Convert.FromBase64String(share.Made["NameKeyPacket"]!.GetValue<string>()), .. AfterKeyPackets(OpenPgpPackets.Dearmor(node.Name))],
            new PgpPrivateKeyRing([shareKey])));
    }

    [Fact]
    public async Task The_top_of_the_Drive_and_an_encrypted_folder_are_not_shared()
    {
        var a = new ProtonDriveHarness();
        try
        {
            await using var service = await a.StartServiceAsync();
            Assert.Contains("top of your Drive", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveLinkAsync(service.DriveRoot()!, null, null, Ct))).Message, StringComparison.Ordinal);

            await service.CreateCodeAsync(Ct);
            var local = Directory.CreateDirectory(a.Folder.Combine("Private here")).FullName;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "secret.txt"), "secret");
            var folder = await service.AddNewEncryptedFolderAsync(local, "Private", Ct);
            await a.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
            var inside = (await service.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "secret.txt");

            foreach (var id in new[] { folder.RemoteFolderId, inside.Id })
            {
                Assert.Contains("encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveLinkAsync(id, null, null, Ct))).Message, StringComparison.Ordinal);
            }

            Assert.Empty(a.Proton.Drive.ItemShares);
        }
        finally
        {
            a.Dispose();
        }
    }
}
