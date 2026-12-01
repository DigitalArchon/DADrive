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
/// Kept in the vault, so encrypted: it holds item IDs and times, no names. Without a vault (no keyring), it is kept in
/// memory only, and a restart forgets what was seen. Recording never waits on the disk: a save follows a moment later.
/// </para>
/// </remarks>
internal sealed class SignatureTimes : ISignatureTimes, IAsyncDisposable
{
    public const string ItemName = VaultRepositoryFactory.ItemPrefix + "signature-times";

    /// <summary>How much older than one seen before a signature may be and still pass: clocks differ a little.</summary>
    public static readonly TimeSpan Allowance = TimeSpan.FromHours(1);

    private const byte FormatVersion = 1;
    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(10);

    private readonly Dictionary<(string LinkId, SignedPart Part), long> _seen = [];
    private readonly SecretVault? _vault;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private bool _dirty;
    private bool _saveScheduled;

    public SignatureTimes(SecretVault? vault, ILogger logger)
    {
        _vault = vault;
        _logger = logger;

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
        }
    }

    /// <summary>How long after a change it is saved. Shorter in tests.</summary>
    internal static TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(30);

    public bool IsOlderThanSeen(string linkId, SignedPart part, DateTimeOffset signedAt)
    {
        var ticks = signedAt.UtcTicks;
        lock (_lock)
        {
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

            _seen[(linkId, part)] = ticks;
            Changed();

            return false;
        }
    }

    /// <summary>Forgets everything (signed out), here and in the vault.</summary>
    public static void Delete(SecretVault? vault) => vault?.Delete(ItemName);

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            lock (_lock)
            {
                if (!_dirty || _vault is null)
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

    // Layout: version, count; then per entry: part (1 byte), time (8 bytes, UTC ticks), ID length (2 bytes), ID (UTF-8).
    // All little-endian.
    private void Parse(byte[] bytes)
    {
        if (bytes.Length < 5 || bytes[0] != FormatVersion)
        {
            throw new FormatException("Unknown format");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1));
        var offset = 5;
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
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelay, _closing.Token).ConfigureAwait(false);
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
