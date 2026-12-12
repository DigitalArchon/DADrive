// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// What DA Drive knows of an item in the store of a folder with files on demand, kept on the item itself in one
/// extended attribute (<see cref="Name"/>), so that it changes in one step and moves with the item. The mount
/// (dadrive-mount) reads it too: a file whose content is not here is shown with its Drive size, and opening it waits
/// for the content.
/// </summary>
/// <remarks>
/// <para>
/// Written as space-separated words: <c>v1</c>, then <c>p=SIZE:TICKS</c> while the content is not here (the file is
/// empty; SIZE and the time, in .NET ticks, are the Drive's: a placeholder is what its state says, whatever its
/// inode's own time), <c>k</c> for "keep on this computer", <c>f</c> for "free up space" (asked once: it goes when the
/// space is freed), and <c>s=SIZE:TICKS</c>, the size and time the item was in sync at (taken as in sync only while it
/// still has them, so that an edit makes it out of sync by itself).
/// </para>
/// <para>
/// A state that cannot be read is never taken for "no state": an empty placeholder read as an ordinary file would be
/// an empty file to upload in place of the Drive's. Such an item is <see cref="PlaceholderState.Invalid"/>, which the
/// engine leaves alone.
/// </para>
/// </remarks>
internal readonly record struct OnDemandState(long? DriveSize = null, long DriveTicks = 0, bool Keep = false, bool Free = false, long? InSyncSize = null, long InSyncTicks = 0)
{
    public const string Name = "user.dadrive.state";

    /// <summary>The attribute's longest form, with room to spare.</summary>
    private const int MostBytes = 256;

    /// <summary>The engine's "keep on this computer" and "free up space" marks (Windows' pinned and unpinned).</summary>
    public const FileAttributes Pinned = (FileAttributes)0x00080000;

    public const FileAttributes Unpinned = (FileAttributes)0x00100000;

    public bool IsPlaceholder => DriveSize is not null;

    public DateTime DriveTimeUtc => new(DriveTicks, DateTimeKind.Utc);

    public OnDemandState Placeholder(long size, DateTime lastWriteTimeUtc) => this with { DriveSize = size, DriveTicks = lastWriteTimeUtc.Ticks };

    public OnDemandState Here() => this with { DriveSize = null, DriveTicks = 0 };

    public bool IsInSyncAt(long size, DateTime lastWriteTimeUtc) => InSyncSize == size && InSyncTicks == lastWriteTimeUtc.Ticks;

    public OnDemandState InSyncAt(long size, DateTime lastWriteTimeUtc) => this with { InSyncSize = size, InSyncTicks = lastWriteTimeUtc.Ticks };

    public FileAttributes Marks => (Keep ? Pinned : 0) | (Free ? Unpinned : 0);

    public string Format()
    {
        var text = new StringBuilder("v1");
        if (DriveSize is { } size)
        {
            text.Append(CultureInfo.InvariantCulture, $" p={size}:{DriveTicks}");
        }

        if (Keep)
        {
            text.Append(" k");
        }

        if (Free)
        {
            text.Append(" f");
        }

        if (InSyncSize is { } inSync)
        {
            text.Append(CultureInfo.InvariantCulture, $" s={inSync}:{InSyncTicks}");
        }

        return text.ToString();
    }

    /// <summary>Reads a state from the attribute's bytes as they are: it is read for every item listed, and holds nothing but ASCII.</summary>
    public static bool TryParse(ReadOnlySpan<byte> value, out OnDemandState state)
    {
        state = default;
        if (!TryParseWords(value, ref state))
        {
            state = default;

            return false;
        }

        return true;
    }

    private static bool TryParseWords(ReadOnlySpan<byte> value, ref OnDemandState state)
    {
        var first = true;
        while (true)
        {
            var space = value.IndexOf((byte)' ');
            var word = space < 0 ? value : value[..space];
            if (first)
            {
                if (!word.SequenceEqual("v1"u8))
                {
                    return false;
                }

                first = false;
            }
            else if (word.SequenceEqual("k"u8) && !state.Keep)
            {
                state = state with { Keep = true };
            }
            else if (word.SequenceEqual("f"u8) && !state.Free)
            {
                state = state with { Free = true };
            }
            else if (word.StartsWith("p="u8) && state.DriveSize is null && TryParsePair(word[2..], out var size, out var driveTicks))
            {
                state = state with { DriveSize = size, DriveTicks = driveTicks };
            }
            else if (word.StartsWith("s="u8) && state.InSyncSize is null && TryParsePair(word[2..], out var inSync, out var ticks))
            {
                state = state with { InSyncSize = inSync, InSyncTicks = ticks };
            }
            else
            {
                return false;
            }

            if (space < 0)
            {
                return true;
            }

            value = value[(space + 1)..];
        }
    }

    /// <summary>A size and a time in ticks, "SIZE:TICKS".</summary>
    private static bool TryParsePair(ReadOnlySpan<byte> text, out long size, out long ticks)
    {
        ticks = 0;
        size = 0;
        var colon = text.IndexOf((byte)':');

        return colon > 0
               && long.TryParse(text[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out size)
               && long.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out ticks)
               && ticks <= DateTime.MaxValue.Ticks;
    }

    /// <summary>
    /// Reads the state of an open item: false when it has one that cannot be read, or it cannot be asked (the item is
    /// then <see cref="PlaceholderState.Invalid"/>). An item that has none has the default state.
    /// </summary>
    public static unsafe bool TryRead(int fd, out OnDemandState state)
    {
        state = default;
        var buffer = stackalloc byte[MostBytes];
        var length = Libc.FGetXAttr(fd, Name, buffer, MostBytes);
        if (length < 0)
        {
            return Marshal.GetLastPInvokeError() == Libc.ENODATA;
        }

        return TryParse(new ReadOnlySpan<byte>(buffer, (int)length), out state);
    }

    /// <summary>Writes the state of an open item in one step: what was there before is replaced whole.</summary>
    public unsafe void Write(SafeFd fd, long id)
    {
        var bytes = Encoding.UTF8.GetBytes(Format());
        fixed (byte* value = bytes)
        {
            if (Libc.FSetXAttr(fd.Value, Name, value, (nuint)bytes.Length, 0) != 0)
            {
                throw Client.Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "setxattr"), id);
            }
        }
    }
}
