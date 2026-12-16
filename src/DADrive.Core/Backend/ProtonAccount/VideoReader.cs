// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Security.Cryptography;
using DADrive.Ipc;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// A playback belongs to one signed-in browser, never to a path. A seek never resolves a name or switches
/// revisions. The player and read-only video handles can request these blocks. The store, change records and downloads still require whole files.
/// </summary>
internal sealed class VideoReader(ProtonDriveClient.VerifiedMedia media, ReadOnlyMemory<byte> sha1)
{
    private readonly Guid _session = Guid.NewGuid();
    private readonly Lock _lock = new();
    private bool _reading;
    private SealedCache? _cache;
    private string? _identity;

    // Opt in on a dedicated mount reader only. Playback still requires the container check.
    internal VideoBlock OpenFile(SealedCache? cache, string identity)
    {
        _cache = cache;
        _identity = identity + "/" + Convert.ToHexString(sha1.Span);
        _format = "data";
        return new VideoBlock(_session, media.Offsets[^1], _format, 0, []);
    }
    private string? _format;
    private IncrementalHash? _sequential;
    private long _next;
    private bool _closed;

    internal string Fingerprint => Convert.ToHexString(sha1.Span);

    public Guid Session => _session;

    public static async Task<VideoReader> OpenAsync(ProtonDriveClient client, FileNode file, CancellationToken token)
    {
        var media = await client.OpenVerifiedMediaAsync(file, token).ConfigureAwait(false);
        return new VideoReader(media, file.ActiveRevision.ClaimedDigests.Sha1!.Value);
    }

    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            if (!_reading) _sequential?.Dispose();
        }
    }

    public async Task<VideoBlock> ReadAsync(long position, CancellationToken token) =>
        await ReadBlockAsync(position, token).ConfigureAwait(false)
            ?? throw new ServiceException("This format cannot be streamed. Download the file to play it.");

    // Prefetch starts exactly at a verified block boundary. A seek may abandon it without
    // ending the playback. Authentication failures still close the reader.
    internal long EndOfBlock(long start) => media.Offsets[Array.BinarySearch(media.Offsets, start) + 1];

    internal async Task<VideoBlock> PrefetchAsync(long start, CancellationToken token) =>
        await ReadBlockAsync(start, token, speculative: true).ConfigureAwait(false)
            ?? throw new ServiceException("This format cannot be streamed. Download the file to play it.");

    // A genuine, checked first block of an unsupported type may go back through normal hydration.
    // Authentication failures propagate to the caller, including when probing a new handle.
    internal Task<VideoBlock?> ProbeAsync(CancellationToken token) => ReadBlockAsync(0, token);

    private async Task<VideoBlock?> ReadBlockAsync(long position, CancellationToken token, bool speculative = false)
    {
        lock (_lock)
        {
            if (_closed) throw new ServiceException("This playback has ended.");
            if (_reading || position < 0 || position >= media.Offsets[^1] || (_format is null && position != 0))
            {
                throw new ServiceException("That video position is unavailable.");
            }
            _reading = true;
        }

        try
        {
            var index = Array.BinarySearch(media.Offsets, position);
            if (index < 0) index = ~index - 1;
            var length = checked((int)(media.Offsets[index + 1] - media.Offsets[index]));
            var key = $"{_identity}/{index}/{media.Offsets[index]}/{length}";
            var bytes = _cache?.Read(key, length);
            if (bytes is null || bytes.Length != length)
            {
                bytes = await media.ReadBlock(index, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                _cache?.Write(key, bytes);
            }
            token.ThrowIfCancellationRequested();
            if ((_format ??= Identify(bytes)) is not { } format)
            {
                Close();
                return null;
            }

            // Keep the additional whole-file check for a sequential pass. Seeks rely on the signed block list.
            var start = media.Offsets[index];
            if (start == 0)
            {
                _sequential?.Dispose();
                _sequential = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                _next = 0;
            }

            if (_sequential is not null && start == _next)
            {
                _sequential.AppendData(bytes);
                _next += bytes.Length;
                if (_next == media.Offsets[^1] && !_sequential.GetCurrentHash().AsSpan().SequenceEqual(sha1.Span))
                {
                    throw new ServiceException("The whole video did not match its signed checksum. Playback has stopped.");
                }
            }

            lock (_lock)
            {
                if (_closed) throw new ServiceException("This playback has ended.");
            }
            return new VideoBlock(_session, media.Offsets[^1], format, start, bytes);
        }
        catch (OperationCanceledException) when (speculative && token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Close();
            throw;
        }
        finally
        {
            lock (_lock)
            {
                _reading = false;
                if (_closed) _sequential?.Dispose();
            }
        }
    }

    // Only container families for which we can force a specific demuxer. No playlist or URL detection.
    internal static string? Identify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 12 && bytes[4..8].SequenceEqual("ftyp"u8) &&
            BinaryPrimitives.ReadUInt32BigEndian(bytes) is >= 12 and <= 4096) return "mov";
        if (bytes.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(bytes) == 0x1a45dfa3)
        {
            var header = bytes[..Math.Min(bytes.Length, 4096)];
            if (header.IndexOf("matroska"u8) >= 0 || header.IndexOf("webm"u8) >= 0) return "matroska";
        }

        return IsTransportStream(bytes) ? "mpegts" : null;
    }

    internal static bool IsTransportStream(ReadOnlySpan<byte> bytes)
    {
        // Check a run of 188-byte packets. In addition to the sync byte, each header
        // must advertise a payload, an adaptation field or both. Plain text can contain
        // a 'G' at every packet boundary too.
        const int packet = 188;
        const int packets = 5;
        if (bytes.Length < packet * packets) return false;
        for (var start = 0; start < packet * packets; start += packet)
        {
            if (bytes[start] != 0x47) return false;
            var control = bytes[start + 3] & 0x30;
            if (control == 0 || (control == 0x20 && bytes[start + 4] != 183) || (control == 0x30 && bytes[start + 4] > 182))
                return false;
        }

        return true;
    }
}
