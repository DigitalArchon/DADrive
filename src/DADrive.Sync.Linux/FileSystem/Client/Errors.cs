// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>Turns Linux error numbers into the error codes the engine decides by.</summary>
internal static class Errors
{
    /// <summary>What the failing call was looking for, which decides how "not there" is reported.</summary>
    public enum Target
    {
        Object,
        ParentDirectory,
    }

    public static FileSystemClientException<long> Map(LinuxIoException exception, long id, Target target = Target.Object)
    {
        var code = exception.Errno switch
        {
            Libc.ENOENT => target == Target.ParentDirectory ? FileSystemErrorCode.DirectoryNotFound : FileSystemErrorCode.PathNotFound,
            Libc.ENOTDIR => FileSystemErrorCode.DirectoryNotFound,

            // A symbolic link where a file or folder was expected. Links are never synced, so to the engine there is nothing there.
            Libc.ELOOP => target == Target.ParentDirectory ? FileSystemErrorCode.DirectoryNotFound : FileSystemErrorCode.PathNotFound,
            Libc.EEXIST or Libc.ENOTEMPTY => FileSystemErrorCode.DuplicateName,
            Libc.EACCES or Libc.EPERM or Libc.EROFS => FileSystemErrorCode.UnauthorizedAccess,
            Libc.ENOSPC or Libc.EDQUOT or Libc.EFBIG => FileSystemErrorCode.FreeSpaceExceeded,
            Libc.ENAMETOOLONG => FileSystemErrorCode.InvalidName,
            Libc.EBUSY or Libc.ETXTBSY => FileSystemErrorCode.SharingViolation,
            Libc.EISDIR => FileSystemErrorCode.MetadataMismatch,
            Libc.ESTALE => FileSystemErrorCode.IdentityMismatch,
            Libc.EIO => FileSystemErrorCode.LocalStorageError,
            _ => FileSystemErrorCode.Unknown,
        };

        // The inner exception names the failed call and the error number, never a path.
        return new FileSystemClientException<long>($"{code}", code, id, exception);
    }

    public static T Mapped<T>(Func<T> action, long id, Target target = Target.Object)
    {
        try
        {
            return action();
        }
        catch (LinuxIoException ex)
        {
            throw Map(ex, id, target);
        }
    }

    public static void Mapped(Action action, long id, Target target = Target.Object)
    {
        try
        {
            action();
        }
        catch (LinuxIoException ex)
        {
            throw Map(ex, id, target);
        }
    }
}

/// <summary>
/// Decides whether a name may be used for a file or folder in a sync folder. Names arrive from the
/// remote side, so this is a safety check as much as a correctness one: a name must never be able to
/// point outside the folder it is meant for.
/// </summary>
internal static class NameValidator
{
    /// <summary>The longest name ext4 and btrfs accept, in bytes of UTF-8.</summary>
    public const int MaxNameBytes = 255;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.AsSpan().ContainsAny('/', '\0'))
        {
            return false;
        }

        try
        {
            return StrictUtf8.GetByteCount(name) <= MaxNameBytes;
        }
        catch (ArgumentException)
        {
            // Unpaired surrogates: not representable on disk.
            return false;
        }
    }

    /// <summary>
    /// A name Proton's engine made up (for a backup) that is too long in bytes, though not in characters, as names in
    /// scripts that take two or three bytes a character can be: cut, at the end of the part before the extension, until
    /// it fits. Any other problem with the name is left for <see cref="ThrowIfInvalid"/>.
    /// </summary>
    public static string ShortenToFit(string name)
    {
        if (IsValid(name) || string.IsNullOrEmpty(name) || name.AsSpan().ContainsAny('/', '\0'))
        {
            return name;
        }

        var extension = Path.GetExtension(name);
        if (extension.Length > 16)
        {
            extension = string.Empty;
        }

        var stem = new System.Globalization.StringInfo(name[..^extension.Length]);
        var keep = stem.LengthInTextElements;
        while (keep > 1 && Encoding.UTF8.GetByteCount(stem.SubstringByTextElements(0, keep) + "…" + extension) > MaxNameBytes)
        {
            keep--;
        }

        return stem.SubstringByTextElements(0, keep) + "…" + extension;
    }

    /// <summary>The longest start of a name, in whole characters, that is at most this many bytes of UTF-8.</summary>
    public static string CutToBytes(string name, int maxBytes)
    {
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(name);
        var length = 0;
        var bytes = 0;
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            bytes += Encoding.UTF8.GetByteCount(element);
            if (bytes > maxBytes)
            {
                break;
            }

            length += element.Length;
        }

        return name[..length];
    }

    public static void ThrowIfInvalid(string? name)
    {
        if (!IsValid(name))
        {
            throw new FileSystemClientException<long>("The name cannot be used on this file system", FileSystemErrorCode.InvalidName, objectId: 0);
        }
    }
}
