// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DADrive.Encryption;

/// <summary>What <see cref="FolderRecovery.OpenAsync"/> did.</summary>
/// <param name="Files">How many files were written, whole.</param>
/// <param name="Folders">How many folders were made.</param>
/// <param name="NotOpened">What was left out, and why: items not made by DA Drive for this folder, or changed since.</param>
public sealed record RecoveredFolder(int Files, int Folders, IReadOnlyList<NotOpenedItem> NotOpened);

/// <param name="Name">The item's path: in plain where its name opened, as it is in the download where it did not.</param>
public sealed record NotOpenedItem(string Name, string Why);

/// <summary>
/// How much a download is let cost. A download is what a server (or whoever made the zip) says it is: one made to
/// hold millions of entries, or to say of a small file that it unpacks to more than the disk holds, is stopped.
/// </summary>
/// <param name="MostItems">The most files and folders a download may list.</param>
/// <param name="MostBytes">
/// The most the files opened may take in the download, by what the download says of each; null for no more than the
/// download itself takes (what DA Drive encrypted does not shrink, so the files of a real download never add up to
/// more than its own size, and a zip that says otherwise was made to).
/// </param>
public sealed record RecoveryLimits(int MostItems = 1_000_000, long? MostBytes = null)
{
    /// <summary>For a download that really is that large: nothing is counted.</summary>
    public static RecoveryLimits None { get; } = new(int.MaxValue, long.MaxValue);
}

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
public static partial class FolderRecovery
{
    /// <summary>
    /// The deepest an item may sit in the encrypted folder. Far beyond anything a computer syncs (a path there is
    /// 4096 bytes at most); it keeps a download made to be deep from costing more than it is worth.
    /// </summary>
    private const int DeepestPath = 255;

    /// <summary>
    /// What a file that opened is, and what cannot be told, said after every run that wrote something: each name and
    /// each content is one DA Drive encrypted for the folder, but the format does not tie a content to its name, and a
    /// download says nothing of what it lacks.
    /// </summary>
    public const string WhatOpenedMeans =
        "Every name and every content written is one DA Drive encrypted for this folder with your code. "
        + "What this cannot tell: whether each content was the one under that name (whoever made the download could have swapped two files' contents), "
        + "whether a file is its newest version, and whether anything is missing. Check what matters against what you remember.";

    /// <summary>The most header files of a download tried with the code: a real download has one.</summary>
    private const int HeadersTried = 64;

    private const int EEXIST = 17;
    private const int ENOENT = 2;

    /// <param name="download">The zip file, or a folder, holding the encrypted folder.</param>
    /// <param name="output">A folder that does not exist yet, in one that does.</param>
    /// <param name="header">The folder's header from a recovery sheet, for a download that has none; null to use the download's own.</param>
    /// <exception cref="FolderRecoveryException">The download cannot be opened: no header, another code's folder, an output folder already there.</exception>
    /// <param name="limits">How much the download is let cost; the usual limits if not given.</param>
    public static Task<RecoveredFolder> OpenAsync(string download, string output, DADriveCode code, byte[]? header, CancellationToken cancellationToken, RecoveryLimits? limits = null) =>
        OpenFolderAsync(download, output, bytes => FolderHeader.Open(code, bytes, cancellationToken), header, cancellationToken, limits);

    /// <summary>The most passphrase headers of a download stretched with Argon2id (each takes a second or more).</summary>
    internal const int PassphraseHeadersTried = 8;

    public static Task<RecoveredFolder> OpenTypedAsync(string download, string output, string typed, byte[]? header, CancellationToken cancellationToken, RecoveryLimits? limits = null)
    {
        DADriveCode? passphrase = null;
        var stretched = 0;
        var generated = DADriveCode.Parse(typed);
        return OpenFolderAsync(download, output, bytes =>
        {
            var usesPassphrase = FolderHeader.IsHeader(bytes) && FolderHeader.UsesPassphrase(bytes) && typed.Length != 0;
            if (usesPassphrase && ++stretched > PassphraseHeadersTried) throw new FolderHeaderException(FolderHeaderProblem.NotOpened);
            var code = usesPassphrase ? passphrase ??= DADriveCode.FromPassphrase(typed, account: null) : generated;
            if (code is null) throw new FolderHeaderException(FolderHeaderProblem.BadCode);
            return FolderHeader.Open(code, bytes, cancellationToken);
        }, header, cancellationToken, limits);
    }

    private static async Task<RecoveredFolder> OpenFolderAsync(string download, string output, Func<byte[], FolderKey> open, byte[]? header, CancellationToken cancellationToken, RecoveryLimits? limits)
    {
        limits ??= new RecoveryLimits();
        if (string.IsNullOrWhiteSpace(download) || string.IsNullOrWhiteSpace(output))
        {
            throw new FolderRecoveryException("Give the download, and a folder to write the plain files to.");
        }

        if (Path.Exists(output))
        {
            throw new FolderRecoveryException($"{output} is already there: give a folder that does not exist yet.");
        }

        using var source = OpenSource(download, limits.MostItems);
        var entries = source.Entries;
        var mostBytes = limits.MostBytes ?? source.Size;

        // The header: the one given (from the recovery sheet), or else a file of the header's name in the download that
        // this code opens. Each such file is tried, the nearest the top first: a file of that name put above the real
        // folder (or beside it) is passed over, and does not stand in the way of the real one.
        var headerFiles = entries
            .Where(e => e is { IsFolder: false, Link: false, Unreadable: false } && e.Parts[^1] == FolderHeader.FileName)
            .OrderBy(e => e.Parts.Length)
            .Take(HeadersTried)
            .ToList();
        FolderKey? opened = null;
        Entry? headerEntry = null;
        if (header is not null)
        {
            try
            {
                opened = open(header);
            }
            catch (FolderHeaderException ex)
            {
                throw new FolderRecoveryException(ex.Message);
            }
        }
        else
        {
            if (headerFiles.Count == 0)
            {
                throw new FolderRecoveryException($"There is no {FolderHeader.FileName} file in the download. Give the folder's header from your recovery sheet.");
            }

            string? firstProblem = null;
            foreach (var candidate in headerFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    opened = open(await ReadHeaderAsync(source, candidate, cancellationToken).ConfigureAwait(false));
                    headerEntry = candidate;

                    break;
                }
                catch (FolderHeaderException ex)
                {
                    firstProblem ??= ex.Message;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
                {
                    firstProblem ??= $"The download's {FolderHeader.FileName} file could not be read ({ex.GetType().Name}). Give the folder's header from your recovery sheet.";
                }
            }

            if (opened is null)
            {
                throw new FolderRecoveryException(headerFiles.Count == 1
                    ? firstProblem!
                    : $"The download holds {headerFiles.Count} files called {FolderHeader.FileName}, and this code opens none of them. Of the first: {firstProblem}");
            }
        }

        var key = opened;
        using var names = new NameCipher(key);

        // The encrypted folder's top is where the names are its own: the folder whose items' names this key opens. Not
        // where a header file happens to lie: a header (a copy of the real one, even) put somewhere else in the download
        // would otherwise move the top, and nothing would open. Where no name opens at all (an empty folder), it is the
        // folder the header was in, or with a header from the recovery sheet the download itself, or the one folder at
        // its top.
        string[] top;
        if (TopByNames(entries, names) is { } found)
        {
            top = found;
        }
        else if (headerEntry is not null)
        {
            top = headerEntry.Parts[..^1];
        }
        else
        {
            var tops = entries.Select(e => e.Parts[0]).Distinct(StringComparer.Ordinal).ToList();
            var oneFolder = tops.Count == 1 && entries.All(e => e.Parts.Length > 1 || e.IsFolder);
            top = oneFolder ? [tops[0]] : [];
        }

        MakeNew(output);

        var tree = new NameTree(names);
        var notOpened = new List<NotOpenedItem>();
        var files = 0;
        var folders = 0;

        // The folders this run made, by their exact names. The output folder is new, so a folder there that this run did
        // not make is one whose name differs only in case, on a disk that does not tell such names apart (a vfat or exFAT
        // stick): what was in both went into one (sync-failure review of 6 December, item 70; the Drive page's folder
        // download had it fixed as U23 of the third review).
        var madeFolders = new HashSet<string>(StringComparer.Ordinal);
        long written = 0;
        foreach (var entry in entries.OrderBy(e => e.Parts.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var within = entry.Parts.Length >= top.Length && entry.Parts.AsSpan(0, top.Length).SequenceEqual(top);
            if (!within)
            {
                // The folders the encrypted folder is in are no items of it; everything else outside it is said, so
                // that "all opened" is never said of a download only part of which was looked at.
                if (!(entry.IsFolder && entry.Parts.Length < top.Length && top.AsSpan(0, entry.Parts.Length).SequenceEqual(entry.Parts)))
                {
                    notOpened.Add(new NotOpenedItem(Shown(entry.Parts, []), "it is outside the encrypted folder that was opened (the one holding the header file)"));
                }

                continue;
            }

            var inside = entry.Parts[top.Length..];
            if (inside.Length == 0 || (inside is [FolderHeader.FileName] && entry is { IsFolder: false, Link: false }))
            {
                // The folder itself, and the header file at its top (the one that was opened, or one that was not
                // needed because the header was given).
                continue;
            }

            // Every part of the path is decrypted before anything is made for it.
            var plain = inside.Length <= DeepestPath ? tree.Decrypt(inside) : [];
            var shown = Shown(inside, plain);
            try
            {
                if (inside.Length > DeepestPath)
                {
                    throw new NotOpened("it is nested deeper than any folder DA Drive syncs");
                }

                if (plain.Length < inside.Length)
                {
                    throw new NotOpened(plain.Length == inside.Length - 1
                        ? "its name is not one DA Drive encrypted for this folder"
                        : "it is in a folder whose name is not one DA Drive encrypted for this folder");
                }

                if (entry.Unreadable)
                {
                    throw new NotOpened("it could not be read: nothing in it was opened");
                }

                if (entry.Link)
                {
                    throw new NotOpened("a link, which no encrypted folder holds");
                }

                var target = output;
                for (var i = 0; i < plain.Length; i++)
                {
                    target = Path.Combine(target, plain[i]);
                    if ((i < plain.Length - 1 || entry.IsFolder) && !madeFolders.Contains(target))
                    {
                        if (Directory.Exists(target))
                        {
                            throw new NotOpened("a folder of the same name, but for upper and lower case, is there already: the disk it goes to does not tell such names apart");
                        }

                        Directory.CreateDirectory(target);
                        madeFolders.Add(target);
                        folders++;
                    }
                }

                if (entry.IsFolder)
                {
                    continue;
                }

                if (!ContentFormat.TryPlainSize(entry.Length, out _))
                {
                    throw new NotOpened("not a file DA Drive encrypted: no encrypted file has its size");
                }

                if (entry.Length > mostBytes - written)
                {
                    // What DA Drive encrypted does not shrink when zipped: a download that opens to more than it takes
                    // itself was made to. Nothing more of it is written.
                    notOpened.Add(new NotOpenedItem(shown, "it and everything after it were left out: the download says it holds more than it can (more than its own size). If the download really is yours, run this again with --no-limits"));

                    break;
                }

                await WriteAsync(source, entry, key, target, cancellationToken).ConfigureAwait(false);
                written += entry.Length;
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                notOpened.Add(new NotOpenedItem(shown, $"could not be read or written ({ex.GetType().Name})"));
            }
        }

        return new RecoveredFolder(files, folders, notOpened);
    }

    /// <summary>
    /// The folder of the download whose items' names the key opens: for each item, the place of the first part of its
    /// path that is a name of this folder's; the place most items agree on (the one nearest the top if two tie). Null
    /// if no name in the download opens.
    /// </summary>
    private static string[]? TopByNames(List<Entry> entries, NameCipher names)
    {
        var isOurs = new Dictionary<string, bool>(StringComparer.Ordinal);
        var counts = new Dictionary<string, (string[] Top, int Items)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var parts = entry.Parts;
            for (var i = 0; i < parts.Length && i <= DeepestPath; i++)
            {
                var part = parts[i];
                if (part.Length > NameCipher.LongestName)
                {
                    break;
                }

                if (!isOurs.TryGetValue(part, out var ours))
                {
                    isOurs[part] = ours = names.TryDecrypt(part, out _);
                }

                if (ours)
                {
                    var place = string.Join('/', parts.AsSpan(0, i).ToArray());
                    counts[place] = (parts[..i], counts.GetValueOrDefault(place).Items + 1);

                    break;
                }
            }
        }

        return counts.Count == 0 ? null : counts.Values.OrderByDescending(c => c.Items).ThenBy(c => c.Top.Length).First().Top;
    }

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Makes the output folder, private to the user (what is written there is what the encryption was for), and only
    /// if nothing is there: a folder that someone else put there in the meantime is never written into.
    /// </summary>
    private static void MakeNew(string output)
    {
        if (MakeDirectory(Path.GetFullPath(output), (uint)Private) == 0)
        {
            return;
        }

        throw new FolderRecoveryException(Marshal.GetLastPInvokeError() switch
        {
            EEXIST => $"{output} is already there: give a folder that does not exist yet.",
            ENOENT => $"{output} cannot be made: the folder it would be in does not exist.",
            var error => $"{output} cannot be made (error {error}).",
        });
    }

    [LibraryImport("libc", EntryPoint = "mkdir", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MakeDirectory(string path, uint mode);

    private const int O_NONBLOCK = 0x800;
    private const int O_NOFOLLOW = 0x20000;
    private const int O_CLOEXEC = 0x80000;
    private const int F_GETFL = 3;
    private const int F_SETFL = 4;
    private const uint S_IFMT = 0xF000;
    private const uint S_IFREG = 0x8000;

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenFile(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int command, int argument);

    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int Fstat(int fd, [Out] byte[] stat);

    [LibraryImport("libc", EntryPoint = "__fxstat", SetLastError = true)]
    private static partial int FstatBefore233(int version, int fd, [Out] byte[] stat);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);

    /// <summary>
    /// Opens a file of an unpacked download for reading, if it is a plain file: not a link, not a pipe or a device. It
    /// is opened without waiting (opening a named pipe for reading otherwise waits for a writer, for ever: review of
    /// rc.12), its type taken from what was opened, and only then is it read as usual.
    /// </summary>
    /// <remarks>Used by the app as well, for a small file of its own that it reads at start.</remarks>
    /// <exception cref="IOException">It is not a plain file, or could not be opened.</exception>
    public static FileStream OpenRegularFile(string path)
    {
        var fd = OpenFile(path, O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
        if (fd < 0)
        {
            throw new IOException($"It could not be opened (error {Marshal.GetLastPInvokeError()}).");
        }

        try
        {
            // struct stat on x86-64 Linux: st_mode is the 32 bits at byte 24. fstat is in glibc from 2.33; __fxstat before.
            var stat = new byte[256];
            int answered;
            try
            {
                answered = Fstat(fd, stat);
            }
            catch (EntryPointNotFoundException)
            {
                answered = FstatBefore233(1, fd, stat);
            }

            if (answered != 0 || (BitConverter.ToUInt32(stat, 24) & S_IFMT) != S_IFREG)
            {
                throw new IOException("It is not a plain file: an encrypted folder holds nothing else.");
            }

            var flags = Fcntl(fd, F_GETFL, 0);
            if (flags < 0 || Fcntl(fd, F_SETFL, flags & ~O_NONBLOCK) < 0)
            {
                throw new IOException("It could not be made ready to read.");
            }

            var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, ownsHandle: true);
            fd = -1;

            return new FileStream(handle, FileAccess.Read);
        }
        finally
        {
            if (fd >= 0)
            {
                Close(fd);
            }
        }
    }

    /// <summary>The most a zip's list of entries may take, unless the user says there is no limit.</summary>
    private const long MostDirectoryBytes = 256L * 1024 * 1024;

    /// <summary>
    /// How many entries a zip says it holds, and how large its list of them is, read from its end before the list is:
    /// ZipArchive reads the whole list at once, and one made to hold millions of entries used up the memory before the
    /// limit on them was asked (review of rc.12). ZIP64's larger fields are read where the zip has them.
    /// </summary>
    internal static (ulong Entries, ulong Size) ZipDirectorySize(FileStream file)
    {
        var tailLength = (int)Math.Min(file.Length, 65557);
        var tail = new byte[tailLength];
        file.Seek(-tailLength, SeekOrigin.End);
        file.ReadExactly(tail);
        var at = tail.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        if (at < 0 || tailLength - at < 22)
        {
            throw new InvalidDataException("This is not a zip file: it has no end of its list of entries.");
        }

        ulong entries = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(at + 10));
        ulong size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 12));
        if (entries == 0xFFFF || size == 0xFFFFFFFF)
        {
            var locator = tail.AsSpan(0, at).LastIndexOf("PK\u0006\u0007"u8);
            if (locator < 0)
            {
                throw new InvalidDataException("This zip says it is a ZIP64 one, and is not.");
            }

            var record = new byte[56];
            file.Seek((long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(locator + 8)), SeekOrigin.Begin);
            file.ReadExactly(record);
            if (!record.AsSpan(0, 4).SequenceEqual("PK\u0006\u0006"u8))
            {
                throw new InvalidDataException("This zip says it is a ZIP64 one, and is not.");
            }

            entries = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(32));
            size = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(40));
        }

        file.Seek(0, SeekOrigin.Begin);

        return (entries, size);
    }

    private static async Task<byte[]> ReadHeaderAsync(Source source, Entry entry, CancellationToken cancellationToken)
    {
        var header = new byte[FolderHeader.MaxSize + 1];
        await using var stream = source.Open(entry);
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);

        return header[..read];
    }

    /// <summary>
    /// Decrypts one file. It is written under another name until it has opened to its end and is on the disk, so that
    /// a file cut short is never left looking whole. (A short name of its own: the file's may already be as long as a
    /// name can be.)
    /// </summary>
    private static async Task WriteAsync(Source source, Entry entry, FolderKey key, string target, CancellationToken cancellationToken)
    {
        if (Path.Exists(target))
        {
            throw new NotOpened("another item of the download has the same name");
        }

        var partial = Path.Combine(Path.GetDirectoryName(target)!, $".dadrive-partial-{Environment.ProcessId}");
        var made = false;
        try
        {
            await using (var encrypted = source.Open(entry))
            await using (var plain = new DecryptingReadStream(encrypted, key, entry.Length, leaveOpen: true))
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                made = true;
                await plain.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            File.Move(partial, target, overwrite: false);
            made = false;
        }
        finally
        {
            // Only what this call made: a file of that very name in the download is another matter.
            if (made)
            {
                File.Delete(partial);
            }
        }
    }

    private static Source OpenSource(string download, int mostItems)
    {
        try
        {
            if (Directory.Exists(download))
            {
                return new FolderSource(download, mostItems);
            }

            if (File.Exists(download))
            {
                return new ZipSource(download, mostItems);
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

    /// <summary>An item's path for a message: in plain as far as its names opened, as the download has it from there on.</summary>
    private static string Shown(string[] parts, string[] plain) =>
        Printable(string.Join('/', parts.Select((part, i) => i < plain.Length ? plain[i] : part)));

    /// <summary>
    /// A name from the download, for a message: nothing in it that could act on a terminal or change how the line
    /// reads (control and formatting characters), and no longer than a line or two.
    /// </summary>
    private static string Printable(string name)
    {
        const int longest = 300;
        var text = name.Length <= longest ? name : string.Concat(name.AsSpan(0, longest), "…");

        return string.Create(text.Length, text, static (shown, source) =>
        {
            for (var i = 0; i < shown.Length; i++)
            {
                shown[i] = char.GetUnicodeCategory(source[i]) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    ? '?'
                    : source[i];
            }
        });
    }

    private sealed class NotOpened(string why) : Exception(why);

    /// <param name="Unreadable">A folder of an unpacked download that could not be listed.</param>
    private sealed record Entry(string[] Parts, bool IsFolder, long Length, object? Handle, bool Link = false, bool Unreadable = false);

    /// <summary>
    /// The encrypted names met, each once, by the folder they are in: so that a download with many items, or one made to
    /// be deep, costs memory by its number of names and not by the length of its paths.
    /// </summary>
    private sealed class NameTree(NameCipher names)
    {
        private readonly Dictionary<(int Folder, string Name), int> _ids = [];
        private readonly List<string?> _plain = [null];

        /// <summary>The plain names of the path's parts, up to (not including) the first that is not a name of this folder's.</summary>
        public string[] Decrypt(string[] parts)
        {
            var plain = new List<string>(parts.Length);
            var folder = 0;
            foreach (var part in parts)
            {
                // Longer than any encrypted name: not looked up, and not kept.
                if (part.Length > NameCipher.LongestName)
                {
                    break;
                }

                if (!_ids.TryGetValue((folder, part), out var id))
                {
                    id = _plain.Count;
                    _plain.Add(names.TryDecrypt(part, out var name) ? name : null);
                    _ids[(folder, part)] = id;
                }

                if (_plain[id] is not { } known)
                {
                    break;
                }

                plain.Add(known);
                folder = id;
            }

            return [.. plain];
        }
    }

    private abstract class Source(int mostItems) : IDisposable
    {
        public List<Entry> Entries { get; } = [];

        /// <summary>What the download takes on the disk: no real one opens to more.</summary>
        public long Size { get; protected set; }

        /// <summary>Adds an item of the download, up to the most it is let list.</summary>
        protected void Add(Entry entry)
        {
            if (Entries.Count >= mostItems)
            {
                throw new FolderRecoveryException($"The download lists more than {mostItems:N0} files and folders, which no folder DA Drive syncs comes near. Nothing was opened. If the download really is yours, run this again with --no-limits.");
            }

            Entries.Add(entry);
        }

        public abstract Stream Open(Entry entry);

        public virtual void Dispose()
        {
        }
    }

    /// <summary>The zip as Proton's web app gives it.</summary>
    private sealed class ZipSource : Source
    {
        private readonly ZipArchive _zip;

        public ZipSource(string path, int mostItems)
            : base(mostItems)
        {
            // Names without the zip's own "this is UTF-8" mark are read as UTF-8 all the same: that is what they are.
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Size = file.Length;
            try
            {
                var (entries, size) = ZipDirectorySize(file);
                if (mostItems < int.MaxValue && (entries > (ulong)mostItems || size > MostDirectoryBytes))
                {
                    throw new FolderRecoveryException($"The download lists more than {mostItems:N0} files and folders, which no folder DA Drive syncs comes near. Nothing was opened. If the download really is yours, run this again with --no-limits.");
                }
            }
            catch
            {
                file.Dispose();
                throw;
            }

            _zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
            try
            {
                foreach (var entry in _zip.Entries)
                {
                    var parts = entry.FullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0)
                    {
                        Add(new Entry(parts, entry.FullName.EndsWith('/'), entry.Length, entry));
                    }
                }
            }
            catch
            {
                _zip.Dispose();
                throw;
            }
        }

        public override Stream Open(Entry entry) => ((ZipArchiveEntry)entry.Handle!).Open();

        public override void Dispose() => _zip.Dispose();
    }

    /// <summary>The zip unpacked. Links in it are not followed: an encrypted folder holds none.</summary>
    private sealed class FolderSource : Source
    {
        public FolderSource(string path, int mostItems)
            : base(mostItems)
        {
            var listing = new EnumerationOptions { AttributesToSkip = 0, ReturnSpecialDirectories = false, IgnoreInaccessible = false };
            var pending = new Stack<(DirectoryInfo Folder, string[] Parts)>([(new DirectoryInfo(path), [])]);
            while (pending.TryPop(out var current))
            {
                try
                {
                    foreach (var item in current.Folder.EnumerateFileSystemInfos("*", listing))
                    {
                        string[] parts = [.. current.Parts, item.Name];
                        if (item.LinkTarget is not null)
                        {
                            Add(new Entry(parts, false, 0, null, Link: true));
                        }
                        else if (item is DirectoryInfo folder)
                        {
                            Add(new Entry(parts, true, 0, null));
                            pending.Push((folder, parts));
                        }
                        else if (item is FileInfo file)
                        {
                            Add(new Entry(parts, false, file.Length, file));
                            Size += file.Length;
                        }
                    }
                }
                catch (Exception ex) when (current.Parts.Length > 0 && ex is IOException or UnauthorizedAccessException)
                {
                    // Said, not passed over: a folder that could not be listed is part of the download that was not opened.
                    Add(new Entry(current.Parts, true, 0, null, Unreadable: true));
                }
            }
        }

        public override Stream Open(Entry entry) => OpenRegularFile(((FileInfo)entry.Handle!).FullName);
    }
}
