// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using System.Text;

namespace DADrive.Encryption;

/// <summary>What <see cref="FolderRecovery.OpenAsync"/> did.</summary>
/// <param name="Files">How many files were written, whole.</param>
/// <param name="Folders">How many folders were made.</param>
/// <param name="NotOpened">What was left out, and why: items not made by DA Drive for this folder, or changed since.</param>
public sealed record RecoveredFolder(int Files, int Folders, IReadOnlyList<NotOpenedItem> NotOpened);

/// <param name="Name">The item's path: in plain where its name opened, as it is in the download where it did not.</param>
public sealed record NotOpenedItem(string Name, string Why);

/// <summary>The download cannot be opened at all; the message says why, in words for the user.</summary>
public sealed class FolderRecoveryException(string message) : Exception(message);

/// <summary>
/// Opens an encrypted folder downloaded from Proton Drive, without any sync: given the DA Drive code and the download
/// (the zip Proton's web app gives, or that zip unpacked), writes the plain files and folders to a new folder. This is
/// what <c>dadrive decrypt</c> runs. A user's files must stay within reach with the code alone, whatever becomes of the
/// computers that synced them.
/// </summary>
/// <remarks>
/// <para>
/// Nothing in the download decides where anything is written: every path in the output is made of names that
/// decrypted, which have no separator in them and are never "." or "..". An item whose name does not decrypt, or whose
/// content does not open to its end, is left out and reported; a file is given its name only once it has opened whole.
/// </para>
/// <para>
/// The zip is read as it is: an encrypted name in the denser form is longer than a file system holds, so such a
/// folder cannot be unpacked first.
/// </para>
/// </remarks>
public static class FolderRecovery
{
    /// <param name="download">The zip file, or a folder, holding the encrypted folder.</param>
    /// <param name="output">A folder that does not exist yet.</param>
    /// <param name="header">The folder's header from a recovery sheet, for a download that has none; null to use the download's own.</param>
    /// <exception cref="FolderRecoveryException">The download cannot be opened: no header, another code's folder, an output folder already there.</exception>
    public static async Task<RecoveredFolder> OpenAsync(string download, string output, DADriveCode code, byte[]? header, CancellationToken cancellationToken)
    {
        if (Path.Exists(output))
        {
            throw new FolderRecoveryException($"{output} is already there: give a folder that does not exist yet.");
        }

        using var source = OpenSource(download);
        var entries = source.Entries;

        // The encrypted folder is the one holding the header file. With a header from the recovery sheet and none in the
        // download, it is the download itself, or the one folder at its top (when that folder's name is not itself a
        // name of the encrypted folder's).
        var headerEntry = entries.Where(e => !e.IsFolder && e.Parts[^1] == FolderHeader.FileName).MinBy(e => e.Parts.Length);
        if (header is null)
        {
            if (headerEntry is null)
            {
                throw new FolderRecoveryException($"There is no {FolderHeader.FileName} file in the download. Give the folder's header from your recovery sheet.");
            }

            header = await ReadHeaderAsync(source, headerEntry, cancellationToken).ConfigureAwait(false);
        }

        FolderKey key;
        try
        {
            key = FolderHeader.Open(code, header);
        }
        catch (FolderHeaderException ex)
        {
            throw new FolderRecoveryException(ex.Message);
        }

        using var names = new NameCipher(key);
        string[] top;
        if (headerEntry is not null)
        {
            top = headerEntry.Parts[..^1];
        }
        else
        {
            var tops = entries.Select(e => e.Parts[0]).Distinct(StringComparer.Ordinal).ToList();
            var oneFolder = tops.Count == 1 && entries.All(e => e.Parts.Length > 1 || e.IsFolder);
            top = oneFolder && !names.TryDecrypt(tops[0], out _) ? [tops[0]] : [];
        }

        // Private to the user: what is written here is what the encryption was for.
        Directory.CreateDirectory(output, UnixFileMode.UserRead | UserWriteExecute);

        // Each encrypted name met, by its path in the download, and what it decrypted to (null: it did not).
        var plainNames = new Dictionary<string, string?>(StringComparer.Ordinal);
        var notOpened = new List<NotOpenedItem>();
        var files = 0;
        var folders = 0;
        foreach (var entry in entries.OrderBy(e => e.Parts.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Parts.Length <= top.Length || !entry.Parts.AsSpan(0, top.Length).SequenceEqual(top))
            {
                continue;
            }

            var inside = entry.Parts[top.Length..];
            if (inside is [FolderHeader.FileName] && !entry.IsFolder)
            {
                continue;
            }

            // Every part of the path is decrypted before anything is made for it.
            var plain = Decrypt(inside);
            var shown = Printable(string.Join('/', inside.Select((part, i) => plain[i] ?? part)));
            try
            {
                var failed = Array.IndexOf(plain, null);
                if (failed >= 0)
                {
                    throw new NotOpened(failed == plain.Length - 1
                        ? "its name is not one DA Drive encrypted for this folder"
                        : "it is in a folder whose name is not one DA Drive encrypted for this folder");
                }

                var target = output;
                for (var i = 0; i < plain.Length; i++)
                {
                    target = Path.Combine(target, plain[i]!);
                    if ((i < plain.Length - 1 || entry.IsFolder) && !Directory.Exists(target))
                    {
                        Directory.CreateDirectory(target);
                        folders++;
                    }
                }

                if (entry.IsFolder)
                {
                    continue;
                }

                if (entry.Link)
                {
                    throw new NotOpened("a link, which no encrypted folder holds");
                }

                if (!ContentFormat.TryPlainSize(entry.Length, out _))
                {
                    throw new NotOpened("not a file DA Drive encrypted: no encrypted file has its size");
                }

                await WriteAsync(source, entry, key, target, cancellationToken).ConfigureAwait(false);
                files++;
            }
            catch (NotOpened problem)
            {
                notOpened.Add(new NotOpenedItem(shown, problem.Message));
            }
            catch (ContentNotOpenedException)
            {
                notOpened.Add(new NotOpenedItem(shown, "its content was changed or cut short, or was not encrypted by DA Drive for this folder"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                notOpened.Add(new NotOpenedItem(shown, $"could not be read or written ({ex.GetType().Name})"));
            }
        }

        return new RecoveredFolder(files, folders, notOpened);

        // The plain name of each part of a path, null for a part that is not a name of this folder's. A link is no folder.
        string?[] Decrypt(string[] parts)
        {
            var plain = new string?[parts.Length];
            var seen = string.Empty;
            for (var i = 0; i < parts.Length; i++)
            {
                seen = i == 0 ? parts[i] : seen + "/" + parts[i];
                if (!plainNames.TryGetValue(seen, out var name))
                {
                    name = names.TryDecrypt(parts[i], out var decrypted) ? decrypted : null;
                    plainNames[seen] = name;
                }

                plain[i] = name;
            }

            return plain;
        }
    }

    private const UnixFileMode UserWriteExecute = UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static async Task<byte[]> ReadHeaderAsync(Source source, Entry entry, CancellationToken cancellationToken)
    {
        var header = new byte[FolderHeader.Size + 1];
        await using var stream = source.Open(entry);
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);

        return header[..read];
    }

    /// <summary>
    /// Decrypts one file. It is written under another name until it has opened to its end, so that a file cut short is
    /// never left looking whole. (A short name of its own: the file's may already be as long as a name can be.)
    /// </summary>
    private static async Task WriteAsync(Source source, Entry entry, FolderKey key, string target, CancellationToken cancellationToken)
    {
        if (Path.Exists(target))
        {
            throw new NotOpened("another item of the download has the same name");
        }

        var partial = Path.Combine(Path.GetDirectoryName(target)!, $".dadrive-partial-{Environment.ProcessId}");
        try
        {
            await using (var encrypted = source.Open(entry))
            await using (var plain = new DecryptingReadStream(encrypted, key, entry.Length, leaveOpen: true))
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await plain.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            }

            File.Move(partial, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(partial))
            {
                File.Delete(partial);
            }
        }
    }

    private static Source OpenSource(string download)
    {
        try
        {
            if (Directory.Exists(download))
            {
                return new FolderSource(download);
            }

            if (File.Exists(download))
            {
                return new ZipSource(download);
            }
        }
        catch (InvalidDataException)
        {
            throw new FolderRecoveryException($"{download} is not a zip file.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FolderRecoveryException($"{download} could not be read ({ex.GetType().Name}).");
        }

        throw new FolderRecoveryException($"{download} is neither a zip file nor a folder.");
    }

    /// <summary>A name from the download, for a message: nothing in it that could act on a terminal.</summary>
    private static string Printable(string name) =>
        string.Create(name.Length, name, static (text, source) =>
        {
            for (var i = 0; i < text.Length; i++)
            {
                text[i] = char.IsControl(source[i]) ? '?' : source[i];
            }
        });

    private sealed class NotOpened(string why) : Exception(why);

    private sealed record Entry(string[] Parts, bool IsFolder, long Length, object Handle, bool Link = false);

    private abstract class Source : IDisposable
    {
        public List<Entry> Entries { get; } = [];

        public abstract Stream Open(Entry entry);

        public virtual void Dispose()
        {
        }
    }

    /// <summary>The zip as Proton's web app gives it.</summary>
    private sealed class ZipSource : Source
    {
        private readonly ZipArchive _zip;

        public ZipSource(string path)
        {
            // Names without the zip's own "this is UTF-8" mark are read as UTF-8 all the same: that is what they are.
            _zip = new ZipArchive(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
            foreach (var entry in _zip.Entries)
            {
                var parts = entry.FullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    Entries.Add(new Entry(parts, entry.FullName.EndsWith('/'), entry.Length, entry));
                }
            }
        }

        public override Stream Open(Entry entry) => ((ZipArchiveEntry)entry.Handle).Open();

        public override void Dispose() => _zip.Dispose();
    }

    /// <summary>The zip unpacked. Links in it are not followed: an encrypted folder holds none.</summary>
    private sealed class FolderSource : Source
    {
        public FolderSource(string path)
        {
            var root = new DirectoryInfo(path);
            var pending = new Stack<(DirectoryInfo Folder, string[] Parts)>([(root, [])]);
            while (pending.TryPop(out var current))
            {
                foreach (var item in current.Folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, ReturnSpecialDirectories = false }))
                {
                    string[] parts = [.. current.Parts, item.Name];
                    if (item.LinkTarget is not null)
                    {
                        Entries.Add(new Entry(parts, false, 0, item, Link: true));
                    }
                    else if (item is DirectoryInfo folder)
                    {
                        Entries.Add(new Entry(parts, true, 0, item));
                        pending.Push((folder, parts));
                    }
                    else if (item is FileInfo file)
                    {
                        Entries.Add(new Entry(parts, false, file.Length, item));
                    }
                }
            }
        }

        public override Stream Open(Entry entry) =>
            new FileStream(((FileInfo)entry.Handle).FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
}
