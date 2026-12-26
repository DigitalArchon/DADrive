// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// Proton Photos on the Drive page: favourites, albums, and imports that skip what is there already (see
/// <see cref="ProtonPhotos"/>). The timeline, favourites, albums and an album's photos are listed as folders are
/// (<see cref="StartListing"/>, by the IDs <see cref="ProtonPhotos"/> gives them), and photos previewed and downloaded as
/// files are.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The most photos changed in one request: as many as the Drive page acts on at once.</summary>
    private const int PhotosAtOnce = 500;

    /// <summary>The most files one import takes, and how deep into folders it looks.</summary>
    private const int MostImported = 100_000;

    private const int ImportDeepest = 64;

    private ProtonPhotos Photos() =>
        (Browser() as Backend.ProtonAccount.ProtonDriveBrowser)?.Photos ?? throw new ServiceException("Photos are only on a Proton account.");

    public Task<IReadOnlyList<string>> SetPhotosFavouriteAsync(IReadOnlyList<string> ids, bool favourite, CancellationToken cancellationToken)
    {
        ThrowIfBadPhotos(ids);
        return Changing(_ => Photos().SetFavouriteAsync(ids, favourite, cancellationToken), cancellationToken);
    }

    public Task<string> CreateAlbumAsync(string name, CancellationToken cancellationToken)
    {
        ThrowIfBadAlbumName(name);
        return Changing(_ => Photos().CreateAlbumAsync(name.Trim(), cancellationToken), cancellationToken);
    }

    public Task RenameAlbumAsync(string id, string name, CancellationToken cancellationToken)
    {
        ThrowIfBadAlbum(id);
        ThrowIfBadAlbumName(name);
        return Changing(async _ =>
        {
            await Photos().RenameAlbumAsync(id, name.Trim(), cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    public Task DeleteAlbumAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfBadAlbum(id);
        return Changing(async _ =>
        {
            await Photos().DeleteAlbumAsync(id, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<string>> AddToAlbumAsync(string albumId, IReadOnlyList<string> photoIds, CancellationToken cancellationToken)
    {
        ThrowIfBadAlbum(albumId);
        ThrowIfBadPhotos(photoIds);
        return Changing(_ => Photos().AddToAlbumAsync(albumId, photoIds, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<string>> RemoveFromAlbumAsync(string albumId, IReadOnlyList<string> photoIds, CancellationToken cancellationToken)
    {
        ThrowIfBadAlbum(albumId);
        ThrowIfBadPhotos(photoIds);
        return Changing(_ => Photos().RemoveFromAlbumAsync(albumId, photoIds, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Imports files of this computer into Photos, as one transfer: each photo or video in the paths (a folder's, below
    /// it too) is uploaded unless a photo of the same name and content is there already, and put into the album if one
    /// is given. Its line ends by saying how many went up and how many were there already.
    /// </summary>
    public int StartImportPhotos(IReadOnlyList<string> paths, string? albumId)
    {
        if (paths is not { Count: > 0 and <= 10_000 } || paths.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)))
        {
            throw new ServiceException("Give the full paths of the photos or folders to import.");
        }

        if (albumId is not null)
        {
            ThrowIfBadAlbum(albumId);
        }

        var photos = Photos();
        var types = _backend is Backend.ProtonAccount.ProtonDriveBackend proton
            ? Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Proton.Drive.Sdk.Sync.Client.MediaTypes.IFileContentTypeProvider>(proton.Api.Services)
            : throw new ServiceException("Photos are only on a Proton account.");
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = StartTransfer("Importing into Photos", TransferDirection.Upload, async (progress, ct) =>
        {
            var line = await started.Task.ConfigureAwait(false);

            // Looked for on the transfer's own thread: a folder may be on a share that answers slowly. The line says how
            // far the looking is, so that a large folder does not look like nothing happening.
            var found = FindPhotos(
                paths,
                types,
                ct,
                soFar: count => UpdateTransfer(line, t => t with { Name = $"Importing into Photos: looking for photos, {count:N0} found" }));
            var files = found.Files;
            AfterPhotosFound?.Invoke();
            if (files.Count == 0)
            {
                throw new ServiceException(found.LeftOut is { } nothing
                    ? $"No photos or videos were found to import, and not everything there was looked at: {nothing}."
                    : "There are no photos or videos there to import.");
            }

            // Of those that fail, the first one's name and how many: not a list as long as the import.
            var (uploaded, there, failed, firstFailed) = (0, 0, 0, (string?)null);
            var said = Environment.TickCount64;
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var at = i;
                var each = new Progress<double>(value => progress.Report((at + Math.Clamp(value, 0, 1)) / files.Count));
                var path = Path.Combine(files[i].Folder, files[i].Name);
                try
                {
                    var (what, _) = await photos.ImportAsync(path, albumId, each, ct, files[i].File).ConfigureAwait(false);
                    if (what == ProtonPhotos.Imported.Uploaded)
                    {
                        uploaded++;
                    }
                    else
                    {
                        there++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning("A photo was not imported: {ExceptionType}", ex.GetType().Name);
                    failed++;
                    firstFailed ??= files[i].Name;
                }

                // The line is written a few times a second at most, and at the end: thousands of small photos that are
                // there already go by faster than anyone reads, and each writing of it sends the app the state.
                if (i == files.Count - 1 || Environment.TickCount64 - said >= ImportLineEveryMs)
                {
                    said = Environment.TickCount64;
                    UpdateTransfer(line, t => t with { Name = ImportSummary(uploaded, there, failed, files.Count - i - 1) });
                }
            }

            if (failed > 0 || found.LeftOut is not null)
            {
                var notImported = failed > 0
                    ? $"{failed:N0} of {files.Count:N0} could not be imported (the first: \"{firstFailed}\"). "
                    : string.Empty;
                var notLookedAt = found.LeftOut is { } leftOut
                    ? $"Not everything there was looked at: {leftOut}. What was found {(failed > 0 ? "and went up " : string.Empty)}is in Photos. "
                    : string.Empty;

                throw new ServiceException($"{notImported}{notLookedAt}Import again to try once more: what went up is not uploaded twice.");
            }
        }, activity: new(null, null, There: "Photos on your Drive", Done: "Import finished"));
        started.SetResult(id);

        return id;
    }

    /// <summary>For tests: called once an import has found its photos, before it opens the first.</summary>
    internal Action? AfterPhotosFound { get; set; }

    /// <summary>How often the import's line is written at most, in milliseconds.</summary>
    private const int ImportLineEveryMs = 250;

    private static string ImportSummary(int uploaded, int there, int failed, int left) =>
        $"Importing into Photos: {uploaded:N0} uploaded, {there:N0} there already" + (failed > 0 ? $", {failed:N0} not imported" : "") + (left > 0 ? $", {left:N0} to go" : "");

    /// <summary>
    /// What an import found, and what it did not look at: folders that could not be read, folders deeper than it
    /// goes, and whether there were more files than it takes. A file is kept as its folder and its name, the folder's
    /// text shared by all the files in it.
    /// </summary>
    internal sealed class PhotosFound
    {
        /// <summary>
        /// Each with the file it was when it was found (its device and inode number): an import of thousands of photos takes a while, and the file that is opened then must be this one.
        /// </summary>
        public List<(string Folder, string Name, (ulong Device, ulong Inode) File)> Files { get; } = [];

        public int Unreadable { get; set; }

        public int UnreadableFiles { get; set; }

        public int TooDeep { get; set; }

        public bool More { get; set; }

        public int Most { get; init; }

        public int Deepest { get; init; }

        /// <summary>What was not looked at, in words for the user; null if everything was.</summary>
        public string? LeftOut
        {
            get
            {
                var parts = new List<string>();
                if (Unreadable > 0)
                {
                    parts.Add(Unreadable == 1 ? "1 folder could not be read" : $"{Unreadable:N0} folders could not be read");
                }

                if (UnreadableFiles > 0)
                {
                    parts.Add(UnreadableFiles == 1 ? "1 file could not be checked" : $"{UnreadableFiles:N0} files could not be checked");
                }

                if (TooDeep > 0)
                {
                    parts.Add($"{(TooDeep == 1 ? "1 folder" : $"{TooDeep:N0} folders")} more than {Deepest:N0} levels down {(TooDeep == 1 ? "was" : "were")} not looked into");
                }

                if (More)
                {
                    parts.Add($"only the first {Most:N0} photos and videos were taken");
                }

                return parts.Count == 0 ? null : string.Join("; ", parts);
            }
        }
    }

    /// <summary>
    /// The photos and videos among the paths (by what the file is named: Proton Photos takes images and videos), folders
    /// looked into: a folder's own files in the order of their names, then its folders. What is not looked at is
    /// counted, not passed over in silence (review of 12 December): a folder that cannot be read, a folder deeper than
    /// <paramref name="deepest"/>, files beyond <paramref name="most"/>. Stops as soon as it has that many, and when the
    /// caller gives up, at any entry.
    /// </summary>
    internal static PhotosFound FindPhotos(
        IReadOnlyList<string> paths,
        Proton.Drive.Sdk.Sync.Client.MediaTypes.IFileContentTypeProvider types,
        CancellationToken cancellationToken,
        int most = MostImported,
        int deepest = ImportDeepest,
        Action<int>? soFar = null)
    {
        var found = new PhotosFound { Most = most, Deepest = deepest };
        var said = Environment.TickCount64;
        bool IsPhoto(string name) =>
            types.GetContentType(name) is { } type && (type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal));

        bool Identified(string path, bool followLink, out (ulong Device, ulong Inode) file)
        {
            try
            {
                return IsRegularFile(path, followLink, out file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A later open might succeed on a different file. Leave this name out of the queue.
                found.UnreadableFiles++;
                file = default;

                return false;
            }
        }

        void Look(string folder, int depth)
        {
            if (depth > deepest)
            {
                found.TooDeep++;

                return;
            }

            // Names only are kept of a folder while it is read, and a folder of more files than are taken is not read
            // to its end.
            var names = new List<(string Name, (ulong Device, ulong Inode) File)>();
            var folders = new List<string>();
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo)
                    {
                        folders.Add(entry.Name);
                    }
                    else if (IsPhoto(entry.Name) && Identified(entry.FullName, followLink: false, out var file))
                    {
                        if (found.Files.Count + names.Count >= most)
                        {
                            found.More = true;

                            break;
                        }

                        names.Add((entry.Name, file));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Not to be read (or not to its end): said at the end. What was read of it is taken.
                found.Unreadable++;
            }

            names.Sort((one, other) => StringComparer.Ordinal.Compare(one.Name, other.Name));
            foreach (var (name, file) in names)
            {
                found.Files.Add((folder, name, file));
            }

            if (soFar is not null && Environment.TickCount64 - said >= ImportLineEveryMs)
            {
                said = Environment.TickCount64;
                soFar(found.Files.Count);
            }

            folders.Sort(StringComparer.Ordinal);
            foreach (var inner in folders)
            {
                if (found.More)
                {
                    return;
                }

                // (With no room for more files, the folders are still looked into, up to the first photo in one: only then
                // is it true that there were more.)
                Look(Path.Combine(folder, inner), depth + 1);
            }
        }

        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (found.More)
            {
                break;
            }

            if (Directory.Exists(path))
            {
                Look(path, 0);
            }
            else if (IsPhoto(Path.GetFileName(path)) && Identified(path, followLink: true, out var file))
            {
                if (found.Files.Count >= most)
                {
                    found.More = true;

                    break;
                }

                found.Files.Add((Path.GetDirectoryName(path) ?? "/", Path.GetFileName(path), file));
            }
        }

        return found;
    }

    private static void ThrowIfBadPhotos(IReadOnlyList<string> ids)
    {
        if (ids is not { Count: > 0 and <= PhotosAtOnce } || ids.Any(id => id is not { Length: > 6 and <= 300 } || !id.StartsWith(ProtonPhotos.PhotoPrefix, StringComparison.Ordinal)))
        {
            throw new ServiceException("Those are not photos of your Photos.");
        }
    }

    private static void ThrowIfBadAlbum(string id)
    {
        if (id is not { Length: > 6 and <= 300 } || !id.StartsWith(ProtonPhotos.AlbumPrefix, StringComparison.Ordinal))
        {
            throw new ServiceException("That is not one of your albums.");
        }
    }

    private static void ThrowIfBadAlbumName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 255 || name.Any(char.IsControl))
        {
            throw new ServiceException("That name cannot be used for an album.");
        }
    }
}
