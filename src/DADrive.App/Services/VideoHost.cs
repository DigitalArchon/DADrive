// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DADrive.App.Services;

/// <summary>libmpv's read-only stream callback API. One local, fixed URI per short-lived player process.</summary>
internal static unsafe partial class VideoHost
{
    private const string Library = "libmpv.so.2";
    private static readonly BinaryReader Input = new(Console.OpenStandardInput());
    private static readonly BinaryWriter Output = new(Console.OpenStandardOutput());
    private static readonly byte[] Block = new byte[4194304];
    private static long _size;
    private static long _position;
    private static long _start;
    private static int _length;
    private static int _opened;

    [LibraryImport(Library)] private static partial nint mpv_create();
    [LibraryImport(Library)] private static partial int mpv_initialize(nint handle);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int mpv_set_option_string(nint handle, string key, string value);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int mpv_stream_cb_add_ro(nint handle, string protocol, nint user, delegate* unmanaged[Cdecl]<nint, nint, Callbacks*, int> open);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int mpv_command_string(nint handle, string command);
    [LibraryImport(Library)] private static partial PlayerEvent* mpv_wait_event(nint handle, double timeout);
    [LibraryImport("libc")] private static partial int prctl(int option, nuint value, nuint a, nuint b, nuint c);

    [StructLayout(LayoutKind.Sequential)]
    private struct Callbacks
    {
        public nint Cookie;
        public delegate* unmanaged[Cdecl]<nint, byte*, ulong, long> Read;
        public delegate* unmanaged[Cdecl]<nint, long, long> Seek;
        public delegate* unmanaged[Cdecl]<nint, long> Size;
        public delegate* unmanaged[Cdecl]<nint, void> Close;
        public nint Cancel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlayerEvent
    {
        public int Id;
        public int Error;
        public ulong Reply;
        public int* Data;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Open(nint user, nint uri, Callbacks* result)
    {
        if (Interlocked.Exchange(ref _opened, 1) != 0) return -13;
        *result = new Callbacks { Read = &Read, Seek = &Seek, Size = &Size, Close = &Close };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Close(nint cookie) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Size(nint cookie) => _size;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Seek(nint cookie, long position) =>
        position < 0 || position > _size ? -1 : _position = position;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Read(nint cookie, byte* destination, ulong requested)
    {
        try
        {
            if (_position >= _size || requested == 0) return 0;
            if (_position < _start || _position - _start >= _length)
            {
                Output.Write(_position);
                Output.Flush();
                _start = Input.ReadInt64();
                _length = Input.ReadInt32();
                if (_length <= 0 || _length > Block.Length || _start < 0 || _start > _position ||
                    _position - _start >= _length || _start > _size - _length) return -1;
                Input.BaseStream.ReadExactly(Block.AsSpan(0, _length));
            }

            var index = (int)(_position - _start);
            var count = (int)Math.Min(requested, (ulong)(_length - index));
            Block.AsSpan(index, count).CopyTo(new Span<byte>(destination, count));
            _position += count;
            return count;
        }
        catch (Exception) { return -1; }
    }

    internal static int Run(string format, string size, bool headless = false)
    {
        if (format is not ("mov" or "matroska" or "mpegts") || !long.TryParse(size, out _size) || _size <= 0 ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
        try
        {
            // PR_SET_PDEATHSIG. Closing the app must stop even a paused player.
            if (prctl(1, 9, 0, 0, 0) != 0) return 1;
            var handle = mpv_create();
            if (handle == 0) return 2;
            void Set(string key, string value)
            {
                if (mpv_set_option_string(handle, key, value) < 0) throw new InvalidOperationException();
            }

            foreach (var key in new[] { "config", "load-scripts", "ytdl", "autoload-files", "access-references",
                         "ordered-chapters", "cache-on-disk", "resume-playback", "input-terminal", "terminal" })
                Set(key, "no");
            Set("demuxer", "lavf");
            Set("demuxer-lavf-format", format);
            Set("demuxer-lavf-o", "protocol_whitelist=none");
            Set("demuxer-max-bytes", "32MiB");
            Set("demuxer-max-back-bytes", "8MiB");
            Set("title", "DA Drive");
            Set("input-default-bindings", "yes");
            Set("input-vo-keyboard", "yes");
            Set("osc", headless ? "no" : "yes");
            if (headless)
            {
                Set("vo", "null");
                Set("ao", "null");
            }

            if (mpv_initialize(handle) < 0 || mpv_stream_cb_add_ro(handle, "dadrive", 0, &Open) < 0 ||
                mpv_command_string(handle, "loadfile dadrive://video") < 0) return 1;
            // Exit the helper directly. There is no decoder shutdown wait on the desktop process.
            while (true)
            {
                var message = mpv_wait_event(handle, 1);
                if (message->Id == 1) return 0; // shutdown
                if (message->Id == 7) return message->Data != null && *message->Data == 4 ? 1 : 0; // end-file, error
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return 2;
        }
    }
}
