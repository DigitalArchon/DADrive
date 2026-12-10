// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using DADrive.Sync.Linux.FileSystem.Client;

namespace DADrive.Core.Tests;

/// <summary>
/// Found in the live check of 10 December 2026: pictures were thumbnailed only with GDK-Pixbuf's thumbnailer, which
/// GNOME's desktops no longer ship (Fedora 44, Ubuntu 26.04, CachyOS and Omarchy in the lab have only glycin's), so there
/// every picture went up without a thumbnail and Proton's apps showed none. Glycin's is used where GDK-Pixbuf's is not.
/// </summary>
public sealed class DesktopThumbnailerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dadrive-thumbnails-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static bool CanMakePictures() =>
        File.Exists("/usr/bin/bwrap") && (File.Exists(DesktopThumbnailer.Pixbuf) || File.Exists(DesktopThumbnailer.Glycin));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A picture of the given size, its pixels varied enough not to compress to nothing.</summary>
    private static byte[] Picture(int width, int height)
    {
        var rows = new byte[height * (1 + (width * 3))];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var at = (y * (1 + (width * 3))) + 1 + (x * 3);
                (rows[at], rows[at + 1], rows[at + 2]) = ((byte)(x * 255 / width), (byte)(y * 255 / height), (byte)((x ^ y) & 0xFF));
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(rows);
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Chunk(png, "IHDR"u8, header);
        Chunk(png, "IDAT"u8, compressed.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        var both = new byte[kind.Length + data.Length];
        kind.CopyTo(both);
        data.CopyTo(both.AsSpan(kind.Length));
        png.Write(both);
        BinaryPrimitives.WriteUInt32BigEndian(number, System.IO.Hashing.Crc32.HashToUInt32(both));
        png.Write(number);
    }

    private static (int Width, int Height) SizeOf(ReadOnlySpan<byte> png) =>
        (BinaryPrimitives.ReadInt32BigEndian(png[16..]), BinaryPrimitives.ReadInt32BigEndian(png[20..]));

    [Fact]
    public async Task Where_only_glycin_is_installed_a_picture_gets_a_thumbnail_of_the_size_asked_for()
    {
        Assert.SkipUnless(File.Exists(DesktopThumbnailer.Glycin) && File.Exists("/usr/bin/bwrap"), "Needs glycin's thumbnailer and bubblewrap");
        var path = Path.Combine(_folder, "photo.png");
        await File.WriteAllBytesAsync(path, Picture(1200, 800), Ct);
        var started = new List<string>();
        var thumbnailer = new DesktopThumbnailer
        {
            Installed = program => program != DesktopThumbnailer.Pixbuf && File.Exists(program),
            Start = run =>
            {
                started.Add(run.ArgumentList.Last(a => a.StartsWith("/usr/bin/", StringComparison.Ordinal) && a.EndsWith("thumbnailer", StringComparison.Ordinal)));
                return Process.Start(run);
            },
        };

        var made = await thumbnailer.TryGenerateThumbnailAsync(path, 512, 1024 * 1024, Ct);

        Assert.True(made is { Length: > 0 }, "glycin made no thumbnail");
        var png = made.Value.ToArray();
        Assert.Equal(SignedContentTests.Picture()[..8], png[..8]);
        Assert.Equal((512, 341), SizeOf(png));
        Assert.All(started, p => Assert.Equal(DesktopThumbnailer.Glycin, p));
    }

    [Fact]
    public async Task Glycin_making_nothing_of_a_file_is_taken_for_no_thumbnail()
    {
        // Glycin's thumbnailer ends with 0 on a file it cannot read, having made no picture.
        Assert.SkipUnless(File.Exists(DesktopThumbnailer.Glycin) && File.Exists("/usr/bin/bwrap"), "Needs glycin's thumbnailer and bubblewrap");
        var path = Path.Combine(_folder, "broken.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3], Ct);
        var thumbnailer = new DesktopThumbnailer { Installed = program => program != DesktopThumbnailer.Pixbuf && File.Exists(program) };

        Assert.Null(await thumbnailer.TryGenerateThumbnailAsync(path, 512, 64 * 1024, Ct));
    }

    [Fact]
    public async Task With_no_thumbnailer_installed_nothing_is_started()
    {
        var path = Path.Combine(_folder, "photo.png");
        await File.WriteAllBytesAsync(path, SignedContentTests.Picture(), Ct);
        var started = 0;
        var thumbnailer = new DesktopThumbnailer
        {
            Installed = _ => false,
            Start = _ =>
            {
                Interlocked.Increment(ref started);
                return null;
            },
        };

        Assert.Null(await thumbnailer.TryGenerateThumbnailAsync(path, 512, 64 * 1024, Ct));
        Assert.Equal(0, started);
    }
}
