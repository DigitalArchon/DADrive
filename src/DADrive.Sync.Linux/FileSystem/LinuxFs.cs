// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>An open file descriptor, closed when disposed.</summary>
internal sealed class SafeFd : SafeHandle
{
    public SafeFd(int fd)
        : base(-1, ownsHandle: true)
    {
        SetHandle(fd);
    }

    public override bool IsInvalid => handle == -1;

    public int Value => (int)handle;

    protected override bool ReleaseHandle()
    {
        return Libc.Close((int)handle) == 0;
    }
}

/// <summary>A failed Linux call, carrying its error number and never a path.</summary>
internal sealed class LinuxIoException : IOException
{
    public LinuxIoException(int errno, string operation)
        : base($"{operation} failed with error {errno}")
    {
        Errno = errno;
    }

    public int Errno { get; }
}

internal enum NodeKind
{
    /// <summary>Something that is never synced: symbolic link, socket, pipe, device.</summary>
    Other,
    File,
    Directory,
}

/// <summary>What one look at a file or folder found.</summary>
/// <param name="Id">The file ID (see <see cref="FileId"/>); zero when <paramref name="Kind"/> is <see cref="NodeKind.Other"/>.</param>
/// <param name="Device">The device number, which differs across mount points and btrfs subvolumes.</param>
/// <param name="Placeholder">
/// In a folder with files on demand, how the item stands (see <see cref="OnDemand.OnDemandView"/>): whether its content is
/// here, and whether it is in sync. <see cref="PlaceholderState.NoStates"/> everywhere else.
/// </param>
/// <param name="Marks">In a folder with files on demand, "keep on this computer" and "free up space", as the engine's attributes.</param>
internal readonly record struct NodeStat(
    long Id,
    NodeKind Kind,
    long Size,
    DateTime LastWriteTimeUtc,
    ulong Device,
    uint Mode,
    uint LinkCount,
    bool MountRoot = false,
    PlaceholderState Placeholder = PlaceholderState.NoStates,
    FileAttributes Marks = 0);

/// <summary>
/// Thin, exact wrappers over the Linux file calls. Every lookup is relative to an open directory
/// and never follows a symbolic link in the final component.
/// </summary>
internal static unsafe class LinuxFs
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Opens a handle on whatever is at <paramref name="path"/> without opening it for reading or writing,
    /// so it works on anything and has no side effects. A symbolic link is opened itself, not followed.
    /// </summary>
    public static SafeFd OpenPath(int dirFd, string path)
    {
        return Open(dirFd, path, Libc.O_PATH | Libc.O_NOFOLLOW, "open");
    }

    /// <summary>Opens a directory for listing. Fails with ENOTDIR on anything else, ELOOP on a symbolic link.</summary>
    public static SafeFd OpenDirectory(int dirFd, string path)
    {
        return Open(dirFd, path, Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
    }

    /// <summary>
    /// Opens a handle on the folder at <paramref name="path"/>, which must be <paramref name="root"/> or inside it,
    /// going down from the root one folder at a time and never through a symbolic link. A link left in place of a
    /// folder on the way (to somewhere else on the disk, or to that very folder moved elsewhere) fails the open, so
    /// nothing done through the handle can land outside the root.
    /// </summary>
    /// <exception cref="LinuxIoException">Not inside the root (<see cref="Libc.EINVAL"/>), a link on the way, or not there.</exception>
    public static SafeFd OpenDirectoryBelow(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        var folder = Path.TrimEndingDirectorySeparator(path);
        string below;
        if (folder == root)
        {
            below = string.Empty;
        }
        else if (folder.Length > root.Length + 1 && folder.StartsWith(root, StringComparison.Ordinal) && folder[root.Length] == '/')
        {
            below = folder[(root.Length + 1)..];
        }
        else
        {
            throw new LinuxIoException(Libc.EINVAL, "open");
        }

        var top = Open(Libc.AT_FDCWD, root, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
        if (below.Length == 0)
        {
            return top;
        }

        using (top)
        {
            return OpenDirectoryBelow(top, below.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    /// <summary>
    /// Opens a handle on a folder below one that is open, by the names on the way down, never through a symbolic link:
    /// whatever has happened to the open folder's own path since, this goes down from that very folder. That one may be
    /// closed meanwhile, by whoever let go of this: it is held until this is done with it.
    /// </summary>
    /// <exception cref="LinuxIoException">A link on the way, a name that is none (<see cref="Libc.EINVAL"/>), not there, or the open folder is closed (<see cref="Libc.EBADF"/>).</exception>
    public static SafeFd OpenDirectoryBelow(SafeFd root, IEnumerable<string> names)
    {
        const int step = Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW;
        SafeFd? current = null;
        var held = false;
        try
        {
            // Not whatever has that descriptor's number by now.
            root.DangerousAddRef(ref held);
            foreach (var name in names)
            {
                if (name is "" or "." or ".." || name.Contains('/', StringComparison.Ordinal))
                {
                    throw new LinuxIoException(Libc.EINVAL, "open");
                }

                var next = Open((current ?? root).Value, name, step, "open");
                current?.Dispose();
                current = next;
            }

            return current ?? Open(root.Value, ".", step, "open");
        }
        catch (ObjectDisposedException) when (!held)
        {
            throw new LinuxIoException(Libc.EBADF, "open");
        }
        catch
        {
            current?.Dispose();
            throw;
        }
        finally
        {
            if (held)
            {
                root.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Opens the file <paramref name="name"/> of an open folder for reading; null if it is not a regular file. A link is
    /// not followed, and a pipe or a device not opened (that could wait for good, or do something): what is there is
    /// looked at first, without opening it, and it is that very file that is then opened, whatever has its name by then.
    /// </summary>
    public static SafeFileHandle? OpenFileIn(SafeFd folder, string name)
    {
        using var there = OpenPath(folder.Value, name);
        GC.KeepAlive(folder);
        if ((StatRaw(there).Mode & Libc.S_IFMT) != Libc.S_IFREG)
        {
            return null;
        }

        using var opened = Open(Libc.AT_FDCWD, string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{there.Value}"), Libc.O_RDONLY, "open");
        var file = new SafeFileHandle(opened.Value, ownsHandle: true);
        opened.SetHandleAsInvalid();

        return file;
    }

    public static SafeFd Open(int dirFd, string path, int flags, string operation, uint mode = 0)
    {
        while (true)
        {
            var fd = Libc.OpenAt(dirFd, path, flags | Libc.O_CLOEXEC | Libc.O_NOCTTY, mode);
            if (fd >= 0)
            {
                return new SafeFd(fd);
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno != Libc.EINTR)
            {
                throw new LinuxIoException(errno, operation);
            }
        }
    }

    /// <summary>Reads type, size, times and file ID of the object an open descriptor refers to.</summary>
    internal static string? ThumbnailIdentity(int fd)
    {
        Libc.StatxBuffer stat;
        byte empty = 0;
        if (Libc.Statx(fd, &empty, Libc.AT_EMPTY_PATH, Libc.STATX_BASIC_STATS, &stat) != 0 ||
            (stat.Mode & 0xF000) != 0x8000) return null;
        return FormattableString.Invariant($"{stat.DeviceMajor}:{stat.DeviceMinor}:{stat.Inode}");
    }

    public static NodeStat Describe(SafeFd fd)
    {
        return Describe(fd.Value);
    }

    /// <param name="idOnlyOnDevice">
    /// If given, the file ID is read only when the object is on this device; elsewhere it is left 0. Other file systems
    /// (FUSE, NFS, CIFS) may give no usable ID, and what is on them is not synced anyway.
    /// </param>
    public static NodeStat Describe(int fd, ulong? idOnlyOnDevice = null)
    {
        Libc.StatxBuffer buffer;
        var emptyPath = stackalloc byte[1];
        if (Libc.Statx(fd, emptyPath, Libc.AT_EMPTY_PATH | Libc.AT_SYMLINK_NOFOLLOW | Libc.AT_NO_AUTOMOUNT, Libc.STATX_BASIC_STATS, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "statx");
        }

        var kind = (buffer.Mode & Libc.S_IFMT) switch
        {
            Libc.S_IFREG => NodeKind.File,
            Libc.S_IFDIR => NodeKind.Directory,
            _ => NodeKind.Other,
        };

        var device = ((ulong)buffer.DeviceMajor << 32) | buffer.DeviceMinor;
        long id = 0;
        if (kind != NodeKind.Other && (idOnlyOnDevice is null || idOnlyOnDevice == device) && !TryGetId(fd, out id, out var errno))
        {
            throw new LinuxIoException(errno, "name_to_handle_at");
        }

        return new NodeStat(
            id,
            kind,
            kind == NodeKind.File ? (long)buffer.Size : 0,
            ToDateTime(buffer.ModificationTimeSeconds, buffer.ModificationTimeNanoseconds),
            device,
            buffer.Mode,
            buffer.LinkCount,
            // The top of a mount, a bind mount of a folder on the same file system included: it has the same device
            // number as what holds it, and only this says it is somewhere else (Linux 5.8 and later).
            (buffer.AttributesMask & Libc.STATX_ATTR_MOUNT_ROOT) != 0 && (buffer.Attributes & Libc.STATX_ATTR_MOUNT_ROOT) != 0);
    }

    /// <summary>
    /// When the object an open descriptor refers to last changed in any way (its status change time, ctime): its content,
    /// size, times, mode, links or extended attributes. Unlike the modification time, no program can set it back.
    /// </summary>
    public static (long Seconds, uint Nanoseconds) ChangeTime(int fd)
    {
        Libc.StatxBuffer buffer;
        var emptyPath = stackalloc byte[1];
        if (Libc.Statx(fd, emptyPath, Libc.AT_EMPTY_PATH | Libc.AT_SYMLINK_NOFOLLOW | Libc.AT_NO_AUTOMOUNT, Libc.STATX_BASIC_STATS, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "statx");
        }

        return (buffer.StatusChangeTimeSeconds, buffer.StatusChangeTimeNanoseconds);
    }

    /// <summary>The status change time of the entry <paramref name="name"/> of an open directory (see <see cref="ChangeTime(int)"/>); false if it is not there.</summary>
    public static bool TryChangeTimeAt(int dirFd, string name, out (long Seconds, uint Nanoseconds) changed)
    {
        SafeFd fd;
        try
        {
            fd = OpenPath(dirFd, name);
        }
        catch (LinuxIoException ex) when (ex.Errno is Libc.ENOENT or Libc.ENOTDIR)
        {
            changed = default;
            return false;
        }

        using (fd)
        {
            changed = ChangeTime(fd.Value);
            return true;
        }
    }

    /// <summary>
    /// Whether the folder <paramref name="name"/> in an open directory can be listed. False when that is refused (no
    /// permission, as for lost+found at the top of a disk, or a folder of another user's); other errors are thrown.
    /// </summary>
    public static bool CanList(int dirFd, string name)
    {
        var fd = Libc.OpenAt(dirFd, name, Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0);
        if (fd >= 0)
        {
            Libc.Close(fd);

            return true;
        }

        var errno = Marshal.GetLastPInvokeError();

        return errno is Libc.EACCES or Libc.EPERM ? false : throw new LinuxIoException(errno, "open");
    }

    /// <summary>
    /// When the file's status last changed (its content, size, time, mode or name): a time no program can set, unlike
    /// the modification time a copy gives back. Null if the kernel does not say.
    /// </summary>
    public static DateTime? StatusChangedUtc(SafeFd fd)
    {
        Libc.StatxBuffer buffer;
        var emptyPath = stackalloc byte[1];
        if (Libc.Statx(fd.Value, emptyPath, Libc.AT_EMPTY_PATH | Libc.AT_SYMLINK_NOFOLLOW | Libc.AT_NO_AUTOMOUNT, Libc.STATX_BASIC_STATS, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "statx");
        }

        return (buffer.Mask & Libc.STATX_CTIME) == 0
            ? null
            : DateTime.UnixEpoch.AddTicks(buffer.StatusChangeTimeSeconds * TimeSpan.TicksPerSecond + buffer.StatusChangeTimeNanoseconds / 100);
    }

    /// <summary>Whether an open folder is the root of a mount; null if the kernel does not say (before Linux 5.8).</summary>
    public static bool? IsMountRoot(SafeFd fd)
    {
        Libc.StatxBuffer buffer;
        var emptyPath = stackalloc byte[1];
        if (Libc.Statx(fd.Value, emptyPath, Libc.AT_EMPTY_PATH | Libc.AT_SYMLINK_NOFOLLOW | Libc.AT_NO_AUTOMOUNT, Libc.STATX_BASIC_STATS, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "statx");
        }

        return (buffer.AttributesMask & Libc.STATX_ATTR_MOUNT_ROOT) == 0 ? null : (buffer.Attributes & Libc.STATX_ATTR_MOUNT_ROOT) != 0;
    }

    /// <summary>
    /// Device, inode number and mode of an open descriptor, without a file ID. Unlike <see cref="Describe(SafeFd)"/>
    /// this works on every file system, so it is what is used when walking up towards the root.
    /// </summary>
    public static (ulong Device, ulong Inode, uint Mode, uint Owner) StatRaw(SafeFd fd) => StatRaw(fd.Value);

    /// <summary>As <see cref="StatRaw(SafeFd)"/>, of a descriptor someone else holds.</summary>
    public static (ulong Device, ulong Inode, uint Mode, uint Owner) StatRaw(int fd)
    {
        Libc.StatxBuffer buffer;
        var emptyPath = stackalloc byte[1];
        if (Libc.Statx(fd, emptyPath, Libc.AT_EMPTY_PATH | Libc.AT_SYMLINK_NOFOLLOW | Libc.AT_NO_AUTOMOUNT, Libc.STATX_BASIC_STATS, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "statx");
        }

        return (((ulong)buffer.DeviceMajor << 32) | buffer.DeviceMinor, buffer.Inode, buffer.Mode, buffer.Uid);
    }

    /// <summary>
    /// Describes the entry called <paramref name="name"/> in an open directory. Returns false when there is
    /// no such entry. The handle is opened first and everything is read from it, so the ID and the
    /// other values always belong to the same object.
    /// </summary>
    /// <param name="idOnlyOnDevice">See <see cref="Describe(int, ulong?)"/>.</param>
    public static bool TryDescribeAt(int dirFd, string name, out NodeStat stat, ulong? idOnlyOnDevice = null)
    {
        SafeFd fd;
        try
        {
            fd = OpenPath(dirFd, name);
        }
        catch (LinuxIoException ex) when (ex.Errno is Libc.ENOENT or Libc.ENOTDIR)
        {
            stat = default;
            return false;
        }

        using (fd)
        {
            stat = Describe(fd.Value, idOnlyOnDevice);
            return true;
        }
    }

    /// <summary>Gets the file ID of the object an open descriptor refers to.</summary>
    public static bool TryGetId(int fd, out long id, out int errno)
    {
        const int headerSize = 8;
        var buffer = stackalloc byte[headerSize + Libc.MAX_HANDLE_SZ];
        *(uint*)buffer = Libc.MAX_HANDLE_SZ;
        int mountId;
        var emptyPath = stackalloc byte[1];

        if (Libc.NameToHandleAt(fd, emptyPath, buffer, &mountId, Libc.AT_EMPTY_PATH) != 0)
        {
            errno = Marshal.GetLastPInvokeError();
            id = 0;
            return false;
        }

        var handleBytes = (int)*(uint*)buffer;
        var handleType = *(int*)(buffer + 4);
        if (!FileId.TryFromHandle(handleType, new ReadOnlySpan<byte>(buffer + headerSize, handleBytes), out id))
        {
            errno = Libc.EOPNOTSUPP;
            return false;
        }

        errno = 0;
        return true;
    }

    /// <summary>The ID of the mount an open descriptor was reached through, as /proc/self/mountinfo numbers mounts; null if the kernel does not say (before Linux 5.8).</summary>
    public static ulong? GetMountId(SafeFd fd)
    {
        Libc.StatxBuffer buffer;
        var emptyPath = stackalloc byte[1];
        if (Libc.Statx(fd.Value, emptyPath, Libc.AT_EMPTY_PATH | Libc.AT_SYMLINK_NOFOLLOW | Libc.AT_NO_AUTOMOUNT, Libc.STATX_MNT_ID, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "statx");
        }

        return (buffer.Mask & Libc.STATX_MNT_ID) == 0 ? null : buffer.MountId;
    }

    /// <summary>
    /// What tells the file system an open descriptor is on from any other (its <c>f_fsid</c>): another disk, or the same
    /// disk reformatted, or another btrfs subvolume (a snapshot rolled back to, say), gives another value.
    /// </summary>
    public static ulong GetFileSystemId(SafeFd fd)
    {
        Libc.StatFsBuffer buffer;
        if (Libc.FStatFs(fd.Value, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fstatfs");
        }

        return buffer.FileSystemId;
    }

    /// <summary>The room an unprivileged user may still write on the file system an open descriptor is on, and its whole size, in bytes.</summary>
    public static (long Available, long Whole) GetSpace(SafeFd fd)
    {
        Libc.StatFsBuffer buffer;
        if (Libc.FStatFs(fd.Value, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fstatfs");
        }

        var available = unchecked((long)(buffer.BlocksAvailable * (ulong)buffer.BlockSize));
        var whole = unchecked((long)(buffer.Blocks * (ulong)buffer.BlockSize));

        return (available < 0 ? long.MaxValue : available, whole < 0 ? long.MaxValue : whole);
    }

    /// <summary>The file system type number ("magic") of the file system an open descriptor is on.</summary>
    public static long GetFileSystemType(SafeFd fd, out long availableBytes)
    {
        Libc.StatFsBuffer buffer;
        if (Libc.FStatFs(fd.Value, &buffer) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fstatfs");
        }

        availableBytes = unchecked((long)(buffer.BlocksAvailable * (ulong)buffer.BlockSize));
        if (availableBytes < 0)
        {
            availableBytes = long.MaxValue;
        }

        return buffer.Type & 0xFFFF_FFFF;
    }

    /// <summary>Snapshot the names before a caller changes a directory as it walks it.</summary>
    public static List<string> ReadNames(SafeFd directory, Action? onUnrepresentableName = null, CancellationToken cancellationToken = default)
    {
        var names = new List<string>();
        VisitNames(directory, names.Add, onUnrepresentableName, cancellationToken);

        return names;
    }

    /// <summary>
    /// Visit entries without retaining an entire directory. The caller must not change the directory.
    /// Names that are not valid UTF-8 are reported to <paramref name="onUnrepresentableName"/>.
    /// </summary>
    public static void VisitNames(SafeFd directory, Action<string> visit, Action? onUnrepresentableName, CancellationToken cancellationToken,
        Func<bool>? stop = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // fdopendir takes over the descriptor it is given, so it gets its own.
        var ownFd = Libc.OpenAt(directory.Value, ".", Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_CLOEXEC, 0);
        if (ownFd < 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "open");
        }

        var stream = Libc.FdOpenDir(ownFd);
        if (stream == 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            Libc.Close(ownFd);
            throw new LinuxIoException(errno, "fdopendir");
        }

        try
        {
            const int nameOffset = 19;

            while (stop?.Invoke() != true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Marshal.SetLastPInvokeError(0);
                var entry = Libc.ReadDir(stream);
                if (entry == null)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno != 0)
                    {
                        throw new LinuxIoException(errno, "readdir");
                    }

                    return;
                }

                var nameBytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry + nameOffset);
                if (nameBytes is [(byte)'.'] or [(byte)'.', (byte)'.'])
                {
                    continue;
                }

                string name;
                try
                {
                    name = StrictUtf8.GetString(nameBytes);
                }
                catch (ArgumentException)
                {
                    onUnrepresentableName?.Invoke();

                    continue;
                }

                visit(name);
            }
        }
        finally
        {
            Libc.CloseDir(stream);
        }
    }

    public static string DecodeName(ReadOnlySpan<byte> nameBytes)
    {
        return StrictUtf8.GetString(nameBytes);
    }

    /// <summary>
    /// Converts a file time to the engine's <see cref="DateTime"/>, dropping what is finer than its 100 ns
    /// steps. The same conversion is used everywhere, so two looks at an unchanged file always agree.
    /// </summary>
    public static DateTime ToDateTime(long seconds, uint nanoseconds)
    {
        const long minSeconds = -62_135_596_800;
        const long maxSeconds = 253_402_300_799;
        seconds = Math.Clamp(seconds, minSeconds, maxSeconds);

        return DateTime.UnixEpoch.AddTicks((seconds * TimeSpan.TicksPerSecond) + (nanoseconds / 100));
    }

    public static Libc.Timespec ToTimespec(DateTime utc)
    {
        var ticks = (utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc).Ticks - DateTime.UnixEpoch.Ticks;
        var seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var remainder);
        if (remainder < 0)
        {
            seconds--;
            remainder += TimeSpan.TicksPerSecond;
        }

        return new Libc.Timespec { Seconds = seconds, Nanoseconds = remainder * 100 };
    }
}
