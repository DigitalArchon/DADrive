// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Secrets.Tests;

public sealed class SecretVaultTests : IDisposable
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "work", Guid.NewGuid().ToString("N"), "vault");
    private readonly MemoryKeyring _keyring = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_directory)!, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <summary>
    /// Review of 15 December: a write cut off by a crash left its temporary file in the vault folder for good. Opening
    /// the vault removes those left for a while, and not one that may be a write under way, nor any item.
    /// </summary>
    [Fact]
    public async Task Writes_a_crash_cut_off_are_removed_when_the_vault_is_opened()
    {
        var vault = await SecretVault.OpenAsync(_keyring, _directory, NullLogger.Instance, Ct);
        vault.WriteString("session", "token");
        var old = Path.Combine(_directory, ".write-" + Guid.NewGuid().ToString("N"));
        var recent = Path.Combine(_directory, ".write-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(old, new byte[4096], Ct);
        await File.WriteAllBytesAsync(recent, new byte[16], Ct);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - SecretVault.UnfinishedAfter - TimeSpan.FromMinutes(1));

        var opened = await SecretVault.OpenAsync(_keyring, _directory, NullLogger.Instance, Ct);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.Equal("token", opened.ReadString("session"));
    }

    /// <summary>Third review, S45: a folder is written through to the disk after a rename into it; one not there says so.</summary>
    [Fact]
    public void A_folder_is_written_through_to_the_disk()
    {
        Directory.CreateDirectory(_directory);
        Assert.True(DurableDirectory.Sync(_directory));
        Assert.False(DurableDirectory.Sync(Path.Combine(_directory, "not there")));
    }

    [Fact]
    public async Task Bounded_reads_and_writes_leave_a_preexisting_temporary_link_alone()
    {
        var vault = await Open();
        var other = Path.Combine(_directory, "other");
        await File.WriteAllTextAsync(other, "untouched", Ct);
        File.CreateSymbolicLink(Path.Combine(_directory, "slot.bin.new"), other);
        vault.Write("slot", [1, 2, 3]);
        Assert.Null(vault.ReadLimited("slot", 2));
        Assert.Equal(new byte[] { 1, 2, 3 }, vault.ReadLimited("slot", 3));
        Assert.Equal("untouched", await File.ReadAllTextAsync(other, Ct));
    }

    [Fact]
    public async Task What_is_written_reads_back_and_the_file_does_not_contain_it()
    {
        var vault = await Open();
        vault.WriteString("session", "refresh-token-1234567890");

        Assert.Equal("refresh-token-1234567890", vault.ReadString("session"));
        Assert.DoesNotContain("refresh-token", Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(_directory, "session.bin"))));
        Assert.Null(vault.Read("missing"));
    }

    [Fact]
    public async Task Files_and_the_folder_are_readable_by_the_user_only()
    {
        var vault = await Open();
        vault.WriteString("session", "x");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_directory, "session.bin")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_directory));
        Assert.Equal(["session.bin"], Directory.EnumerateFiles(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task The_key_is_made_once_and_kept_in_the_keyring()
    {
        (await Open()).WriteString("session", "kept");

        Assert.Single(_keyring.Items);
        Assert.Equal("kept", (await Open()).ReadString("session"));
        Assert.Single(_keyring.Items);
    }

    [Fact]
    public async Task One_items_file_cannot_be_passed_off_as_another()
    {
        var vault = await Open();
        vault.WriteString("session", "the session");
        vault.WriteString("cache-key", "the cache key");

        File.Copy(Path.Combine(_directory, "session.bin"), Path.Combine(_directory, "cache-key.bin"), overwrite: true);

        Assert.Throws<VaultItemUnreadableException>(() => vault.Read("cache-key"));
    }

    [Fact]
    public async Task A_damaged_file_is_reported_as_unreadable_not_returned()
    {
        var vault = await Open();
        vault.WriteString("session", "the session");
        var path = Path.Combine(_directory, "session.bin");
        var bytes = File.ReadAllBytes(path);
        bytes[^20] ^= 1;
        File.WriteAllBytes(path, bytes);

        Assert.Throws<VaultItemUnreadableException>(() => vault.Read("session"));

        File.WriteAllBytes(path, "not a vault file"u8.ToArray());
        Assert.Throws<VaultItemUnreadableException>(() => vault.Read("session"));
    }

    [Fact]
    public async Task An_item_this_user_cannot_read_is_said_when_the_vault_is_opened()
    {
        // As after DA Drive was once run as root: the item's file belongs to another user. It failed deep in the start,
        // where it was first read, with nothing said.
        var vault = await Open();
        vault.WriteString("account", "the sign-in");
        var item = Directory.EnumerateFiles(_directory).Single();
        File.SetUnixFileMode(item, UnixFileMode.None);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(Open);
        }
        finally
        {
            File.SetUnixFileMode(item, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task A_key_missing_from_the_keyring_is_not_quietly_replaced_while_items_exist()
    {
        (await Open()).WriteString("session", "old");

        // The keyring was reset, or is another one, or the key is out of reach for now.
        _keyring.Items.Clear();

        await Assert.ThrowsAsync<VaultKeyMissingException>(Open);
        Assert.Empty(_keyring.Items);

        // Starting afresh is a deliberate step.
        await SecretVault.DestroyAsync(_keyring, _directory, Ct);
        var fresh = await Open();
        Assert.Null(fresh.Read("session"));
        Assert.Single(_keyring.Items);
    }

    [Fact]
    public async Task Starting_afresh_never_replaces_the_key_of_what_was_set_aside()
    {
        (await Open()).WriteString("session", "old");
        var (oldName, oldKey) = _keyring.Items.Single();

        // The keyring's question was closed: its key is there, but out of reach for now.
        _keyring.Items.Clear();
        await Assert.ThrowsAsync<VaultKeyMissingException>(Open);

        // Started afresh; the keyring is unlocked when the new key is stored, and the old key is in it again. The new
        // key went under the same name, and the old one was gone for good, and with it what was set aside.
        var aside = SecretVault.SetAside(_directory)!;
        _keyring.Items[oldName] = oldKey;
        var fresh = await SecretVault.OpenAsync(_keyring, _directory, NullLogger.Instance, Ct, afresh: true);
        Assert.Null(fresh.ReadString("session"));
        fresh.WriteString("session", "new");
        Assert.Equal(2, _keyring.Items.Count);
        Assert.Equal(oldKey, _keyring.Items[oldName]);

        // What was set aside still opens with its own key, and the new vault with its.
        Assert.Equal("old", (await SecretVault.OpenAsync(_keyring, aside, NullLogger.Instance, Ct)).ReadString("session"));
        Assert.Equal("new", (await Open()).ReadString("session"));

        // Signing out takes the new vault's key only.
        await SecretVault.DestroyAsync(_keyring, _directory, Ct);
        Assert.Equal([oldName], _keyring.Items.Keys);
    }

    [Fact]
    public async Task Items_stored_under_another_key_cannot_be_read()
    {
        (await Open()).WriteString("session", "old");
        _keyring.Items["vault-key"] = Convert.ToBase64String(new byte[32]);

        Assert.Throws<VaultItemUnreadableException>(() => Open().Result.Read("session"));
    }

    [Fact]
    public async Task A_keyring_that_does_not_keep_what_it_is_given_is_not_trusted()
    {
        _keyring.ForgetsEverything = true;

        await Assert.ThrowsAsync<SecretStoreUnavailableException>(Open);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task When_the_keyring_cannot_be_used_nothing_is_stored_at_all()
    {
        _keyring.Unavailable = true;

        await Assert.ThrowsAsync<SecretStoreUnavailableException>(Open);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task Signing_out_removes_the_key_and_every_item()
    {
        var vault = await Open();
        vault.WriteString("session", "s");
        vault.WriteString("cache-key", "c");

        await SecretVault.DestroyAsync(_keyring, _directory, Ct);

        Assert.Empty(_keyring.Items);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task A_purpose_key_is_made_once_kept_encrypted_and_gone_when_deleted()
    {
        var vault = await Open();
        var key = vault.GetOrCreateKey("journal-key");

        Assert.Equal(32, key.Length);
        Assert.Equal(key, (await Open()).GetOrCreateKey("journal-key"));
        Assert.DoesNotContain(Convert.ToHexString(key), Convert.ToHexString(File.ReadAllBytes(Path.Combine(_directory, "journal-key.bin"))));

        vault.Delete("journal-key");
        Assert.NotEqual(key, vault.GetOrCreateKey("journal-key"));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("name.bin")]
    public async Task Item_names_cannot_point_anywhere_else(string name)
    {
        var vault = await Open();

        Assert.Throws<ArgumentException>(() => vault.WriteString(name, "x"));
    }

    private Task<SecretVault> Open() => SecretVault.OpenAsync(_keyring, _directory, NullLogger.Instance, Ct);

    private sealed class MemoryKeyring : ISecretStore
    {
        public Dictionary<string, string> Items { get; } = [];

        public bool Unavailable { get; set; }

        public bool ForgetsEverything { get; set; }

        public Task<string?> LookupAsync(string name, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();

            return Task.FromResult(Items.GetValueOrDefault(name));
        }

        public Task StoreAsync(string name, string label, string secret, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            if (!ForgetsEverything)
            {
                Items[name] = secret;
            }

            return Task.CompletedTask;
        }

        public Task<bool> ClearAsync(string name, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();

            return Task.FromResult(Items.Remove(name));
        }

        private void ThrowIfUnavailable()
        {
            if (Unavailable)
            {
                throw new SecretStoreUnavailableException("no keyring");
            }
        }
    }
}
