// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Secrets;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Encrypted;

/// <summary>
/// What this computer knows, for good, of the folders at the top of the Drive that it cannot place by itself: whether
/// each is plain or one of the user's encrypted folders, by the user's word, by having made it here, or by having seen
/// its header once.
/// </summary>
/// <remarks>
/// <para>
/// An encrypted folder that is not set up on this computer is known only by its header, which the server lists. A server
/// that has the account's keys could leave the header out, and have the Drive page put a file into the folder, or rename
/// one there, with Proton's encryption alone. Nothing here can show that a folder is plain: only the user can say so. So
/// before the Drive page changes anything under a folder at the top that holds no header and is not known here, the
/// user is asked once, and the answer kept. A header seen once is kept as well: hidden later, it does not make the folder
/// plain (review of 6 December, point 3).
/// </para>
/// <para>
/// Kept in the vault (encrypted, out of the server's reach), with the encrypted folders' keys, and deleted with them at
/// sign-out. Rarely written: once per folder.
/// </para>
/// </remarks>
internal sealed class TopFolderAnswers(SecretVault? vault, string itemName, ILogger logger)
{
    private const int Format = 1;

    /// <param name="Encrypted">One of the user's encrypted folders (true), or a plain one.</param>
    /// <param name="How">"user" (the user said), "made" (made plain on this computer), or "header" (its header was seen).</param>
    internal sealed record Answer(bool Encrypted, string How, DateTime AtUtc);

    private sealed class Stored
    {
        public int V { get; init; }

        public Dictionary<string, Answer> Folders { get; init; } = [];
    }

    private readonly Lock _lock = new();
    private Dictionary<string, Answer>? _folders;

    /// <summary>Whether the folder is known to be encrypted (true) or plain (false); null if nothing is known of it here.</summary>
    public bool? Of(string folderId)
    {
        lock (_lock)
        {
            return Loaded().TryGetValue(folderId, out var answer) ? answer.Encrypted : null;
        }
    }

    /// <summary>
    /// Keeps what is known of a folder. An encrypted folder stays encrypted: only the user's own word changes that (a
    /// folder they had said was encrypted, by mistake), never a header that is no longer seen or a plain folder made here.
    /// </summary>
    public void Set(string folderId, bool encrypted, string how)
    {
        lock (_lock)
        {
            var known = Loaded();
            if (known.TryGetValue(folderId, out var before) && before.Encrypted && !encrypted && how != "user")
            {
                return;
            }

            if (before is not null && before.Encrypted == encrypted && before.How == how)
            {
                return;
            }

            known[folderId] = new Answer(encrypted, how, DateTime.UtcNow);
            try
            {
                vault?.Write(itemName, JsonSerializer.SerializeToUtf8Bytes(new Stored { V = Format, Folders = known }));
            }
            catch (IOException ex)
            {
                logger.LogWarning("What is known of the folders at the top of the Drive could not be written ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    /// <summary>Forgets everything (signed out): read again from the vault at the next use.</summary>
    public void Forget()
    {
        lock (_lock)
        {
            _folders = null;
        }
    }

    private Dictionary<string, Answer> Loaded()
    {
        if (_folders is { } known)
        {
            return known;
        }

        try
        {
            if (vault?.Read(itemName) is { } bytes && JsonSerializer.Deserialize<Stored>(bytes) is { V: Format } stored)
            {
                return _folders = new Dictionary<string, Answer>(stored.Folders, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is VaultItemUnreadableException or IOException or JsonException)
        {
            // Asked again: the user says once more what each is.
            logger.LogWarning("What is known of the folders at the top of the Drive could not be read ({ExceptionType}); asked again", ex.GetType().Name);
        }

        return _folders = new Dictionary<string, Answer>(StringComparer.Ordinal);
    }
}
