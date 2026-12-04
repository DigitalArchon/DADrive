// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Sync;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>Proton Docs and Sheets: where one opens (see <see cref="ProtonDocuments"/>).</summary>
public sealed partial class DADriveService
{
    private const string NotADocumentText =
        "That is not a Proton Doc or Sheet on your Drive. (A copy of a document's file is only an empty file: the document is the one in your Drive.)";

    /// <summary>How long the engine and the disk are given to say which Drive item a local file is.</summary>
    private static readonly TimeSpan PathLookupLimit = TimeSpan.FromSeconds(10);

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
        FolderSync? engine = null;
        var inFolder = false;
        lock (_lock)
        {
            foreach (var folder in _folders.Folders)
            {
                var root = Path.TrimEndingDirectorySeparator(folder.LocalPath) + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.Ordinal))
                {
                    inFolder = true;
                    engine = _engines.GetValueOrDefault(folder.Id);

                    break;
                }
            }
        }

        if (!inFolder)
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
