// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// When a photo was taken, as its camera wrote it (EXIF's DateTimeOriginal, with OffsetTimeOriginal where there is one),
/// for the timeline of Proton Photos, which is ordered by it. Read from a JPEG's APP1 segment, a TIFF-based file
/// (TIFF itself, and the raw formats built on it: DNG, CR2, NEF, ARW and others) or a PNG's eXIf chunk; null for any
/// other file, or one that does not say, and the import then takes the file's modification time, as Proton's SDK does.
/// </summary>
/// <remarks>
/// Only the start of the file is read, and every offset is checked against what was read: a file made to point
/// elsewhere is read as one that does not say. A time with no offset is the camera's own clock, taken as this
/// computer's time zone.
/// </remarks>
internal static class PhotoCaptureTime
{
    /// <summary>How much of a file is read: where cameras put the EXIF block, with room to spare.</summary>
    private const int ReadAtMost = 1024 * 1024;

    private const ushort ExifIfdPointer = 0x8769;
    private const ushort DateTimeOriginal = 0x9003;
    private const ushort OffsetTimeOriginal = 0x9011;

    /// <summary>
    /// The capture time of a photo, read from the start of the open file (from wherever it is; the caller puts it back
    /// where it wants it). The megabyte it reads into is borrowed and given back, so an import of thousands of photos
    /// uses one, not one each.
    /// </summary>
    public static async ValueTask<DateTime?> ReadAsync(Stream file, CancellationToken cancellationToken)
    {
        var start = System.Buffers.ArrayPool<byte>.Shared.Rent(ReadAtMost);
        try
        {
            file.Position = 0;
            var read = await file.ReadAtLeastAsync(start.AsMemory(0, ReadAtMost), ReadAtMost, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);

            return Parse(start.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(start);
        }
    }

    /// <summary>The capture time in the start of a file; null if it says none that can be read.</summary>
    public static DateTime? Parse(ReadOnlySpan<byte> data) => FromTiff(Exif(data));

    private static ReadOnlySpan<byte> Exif(ReadOnlySpan<byte> data)
    {
        if (IsTiff(data))
        {
            return data;
        }

        if (data.Length > 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            // JPEG: segments to the first APP1 that holds "Exif\0\0".
            var at = 2;
            while (at + 4 <= data.Length && data[at] == 0xFF)
            {
                var marker = data[at + 1];
                if (marker is 0xD9 or 0xDA)
                {
                    break;
                }

                var length = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
                if (length < 2 || at + 2 + length > data.Length)
                {
                    break;
                }

                var segment = data.Slice(at + 4, length - 2);
                if (marker == 0xE1 && segment.Length > 6 && segment[..6].SequenceEqual("Exif\0\0"u8))
                {
                    return segment[6..];
                }

                at += 2 + length;
            }

            return default;
        }

        if (data.Length > 8 && data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            var at = 8;
            while (at + 8 <= data.Length)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
                if (length > int.MaxValue || at + 12 + (long)length > data.Length)
                {
                    break;
                }

                if (data.Slice(at + 4, 4).SequenceEqual("eXIf"u8))
                {
                    return data.Slice(at + 8, (int)length);
                }

                at += 12 + (int)length;
            }
        }

        return default;
    }

    internal static string Describe(ReadOnlySpan<byte> data)
    {
        var tiff = Exif(data[..Math.Min(data.Length, ReadAtMost)]);
        const string none = "No readable EXIF fields in the first megabyte.";
        if (!IsTiff(tiff)) return none;
        var little = tiff[0] == (byte)'I';
        var first = UInt32(tiff, 4, little);
        var exif = Entry(tiff, first, ExifIfdPointer, little) is { } pointer ? UInt32(tiff, pointer + 8, little) : 0;
        var details = new List<string>();
        AddText("Camera", Text(tiff, first, 0x010f, little));
        AddText("Model", Text(tiff, first, 0x0110, little));
        AddText("Lens", Text(tiff, exif, 0xa434, little));
        AddText("Taken", Text(tiff, exif, DateTimeOriginal, little));
        AddText("UTC offset", Text(tiff, exif, OffsetTimeOriginal, little));
        if (Number(tiff, exif, 0xa002, little) is { } w && Number(tiff, exif, 0xa003, little) is { } h) details.Add($"{w} × {h} px");
        if (Number(tiff, exif, 0x8827, little) is { } iso) details.Add($"ISO {iso}");
        if (Number(tiff, exif, 0x829d, little) is > 0 and var aperture) details.Add($"Aperture  f/{aperture:0.##}");
        if (Number(tiff, exif, 0x829a, little) is > 0 and var seconds)
            details.Add(seconds < 0.25 ? $"Exposure  1/{1 / seconds:0.##} s" : $"Exposure  {seconds:0.###} s");
        if (Number(tiff, exif, 0x920a, little) is { } focal) details.Add($"Focal length  {focal:0.##} mm");
        if (Number(tiff, first, 0x0112, little) is { } orientation) details.Add($"Orientation  {orientation}");
        return details.Count > 0 ? string.Join('\n', details) : none;

        void AddText(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)) details.Add($"{label}  {value}");
        }
    }

    private static double? Number(ReadOnlySpan<byte> data, uint ifd, ushort tag, bool little)
    {
        if (Entry(data, ifd, tag, little) is not { } entry || UInt32(data, entry + 4, little) != 1) return null;
        var value = UInt32(data, entry + 8, little);
        return UInt16(data, entry + 2, little) switch
        {
            3 => UInt16(data, entry + 8, little),
            4 => value,
            5 when value + 8L <= data.Length && UInt32(data, value + 4, little) is > 0 and var denominator =>
                UInt32(data, value, little) / (double)denominator,
            _ => null,
        };
    }

    private static bool IsTiff(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual("MM\0*"u8));

    private static DateTime? FromTiff(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
        {
            return null;
        }

        var little = tiff[0] == (byte)'I';
        if (!little && tiff[0] != (byte)'M')
        {
            return null;
        }

        var ifd0 = UInt32(tiff, 4, little);
        if (Entry(tiff, ifd0, ExifIfdPointer, little) is not { } exif)
        {
            return null;
        }

        var exifIfd = UInt32(tiff, exif + 8, little);

        if (Text(tiff, exifIfd, DateTimeOriginal, little) is not { } taken
            || !DateTime.TryParseExact(taken, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            || local.Year < 1900)
        {
            return null;
        }

        if (Text(tiff, exifIfd, OffsetTimeOriginal, little) is { Length: 6 } offsetText && offsetText[0] is '+' or '-'
            && TimeSpan.TryParseExact(offsetText[1..], @"hh\:mm", CultureInfo.InvariantCulture, out var offset) && offset <= TimeSpan.FromHours(14))
        {
            var utc = local.Ticks + (offsetText[0] == '-' ? offset.Ticks : -offset.Ticks);
            return utc <= DateTime.MaxValue.Ticks ? new DateTime(utc, DateTimeKind.Utc) : null;
        }

        return DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
    }

    /// <summary>Where an IFD's entry of a tag is (the offset of the entry), or null.</summary>
    private static uint? Entry(ReadOnlySpan<byte> tiff, uint ifd, ushort tag, bool little)
    {
        if (ifd == 0 || ifd + 2L > tiff.Length)
        {
            return null;
        }

        var count = UInt16(tiff, ifd, little);
        for (uint i = 0; i < count; i++)
        {
            var entry = ifd + 2 + (i * 12);
            if (entry + 12 > tiff.Length)
            {
                return null;
            }

            if (UInt16(tiff, entry, little) == tag)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>An ASCII value of a tag, without its terminating NUL; null if it is not there or not ASCII.</summary>
    private static string? Text(ReadOnlySpan<byte> tiff, uint ifd, ushort tag, bool little)
    {
        if (Entry(tiff, ifd, tag, little) is not { } entry || UInt16(tiff, entry + 2, little) != 2)
        {
            return null;
        }

        var length = UInt32(tiff, entry + 4, little);
        if (length is 0 or > 64)
        {
            return null;
        }

        var at = length <= 4 ? entry + 8 : UInt32(tiff, entry + 8, little);
        if ((long)at + length > tiff.Length)
        {
            return null;
        }

        return Encoding.ASCII.GetString(tiff.Slice((int)at, (int)length)).TrimEnd('\0', ' ');
    }

    private static ushort UInt16(ReadOnlySpan<byte> data, uint at, bool little) =>
        at + 2L > data.Length ? (ushort)0 : little ? BinaryPrimitives.ReadUInt16LittleEndian(data[(int)at..]) : BinaryPrimitives.ReadUInt16BigEndian(data[(int)at..]);

    private static uint UInt32(ReadOnlySpan<byte> data, uint at, bool little) =>
        at + 4L > data.Length ? 0 : little ? BinaryPrimitives.ReadUInt32LittleEndian(data[(int)at..]) : BinaryPrimitives.ReadUInt32BigEndian(data[(int)at..]);
}
