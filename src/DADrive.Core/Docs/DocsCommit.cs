// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace DADrive.Core.Docs;

/// <summary>One update of a document as a commit holds it: still encrypted, with what its context is made of.</summary>
/// <param name="Encrypted">The update, encrypted (<c>salt ‖ iv ‖ ciphertext ‖ tag</c>).</param>
/// <param name="Author">The address it says wrote it; empty for one written anonymously (through a public link).</param>
internal sealed record DocsUpdate(byte[] Encrypted, int Version, ulong Timestamp, string Author)
{
    /// <summary>
    /// What it was encrypted and signed in: <c>docs.rts.&lt;version&gt;.&lt;author or "anonymous"&gt;.&lt;time&gt;</c>, as
    /// Proton's Docs make it (WebClients, docs-core: EncryptionService.getContext and GetAdditionalEncryptionData).
    /// The author and time are inside what the encryption authenticates, so a server that changes either has the
    /// update refused.
    /// </summary>
    public string Context => string.Create(
        CultureInfo.InvariantCulture,
        $"docs.rts.{Version}.{(Author.Length > 0 ? Author : "anonymous")}.{Timestamp}");
}

/// <summary>What an update holds once opened: the Yjs update, and its author's signature of it.</summary>
internal sealed record DocsSignedContent(byte[] Content, byte[] Signature);

/// <summary>
/// The parts of Proton's Docs format DA Drive reads: a commit (the protobuf Proton's Docs service hands out for a
/// document), the updates in it, and what an update holds once opened. Read from Proton's own definitions
/// (WebClients, docs-proto: Commit, DocumentUpdateArray, DocumentUpdate, SignedPlaintextContent), only the fields
/// DA Drive uses; any other field is passed over, as protobuf asks.
/// </summary>
internal static class DocsCommit
{
    /// <summary>What a large update is cut into pieces under (WebClients, docs-core: utils/document-update-chunking.ts).</summary>
    private static readonly byte[] ChunkSignal = "update-chunk-header"u8.ToArray();

    /// <summary>After the signal: version (0), the update's number, how many pieces, this piece's index; one byte each.</summary>
    private const int ChunkHeaderLength = 19 + 4;

    /// <summary>More updates than any document keeps between two squashes, by far; a server could send any number.</summary>
    private const int MostUpdates = 200_000;

    /// <summary>The most an update may hold once unpacked: no real one comes near it (Proton cuts them at about 500 KB).</summary>
    private const int MostUnpackedBytes = 64 * 1024 * 1024;

    /// <summary>The updates of a commit, with those Proton cut into pieces put together again.</summary>
    /// <exception cref="InvalidDataException">It is not a commit as Proton writes them.</exception>
    public static IReadOnlyList<DocsUpdate> Updates(ReadOnlySpan<byte> commit)
    {
        var raw = new List<DocsUpdate>();
        var reader = new ProtobufReader(commit);
        while (reader.Next(out var field, out var wireType))
        {
            if (field == 1 && wireType == ProtobufReader.LengthDelimited)
            {
                var array = new ProtobufReader(reader.Bytes());
                while (array.Next(out var inner, out var innerType))
                {
                    if (inner == 1 && innerType == ProtobufReader.LengthDelimited)
                    {
                        if (raw.Count >= MostUpdates)
                        {
                            throw new InvalidDataException("The document holds more updates than any real one");
                        }

                        raw.Add(Update(array.Bytes()));
                    }
                    else
                    {
                        array.Skip(innerType);
                    }
                }
            }
            else
            {
                reader.Skip(wireType);
            }
        }

        return Joined(raw);
    }

    private static DocsUpdate Update(ReadOnlySpan<byte> message)
    {
        var reader = new ProtobufReader(message);
        byte[] encrypted = [];
        var version = 0;
        ulong timestamp = 0;
        var author = "";
        while (reader.Next(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, ProtobufReader.LengthDelimited):
                    encrypted = reader.Bytes().ToArray();
                    break;
                case (2, ProtobufReader.VarintType):
                    version = unchecked((int)reader.Varint());
                    break;
                case (3, ProtobufReader.VarintType):
                    timestamp = reader.Varint();
                    break;
                case (4, ProtobufReader.LengthDelimited):
                    author = Encoding.UTF8.GetString(reader.Bytes());
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        return new DocsUpdate(encrypted, version, timestamp, author);
    }

    /// <summary>
    /// The updates with those cut into pieces put together, as Proton's own client does
    /// (<c>processMultipleDocumentUpdates</c>): an update stands where its last piece came, with that piece's
    /// details. A piece that repeats another with other content, or a number of pieces that never completes, is
    /// refused: Proton's client refuses the first, and the second would leave part of the document out unseen.
    /// </summary>
    private static List<DocsUpdate> Joined(List<DocsUpdate> raw)
    {
        var joined = new List<DocsUpdate>(raw.Count);
        var pending = new Dictionary<byte, (byte Total, SortedDictionary<byte, byte[]> Pieces)>();
        foreach (var update in raw)
        {
            var content = update.Encrypted;
            if (content.Length < ChunkHeaderLength || !content.AsSpan(0, ChunkSignal.Length).SequenceEqual(ChunkSignal))
            {
                joined.Add(update);
                continue;
            }

            var header = content.AsSpan(ChunkSignal.Length, 4);
            if (header[0] != 0)
            {
                throw new InvalidDataException("A piece of an update is of a form DA Drive does not know");
            }

            var (id, total, index) = (header[1], header[2], header[3]);
            var piece = content[ChunkHeaderLength..];
            if (total == 0 || index >= total)
            {
                throw new InvalidDataException("A piece of an update is numbered past its update's pieces");
            }

            if (!pending.TryGetValue(id, out var entry))
            {
                entry = (total, new SortedDictionary<byte, byte[]>());
                pending[id] = entry;
            }

            if (entry.Pieces.TryGetValue(index, out var earlier))
            {
                if (!earlier.AsSpan().SequenceEqual(piece))
                {
                    throw new InvalidDataException("A piece of an update comes twice, with different content");
                }

                continue;
            }

            entry.Pieces[index] = piece;
            if (entry.Pieces.Count == entry.Total)
            {
                joined.Add(update with { Encrypted = [.. entry.Pieces.Values.SelectMany(part => part)] });
                pending.Remove(id);
            }
        }

        if (pending.Count > 0)
        {
            throw new InvalidDataException("An update of the document is missing some of its pieces");
        }

        return joined;
    }

    /// <summary>What an opened update holds: Proton's <c>SignedPlaintextContent</c>.</summary>
    public static DocsSignedContent SignedContent(ReadOnlySpan<byte> opened)
    {
        var reader = new ProtobufReader(opened);
        byte[] content = [];
        byte[] signature = [];
        while (reader.Next(out var field, out var wireType))
        {
            switch (field, wireType)
            {
                case (1, ProtobufReader.LengthDelimited):
                    content = reader.Bytes().ToArray();
                    break;
                case (2, ProtobufReader.LengthDelimited):
                    signature = reader.Bytes().ToArray();
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        return new DocsSignedContent(content, signature);
    }

    /// <summary>
    /// The Yjs update in an opened update's content: Proton's client gzips some (WebClients, docs-core:
    /// document-update-compression.ts, told by gzip's first two bytes), and takes the rest as they are.
    /// </summary>
    public static byte[] Unpacked(byte[] content)
    {
        if (content.Length < 2 || content[0] != 0x1f || content[1] != 0x8b)
        {
            return content;
        }

        using var input = new MemoryStream(content, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new LimitedMemoryStream(MostUnpackedBytes, () => new InvalidDataException("An update unpacks to more than any real one"));
        gzip.CopyTo(output);

        return output.ToArray();
    }
}

/// <summary>Just enough of protobuf's wire format to read the messages above.</summary>
internal ref struct ProtobufReader(ReadOnlySpan<byte> data)
{
    public const int VarintType = 0;
    public const int Fixed64Type = 1;
    public const int LengthDelimited = 2;
    public const int Fixed32Type = 5;

    private readonly ReadOnlySpan<byte> _data = data;
    private int _at;

    public bool Next(out int field, out int wireType)
    {
        if (_at >= _data.Length)
        {
            field = 0;
            wireType = 0;
            return false;
        }

        var key = Varint();
        field = (int)(key >> 3);
        wireType = (int)(key & 7);
        if (field <= 0)
        {
            throw new InvalidDataException("Not a message as protobuf writes them");
        }

        return true;
    }

    public ulong Varint()
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (_at >= _data.Length)
            {
                throw new InvalidDataException("A message ends in the middle of a number");
            }

            var b = _data[_at++];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw new InvalidDataException("A number in a message is longer than any");
    }

    public ReadOnlySpan<byte> Bytes()
    {
        var length = Varint();
        if (length > (ulong)(_data.Length - _at))
        {
            throw new InvalidDataException("A message ends before what it says it holds");
        }

        var bytes = _data.Slice(_at, (int)length);
        _at += (int)length;
        return bytes;
    }

    public void Skip(int wireType)
    {
        switch (wireType)
        {
            case VarintType:
                Varint();
                break;
            case LengthDelimited:
                Bytes();
                break;
            case Fixed64Type:
                Advance(8);
                break;
            case Fixed32Type:
                Advance(4);
                break;
            default:
                throw new InvalidDataException("A message holds a field of a kind protobuf no longer writes");
        }
    }

    private void Advance(int count)
    {
        if (count > _data.Length - _at)
        {
            throw new InvalidDataException("A message ends in the middle of a field");
        }

        _at += count;
    }
}
