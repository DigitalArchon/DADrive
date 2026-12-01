// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Text;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Secrets;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Client;

namespace DADrive.Core.Tests;

/// <summary>The record of when each item was last seen signed, which catches old names and versions offered again.</summary>
public sealed class SignatureTimesTests : IDisposable
{
    private static readonly DateTimeOffset Renamed = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task What_was_seen_outlives_the_session_and_is_another_accounts_no_more()
    {
        var vault = await OpenVaultAsync();
        await SeeAsync(vault, "account-a");

        // The server ended the session; the user signs in again to the same account: the earlier name is caught.
        ProtonBackendProvider.ForgetSession(vault);
        await using (var again = Open(vault, "account-a"))
        {
            Assert.True(again.IsOlderThanSeen("link", SignedPart.Name, Renamed.AddHours(-3)));
        }

        // Another account signs in: the record is not about its items, and is replaced.
        await using (var other = Open(vault, "account-b"))
        {
            Assert.False(other.IsOlderThanSeen("link", SignedPart.Name, Renamed.AddHours(-3)));
        }

        await using var back = Open(vault, "account-a");
        Assert.False(back.IsOlderThanSeen("link", SignedPart.Name, Renamed.AddHours(-6)));
    }

    [Fact]
    public async Task Signing_out_removes_it_and_nothing_saves_it_again()
    {
        var vault = await OpenVaultAsync();
        var times = Open(vault, "account-a");
        times.IsOlderThanSeen("link", SignedPart.Name, Renamed);

        // As the provider signs out: the record is let go of first, the vault cleared, and the backend closed after.
        times.Discard();
        ProtonBackendProvider.Forget(vault);
        await times.DisposeAsync();

        Assert.Null(vault.Read(SignatureTimes.ItemName));
    }

    [Fact]
    public async Task A_record_in_the_first_format_is_taken_as_the_accounts_that_resumes()
    {
        var vault = await OpenVaultAsync();
        var id = Encoding.UTF8.GetBytes("link");
        var bytes = new byte[1 + 4 + 1 + 8 + 2 + id.Length];
        bytes[0] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), 1);
        bytes[5] = (byte)SignedPart.Name;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(6), Renamed.UtcTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), (ushort)id.Length);
        id.CopyTo(bytes, 16);
        vault.Write(SignatureTimes.ItemName, bytes);

        await using var times = Open(vault, "account-a");
        Assert.True(times.IsOlderThanSeen("link", SignedPart.Name, Renamed.AddHours(-3)));
    }

    [Fact]
    public async Task Nothing_is_saved_before_the_account_is_known()
    {
        var vault = await OpenVaultAsync();
        await using (var times = new SignatureTimes(vault, NullLogger.Instance))
        {
            times.IsOlderThanSeen("link", SignedPart.Name, Renamed);
        }

        Assert.Null(vault.Read(SignatureTimes.ItemName));
    }

    [Fact]
    public async Task A_signature_dated_ahead_of_the_clock_is_not_taken_as_seen()
    {
        // Another device whose clock runs five hours fast renamed the item: taken as seen, every genuine change for the
        // next five hours would look older than it.
        await using var times = new SignatureTimes(null, NullLogger.Instance, new FixedClock(Renamed));
        times.UseAccount("account-a");

        Assert.False(times.IsOlderThanSeen("link", SignedPart.Name, Renamed.AddHours(5)));
        Assert.False(times.IsOlderThanSeen("link", SignedPart.Name, Renamed));
    }

    private static SignatureTimes Open(SecretVault vault, string accountId)
    {
        var times = new SignatureTimes(vault, NullLogger.Instance);
        times.UseAccount(accountId);

        return times;
    }

    private static async Task SeeAsync(SecretVault vault, string accountId)
    {
        await using var times = Open(vault, accountId);
        Assert.False(times.IsOlderThanSeen("link", SignedPart.Name, Renamed));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private async Task<SecretVault> OpenVaultAsync() =>
        await SecretVault.OpenAsync(new MemoryKeyring(), Path.Combine(_folder.Path, "vault"), NullLogger.Instance, Ct);
}
