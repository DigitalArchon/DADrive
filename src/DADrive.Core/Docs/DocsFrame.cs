// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.IO.Compression;

namespace DADrive.Core.Docs;

/// <summary>
/// A document's opened updates as <see cref="DocsNative.Tree"/> takes them, each a 4-byte big-endian length and then
/// its bytes, gathered in one buffer that is never larger than the library accepts.
/// </summary>
/// <remarks>
/// Each update is charged against the whole as it is added, and one that Proton's client gzipped (WebClients,
/// docs-core: document-update-compression.ts, told by gzip's first two bytes) is unpacked straight into the buffer and
/// charged as it grows. Until the review of 12 December every update was unpacked on its own, to 64 MiB at most each,
/// all were kept, then copied into a stream that grew by doubling and copied once more: the library's limit on all of
/// them together (256 MiB) was only met after that, so a commit of many small updates that each unpack large took
/// many times what the library would then refuse.
/// </remarks>
internal sealed class DocsFrame
{
    /// <summary>The most all the updates may be together, with their lengths: the library's own limit (MOST_TOTAL_BYTES).</summary>
    public const int MostTotalBytes = 256 * 1024 * 1024;

    /// <summary>The most one update may be, unpacked: the library's own limit (MOST_UPDATE_BYTES).</summary>
    public const int MostUpdateBytes = 64 * 1024 * 1024;

    /// <summary>The most updates: the library's own limit (MOST_UPDATES).</summary>
    public const int MostUpdates = 200_000;

    private const int Step = 64 * 1024;

    private readonly int _most;
    private readonly int _mostEach;
    private readonly byte[] _one = new byte[1];
    private byte[] _bytes;
    private int _length;

    /// <param name="expected">About how much is to come, if known: the buffer starts that large (within the limit).</param>
    public DocsFrame(long expected = 0, int most = MostTotalBytes, int mostEach = MostUpdateBytes)
    {
        (_most, _mostEach) = (most, mostEach);
        _bytes = new byte[(int)Math.Clamp(expected, 0, most)];
    }

    /// <summary>How many updates were added.</summary>
    public int Count { get; private set; }

    /// <summary>The updates, framed.</summary>
    public ReadOnlySpan<byte> Framed => _bytes.AsSpan(0, _length);

    /// <summary>The same, to hand to the reader's program.</summary>
    public ReadOnlyMemory<byte> FramedMemory => _bytes.AsMemory(0, _length);

    /// <summary>Adds an opened update's content, unpacked if it is gzipped.</summary>
    /// <exception cref="DocsReadException">With this one, the updates are more than the library takes (<see cref="DocsReadFailure.TooLarge"/>).</exception>
    /// <exception cref="InvalidDataException">It does not unpack, or unpacks to more than any one update may be.</exception>
    public void Add(ReadOnlySpan<byte> content)
    {
        if (Count >= MostUpdates || _most - _length < 4)
        {
            throw new DocsReadException(DocsReadFailure.TooLarge);
        }

        var start = _length;
        if (content.Length < 2 || content[0] != 0x1f || content[1] != 0x8b)
        {
            if (content.Length > _mostEach)
            {
                throw new InvalidDataException("An update is larger than any real one");
            }

            if (content.Length > _most - _length - 4)
            {
                throw new DocsReadException(DocsReadFailure.TooLarge);
            }

            Room(4 + content.Length);
            content.CopyTo(_bytes.AsSpan(_length + 4));
            _length += 4 + content.Length;
        }
        else
        {
            Room(4);
            _length += 4;
            try
            {
                Unpack(content, start + 4);
            }
            catch
            {
                _length = start;
                throw;
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(start), (uint)(_length - start - 4));
        Count++;
    }

    private unsafe void Unpack(ReadOnlySpan<byte> packed, int from)
    {
        fixed (byte* pointer = packed)
        {
            using var input = new UnmanagedMemoryStream(pointer, packed.Length);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            while (true)
            {
                var room = Math.Min(_mostEach - (_length - from), _most - _length);
                if (room == 0)
                {
                    // Full, of this update or of all of them: fine only if that is the end of it.
                    if (gzip.Read(_one, 0, 1) == 0)
                    {
                        return;
                    }

                    if (_length - from >= _mostEach)
                    {
                        throw new InvalidDataException("An update unpacks to more than any real one");
                    }

                    throw new DocsReadException(DocsReadFailure.TooLarge);
                }

                Room(Math.Min(room, Step));
                var read = gzip.Read(_bytes, _length, Math.Min(room, _bytes.Length - _length));
                if (read == 0)
                {
                    return;
                }

                _length += read;
            }
        }
    }

    /// <summary>Makes room for <paramref name="more"/> bytes, which the caller has checked fit under the limit.</summary>
    private void Room(int more)
    {
        if (_bytes.Length - _length >= more)
        {
            return;
        }

        var larger = Math.Max((long)_length + more, Math.Min(_bytes.Length * 2L, _most));
        Array.Resize(ref _bytes, (int)Math.Min(Math.Max(larger, Step), _most));
    }
}
