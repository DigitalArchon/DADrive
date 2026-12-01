// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.Linux.Tests;

/// <summary>Keeping what can be read of a damaged file, before the Drive's copy is put back into it.</summary>
public sealed class ContentRestorerTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>
    /// A disk that cannot read a file in places (the typical failure) fails each read that touches them. What can be
    /// read is kept, down to the small piece; only the unreadable places are left blank.
    /// </summary>
    [Fact]
    public void What_the_disk_can_read_is_kept_and_only_the_unreadable_places_are_blank()
    {
        var content = RandomNumberGenerator.GetBytes((3 * 1024 * 1024) + 5000);
        var bad = new[] { (Start: 1_500_000L, Length: 100), (Start: (3L * 1024 * 1024) + 4097, Length: 1) };

        int Read(Memory<byte> buffer, long offset)
        {
            var end = offset + buffer.Length;
            if (bad.Any(b => b.Start < end && b.Start + b.Length > offset))
            {
                throw new IOException("Input/output error");
            }

            var count = (int)Math.Min(buffer.Length, content.Length - offset);
            content.AsSpan((int)offset, count).CopyTo(buffer.Span);

            return count;
        }

        var copyPath = _folder.Combine("copy");
        long unreadable;
        using (var copy = File.OpenHandle(copyPath, FileMode.CreateNew, FileAccess.Write))
        {
            unreadable = ContentRestorer.CopyReadable(Read, copy, content.Length);
        }

        // The 4 KiB pieces that hold a bad place are blank; everything else is as it was.
        var copied = File.ReadAllBytes(copyPath);
        Assert.Equal(content.Length, copied.Length);
        var blank = new HashSet<long>();
        foreach (var (start, length) in bad)
        {
            for (var piece = start / 4096 * 4096; piece < start + length; piece += 4096)
            {
                blank.Add(piece);
            }
        }

        Assert.Equal(blank.Sum(piece => Math.Min(4096, content.Length - piece)), unreadable);
        for (long piece = 0; piece < content.Length; piece += 4096)
        {
            var length = (int)Math.Min(4096, content.Length - piece);
            var expected = blank.Contains(piece) ? new byte[length] : content.AsSpan((int)piece, length).ToArray();
            Assert.True(expected.AsSpan().SequenceEqual(copied.AsSpan((int)piece, length)), $"the piece at {piece}");
        }
    }
}
