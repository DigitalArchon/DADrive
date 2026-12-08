// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>Runs the desktop image or video decoder with a single read-only input and no network or home directory.</summary>
public sealed class DesktopThumbnailer : IThumbnailGenerator
{
    internal static readonly DesktopThumbnailer Instance = new();
    internal Func<ProcessStartInfo, Process?> Start { get; init; } = Process.Start;
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(8);
    private static readonly SemaphoreSlim Slots = new(2);

    internal static bool IsVideo(string extension) => extension is ".mp4" or ".m4v" or ".mov" or ".mkv" or ".avi" or ".webm" or ".mpeg" or ".mpg" or ".ogv";
    internal static bool IsImage(string extension) => extension is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".avif" or ".heic";

    public async Task<ReadOnlyMemory<byte>?> TryGenerateThumbnailAsync(string filePath, int pixels, int maxBytes, CancellationToken cancellationToken)
    {
        if (!Supports(filePath)) return null;
        try
        {
            using var file = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await FromHandleAsync(file, filePath, pixels, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool Supports(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return IsImage(ext) || IsVideo(ext);
    }

    internal async Task<ReadOnlyMemory<byte>?> FromHandleAsync(SafeHandle file, string name, int pixels, int maxBytes, CancellationToken cancellationToken)
    {
        if (!Supports(name) || pixels <= 0 || maxBytes <= 0) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        var held = false;
        var slot = false;
        try
        {
            await Slots.WaitAsync(limit.Token).ConfigureAwait(false);
            slot = true;
            file.DangerousAddRef(ref held);
            var identity = LinuxFs.ThumbnailIdentity((int)file.DangerousGetHandle());
            if (identity is null) return null;
            var video = IsVideo(Path.GetExtension(name).ToLowerInvariant());
            for (var side = Math.Min(1920, pixels); side >= 32; side /= 2)
            {
                var size = side.ToString(CultureInfo.InvariantCulture);
                var run = new ProcessStartInfo("/usr/bin/bwrap") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                run.Environment.Clear();
                foreach (var arg in new[] { "--unshare-all", "--die-with-parent", "--new-session", "--ro-bind", "/usr", "/usr",
                    "--ro-bind-try", "/lib", "/lib", "--ro-bind-try", "/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev",
                    "--tmpfs", "/tmp", "--ro-bind", Path.GetFullPath(name), "/input", "--setenv", "PATH", "/usr/bin", "--setenv", "HOME", "/tmp",
                    "/usr/bin/prlimit", "--as=1073741824", "--cpu=6", "--core=0", "--",
                    "/usr/bin/sh", "-c", """[ -f /input ] && [ "$(stat -Lc '%Hd:%Ld:%i' /input)" = "$1" ] || exit 1; shift; exec "$@" """, "thumbnail", identity })
                    run.ArgumentList.Add(arg);
                foreach (var arg in video ? new[] { "/usr/bin/ffmpegthumbnailer", "-i", "/input", "-o", "-", "-c", "png", "-s", size }
                    : new[] { "/usr/bin/gdk-pixbuf-thumbnailer", "-s", size, "/input", "/dev/stdout" })
                    run.ArgumentList.Add(arg);

                using var process = Start(run);
                if (process is null) return null;
                try
                {
                    var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
                    var output = new byte[Math.Min(maxBytes + 1L, 1024 * 1024 + 1L)];
                    var count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(output, output.Length, false, limit.Token).ConfigureAwait(false);
                    if (count < output.Length)
                    {
                        await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                        await errors.ConfigureAwait(false);
                        if (process.ExitCode != 0) return null;
                        return StripMetadata(output.AsSpan(0, count));
                    }
                }
                finally
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException) { }
        finally
        {
            if (held) file.DangerousRelease();
            if (slot) Slots.Release();
        }
        return null;
    }

    // Desktop thumbnailers can put paths and other source metadata in optional PNG chunks.
    private static byte[]? StripMetadata(ReadOnlySpan<byte> png)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!png.StartsWith(signature)) return null;
        using var clean = new MemoryStream();
        clean.Write(signature);
        png = png[8..];
        while (png.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png);
            if (length > png.Length - 12) return null;
            var chunk = png[..(12 + (int)length)];
            var type = chunk[4..8];
            if (type.SequenceEqual("IHDR"u8) || type.SequenceEqual("PLTE"u8) || type.SequenceEqual("tRNS"u8) ||
                type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
                clean.Write(chunk);
            if (type.SequenceEqual("IEND"u8)) return clean.ToArray();
            png = png[chunk.Length..];
        }
        return null;
    }
}
