// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Encryption;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// The DA Drive code (<see cref="DADriveCode"/>): made on one of the user's computers, pasted on the others, and kept
/// in the vault. What needs a secret Proton never has takes its key from it: change records, and encrypted folders.
/// It is made, entered, shown and forgotten on its own; turning one of its uses off does not forget it.
/// </summary>
public sealed partial class DADriveService
{
    private const string CodeSecretItem = "code-secret";
    private const string CodeAccountItem = "code-account";

    private const string CodeComesFirst = "Your DA Drive code comes first: create it, or paste the one your other computers use (Account, DA Drive code).";
    private const string NotACode = "That is not a code DA Drive made: it has eight groups of four letters and digits.";

    /// <summary>The code this computer has; null if none.</summary>
    private DADriveCode? _code;

    /// <summary>What is wrong with the code kept here, in words for the user, or null.</summary>
    private string? _codeProblem;

    private bool CodeAvailable => _backend is { Kind: "proton" } && _vault is not null;

    /// <summary>Makes the user's DA Drive code on this computer, and returns it to be shown once and kept by the user.</summary>
    public async Task<string> CreateCodeAsync(CancellationToken cancellationToken)
    {
        string shown;
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var backend = BackendForCode();
            if (_code is not null)
            {
                throw new ServiceException("This computer already has your DA Drive code. Show it to copy it to another computer.");
            }

            // An encrypted folder set up here was made with a code: a new one opens nothing of it, and would be shown
            // (and written on the recovery sheet) as the code of a folder it cannot open.
            if (HasEncryptedFolders)
            {
                throw new ServiceException("An encrypted folder is set up on this computer, so you already have a DA Drive code: the one that folder was made with. Paste that code here (from another of your computers, or from your recovery sheet). A new code would not open the folder.");
            }

            var code = DADriveCode.New();
            KeepCode(code, backend);
            TakeUpRecordsKeptWithoutCode(backend);
            shown = code.ToString();
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();

        return shown;
    }

    /// <summary>Takes the code made on another of the user's computers, as typed or pasted.</summary>
    /// <remarks>
    /// Nothing on the Drive is asked whether the code is the right one: what is locked with it says so where it is
    /// used (joining change records, adding an encrypted folder), and <see cref="DADriveCode.Check"/> lets the user compare.
    /// </remarks>
    /// <param name="choosing">
    /// A passphrase chosen now: held to the minimum strength. One chosen before is taken as it is, so that a change in
    /// how strength is estimated never locks the user out of their own folders on another computer.
    /// </param>
    public async Task EnterCodeAsync(string typed, CancellationToken cancellationToken, bool passphrase = false, bool choosing = false)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var backend = BackendForCode();
            if (passphrase && Passphrase.Problem(typed) is { } problem)
                throw new ServiceException(problem);
            DADriveCode code;
            try
            {
                if (passphrase && choosing && System.Text.Encoding.UTF8.GetByteCount(typed) > Passphrase.MostBytesChosen)
                    throw new ServiceException($"A passphrase is at most {Passphrase.MostBytesChosen:N0} bytes long (as UTF-8: about as many letters of the Latin alphabet, a third as many in some scripts).");
                if (passphrase && choosing && !Passphrase.Estimate(typed).Accepted)
                    throw new ServiceException("Use at least 16 characters and 70 estimated bits. Add unrelated words or randomly chosen characters.");
                code = passphrase ? DADriveCode.FromPassphrase(typed, backend.AccountId) : DADriveCode.Parse(typed) ?? throw new ServiceException(NotACode);
            }
            catch (ArgumentException)
            {
                throw new ServiceException("Enter complete Unicode characters.");
            }
            catch (InvalidOperationException ex)
            {
                throw new ServiceException(ex.Message);
            }

            // A passphrase is stretched for the account's own uses now, outside any lock: the state shows its check.
            _ = await Task.Run(() => code.Check, cancellationToken).ConfigureAwait(false);
            if (_code is { } held)
            {
                if (held.SameAs(code))
                {
                    return;
                }

                throw new ServiceException("This computer already has a DA Drive code, and it is not this one. If this is the one your other computers use, forget the one here first.");
            }

            // The encrypted folders set up here are locked with a code: one that does not open their headers is not
            // theirs, and the recovery sheet would pair it with headers it does not open.
            ThrowIfNotTheCodeOfFoldersHere(code);
            await RecoverArchiveKeysAsync(backend, code, cancellationToken).ConfigureAwait(false);
            KeepCode(code, backend);
            TakeUpRecordsKeptWithoutCode(backend);

        }
        finally
        {
            _changes.Release();
        }

        OnChanged();

        // An encrypted folder that was not synced for want of the code (or of its key, which the code gets back) is
        // now: started by itself, not while whoever pasted the code waits. So is a folder that waited for change records
        // kept from before (a sign-out), taken up again with the code.
        _ = Task.Run(StartEncryptedFoldersWaitingAsync);
    }

    // A completed archive never starts an engine simply to recover its key. Verify the header against the
    // recorded folder ID first, before accepting the account code or pairing it with the recovery sheet.
    private async Task RecoverArchiveKeysAsync(IDriveBackend backend, DADriveCode code, CancellationToken cancellationToken)
    {
        var recovered = new List<(string Id, FolderKey Key, byte[] Header)>();
        foreach (var folder in _folders.Folders.Where(f => f.Encrypted && f.Archive is { OwnCode: false } && KeptKeyOf(f) is null))
        {
            var header = FolderHeader.FromText(folder.Archive!.Header);
            if (header is null)
            {
                // Older archive lists did not include the wrapped header.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(EncryptedAskLimit);
                header = (await ReadHeaderAsync(RawClient(backend), folder.RemoteFolderId, limit.Token).ConfigureAwait(false))?.Content;
            }

            if (header is null)
            {
                throw new ServiceException("An archive header is missing. Restore the header from a recovery sheet and try again.");
            }

            try
            {
                var key = await Task.Run(() => FolderHeader.Open(code, header, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (key.IdText != folder.EncryptedFolderId)
                {
                    throw new ServiceException("The encrypted archive header belongs to another folder.");
                }

                recovered.Add((folder.RemoteFolderId, key, header));
            }
            catch (FolderHeaderException)
            {
                throw new ServiceException("That code does not open the encrypted archives set up here. Check your DA Drive code.");
            }
        }

        foreach (var entry in recovered)
        {
            Keep(entry.Id, entry.Key, entry.Header, archive: true);
        }
    }

    private async Task StartEncryptedFoldersWaitingAsync()
    {
        try
        {
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            List<Configuration.SyncFolder> waiting;
            lock (_lock)
            {
                waiting = [.. _folders.Folders.Where(f => f.Encrypted && !f.Paused && !_engines.ContainsKey(f.Id))];
            }

            foreach (var folder in waiting)
            {
                await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
            }

            await StartWaitingFoldersAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                _logger.LogWarning("An encrypted folder could not be started after the code was pasted: {ExceptionType}", ex.GetType().Name);
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>The code, to copy to another computer or to somewhere safe.</summary>
    public string ShowCode() => _code?.ToString() ?? throw new ServiceException("This computer has no DA Drive code yet");

    /// <summary>
    /// Forgets the code on this computer. Refused while something here is locked with it: that would be left running
    /// without its key, or silently stop.
    /// </summary>
    public async Task ForgetCodeAsync(CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_records is not null)
            {
                throw new ServiceException("Change records are locked with the code. Turn them off on this computer first.");
            }

            if (HasEncryptedFolders)
            {
                throw new ServiceException("An encrypted folder synced here is locked with the code. Remove it from the list of sync folders first (its files stay where they are).");
            }

            if (!ForgetCodeKept())
            {
                throw new ServiceException("The code kept on this computer could not be deleted. Try again.");
            }

            lock (_lock)
            {
                _code = null;
                _codeProblem = null;

                // What the Drive page found encrypted stays so, and is locked from now on.
                _browsing?.LockAll();
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// A passphrase entered as one chosen before (not chosen here, so not held to the minimum then) opens what is locked
    /// with it already, but locks nothing new while it is below the minimum: a new encrypted folder, or change records
    /// started anew. One chosen here met the minimum when it was chosen; estimates can change, so it is asked again.
    /// </summary>
    private static void ThrowIfTooWeakForNewData(DADriveCode code)
    {
        // Longer than a passphrase can be chosen: what it opens stays open, but nothing new is locked with it. The
        // recovery tools read at most 16,384 bytes of it from a pipe, and one longer than that made a folder they could
        // not open (review of rc.12).
        if (code.IsPassphrase && System.Text.Encoding.UTF8.GetByteCount(code.ToString()) > Passphrase.MostBytesChosen)
        {
            throw new ServiceException($"This passphrase opens what is locked with it already, but is longer than a passphrase can be chosen ({Passphrase.MostBytesChosen:N0} bytes). To make a new encrypted folder or start change records, forget it on this computer and choose a shorter one.");
        }

        if (code.IsPassphrase && !Passphrase.Estimate(code.ToString()).Accepted)
        {
            throw new ServiceException("This passphrase opens what is locked with it already, but is below the minimum for anything new (at least 16 characters and 70 estimated bits). To make a new encrypted folder or start change records, forget it on this computer and choose a stronger one.");
        }
    }

    /// <summary>At start, with an account signed in: the code kept from before is taken up again.</summary>
    private void TakeUpCode(IDriveBackend backend)
    {
        if (_vault is null || backend.Kind != "proton")
        {
            return;
        }

        // Whatever was in use before (an earlier session's, perhaps another account's): what the vault holds decides.
        lock (_lock)
        {
            _code = null;
            _codeProblem = null;
        }

        try
        {
            TakeOverCodeFromRecords();
            if (_vault.Read(CodeSecretItem) is not { } secret)
            {
                return;
            }

            // Whose it is was written before the code itself, so a code without it was not kept by this version: it is
            // taken as this account's. A code is not thrown away for a doubt; it may be the only copy.
            var account = _vault.ReadString(CodeAccountItem);
            if (account is null)
            {
                _vault.WriteString(CodeAccountItem, backend.AccountId);
            }
            else if (account != backend.AccountId)
            {
                // Another account's: of no use here, and not this account's to delete. (Which account this is, is the
                // server's word. The user is asked which account the computer is for before anything of it goes: see
                // AnotherAccountThanSetUp.)
                lock (_lock)
                {
                    _codeProblem = "The DA Drive code kept on this computer is another Proton account's. It is not used. To use a code with this account, forget that one first.";
                }

                return;
            }

            var code = DADriveCode.FromVault(secret, backend.AccountId);
            _ = code.Check;
            lock (_lock)
            {
                _code = code;
                _codeProblem = null;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or Secrets.VaultItemUnreadableException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The DA Drive code kept here could not be read: {ExceptionType}", ex.GetType().Name);
            lock (_lock)
            {
                _codeProblem = "The DA Drive code kept on this computer could not be read. Paste it again (from another of your computers, or from where you keep it).";
            }
        }
    }

    /// <summary>
    /// Before it had a card of its own, the code was kept as change records' own, and only while they were on: taken
    /// over as the DA Drive code, once. Whose it is goes in first, the code after, and the old copy goes last: stopped
    /// at any point, the next start finds either the old copy still there or the new one whole.
    /// </summary>
    private void TakeOverCodeFromRecords()
    {
        byte[]? before;
        try
        {
            before = _vault!.Read(RecordsCodeItemBefore);
        }
        catch (Exception ex) when (ex is InvalidDataException or Secrets.VaultItemUnreadableException)
        {
            // Nothing can be read from it, now or later: not met again at every start.
            _logger.LogWarning("The code kept by change records from before could not be read ({ExceptionType}); it is dropped", ex.GetType().Name);
            _vault!.Delete(RecordsCodeItemBefore);

            return;
        }

        if (before is null)
        {
            return;
        }

        if (_vault.Read(CodeSecretItem) is null && _vault.ReadString(RecordsAccountItem) is { } account)
        {
            _vault.WriteString(CodeAccountItem, account);
            _vault.Write(CodeSecretItem, before);
        }

        _vault.Delete(RecordsCodeItemBefore);
    }

    /// <summary>Deletes the code from the vault; false if it could not be.</summary>
    private bool ForgetCodeKept()
    {
        try
        {
            _vault?.DeleteAll("code-");

            // And a copy from before the code had its card, which would otherwise be taken over again at the next start.
            _vault?.Delete(RecordsCodeItemBefore);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The DA Drive code kept here could not be deleted ({ExceptionType})", ex.GetType().Name);

            return false;
        }
    }

    /// <summary>The account the code is kept for. Called with the change lock held.</summary>
    private IDriveBackend BackendForCode()
    {
        ThrowIfOtherAccount();
        var backend = _backend;
        if (backend is null || !_backendReady)
        {
            throw new ServiceException("Sign in first");
        }

        if (!CodeAvailable)
        {
            throw new ServiceException(_vault is null
                ? "The DA Drive code is kept in the desktop keyring, which DA Drive could not use."
                : "The DA Drive code is for a Proton Drive only.");
        }

        return backend;
    }

    private void KeepCode(DADriveCode code, IDriveBackend backend)
    {
        try
        {
            // Whose it is first: a code is never in the vault without it, whatever stops this half-way.
            _vault!.WriteString(CodeAccountItem, backend.AccountId);
            _vault.Write(CodeSecretItem, code.ForVault());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The DA Drive code could not be kept ({ExceptionType})", ex.GetType().Name);
            throw new ServiceException("The code could not be saved on this computer, so it is not in use. Try again.");
        }

        lock (_lock)
        {
            _code = code;
            _codeProblem = null;

            // What the Drive page found locked for want of the code is looked at again.
            _browsing?.LookAgainAtLocked();
        }
    }

    /// <summary>What the app shows of the code. Called under the lock.</summary>
    private CodeInfo DescribeCode() => new(CodeAvailable, _code is not null, _code?.Check, _codeProblem);
}
