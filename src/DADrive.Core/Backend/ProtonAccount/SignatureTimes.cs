// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Text;
using DADrive.Secrets;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Client;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// When the signature on each item's name, and on each file's current version, was made: the latest seen. A name or a
/// version signed more than <see cref="Allowance"/> before one seen earlier for the same item is an old one offered
/// again (signatures stay valid for ever, so a server can do that), and the item is treated as unverified and held.
/// </summary>
/// <remarks>
/// <para>
/// A rename always signs the name anew, and a new version its details, so these times only go forward. The allowance is
/// for clocks: Proton's apps date signatures by Proton's servers' time, DA Drive within ten minutes of it
/// (<see cref="ProtonClock"/>), and a signature dated in the future does not verify at all.
/// </para>
/// <para>
/// Kept in the vault, so encrypted: it holds item IDs and times, no names, and the ID of the account it is about. It
/// outlives the session: a server that ends the session (any refused request does) and offers old names or versions
/// once the user has signed in again is caught as well. It is deleted when the user signs out, and replaced when another
/// account signs in. (There is no sign-in without a vault: only tests make one without.) Recording never waits on the
/// disk: a save follows a moment later.
/// </para>
/// </remarks>
internal sealed class SignatureTimes : ISignatureTimes, IAsyncDisposable
{
    public const string ItemName = VaultRepositoryFactory.ItemPrefix + "signature-times";

    /// <summary>How much older than one seen before a signature may be and still pass: clocks differ a little.</summary>
    public static readonly TimeSpan Allowance = TimeSpan.FromHours(1);

    /// <summary>The first format had no account ID: it was deleted at every sign-out, so it is the account's that resumes.</summary>
    private const byte FirstFormat = 1;

    private const byte FormatVersion = 2;

    /// <summary>How far ahead of the clock a signature may be dated and still be taken as seen.</summary>
    private static readonly TimeSpan FutureMargin = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(10);

    private readonly Dictionary<(string LinkId, SignedPart Part), long> _seen = [];
    private readonly SecretVault? _vault;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private bool _dirty;
    private bool _saveScheduled;

    /// <summary>The account the record is about; null until known (a sign-in under way), and nothing is saved until then.</summary>
    private string? _accountId;

    /// <summary>The account signed out: nothing is recorded or saved any more.</summary>
    private bool _discarded;

    private readonly TimeProvider _clock;

    /// <param name="clock">The time signatures are checked at; <see cref="ProtonClock.Shared"/> unless a test gives one.</param>
    public SignatureTimes(SecretVault? vault, ILogger logger, TimeProvider? clock = null)
    {
        _vault = vault;
        _logger = logger;
        _clock = clock ?? ProtonClock.Shared;

        try
        {
            if (vault?.Read(ItemName) is { } bytes)
            {
                Parse(bytes);
            }
        }
        catch (Exception ex) when (ex is VaultItemUnreadableException or IOException or FormatException)
        {
            // Every item's times are learnt again as it is read; only a rollback in between would be missed.
            logger.LogWarning("The record of signature times could not be read ({ExceptionType}); starting a new one", ex.GetType().Name);
            _seen.Clear();
            _accountId = null;
        }
    }

    /// <summary>How long after a change it is saved. Shorter in tests.</summary>
    internal static TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The account whose items are read from now on. A record kept for another account is not used, and is replaced
    /// at the next save.
    /// </summary>
    public void UseAccount(string accountId)
    {
        lock (_lock)
        {
            if (_accountId is not null && _accountId != accountId)
            {
                _logger.LogInformation("The record of signature times was another account's; starting a new one");
                _seen.Clear();
                _dirty = true;
            }

            _accountId = accountId;
        }
    }

    /// <summary>The user signed out: forgets everything here, and nothing is saved again (the vault's copy is deleted by the caller).</summary>
    public void Discard()
    {
        lock (_lock)
        {
            _discarded = true;
            _seen.Clear();
            _dirty = false;
        }
    }

    /// <summary>
    /// Forgets when the signature on an item's part was made, on the user's word that what the Drive has now is theirs (a
    /// version they restored on the web): the next one read is taken as seen, as for an item read for the first time.
    /// Saved at once, so that a stop before the next save does not hold the item again at the next start.
    /// </summary>
    public void Forget(string linkId, SignedPart part)
    {
        lock (_lock)
        {
            if (_discarded || !_seen.Remove((linkId, part)))
            {
                return;
            }

            _dirty = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SaveAsync(_closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
        });
    }

    public bool HasSeen(string linkId, SignedPart part)
    {
        lock (_lock)
        {
            return !_discarded && _seen.ContainsKey((linkId, part));
        }
    }

    public bool IsOlderThanSeen(string linkId, SignedPart part, DateTimeOffset signedAt)
    {
        var ticks = signedAt.UtcTicks;
        lock (_lock)
        {
            if (_discarded)
            {
                return false;
            }

            if (_seen.TryGetValue((linkId, part), out var seen))
            {
                if (ticks < seen - Allowance.Ticks)
                {
                    return true;
                }

                if (ticks <= seen)
                {
                    return false;
                }
            }

            // Dated ahead of the clock (by another device whose clock runs fast, say): not taken as seen, or every
            // genuine change until that time came would look older than it.
            if (ticks > (_clock.GetUtcNow() + FutureMargin).UtcTicks)
            {
                return false;
            }

            _seen[(linkId, part)] = ticks;
            Changed();

            return false;
        }
    }

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            lock (_lock)
            {
                if (!_dirty || _vault is null || _discarded || _accountId is null)
                {
                    return;
                }

                bytes = Serialize();
                _dirty = false;
            }

            try
            {
                await Task.Run(() => _vault.Write(ItemName, bytes), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_lock)
                {
                    _dirty = true;
                }

                _logger.LogWarning("The record of signature times could not be saved ({ExceptionType}); trying again later", ex.GetType().Name);
            }
        }
        finally
        {
            _saving.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        try
        {
            await SaveAsync(CancellationToken.None).WaitAsync(SaveLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The record of signature times was not saved in time");
        }
    }

    // Layout: version; the account ID's length (2 bytes) and the ID (UTF-8), from version 2; count (4 bytes); then per
    // entry: part (1 byte), time (8 bytes, UTC ticks), ID length (2 bytes), ID (UTF-8). All little-endian.
    private void Parse(byte[] bytes)
    {
        if (bytes.Length < 1 || bytes[0] is not (FirstFormat or FormatVersion))
        {
            throw new FormatException("Unknown format");
        }

        var offset = 1;
        if (bytes[0] == FormatVersion)
        {
            if (bytes.Length < offset + 2)
            {
                throw new FormatException("Cut short");
            }

            var accountLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
            offset += 2;
            if (accountLength == 0 || bytes.Length < offset + accountLength)
            {
                throw new FormatException("Cut short");
            }

            _accountId = Encoding.UTF8.GetString(bytes, offset, accountLength);
            offset += accountLength;
        }

        if (bytes.Length < offset + 4)
        {
            throw new FormatException("Cut short");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
        offset += 4;
        for (var i = 0; i < count; i++)
        {
            if (offset + 11 > bytes.Length)
            {
                throw new FormatException("Cut short");
            }

            var part = (SignedPart)bytes[offset];
            var ticks = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset + 1));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 9));
            offset += 11;
            if (offset + length > bytes.Length || !Enum.IsDefined(part))
            {
                throw new FormatException("Cut short");
            }

            _seen[(Encoding.UTF8.GetString(bytes, offset, length), part)] = ticks;
            offset += length;
        }
    }

    private byte[] Serialize()
    {
        using var output = new MemoryStream();
        output.WriteByte(FormatVersion);
        Span<byte> number = stackalloc byte[8];
        var account = Encoding.UTF8.GetBytes(_accountId!);
        BinaryPrimitives.WriteUInt16LittleEndian(number, checked((ushort)account.Length));
        output.Write(number[..2]);
        output.Write(account);
        BinaryPrimitives.WriteInt32LittleEndian(number, _seen.Count);
        output.Write(number[..4]);

        foreach (var ((linkId, part), ticks) in _seen)
        {
            var id = Encoding.UTF8.GetBytes(linkId);
            output.WriteByte((byte)part);
            BinaryPrimitives.WriteInt64LittleEndian(number, ticks);
            output.Write(number);
            BinaryPrimitives.WriteUInt16LittleEndian(number, checked((ushort)id.Length));
            output.Write(number[..2]);
            output.Write(id);
        }

        return output.ToArray();
    }

    /// <summary>Called under the lock.</summary>
    private void Changed()
    {
        _dirty = true;
        if (_saveScheduled || _vault is null || _closing.IsCancellationRequested)
        {
            return;
        }

        _saveScheduled = true;
        var delay = SaveDelay + Integrity.RecordSaves.Growth(_seen.Count);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
            finally
            {
                lock (_lock)
                {
                    _saveScheduled = false;
                }
            }

            try
            {
                await SaveAsync(_closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
        });
    }
}
