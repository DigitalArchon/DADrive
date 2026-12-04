// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DADrive.Encryption;

namespace DADrive.Core.Records;

/// <summary>
/// Drive IDs (of items, folders and file versions) are long; the records keep 128 bits of their SHA-256 instead. Only
/// equality is ever asked of them, and the server would need a second preimage of 128 bits to make one ID pass for another.
/// </summary>
internal static class IdKey
{
    public static UInt128 Of(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return UInt128.Zero;
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(id), hash);

        return BinaryPrimitives.ReadUInt128BigEndian(hash);
    }
}

/// <summary>
/// What one DA Drive recorded about one item on the Drive: where it is, under what name, and for a file which version
/// and what content. <see cref="Version"/> counts the item's recorded changes across all the user's computers: each
/// change records one more than the highest it knew of, so the newest is the one with the highest, whatever the clocks say.
/// </summary>
internal sealed record RecordEntry(
    UInt128 Item,
    UInt128 Parent,
    string Name,
    bool IsFolder,
    UInt128 Revision,
    byte[]? Sha256,
    long Version,
    bool Removed,
    DateTime RecordedUtc)
{
    /// <summary>Whether the item as the Drive shows it now is what this entry says.</summary>
    public bool Matches(ObservedItem seen) => Removed
        ? seen.Removed
        : !seen.Removed && Parent == seen.Parent && IsFolder == seen.IsFolder && string.Equals(Name, seen.Name, StringComparison.Ordinal)
          && (IsFolder || Revision == seen.Revision);
}

/// <summary>An item as the Drive shows it, in a listing or the change feed, or removed.</summary>
internal sealed record ObservedItem(UInt128 Item, UInt128 Parent, string Name, bool IsFolder, UInt128 Revision, bool Removed)
{
    public static ObservedItem Gone(UInt128 item, bool isFolder = false) => new(item, UInt128.Zero, string.Empty, isFolder, UInt128.Zero, true);

    public RecordEntry ToEntry(byte[]? sha256, long version, DateTime nowUtc) =>
        new(Item, Removed ? UInt128.Zero : Parent, Removed ? string.Empty : Name, IsFolder, Removed || IsFolder ? UInt128.Zero : Revision, Removed ? null : sha256, version, Removed, nowUtc);
}

/// <summary>Whether a record file holds all of a computer's entries, or those since the last such file.</summary>
internal enum RecordsFileKind : byte
{
    Base = 1,
    Recent = 2,
}

/// <summary>A record file as read and checked: whose it is, where it stands in that computer's sequence, and its entries.</summary>
internal sealed record RecordsFile(
    RecordsFileKind Kind,
    Guid Computer,
    string ComputerName,
    long Sequence,
    long BaseSequence,
    IReadOnlyList<RecordEntry> Entries);

/// <summary>A record file that is not one of this group's, or was altered: never used.</summary>
internal class RecordsFileException(string message) : Exception(message);

/// <summary>
/// A record file in a format newer than this version writes: made by a newer DA Drive on another computer, not
/// altered by anyone. It cannot be read here until DA Drive is updated here.
/// </summary>
internal sealed class RecordsFormatNewerException() : RecordsFileException("A record file of a format newer than this version knows");

/// <summary>
/// The record files' format. Everything after the header is compressed, padded, then locked with AES-256-GCM under the
/// group's key; the header (format, kind, group, computer, sequence numbers) is bound to it as associated data, so no
/// part of a file can be changed, moved to another computer's name or put back in an older place in the sequence unnoticed.
/// </summary>
/// <remarks>
/// The entries hold names in plain (of files in encrypted folders too), and compress the better the more alike the
/// names are: unpadded, a file's length says how well each new name compressed against those before it. So what is
/// locked is the compressed entries with their length in front, filled up with zeros to a size out of a coarse set
/// (<see cref="PaddedLength"/>): the length on the Drive says roughly how much is recorded, and no more.
/// </remarks>
internal static class RecordsFormat
{
    /// <summary>Format 1: the compressed entries as they are. Read still; written by versions before the padding.</summary>
    private const byte UnpaddedFormat = 1;

    /// <summary>Format 2: a 4-byte length (big-endian), the compressed entries, zeros up to <see cref="PaddedLength"/>.</summary>
    private const byte FormatVersion = 2;

    /// <summary>The least a padded file's content takes, however little is recorded.</summary>
    private const int SmallestPadded = 4096;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 5 + 1 + 1 + 16 + 16 + 8 + 8;
    private const int Sha256Size = 32;

    /// <summary>The largest record file read; one of the user's own is far smaller even for a large Drive.</summary>
    public const int MaxFileBytes = 64 * 1024 * 1024;

    private const int MaxNameBytes = 1024;

    private static ReadOnlySpan<byte> Magic => "DADRC"u8;

    public static byte[] Write(DADriveCode code, RecordsFile file) => Write(code, file, FormatVersion);

    /// <summary>
    /// The length a content of <paramref name="length"/> bytes is filled up to: at least 4 KiB, and above that the next
    /// length whose low bits are zero, as many of them as leave it within a ninth of the content (the "Padmé" scheme).
    /// Lengths that differ by little fall on the same one; the more is recorded, the coarser the steps.
    /// </summary>
    internal static int PaddedLength(int length)
    {
        if (length <= SmallestPadded)
        {
            return SmallestPadded;
        }

        var exponent = 31 - int.LeadingZeroCount(length);
        var kept = 32 - int.LeadingZeroCount(exponent);
        var mask = (1 << (exponent - kept)) - 1;

        return checked((length + mask) & ~mask);
    }

    /// <param name="format">The format to write: the current one, or (for tests of reading it) the one before padding.</param>
    internal static byte[] Write(DADriveCode code, RecordsFile file, byte format)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        header[5] = format;
        header[6] = (byte)file.Kind;
        code.RecordsGroup.AsSpan(0, 16).CopyTo(header.AsSpan(7));
        file.Computer.TryWriteBytes(header.AsSpan(23), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(39), file.Sequence);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(47), file.BaseSequence);

        var compressed = Compress(Payload(file));
        byte[] plaintext;
        if (format == UnpaddedFormat)
        {
            plaintext = compressed;
        }
        else
        {
            plaintext = new byte[PaddedLength(4 + compressed.Length)];
            BinaryPrimitives.WriteInt32BigEndian(plaintext, compressed.Length);
            compressed.CopyTo(plaintext, 4);
        }

        var output = new byte[HeaderSize + NonceSize + plaintext.Length + TagSize];
        header.CopyTo(output, 0);
        var nonce = output.AsSpan(HeaderSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(code.RecordsKey, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(HeaderSize + NonceSize, plaintext.Length), output.AsSpan(output.Length - TagSize), header);

        return output;
    }

    /// <summary>Whether a file is one of this group's at all, from its header alone (no key is tried).</summary>
    public static bool IsOfGroup(DADriveCode code, ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && data[..5].SequenceEqual(Magic) && data.Slice(7, 16).SequenceEqual(code.RecordsGroup.AsSpan(0, 16));

    /// <summary>Whether the file checks out once its format number is set to one this version writes.</summary>
    private static bool ChecksOutUnderAKnownFormat(DADriveCode code, ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        var plaintext = new byte[copy.Length - HeaderSize - NonceSize - TagSize];
        foreach (var known in (byte[])[FormatVersion, UnpaddedFormat])
        {
            copy[5] = known;
            try
            {
                using var aes = new AesGcm(code.RecordsKey, TagSize);
                aes.Decrypt(copy.AsSpan(HeaderSize, NonceSize), copy.AsSpan(HeaderSize + NonceSize, plaintext.Length), copy.AsSpan(copy.Length - TagSize), plaintext, copy.AsSpan(0, HeaderSize));
                CryptographicOperations.ZeroMemory(plaintext);

                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
            }
        }

        return false;
    }

    /// <exception cref="RecordsFileException">The file is not this group's, or does not check out.</exception>
    public static RecordsFile Read(DADriveCode code, ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize + NonceSize + TagSize || data.Length > MaxFileBytes || !data[..5].SequenceEqual(Magic))
        {
            throw new RecordsFileException("Not a record file");
        }

        if (data[5] is not (FormatVersion or UnpaddedFormat))
        {
            // The format number is read before anything vouches for it, and a server can change it. A file of a format
            // this version writes, with only its number raised, is not a newer file: put back to a number this
            // version knows, it checks out, which a file of a truly newer format never does. Such a file is what
            // tampering looks like, and is said as that, not as "update DA Drive".
            if (data[5] > FormatVersion && IsOfGroup(code, data) && ChecksOutUnderAKnownFormat(code, data))
            {
                throw new RecordsFileException("A record file whose format number was changed");
            }

            throw data[5] > FormatVersion ? new RecordsFormatNewerException() : new RecordsFileException("A record file of a format this version does not know");
        }

        if (!IsOfGroup(code, data))
        {
            throw new RecordsFileException("A record file of another code");
        }

        var header = data[..HeaderSize];
        var kind = (RecordsFileKind)data[6];
        if (kind is not (RecordsFileKind.Base or RecordsFileKind.Recent))
        {
            throw new RecordsFileException("A record file of an unknown kind");
        }

        var computer = new Guid(data.Slice(23, 16), bigEndian: true);
        var sequence = BinaryPrimitives.ReadInt64BigEndian(data[39..]);
        var baseSequence = BinaryPrimitives.ReadInt64BigEndian(data[47..]);
        var nonce = data.Slice(HeaderSize, NonceSize);
        var ciphertext = data[(HeaderSize + NonceSize)..^TagSize];
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(code.RecordsKey, TagSize);
            aes.Decrypt(nonce, ciphertext, data[^TagSize..], plaintext, header);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new RecordsFileException("A record file that does not check out");
        }

        try
        {
            var compressed = plaintext;
            if (data[5] != UnpaddedFormat)
            {
                // The length in front, and nothing but zeros after what it covers.
                if (plaintext.Length < 4
                    || BinaryPrimitives.ReadInt32BigEndian(plaintext) is var length && (length < 0 || length > plaintext.Length - 4)
                    || plaintext.AsSpan(4 + length).ContainsAnyExcept((byte)0))
                {
                    throw new InvalidDataException("Not padded as a record file is");
                }

                compressed = plaintext[4..(4 + length)];
            }

            var (name, entries) = ReadPayload(Decompress(compressed));

            return new RecordsFile(kind, computer, name, sequence, baseSequence, entries);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentException or DecoderFallbackException or OverflowException)
        {
            // Checked by the key, so made by a computer with the code, but not readable: a fault, not an attack.
            throw new RecordsFileException("A record file that cannot be read");
        }
    }

    private static byte[] Payload(RecordsFile file)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(file.ComputerName);
            writer.Write7BitEncodedInt(file.Entries.Count);
            Span<byte> key = stackalloc byte[16];
            foreach (var entry in file.Entries)
            {
                WriteKey(writer, entry.Item, key);
                WriteKey(writer, entry.Parent, key);
                WriteKey(writer, entry.Revision, key);
                writer.Write((byte)((entry.IsFolder ? 1 : 0) | (entry.Removed ? 2 : 0) | (entry.Sha256 is not null ? 4 : 0)));
                writer.Write7BitEncodedInt64(entry.Version);
                writer.Write(new DateTimeOffset(entry.RecordedUtc).ToUnixTimeMilliseconds());
                writer.Write(entry.Name);
                if (entry.Sha256 is { } sha256)
                {
                    writer.Write(sha256);
                }
            }
        }

        return stream.ToArray();
    }

    private static (string Name, List<RecordEntry> Entries) ReadPayload(byte[] payload)
    {
        using var reader = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
        var name = reader.ReadString();
        var count = reader.Read7BitEncodedInt();
        if (count < 0 || count > payload.Length / 50)
        {
            throw new InvalidDataException("Entry count out of range");
        }

        var entries = new List<RecordEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var item = ReadKey(reader);
            var parent = ReadKey(reader);
            var revision = ReadKey(reader);
            var flags = reader.ReadByte();
            var version = reader.Read7BitEncodedInt64();
            var recorded = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64()).UtcDateTime;
            var entryName = reader.ReadString();
            if (Encoding.UTF8.GetByteCount(entryName) > MaxNameBytes || version < 0)
            {
                throw new InvalidDataException("Entry out of range");
            }

            var sha256 = (flags & 4) != 0 ? reader.ReadBytes(Sha256Size) : null;
            if (sha256 is not null && sha256.Length != Sha256Size)
            {
                throw new EndOfStreamException();
            }

            entries.Add(new RecordEntry(item, parent, entryName, (flags & 1) != 0, revision, sha256, version, (flags & 2) != 0, recorded));
        }

        if (reader.BaseStream.Position != reader.BaseStream.Length)
        {
            throw new InvalidDataException("Trailing data");
        }

        return (name, entries);
    }

    private static void WriteKey(BinaryWriter writer, UInt128 key, Span<byte> buffer)
    {
        BinaryPrimitives.WriteUInt128BigEndian(buffer, key);
        writer.Write(buffer);
    }

    private static UInt128 ReadKey(BinaryReader reader)
    {
        Span<byte> buffer = stackalloc byte[16];
        if (reader.Read(buffer) != 16)
        {
            throw new EndOfStreamException();
        }

        return BinaryPrimitives.ReadUInt128BigEndian(buffer);
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            brotli.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Decompress(byte[] data)
    {
        using var input = new BrotliStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            if (output.Length + read > MaxFileBytes * 4L)
            {
                throw new InvalidDataException("Too large once expanded");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }
}
