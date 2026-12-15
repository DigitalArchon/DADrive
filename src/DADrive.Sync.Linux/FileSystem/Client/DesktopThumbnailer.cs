// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// Runs the desktop image or video decoder with a single read-only input and no network or home directory. Pictures are
/// read with GDK-Pixbuf's thumbnailer or, where the desktop has moved on from it (GNOME's own since 2025: Fedora 44,
/// Ubuntu 26.04, Arch), with glycin's; videos with ffmpegthumbnailer.
/// </summary>
public sealed class DesktopThumbnailer : IThumbnailGenerator
{
    // Before Instance: static fields are set in the order they are written, and Instance takes this one.
    private static readonly SemaphoreSlim SharedSlots = new(2);
    internal static readonly DesktopThumbnailer Instance = new();
    internal Func<ProcessStartInfo, Process?> Start { get; init; } = Process.Start;

    /// <summary>How long one picture is given, from when it has one of the places (<see cref="Slots"/>).</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// How long a picture waits for one of the places. Apart from <see cref="Limit"/>: counted against it, a picture
    /// queued behind two slow ones had no time left, and went up without a thumbnail (review of 10 December).
    /// </summary>
    internal TimeSpan SlotWait { get; init; } = TimeSpan.FromSeconds(30);

    internal Func<string, bool> Installed { get; init; } = File.Exists;
    internal const string Pixbuf = "/usr/bin/gdk-pixbuf-thumbnailer";
    internal const string Glycin = "/usr/bin/glycin-thumbnailer";
    internal const string Ffmpeg = "/usr/bin/ffmpegthumbnailer";

    /// <summary>How many decoders run at once, for every upload of the service together.</summary>
    internal SemaphoreSlim Slots { get; init; } = SharedSlots;

    /// <summary>Ends a decoder that is still running, with what it started.</summary>
    internal Action<Process> Kill { get; init; } = static process => process.Kill(entireProcessTree: true);

    // The decoder runs only on the file it was opened as (the same device and inode), its picture on its output. Glycin's
    // will not write to a pipe: its picture is written in the sandbox's own /tmp and printed from there. It says nothing
    // by its exit code (0 for a file it cannot read, with no picture made); the picture missing fails the cat.
    private const string Check = """[ -f /input ] && [ "$(stat -Lc '%Hd:%Ld:%i' /input)" = "$1" ] || exit 1; shift; """;
    private const string Printed = Check + "exec \"$@\"";
    private const string ThenPrinted = Check + "\"$@\" && exec cat /tmp/thumbnail.png";

    internal static bool IsVideo(string extension) => extension is ".ts" or ".mp4" or ".m4v" or ".mov" or ".mkv" or ".avi" or ".webm" or ".mpeg" or ".mpg" or ".ogv";
    internal static bool IsImage(string extension) => extension is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".avif" or ".heic"
        or ".dng" or ".arw" or ".cr2" or ".cr3" or ".nef" or ".orf" or ".raf" or ".rw2" or ".heif";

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
        var held = false;
        var slot = false;
        try
        {
            slot = await Slots.WaitAsync(SlotWait, cancellationToken).ConfigureAwait(false);
            if (!slot) return null;
            limit.CancelAfter(Limit);
            file.DangerousAddRef(ref held);
            var identity = LinuxFs.ThumbnailIdentity((int)file.DangerousGetHandle());
            if (identity is null) return null;
            var decoder = IsVideo(Path.GetExtension(name).ToLowerInvariant()) ? Ffmpeg : Installed(Pixbuf) ? Pixbuf : Glycin;
            if (!Installed(decoder)) return null;
            for (var side = Math.Min(1920, pixels); side >= 32; side /= 2)
            {
                var size = side.ToString(CultureInfo.InvariantCulture);
                var run = new ProcessStartInfo("/usr/bin/bwrap") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                run.Environment.Clear();
                foreach (var arg in new[] { "--unshare-all", "--die-with-parent", "--new-session", "--ro-bind", "/usr", "/usr",
                    "--ro-bind-try", "/lib", "/lib", "--ro-bind-try", "/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev",
                    "--tmpfs", "/tmp", "--ro-bind", Path.GetFullPath(name), "/input", "--setenv", "PATH", "/usr/bin", "--setenv", "HOME", "/tmp",
                    "/usr/bin/prlimit", "--as=1073741824", "--cpu=6", "--core=0", "--",
                    "/usr/bin/sh", "-c", decoder == Glycin ? ThenPrinted : Printed, "thumbnail", identity })
                    run.ArgumentList.Add(arg);
                foreach (var arg in decoder switch
                {
                    Ffmpeg => new[] { Ffmpeg, "-i", "/input", "-o", "-", "-c", "png", "-s", size },
                    Pixbuf => new[] { Pixbuf, "-s", size, "/input", "/dev/stdout" },
                    _ => new[] { Glycin, "--input", "file:///input", "--output", "/tmp/thumbnail.png", "--size", size },
                })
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
                    EndIfRunning(process);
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

    /// <summary>
    /// Ends the decoder if it is still running. A failure to end it, or a part of what it started (an
    /// <see cref="AggregateException"/>), costs the picture its thumbnail, not the file its upload: it passed every
    /// catch, and took the upload with it. <c>--die-with-parent</c> ends what is left with the service.
    /// </summary>
    private void EndIfRunning(Process process)
    {
        try
        {
            if (!process.HasExited) Kill(process);
        }
        catch (Exception ex) when (ex is AggregateException or InvalidOperationException or Win32Exception or NotSupportedException) { }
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
