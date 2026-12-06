// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Encryption;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// Sharing from the Drive page: a public link to an item (read only, with an expiry and a password of the user's if
/// they like), and stopping sharing. See <see cref="ProtonDriveSharing"/>. Never inside an encrypted folder: whoever had
/// the link would get names and content they cannot read. A link is never logged.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The longest password of the user's for a link (Proton's apps allow 50 characters).</summary>
    private const int LinkPasswordLongest = 50;

    /// <summary>The public link to an item, or null if it has none.</summary>
    public async Task<DriveLinkInfo?> GetDriveLinkAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        var link = await Browse(b => b.GetLinkAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false);

        return link is null ? null : Info(link);
    }

    /// <summary>Makes a read-only public link to an item.</summary>
    public async Task<DriveLinkInfo> CreateDriveLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        CheckLinkSettings(expiresUtc, password);
        ThrowIfClockHeld();
        await ThrowIfInEncryptedFolderAsync(id, cancellationToken).ConfigureAwait(false);
        var link = await Changing(b => b.CreateLinkAsync(id, expiresUtc, Blank(password), cancellationToken), cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("A public link was made to an item of the Drive");

        return Info(link);
    }

    /// <summary>Changes a link's expiry, or the password asked for besides it.</summary>
    public async Task<DriveLinkInfo> UpdateDriveLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        CheckLinkSettings(expiresUtc, password);
        ThrowIfClockHeld();
        var link = await Browse(b => b.UpdateLinkAsync(id, expiresUtc, Blank(password), cancellationToken), cancellationToken).ConfigureAwait(false);

        return Info(link);
    }

    /// <summary>Removes an item's link: whoever has it can no longer open the item.</summary>
    public async Task RemoveDriveLinkAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        await Changing(async b =>
        {
            await b.RemoveLinkAsync(id, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("A public link was removed");
    }

    /// <summary>Stops sharing an item: its link and everyone invited to it.</summary>
    public async Task StopSharingAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        await Changing(async b =>
        {
            await b.StopSharingAsync(id, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("An item is no longer shared");
    }

    /// <summary>The items the user shares, with where each is: "Shared by me".</summary>
    public async Task<IReadOnlyList<DriveItemInfo>> ListSharedAsync(CancellationToken cancellationToken)
    {
        var browser = Browser();
        var ids = await Browse(async b =>
        {
            var found = new List<string>();
            await foreach (var id in b.EnumerateSharedAsync(cancellationToken).ConfigureAwait(false))
            {
                found.Add(id);
                if (found.Count >= ServiceState.ListedAtMost * 10)
                {
                    break;
                }
            }

            return found;
        }, cancellationToken).ConfigureAwait(false);

        var items = new List<DriveItemInfo>();
        foreach (var id in ids)
        {
            try
            {
                if (await Browse(b => b.NameOfAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false) is { } name)
                {
                    items.Add(new DriveItemInfo(id, string.Empty, name, false, null, null));
                }
            }
            catch (ServiceException)
            {
                // Gone meanwhile, or unreadable: not listed.
            }
        }

        return items;
    }

    /// <summary>An item's ID as the app sends it: refused if it cannot be one (the server's IDs are short, of plain characters).</summary>
    private static void ThrowIfBadId(string id)
    {
        if (id is not { Length: > 0 and <= 256 } || id.Any(c => char.IsControl(c) || c is '/' or '~'))
        {
            throw new ServiceException("That is not an item of your Drive.");
        }
    }

    private static DriveLinkInfo Info(DriveLink link) => new(link.Url, link.CreatedUtc, link.ExpiresUtc, link.HasPassword);

    private static string? Blank(string? password) => string.IsNullOrEmpty(password) ? null : password;

    private static void CheckLinkSettings(DateTime? expiresUtc, string? password)
    {
        if (expiresUtc is { } expires && expires.ToUniversalTime() <= DateTime.UtcNow)
        {
            throw new ServiceException("A link cannot expire in the past.");
        }

        if (password is { Length: > LinkPasswordLongest })
        {
            throw new ServiceException($"A link's password can be {LinkPasswordLongest} characters long at most.");
        }

        if (password is not null && password.Any(char.IsControl))
        {
            throw new ServiceException("A link's password cannot hold control characters.");
        }
    }

    /// <summary>
    /// Refuses an item in an encrypted folder (or one itself): encrypted folders are at the top of the Drive, so the top
    /// folder an item is in tells, by being set up here as one, or by holding the header that marks one.
    /// </summary>
    private async Task ThrowIfInEncryptedFolderAsync(string id, CancellationToken cancellationToken)
    {
        var chain = await Browse(b => b.AncestryAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (chain.Count < 2)
        {
            throw new ServiceException("The top of your Drive cannot be shared: share a folder or file in it.");
        }

        var top = chain[^2];
        bool here;
        lock (_lock)
        {
            here = _encrypted.ContainsKey(top);
        }

        var marked = here || await Browse(b => b.HasNameAsync(top, FolderHeader.FileName, cancellationToken), cancellationToken).ConfigureAwait(false) != false;
        if (marked)
        {
            throw new ServiceException("This is in an encrypted folder, so it is not shared: whoever had the link would get names and content they cannot read, as Proton has them. Share a copy from outside the encrypted folder instead.");
        }
    }
}
