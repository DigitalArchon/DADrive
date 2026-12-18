// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Core.Sync;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>Proton Docs and Sheets: where one opens (see <see cref="ProtonDocuments"/>).</summary>
public sealed partial class DADriveService
{
    private const string NotADocumentText =
        "That is not a Proton Doc or Sheet on your Drive. (A copy of a document's file is a file of its own, holding the placeholder's line: the document is the one on your Drive.)";

    /// <summary>How long the engine and the disk are given to say which Drive item a local file is.</summary>
    private static readonly TimeSpan PathLookupLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// "doc" or "sheet" if the Drive calls the item a Proton Doc or Sheet, null otherwise: for the Drive page, which
    /// lists items by how they look (an ending of the two, and no size) and withheld Download and versions from a file
    /// of the user's that only looked like one.
    /// </summary>
    public Task<string?> DocumentKindAsync(string itemId, CancellationToken cancellationToken) =>
        Browse(browser => browser.DocumentKindAsync(itemId, cancellationToken), cancellationToken);

    /// <summary>
    /// The address that opens a Proton Doc or Sheet in the browser, for an item of the Drive. Refused for anything
    /// the Drive does not call a document.
    /// </summary>
    public async Task<string> DocumentAddressAsync(string itemId, CancellationToken cancellationToken)
    {
        var kind = await Browse(browser => browser.DocumentKindAsync(itemId, cancellationToken), cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceException(NotADocumentText);
        var volume = _backend?.VolumeId ?? throw new ServiceException("Not signed in");

        return ProtonDocuments.Address(kind, volume, itemId)
            ?? throw new ServiceException("The Drive's IDs for this document are not ones that can go into an address, so it is not opened.");
    }

    /// <summary>
    /// How long reading a document and writing its Markdown may take in all: under the two minutes a request to the
    /// service has, so that the answer says what happened.
    /// </summary>
    internal TimeSpan ExportLimit { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Writes a Proton Doc of the Drive as Markdown into a new file: read and checked here (<see cref="IDriveBrowser.ReadDocumentAsync"/>),
    /// written beside its name first and given it when whole, never over something there.
    /// </summary>
    public async Task<DocumentExportInfo> ExportDocumentAsync(string itemId, string localPath, CancellationToken cancellationToken)
    {
        ThrowIfBadId(itemId);
        if (string.IsNullOrWhiteSpace(localPath) || !Path.IsPathRooted(localPath))
        {
            throw new ServiceException("Give the full path of the file to write.");
        }

        var target = Path.GetFullPath(localPath);
        ThrowIfBadName(Path.GetFileName(target));
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(ExportLimit);
        try
        {
            var kind = await Browse(browser => browser.DocumentKindAsync(itemId, limited.Token), limited.Token).ConfigureAwait(false);
            if (kind == ProtonDocuments.Sheet)
            {
                throw new ServiceException("A Proton Sheet is not written as Markdown: open it in the browser, and download it from there.");
            }

            if (kind != ProtonDocuments.Doc)
            {
                throw new ServiceException(NotADocumentText);
            }

            var content = await Browse(browser => browser.ReadDocumentAsync(itemId, limited.Token), limited.Token).ConfigureAwait(false);
            var bytes = System.Text.Encoding.UTF8.GetBytes(content.Markdown.Length > 0 ? content.Markdown + "\n" : "");

            // On a thread of its own, and let go of past the limit: the folder may be on a share that no longer answers.
            List<SyncFolder> folders;
            lock (_lock)
            {
                folders = [.. _folders.Folders];
            }

            var writing = Task.Run(() =>
            {
                CheckExportPlace(Path.GetDirectoryName(target) ?? target, folders);
                WriteNewFile(target, bytes, limited.Token);
            }, CancellationToken.None);
            _ = writing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await writing.WaitAsync(limited.Token).ConfigureAwait(false);

            return new DocumentExportInfo(content.Updates, content.Unchecked, content.Anonymous, content.Incomplete);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("Reading the document, or writing its file, took too long, so it was given up. Try again, or write it to another folder.");
        }
    }

    /// <summary>
    /// Refuses to write a document's Markdown into a sync folder, or into DA Drive's own folders: sync would send it up as a new file, in plain where the Doc sat in an encrypted folder.
    /// A copy and the CSV list already refused such places; the export did not (security review of 18 December).
    /// Touches the disk: off the lock, within the export's limit.
    /// </summary>
    private void CheckExportPlace(string place, IReadOnlyList<SyncFolder> folders)
    {
        foreach (var own in (string[])[_paths.DataDirectory, _paths.ConfigDirectory, _paths.LogDirectory, _paths.RuntimeDirectory])
        {
            if (IsWithin(place, own))
            {
                throw new ServiceException("The folder you chose is one of DA Drive's own folders or inside one. Choose another.");
            }
        }

        foreach (var other in folders)
        {
            if (PlacesOf(other).Any(its => IsWithin(place, its)))
            {
                throw new ServiceException($"The folder you chose is inside a sync folder ({other.ShownPath}): the document would be synced to the Drive as a new file. Choose a folder outside your sync folders.");
            }
        }
    }

    /// <summary>A new file of the given content, whole or not at all, and never over something there.</summary>
    private static void WriteNewFile(string target, byte[] content, CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(target);
        if (folder is null || !Directory.Exists(folder))
        {
            throw new ServiceException("The folder to write into is not there.");
        }

        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new ServiceException($"There is already something called \"{Path.GetFileName(target)}\" in that folder, and DA Drive does not write over it. Choose another name.");
        }

        var temporary = Backend.DownloadTemporary.For(target);
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Backend.DownloadTemporary.GiveName(temporary, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                throw new ServiceException($"Something called \"{Path.GetFileName(target)}\" appeared in that folder meanwhile, and DA Drive does not write over it. Choose another name.");
            }
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left as the hidden partial file it is.
            }
        }
    }

    /// <summary>
    /// The same for a file in a sync folder: the engine is asked which Drive item the file is synced with, and the
    /// Drive whether that is a document. The file's content is not read, and its name decides nothing.
    /// </summary>
    public async Task<string> DocumentAddressOfPathAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            throw new ServiceException("Give the file's full path.");
        }

        var full = Path.GetFullPath(path);
        List<(int Id, string LocalPath)> folders;
        lock (_lock)
        {
            folders = [.. _folders.Folders.Select(folder => (folder.Id, folder.LocalPath))];
        }

        // Which sync folder the file lies in, by what its folders are, going up from the one it is in: not by how its
        // path is written. A path through a link, or a sync folder added under another spelling of its path, is told
        // right; a folder of another file system mounted in a sync folder is in none.
        int? inFolder;
        try
        {
            inFolder = await Task.Run(
                    () => Path.GetDirectoryName(full) is { } directory ? folders.FirstOrDefault(folder => IsInsideByIdentity(directory, folder.LocalPath)) is { LocalPath: not null } found ? found.Id : (int?)null : null,
                    CancellationToken.None)
                .WaitAsync(PathLookupLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ServiceException("DA Drive could not find out in time which sync folder that file is in. Try again in a moment.");
        }

        if (inFolder is null && StorePathOf(full) is { } store)
        {
            // The engine indexes a mounted document under its path in the private store.
            inFolder = store.Folder.Id;
            full = store.Path;
        }

        FolderSync? engine;
        lock (_lock)
        {
            engine = inFolder is { } id ? _engines.GetValueOrDefault(id) : null;
        }

        if (inFolder is null)
        {
            throw new ServiceException("That file is not in one of DA Drive's sync folders, so DA Drive does not know which document it stands for. Open the document from the Drive page, or in Proton's web app.");
        }

        if (engine is null)
        {
            throw new ServiceException("Its sync folder is not syncing just now (paused, or still starting). Open the document from the Drive page, or try again once the folder is syncing.");
        }

        string? itemId;
        try
        {
            itemId = await engine.RemoteIdOfPathAsync(full, cancellationToken).WaitAsync(PathLookupLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ServiceException("DA Drive could not find out in time which item on your Drive that file is. Try again in a moment.");
        }

        return await DocumentAddressAsync(itemId ?? throw new ServiceException(NotADocumentText), cancellationToken).ConfigureAwait(false);
    }
}
