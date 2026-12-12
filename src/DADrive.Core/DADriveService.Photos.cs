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

            // Looked for on the transfer's own thread: a folder may be on a share that answers slowly.
            var files = FindPhotos(paths, types, ct);
            if (files.Count == 0)
            {
                throw new ServiceException("There are no photos or videos there to import.");
            }

            var (uploaded, there, failed) = (0, 0, new List<string>());
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var at = i;
                var each = new Progress<double>(value => progress.Report((at + Math.Clamp(value, 0, 1)) / files.Count));
                try
                {
                    var (what, _) = await photos.ImportAsync(files[i], albumId, each, ct).ConfigureAwait(false);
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
                    failed.Add(Path.GetFileName(files[i]));
                }

                UpdateTransfer(line, t => t with { Name = ImportSummary(uploaded, there, failed.Count, files.Count - i - 1) });
            }

            if (failed.Count > 0)
            {
                throw new ServiceException($"{failed.Count:N0} of {files.Count:N0} could not be imported (the first: \"{failed[0]}\"). Import them again to try once more: what went up is not uploaded twice.");
            }
        });
        started.SetResult(id);

        return id;
    }

    private static string ImportSummary(int uploaded, int there, int failed, int left) =>
        $"Importing into Photos: {uploaded:N0} uploaded, {there:N0} there already" + (failed > 0 ? $", {failed:N0} not imported" : "") + (left > 0 ? $", {left:N0} to go" : "");

    /// <summary>The photos and videos among the paths (by what the file is named: Proton Photos takes images and videos), folders looked into.</summary>
    private static List<string> FindPhotos(IReadOnlyList<string> paths, Proton.Drive.Sdk.Sync.Client.MediaTypes.IFileContentTypeProvider types, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        bool IsPhoto(string path) =>
            types.GetContentType(Path.GetFileName(path)) is { } type && (type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal));

        void Look(string folder, int depth)
        {
            if (depth > ImportDeepest || found.Count >= MostImported)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var directory = new DirectoryInfo(folder);
            foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (entry is DirectoryInfo inner)
                {
                    Look(inner.FullName, depth + 1);
                }
                else if (IsRegularFile(entry.FullName) && IsPhoto(entry.FullName) && found.Count < MostImported)
                {
                    found.Add(entry.FullName);
                }
            }
        }

        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                Look(path, 0);
            }
            else if (IsRegularFile(path) && IsPhoto(path))
            {
                found.Add(path);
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
