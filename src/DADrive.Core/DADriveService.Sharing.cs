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

    /// <summary>
    /// Changes a link's expiry, or the password asked for besides it. Either is kept as it is where it is to be
    /// (<paramref name="keepExpiry"/>, <paramref name="keepPassword"/>): changing one never drops the other.
    /// </summary>
    public async Task<DriveLinkInfo> UpdateDriveLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken, bool keepExpiry = false, bool keepPassword = false)
    {
        ThrowIfBadId(id);
        CheckLinkSettings(keepExpiry ? null : expiresUtc, keepPassword ? null : password);
        ThrowIfClockHeld();
        var link = await Browse(b => b.UpdateLinkAsync(id, expiresUtc, Blank(password), keepExpiry, keepPassword, cancellationToken), cancellationToken).ConfigureAwait(false);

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

    /// <summary>The IDs of the items the user shares (by link or with people): what the Drive page marks as shared.</summary>
    public async Task<IReadOnlyList<string>> ListSharedIdsAsync(CancellationToken cancellationToken) => await Browse(async b =>
    {
        var found = new List<string>();
        await foreach (var id in b.EnumerateSharedAsync(cancellationToken).ConfigureAwait(false))
        {
            found.Add(id);
            if (found.Count >= ServiceState.ListedAtMost * 100)
            {
                break;
            }
        }

        return found;
    }, cancellationToken).ConfigureAwait(false);

    // --- Sharing with people

    /// <summary>Whom an item is shared with, and who is invited to it.</summary>
    public async Task<IReadOnlyList<DrivePersonInfo>> ListPeopleAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        var people = await Browse(b => b.PeopleAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false);

        return [.. people.Select(p => new DrivePersonInfo(p.Id, p.Email, p.Editor, p.Pending, p.SinceUtc))];
    }

    /// <summary>Invites a Proton user to an item, as a viewer or an editor. Never an item in an encrypted folder.</summary>
    public async Task<DrivePersonInfo> ShareWithAsync(string id, string email, bool editor, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        email = email.Trim();
        if (email.Length is 0 or > 320 || email.Count(c => c == '@') != 1 || email.StartsWith('@') || email.EndsWith('@') || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ServiceException("That is not an email address.");
        }

        ThrowIfClockHeld();
        await ThrowIfInEncryptedFolderAsync(id, cancellationToken).ConfigureAwait(false);
        var person = await Changing(b => b.InviteAsync(id, email, editor, cancellationToken), cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("An item of the Drive was shared with someone");

        return new DrivePersonInfo(person.Id, person.Email, person.Editor, person.Pending, person.SinceUtc);
    }

    /// <summary>Takes someone off an item: an invitation withdrawn, or a member removed.</summary>
    public async Task RemovePersonAsync(string id, string personId, bool pending, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        ThrowIfBadId(personId);
        await Changing(async b =>
        {
            await b.RemovePersonAsync(id, new DrivePerson(personId, string.Empty, false, pending, DateTime.UtcNow), cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes someone a viewer or an editor of an item (an invitation not accepted yet, or a member).</summary>
    /// <param name="email">
    /// The address the user was shown for them: whom the user made an editor is noted under it (none, or not an address:
    /// the role is changed and nothing is noted).
    /// </param>
    public async Task ChangeRoleAsync(string id, string personId, bool pending, bool editor, CancellationToken cancellationToken, string? email = null)
    {
        ThrowIfBadId(id);
        ThrowIfBadId(personId);
        var shown = ProtonDriveSharing.AddressOrNone(email?.Trim());
        await Changing(async b =>
        {
            await b.ChangeRoleAsync(id, new DrivePerson(personId, shown, editor, pending, DateTime.UtcNow), editor, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Has Proton send an invitation's email once more.</summary>
    public async Task ResendInvitationAsync(string id, string invitationId, CancellationToken cancellationToken)
    {
        ThrowIfBadId(id);
        ThrowIfBadId(invitationId);
        await Changing(async b =>
        {
            await b.ResendInvitationAsync(id, invitationId, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The invitations to items others share with the user, for the Drive page's list. What it finds goes into the
    /// state marked as listed there (<see cref="InvitationNoticeInfo.Listed"/>): the state reaches the app before the
    /// page has everything it shows, and the app said on the desktop what the user was about to see in the window
    /// (second review of 10 December).
    /// </summary>
    public async Task<IReadOnlyList<InvitationInfo>> ListInvitationsAsync(CancellationToken cancellationToken)
    {
        var backend = _backend;
        var answered = Volatile.Read(ref _invitationsAnswered);
        var invitations = await Browse(b => b.InvitationsAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        Found(backend, answered, invitations, listed: true);

        return [.. invitations.Select(i => new InvitationInfo(i.Id, i.From, i.Name, i.IsFolder, i.Editor, i.SinceUtc, i.Verified, i.Token, i.Readable))];
    }

    /// <summary>
    /// Looks for invitations to the user, for the desktop notice: those read before, and those found to be unreadable,
    /// are not read again (see <see cref="_invitationsRead"/>). Given up at the limit of a Drive page request, and then stopped: given up
    /// only, it went on asking in the background (review of 10 December).
    /// </summary>
    private async Task LookForInvitationsAsync(CancellationToken cancellationToken)
    {
        var backend = _backend;
        var answered = Volatile.Read(ref _invitationsAnswered);
        IReadOnlyDictionary<string, DriveInvitation> known;
        lock (_lock)
        {
            known = _invitationsRead is { } read && read.Backend == backend ? read.Invitations : new Dictionary<string, DriveInvitation>();
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(InvitationsLookLimit);
        var invitations = await Browse(b => b.InvitationsAsync(known, limit.Token), limit.Token).ConfigureAwait(false);
        Found(backend, answered, invitations);
    }

    /// <summary>
    /// The invitations last read, by ID, and the backend they were read with: the regular look takes these as they
    /// were, and reads only the new. It asked for every invitation's details, and the keys of who sent it, every time
    /// (review of 10 December). One that cannot be read, being wrong in itself, is kept as that: it was read again at
    /// every look. One Proton did not answer for is not among what a look found, so it is not here, and the next look
    /// reads it. The Drive page reads each again, whatever is here.
    /// </summary>
    private (IDriveBackend Backend, IReadOnlyDictionary<string, DriveInvitation> Invitations)? _invitationsRead;

    /// <summary>What is kept of the invitations read (<see cref="_invitationsRead"/>): for tests, to see that it is no more than the look needs.</summary>
    internal IReadOnlyList<DriveInvitation> InvitationsKept
    {
        get
        {
            lock (_lock)
            {
                return [.. _invitationsRead?.Invitations.Values ?? []];
            }
        }
    }

    /// <summary>How many times invitations were looked for since the service started (<see cref="ServiceState.InvitationsLooked"/>).</summary>
    private int _invitationsLooked;

    /// <summary>How often Proton is asked for invitations to the user, while signed in: the app says on the desktop when one comes.</summary>
    internal TimeSpan InvitationsEvery { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long one look for invitations is given before it is stopped: as long as a request of the Drive page.</summary>
    internal TimeSpan InvitationsLookLimit { get; set; } = BrowserCallLimit;

    /// <summary>The backend whose invitations are looked for, so that it is by one round only.</summary>
    private IDriveBackend? _invitationsFor;

    /// <summary>
    /// Looks for invitations to the user when the account is taken up, and again every so often for as long as it is
    /// the account in use, so that the app can say on the desktop that something was shared with them.
    /// </summary>
    private async Task KeepInvitationsFreshAsync(IDriveBackend backend)
    {
        if (Interlocked.Exchange(ref _invitationsFor, backend) == backend)
        {
            return;
        }

        try
        {
            while (_backend == backend)
            {
                try
                {
                    // Only for the desktop notice: not asked for while the user has it off.
                    if (_settings.InvitationNotices)
                    {
                        await LookForInvitationsAsync(_stopping.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                {
                    _logger.LogInformation("Invitations could not be looked for: {ExceptionType}", ex.GetType().Name);
                }

                await Task.Delay(InvitationsEvery, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>How many invitations were answered here: a list read before the last answer would bring it back, and is not used.</summary>
    private int _invitationsAnswered;

    /// <summary>
    /// The invitations the Drive page's list was given, by ID, for as long as they are found, and the backend they
    /// were found with: marked as such in the state, whichever look finds them from then on.
    /// </summary>
    private (IDriveBackend Backend, HashSet<string> Ids)? _invitationsListed;

    /// <summary>
    /// The invitations found, for the account they were found for (not one signed in to since), unless one was answered
    /// meanwhile. Each look is counted, and said, whether or not it found anything new.
    /// </summary>
    /// <param name="listed">Found for the Drive page's list: the user has them before them in the window.</param>
    private void Found(IDriveBackend? backend, int answered, IReadOnlyList<DriveInvitation> found, bool listed = false)
    {
        lock (_lock)
        {
            if (backend is null || _backend != backend || answered != _invitationsAnswered)
            {
                return;
            }

            var before = _invitationsListed is { } kept && kept.Backend == backend ? kept.Ids : null;
            var inWindow = found.Where(i => listed || before?.Contains(i.Id) == true).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            _invitationsListed = (backend, inWindow);
            _invitations = [.. found.Take(ServiceState.ListedAtMost).Select(i => new InvitationNoticeInfo(i.Id, i.From, i.IsFolder, i.Verified, i.Readable, inWindow.Contains(i.Id)))];
            var read = new Dictionary<string, DriveInvitation>(StringComparer.Ordinal);
            // Without its name, or what acceptance is bound to: the look needs neither, and they need not be kept for as
            // long as the server lists the invitation. One that cannot be read is kept as that.
            foreach (var invitation in found)
            {
                read.TryAdd(invitation.Id, invitation with { Name = string.Empty, Token = string.Empty });
            }

            _invitationsRead = (backend, read);
            _invitationsLooked++;
        }

        OnChanged();
    }

    /// <summary>An invitation answered here is no longer waiting: said at once, not at the next look.</summary>
    private void Answered(string invitationId)
    {
        lock (_lock)
        {
            _invitationsAnswered++;
            if (_invitations is not { } known || !known.Any(i => i.Id == invitationId))
            {
                return;
            }

            _invitations = [.. known.Where(i => i.Id != invitationId)];
        }

        OnChanged();
    }

    /// <summary>Accepts an invitation as it was shown: refused if it changed since (<see cref="InvitationInfo.Token"/>).</summary>
    public async Task AcceptInvitationAsync(string invitationId, string token, CancellationToken cancellationToken)
    {
        ThrowIfBadId(invitationId);
        if (token is not { Length: > 0 and <= 128 })
        {
            throw new ServiceException("Look at the invitation again before you accept it.");
        }

        ThrowIfClockHeld();
        await Changing(async b =>
        {
            await b.AcceptInvitationAsync(invitationId, token, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("An invitation to an item another shares was accepted");
        Answered(invitationId);
    }

    public async Task DeclineInvitationAsync(string invitationId, CancellationToken cancellationToken)
    {
        ThrowIfBadId(invitationId);
        await Changing(async b =>
        {
            await b.DeclineInvitationAsync(invitationId, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
        Answered(invitationId);
    }

    /// <summary>
    /// The user's word that the keys now listed for another's address are that person's: what is signed with them is
    /// taken for theirs from now on (they had checked with the person, it is to be hoped).
    /// </summary>
    public Task TrustChangedKeysAsync(string email, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_backend is not { } backend || !backend.TrustChangedKeys(email ?? string.Empty))
        {
            throw new ServiceException("No change of keys waits for your word for that address.");
        }

        _logger.LogInformation("The changed keys of an address were trusted on the user's word");
        OnChanged();

        // What was held for those keys is read again now (for a proven editor's, the backend says so itself).
        RecheckHeldItems();

        return Task.CompletedTask;
    }

    /// <summary>
    /// The user's answer about someone Proton says is an editor of what they share, though DA Drive did not make them one:
    /// what they made reads from now on if they are, and stays held if not (not asked again).
    /// </summary>
    public Task AnswerAboutEditorAsync(string email, bool editor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_backend is not { } backend || !backend.AnswerAboutEditor(email ?? string.Empty, editor))
        {
            throw new ServiceException("Nothing waits for your word about that address.");
        }

        OnChanged();

        return Task.CompletedTask;
    }

    /// <summary>What others share with the user: opened on the Drive page as any folder is, and downloaded as any file is.</summary>
    public async Task<IReadOnlyList<DriveItemInfo>> ListSharedWithMeAsync(CancellationToken cancellationToken)
    {
        var items = await Browse(b => b.SharedWithMeAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

        return [.. items.Select(i => new DriveItemInfo(i.Id, i.ParentId, i.Name, i.IsFolder, i.Size, i.ModifiedUtc, i.Held, SharedEditor: i.SharedEditor))];
    }

    /// <summary>Leaves an item another shares with the user.</summary>
    public async Task LeaveSharedAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfBadSharedId(id);
        await Changing(async b =>
        {
            await b.LeaveSharedAsync(id, cancellationToken).ConfigureAwait(false);

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void ThrowIfBadSharedId(string id)
    {
        if (id is not { Length: > 2 and <= 513 } || id.Count(c => c == '~') != 1 || id.Any(c => char.IsControl(c) || c == '/'))
        {
            throw new ServiceException("That is not an item shared with you.");
        }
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

        // An item at the top of the Drive is its own top folder: a file there is in no encrypted folder and is none (a
        // file holds no header to look for; asking one was refused, and no file at the top could be shared).
        if (!here && top == id && await Browse(b => b.IsFolderAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false) == false)
        {
            return;
        }

        var marked = here || await Browse(b => b.HasNameAsync(top, FolderHeader.FileName, cancellationToken), cancellationToken).ConfigureAwait(false) != false;
        if (marked)
        {
            throw new ServiceException("This is in an encrypted folder, so it is not shared: whoever had the link would get names and content they cannot read, as Proton has them. Share a copy from outside the encrypted folder instead.");
        }
    }
}
