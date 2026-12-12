// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>Public links someone else made: opened as a visitor opens them, and downloaded (see <see cref="ProtonPublicLink"/>).</summary>
public sealed partial class DADriveService
{
    /// <summary>How long opening a link may take: a handshake and a few small requests.</summary>
    internal TimeSpan PublicLinkLimit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>What a public link gives, or that it needs its owner's password. Nothing is downloaded.</summary>
    public async Task<PublicLinkInfo> OpenPublicLinkAsync(string url, string? password, CancellationToken cancellationToken)
    {
        var address = PublicLinkAddress.Parse(url);
        var backend = LinkBackend();
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(PublicLinkLimit);
        try
        {
            if (string.IsNullOrEmpty(password) && await backend.PublicLinkNeedsPasswordAsync(address, limited.Token).ConfigureAwait(false))
            {
                return new PublicLinkInfo(true, null, false, null);
            }

            using var link = await backend.OpenPublicLinkAsync(address, Blank(password), limited.Token).ConfigureAwait(false);
            var root = await link.RootAsync(limited.Token).ConfigureAwait(false);

            return new PublicLinkInfo(false, root.Name, root.IsFolder, root.Size);
        }
        catch (Exception ex) when (Outside(ex, cancellationToken))
        {
            throw LinkFailure(ex);
        }
    }

    /// <summary>
    /// Downloads what a public link gives into a local folder, under its own name: a file, or a folder with everything
    /// in it (as a folder of the Drive is, <see cref="FolderDownload"/>). The link is opened first; the transfer then
    /// runs with the link's own session, and can be stopped as any other.
    /// </summary>
    public async Task<int> StartDownloadPublicLinkAsync(string url, string? password, string localFolder, CancellationToken cancellationToken)
    {
        var address = PublicLinkAddress.Parse(url);
        if (string.IsNullOrWhiteSpace(localFolder) || !Path.IsPathRooted(localFolder))
        {
            throw new ServiceException("Give the full path of the folder to download into.");
        }

        var backend = LinkBackend();
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(PublicLinkLimit);
        IPublicLink link;
        DriveItem root;
        try
        {
            link = await backend.OpenPublicLinkAsync(address, Blank(password), limited.Token).ConfigureAwait(false);
            root = await link.RootAsync(limited.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Outside(ex, cancellationToken))
        {
            throw LinkFailure(ex);
        }

        if (root.Held)
        {
            link.Dispose();
            throw new ServiceException("What the link gives cannot be read with its keys, so it is not downloaded.");
        }

        if (!DADrive.Sync.Linux.FileSystem.Client.NameValidator.IsValid(root.Name))
        {
            link.Dispose();
            throw new ServiceException("What the link gives has a name that cannot be used for a file here, so it is not downloaded.");
        }

        if (root.IsFolder)
        {
            var download = new FolderDownload(link, _folderFileSlots, ListingStallLimit, DownloadStallLimit);

            return StartTransfer(
                root.Name,
                TransferDirection.Download,
                async (progress, ct) =>
                {
                    using (link)
                    {
                        await download.RunAsync(root.Id, root.Name, localFolder, progress, ct).ConfigureAwait(false);
                    }
                },
                () => download.StoppedNote,
                download.LetGo,
                asItIsNow: download.AsItIsNow);
        }

        var target = Path.Combine(localFolder, root.Name);

        return StartTransfer(root.Name, TransferDirection.Download, async (progress, ct) =>
        {
            using (link)
            {
                if (!Directory.Exists(localFolder))
                {
                    throw new ServiceException("The folder to download into is not there");
                }

                if (File.Exists(target) || Directory.Exists(target))
                {
                    throw new ServiceException($"There is already something called \"{root.Name}\" in that folder, and DA Drive does not write over it. Move it, or download into another folder.");
                }

                await WatchedAsync(progress, ct, (watched, limitedDownload) => link.DownloadAsync(root.Id, target, watched, limitedDownload)).ConfigureAwait(false);
            }
        });
    }

    /// <summary>The signed-in account's backend: a link opens with DA Drive's connection to Proton, not the account's session.</summary>
    private IDriveBackend LinkBackend()
    {
        _ = Browser();

        return _backend ?? throw new ServiceException("Not signed in");
    }

    /// <summary>A failure not of the caller's making (its own cancel is not).</summary>
    private static bool Outside(Exception ex, CancellationToken cancellationToken) =>
        ex is not ServiceException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private Exception LinkFailure(Exception ex)
    {
        if (ex is OperationCanceledException or TimeoutException)
        {
            return new ServiceException("Proton did not answer in time for that link. Try again in a moment.");
        }

        if (ex is NotSupportedException)
        {
            return new ServiceException("Public links open only when signed in to a Proton account.");
        }

        _logger.LogWarning("Opening a public link failed: {ExceptionType}", ex.GetType().Name);

        return new ServiceException(Failures.Describe(ex));
    }
}
