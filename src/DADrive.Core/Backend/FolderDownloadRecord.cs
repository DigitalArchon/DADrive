// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Core.Backend;

/// <summary>
/// What a folder download has brought so far, kept in DA Drive's own folder for as long as the download's folder has
/// its working name: what lets a download that did not all arrive be resumed, rather than fetched again from nothing.
/// </summary>
/// <remarks>
/// <para>
/// One file per download's folder, of lines: the first says which download it is (the account, the Drive folder, and
/// the working folder by its path, file ID and file system), and each further one a folder this download made in it,
/// or a file that arrived whole: its path in the folder, the Drive file and version it is, and the SHA-1 and size of
/// what was written. A line is added as each arrives; one lost (the service stopped between the file getting its name
/// and the line) only means that file is fetched again.
/// </para>
/// <para>
/// A working folder is resumed only if it is the one this record was made for (by its file ID and file system): a
/// folder of that name that is not, someone else's or an older download's, is left alone as before. A file in it is
/// kept only if the Drive's file at its place is the same file in the same version, and the file here still has the
/// SHA-1 of what was written.
/// </para>
/// </remarks>
internal sealed class FolderDownloadRecord : IDisposable
{
    private const int Format = 1;

    private sealed record Header(int V, string Account, string Folder, string Working, long Id, ulong Fs);

    /// <summary>A line of the record: a folder made (<see cref="D"/>), or a file that arrived (the rest).</summary>
    /// <param name="P">The file's path in the download's folder.</param>
    /// <param name="L">The Drive file it is.</param>
    /// <param name="R">The version of it on the Drive.</param>
    /// <param name="S">The SHA-1 of what was written (lowercase hex).</param>
    /// <param name="N">How many bytes were written.</param>
    /// <param name="D">A folder this download made, by its path in the download's folder.</param>
    internal sealed record Line(string? P = null, string? L = null, string? R = null, string? S = null, long N = 0, string? D = null, string? Requested = null, string? OldestNote = null);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>
    /// The most characters one line of a record is read to: a path of the longest kind (4,096 bytes), every character
    /// of it written as an escape (six characters), with the IDs and a note beside it, comes to well under half of
    /// this. A longer line is not one DA Drive wrote (a record damaged on the disk, with no line ends left in it):
    /// it is read past and not kept, where it was read whole into memory, however long, before it was looked at
    /// (review of 12 December, finding 7).
    /// </summary>
    internal const int MostLineChars = 64 * 1024;

    /// <summary>
    /// Read a record in blocks. A line stays in the input buffer until the next call. Only a line split across
    /// blocks needs a copy, into one reusable buffer. Skip the rest of an oversized line without growing either.
    /// </summary>
    private sealed class RecordLines(TextReader reader)
    {
        private readonly char[] _block = new char[4096];
        private char[]? _split;
        private int _at;
        private int _end;

        public bool Next(out ReadOnlySpan<char> line, out bool whole)
        {
            line = default;
            whole = true;
            var saved = 0;
            while (true)
            {
                if (_at == _end)
                {
                    _at = 0;
                    _end = reader.Read(_block);
                    if (_end == 0)
                    {
                        line = _split.AsSpan(0, saved);

                        return saved > 0 || !whole;
                    }
                }

                var rest = _block.AsSpan(_at, _end - _at);
                var newline = rest.IndexOf('\n');
                var part = newline < 0 ? rest : rest[..newline];
                _at += part.Length + (newline < 0 ? 0 : 1);
                if (whole && saved == 0 && newline >= 0)
                {
                    line = part;

                    return true;
                }

                if (whole && part.Length <= MostLineChars - saved)
                {
                    if ((_split?.Length ?? 0) < saved + part.Length)
                    {
                        Array.Resize(ref _split, Math.Min(MostLineChars, Math.Max(_block.Length * 2, (saved + part.Length) * 2)));
                    }

                    part.CopyTo(_split.AsSpan(saved));
                    saved += part.Length;
                }
                else
                {
                    whole = false;
                    saved = 0;
                }

                if (newline >= 0)
                {
                    line = _split.AsSpan(0, saved);

                    return true;
                }
            }
        }
    }

    private readonly string _path;
    private readonly Lock _gate = new();
    private FileStream? _writer;

    private FolderDownloadRecord(string path, Dictionary<string, Line> files, HashSet<string> folders, long workingId, ulong workingFs)
    {
        _path = path;
        Files = files;
        Folders = folders;
        WorkingId = workingId;
        WorkingFs = workingFs;
    }

    /// <summary>The file ID of the download's folder: what is done in it is done only in the folder of this ID.</summary>
    public long WorkingId { get; }

    /// <summary>The file system the download's folder is on.</summary>
    public ulong WorkingFs { get; }

    /// <summary>The files an earlier run of this download brought, by their paths in its folder.</summary>
    public IReadOnlyDictionary<string, Line> Files { get; }

    /// <summary>The folders an earlier run of this download made, by their paths in its folder.</summary>
    public IReadOnlySet<string> Folders { get; }

    /// <summary>Whether this is an earlier download's record, taken up again.</summary>
    public bool Resumed => Files.Count > 0 || Folders.Count > 0;

    /// <summary>Where the record of a download into a working folder is kept: by the account and the folder's path.</summary>
    private static string FileFor(string directory, string account, string working)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(account + "\0" + working));

        return Path.Combine(directory, Convert.ToHexStringLower(key, 0, 16) + ".jsonl");
    }

    /// <summary>A new record, for a working folder this download has just made.</summary>
    public static FolderDownloadRecord Begin(string directory, string account, string folderId, string working)
    {
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!TryIdentify(working, out var id, out var fs))
        {
            throw new IOException("The download's folder could not be looked at");
        }

        var path = FileFor(directory, account, working);
        var record = new FolderDownloadRecord(path, [], [], id, fs);
        record._writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        record.Write(JsonSerializer.Serialize(new Header(Format, account, folderId, working, id, fs), Json));

        return record;
    }

    /// <summary>Checks only the header for a preview, without opening the record for writing.</summary>
    public static bool CanResume(string directory, string account, string folderId, string working)
    {
        try
        {
            using var reader = File.OpenText(FileFor(directory, account, working));
            return new RecordLines(reader).Next(out var line, out var whole) && whole && Matches(JsonSerializer.Deserialize<Header>(line, Json), account, folderId, working);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool Matches(Header? header, string account, string folderId, string working) =>
        header is { V: Format } && header.Account == account && header.Folder == folderId && header.Working == working
        && TryIdentify(working, out var id, out var fs) && id == header.Id && fs == header.Fs;

    /// <summary>
    /// The record of an earlier run of this download into this working folder, to go on from; null if there is none, or
    /// the folder at that path is not the one it was made for. Touches the disk: not without a limit.
    /// </summary>
    public static FolderDownloadRecord? Resume(string directory, string account, string folderId, string working)
    {
        var path = FileFor(directory, account, working);
        try
        {
            // Line by line: read whole first, the record of a large download was held twice over, as its lines and
            // as what they say (review of the changes since 1.0.0-beta.3, performance).
            Header header;
            var files = new Dictionary<string, Line>(StringComparer.Ordinal);
            var folders = new HashSet<string>(StringComparer.Ordinal);
            bool endsWhole;
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8))
            {
                var lines = new RecordLines(reader);
                if (!lines.Next(out var first, out var headerWhole) || !headerWhole || JsonSerializer.Deserialize<Header>(first, Json) is not { } read || !Matches(read, account, folderId, working))
                {
                    return null;
                }

                header = read;
                while (lines.Next(out var text, out var whole))
                {
                    // A line longer than any that is written is damage: left out, as one cut short is.
                    if (!whole)
                    {
                        continue;
                    }

                    // A last line cut short (the service stopped as it was written) is left out, as a file whose line was never written.
                    Line? line;
                    try
                    {
                        line = JsonSerializer.Deserialize<Line>(text, Json);
                    }
                    catch (JsonException)
                    {
                        continue;
                    }

                    if (line is { D: { Length: > 0 } folder })
                    {
                        folders.Add(folder);
                    }
                    else if (line is { P: { Length: > 0 } file, L: { Length: > 0 }, R: { Length: > 0 }, S: { Length: 40 } })
                    {
                        files[file] = line;
                    }
                }

                // Whether the last line has its end: one cut short has none, and the next line written must not
                // be joined to it (it was, and the first file of the resumed run was then not known to the next).
                var stream = reader.BaseStream;
                endsWhole = stream.Length == 0 || (stream.Seek(-1, SeekOrigin.End) >= 0 && stream.ReadByte() == '\n');
            }

            var record = new FolderDownloadRecord(path, files, folders, header.Id, header.Fs);
            record._writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (!endsWhole)
            {
                record._writer.WriteByte((byte)'\n');
                record._writer.Flush();
            }

            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A folder this download made.</summary>
    public void Made(string relative) => Write(JsonSerializer.Serialize(new Line(D: relative), Json));

    /// <summary>A file that arrived whole, as the Drive file and version it is, with the SHA-1 of what was written.</summary>
    public void Arrived(string relative, string fileId, string? revisionId, string sha1, long size, string? requested = null, string? oldestNote = null)
    {
        if (revisionId is { Length: > 0 })
        {
            // A file whose version the Drive did not name is fetched again by a resumed download: there is nothing to know it by.
            Write(JsonSerializer.Serialize(new Line(P: relative, L: fileId, R: revisionId, S: sha1, N: size, Requested: requested, OldestNote: oldestNote), Json));
        }
    }

    private void Write(string line)
    {
        lock (_gate)
        {
            if (_writer is not { } writer)
            {
                return;
            }

            try
            {
                writer.Write(Encoding.UTF8.GetBytes(line + "\n"));
                writer.Flush();
            }
            catch (IOException)
            {
                // Not kept: the record only spares fetching again.
            }
        }
    }

    /// <summary>The download is over and its folder has its name (or is gone): nothing is left to resume.</summary>
    public void Forget()
    {
        Dispose();
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    /// <summary>
    /// Removes the records whose download's folder is gone, or is another folder by now (removed by the user, given its
    /// name by hand): nothing is left of those to resume. Called at the service's start. A record whose folder cannot be
    /// looked at now (its disk unplugged, a share not mounted yet or not answering) is kept: when the folder is back,
    /// a resume knows it by its file ID and file system, as ever. Touches the disk, the folders' own included: not
    /// without a limit.
    /// </summary>
    public static void ForgetGone(string directory)
    {
        string[] records;
        try
        {
            records = Directory.GetFiles(directory, "*.jsonl");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var path in records)
        {
            try
            {
                Header? header;
                using (var reader = new StreamReader(path))
                {
                    var found = new RecordLines(reader).Next(out var first, out var whole);
                    if (!whole)
                    {
                        // Not a header DA Drive wrote: left as it is, as one that does not parse is.
                        continue;
                    }

                    header = found ? JsonSerializer.Deserialize<Header>(first, Json) : null;
                }

                if (header is null || IsGone(header))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
    }

    /// <summary>
    /// Whether a download's folder is gone for certain: the folder it was made in is there, on the disk it was made on,
    /// and holds nothing of its name, or another folder or file in its place. Away is not gone: a disk that is not there
    /// leaves the folder it is mounted on there, empty, and that folder is on another disk.
    /// </summary>
    private static bool IsGone(Header header)
    {
        if (Path.GetDirectoryName(header.Working) is not { Length: > 0 } parent || !TryIdentify(parent, out _, out var parentFs) || parentFs != header.Fs)
        {
            return false;
        }

        SafeFd fd;
        try
        {
            fd = LinuxFs.Open(Libc.AT_FDCWD, header.Working, Libc.O_PATH | Libc.O_NOFOLLOW, "open");
        }
        catch (LinuxIoException ex)
        {
            return ex.Errno == Libc.ENOENT;
        }

        using (fd)
        {
            var stat = LinuxFs.Describe(fd);

            return stat.Kind != NodeKind.Directory || stat.Id != header.Id;
        }
    }

    /// <summary>A folder's file ID and file system, without following a link at its name.</summary>
    private static bool TryIdentify(string folder, out long id, out ulong fileSystem)
    {
        id = 0;
        fileSystem = 0;
        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, folder, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
            if (!LinuxFs.TryGetId(fd.Value, out id, out _))
            {
                return false;
            }

            fileSystem = LinuxFs.GetFileSystemId(fd);

            return true;
        }
        catch (LinuxIoException)
        {
            return false;
        }
    }
}

/// <summary>Where folder downloads keep what they brought, for one account; and which downloads' folders are being written to now.</summary>
/// <param name="underWay">The working folders of the downloads under way, shared by every download of the service.</param>
/// <param name="trash">Where a file at a resumed download's place that is not as it came is put, before it is fetched again.</param>
internal sealed class FolderDownloadRecords(string directory, string account, HashSet<string> underWay, DesktopTrash trash)
{
    public DesktopTrash Trash => trash;

    /// <summary>Takes a working folder for this download: false if another is writing to it.</summary>
    public bool Claim(string working)
    {
        lock (underWay)
        {
            return underWay.Add(working);
        }
    }

    public void Release(string working)
    {
        lock (underWay)
        {
            underWay.Remove(working);
        }
    }

    public FolderDownloadRecord Begin(string folderId, string working) => FolderDownloadRecord.Begin(directory, account, folderId, working);

    public FolderDownloadRecord? Resume(string folderId, string working) => FolderDownloadRecord.Resume(directory, account, folderId, working);
}
