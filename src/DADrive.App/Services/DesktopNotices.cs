// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// Remember notifications across opening the window and returning to the tray; and the invitations said, across starts
/// of the app too (<see cref="KeepIn"/>).
/// </summary>
internal sealed class DesktopNotices
{
    internal static DesktopNotices Current { get; } = new();
    private string? _lastText;
    private string? _reminderDigest;
    private bool _protonChange;

    private readonly Lock _gate = new();

    /// <summary>Invitations already said on the desktop, by a short hash of their IDs: each is said once. Under <see cref="_gate"/>.</summary>
    private readonly HashSet<string> _invitationsSaid = new(StringComparer.Ordinal);

    /// <summary>The same, oldest first: the oldest go first when there are too many to keep. Under <see cref="_gate"/>.</summary>
    private readonly List<string> _saidInOrder = [];

    /// <summary>How many looks for invitations in a row each said invitation has been missing from. Under <see cref="_gate"/>.</summary>
    private readonly Dictionary<string, int> _missing = new(StringComparer.Ordinal);

    /// <summary>The look for invitations last seen (<see cref="ServiceState.InvitationsLooked"/>).</summary>
    private int? _looked;

    /// <summary>The most invitations said one by one at once; more than that are said together.</summary>
    internal const int SaidOneByOne = 3;

    /// <summary>The most invitations remembered as said: more than the service ever reads at once.</summary>
    internal const int KeptAtMost = 1000;

    /// <summary>
    /// How many looks in a row an invitation said must be missing from before it is forgotten (and said again, should it
    /// come back). One empty answer, or a long list in another order, had every invitation said again.
    /// </summary>
    internal const int ForgottenAfter = 2;

    /// <summary>
    /// How an invitation is said on the desktop, in place of the notice given to <see cref="Update"/>: one that opens
    /// DA Drive on Shared with me when clicked. None in tests.
    /// </summary>
    internal Func<string, string, Task>? SayShared { get; set; }

    /// <param name="file">Where the invitations said are kept, across starts of the app; none, in memory only.</param>
    internal DesktopNotices(string? file = null)
    {
        if (file is not null)
        {
            KeepIn(file, ReadLimit);
        }
    }

    /// <summary>How long the file of invitations said is waited for at start: it is in the home folder, which may be on a share.</summary>
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(2);

    internal void Update(ServiceState state, Func<string, string, Task> remind, Func<string, string, Task>? notify)
    {
        if (state.Reminder is not { } text)
        {
            _lastText = _reminderDigest = null;
        }
        else if (_lastText != text)
        {
            _lastText = text;
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            if (_reminderDigest != digest)
            {
                _reminderDigest = digest;
                _ = remind("DA Drive is not syncing", text);
            }
        }

        if (!_protonChange && state.ProtonChange is { SyncAnyway: false } change && notify is not null)
        {
            _protonChange = true;
            _ = notify("DA Drive: " + MainWindowViewModel.ProtonChangeWords(change).Message,
                "Syncing has stopped on this computer, and nothing here was changed. It starts again by itself once DA Drive is updated.");
        }

        if (state.Invitations is { } invitations)
        {
            SayInvitations(invitations, state.InvitationsLooked, state.Settings.InvitationNotices, notify is null ? null : SayShared ?? notify);
        }
    }

    /// <summary>
    /// Says on the desktop, once each, that something was shared with the user. An invitation answered, or withdrawn, is
    /// forgotten once it has been missing for a few looks, so the list of those said stays short. The sender's address
    /// is the server's word unless it was checked, and goes in the body, which is never read as markup. With the notice
    /// turned off, invitations are taken as said: turned on again, it does not say those that were waiting all along.
    /// </summary>
    private void SayInvitations(IReadOnlyList<InvitationNoticeInfo> invitations, int looked, bool on, Func<string, string, Task>? notify)
    {
        List<InvitationNoticeInfo> fresh;
        lock (_gate)
        {
            var listed = invitations.Select(i => Short(i.Id)).ToHashSet(StringComparer.Ordinal);
            var forgotten = false;

            // A list cut at its length says nothing of what is missing from it.
            if (_looked != looked && invitations.Count < ServiceState.ListedAtMost)
            {
                foreach (var said in _saidInOrder.ToList())
                {
                    if (listed.Contains(said))
                    {
                        _missing.Remove(said);
                    }
                    else if ((_missing[said] = _missing.GetValueOrDefault(said) + 1) >= ForgottenAfter)
                    {
                        Forget(said);
                        forgotten = true;
                    }
                }
            }

            _looked = looked;
            fresh = [.. invitations.Where(i => !_invitationsSaid.Contains(Short(i.Id))).DistinctBy(i => Short(i.Id))];
            if (notify is not null)
            {
                foreach (var invitation in fresh)
                {
                    Remember(Short(invitation.Id));
                }
            }

            if (forgotten || (fresh.Count > 0 && notify is not null))
            {
                Save();
            }
        }

        if (fresh.Count == 0 || notify is null || !on)
        {
            return;
        }

        const string Where = "Accept or decline it in DA Drive, on the Drive page, under Shared with me.";
        if (fresh.Count > SaidOneByOne)
        {
            // The list is cut at its length: there may be more than it holds.
            var more = invitations.Count >= ServiceState.ListedAtMost ? " or more" : string.Empty;
            _ = notify("DA Drive: shared with you", $"{fresh.Count}{more} items were shared with you. Accept or decline them in DA Drive, on the Drive page, under Shared with me.");

            return;
        }

        foreach (var invitation in fresh)
        {
            var who = invitation.From is { Length: > 0 } from
                ? invitation.Verified ? from : $"Someone giving the address {from} (not checked)"
                : "Someone";
            _ = notify("DA Drive: shared with you", invitation.Readable
                ? $"{who} shared {(invitation.IsFolder ? "a folder" : "a file")} with you. {Where}"
                : $"{who} shared something with you that cannot be read here: whether it is a file or a folder is not known. It can only be declined, in DA Drive, on the Drive page, under Shared with me.");
        }
    }

    /// <summary>Invitations shown in the app's list (Shared with me): the user has seen them there, and they are not said on the desktop.</summary>
    internal void Seen(IEnumerable<string> ids)
    {
        lock (_gate)
        {
            var added = false;
            foreach (var hash in ids.Select(Short))
            {
                _missing.Remove(hash);
                added |= Remember(hash);
            }

            if (added)
            {
                Save();
            }
        }
    }

    /// <summary>Remembers an invitation as said; the oldest is let go of past <see cref="KeptAtMost"/>. Under <see cref="_gate"/>.</summary>
    private bool Remember(string hash)
    {
        if (!_invitationsSaid.Add(hash))
        {
            return false;
        }

        _saidInOrder.Add(hash);
        while (_saidInOrder.Count > KeptAtMost)
        {
            Forget(_saidInOrder[0]);
        }

        return true;
    }

    private void Forget(string hash)
    {
        _invitationsSaid.Remove(hash);
        _saidInOrder.Remove(hash);
        _missing.Remove(hash);
    }

    /// <summary>A short hash of an invitation's ID: what is kept of it, and passed on to the tray, not the ID itself.</summary>
    private static string Short(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 8));

    private static bool IsShort(string text) => text.Length == 16 && text.All(char.IsAsciiHexDigitLower);

    internal string Export()
    {
        lock (_gate)
        {
            return (_protonChange ? "1" : "0") + _reminderDigest + (_saidInOrder.Count > 0 ? "|" + string.Join(",", _saidInOrder.TakeLast(ServiceState.ListedAtMost)) : string.Empty);
        }
    }

    internal void Restore(string? saved)
    {
        var parts = saved?.Split('|', 2);
        if (parts is null || parts[0] is not { Length: 1 or 65 } head) return;
        _protonChange = head[0] == '1';
        _reminderDigest = head.Length > 1 ? head[1..] : null;
        if (parts.Length == 2)
        {
            lock (_gate)
            {
                foreach (var hash in parts[1].Split(',').Where(IsShort).Take(ServiceState.ListedAtMost))
                {
                    Remember(hash);
                }
            }
        }
    }

    // --- Kept across starts

    /// <summary>
    /// Where the invitations said are kept: <c>$XDG_STATE_HOME/dadrive/invitations-said</c>, by default under
    /// <c>~/.local/state</c>. Short hashes only, one to a line, the most recent last.
    /// </summary>
    internal static string DefaultFile() => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } state && Path.IsPathRooted(state)
            ? state
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"),
        AppFolders.Name,
        "invitations-said");

    private string? _file;

    /// <summary>
    /// Keeps the invitations said in a file from now on, and takes those it holds: every start of the app said every
    /// invitation waiting all over again (review of 10 December). Read off the caller's thread and waited for no longer
    /// than <paramref name="readLimit"/>: a home folder that does not answer leaves only those said from now on.
    /// </summary>
    internal void KeepIn(string file, TimeSpan readLimit)
    {
        string[]? lines = null;
        try
        {
            var reading = Task.Run(() => File.ReadAllLines(file));
            _ = reading.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (reading.Wait(readLimit))
            {
                lines = reading.Result;
            }
        }
        catch (AggregateException)
        {
            // None kept yet, or not readable: those said from now on are kept.
        }

        lock (_gate)
        {
            _file = file;
            foreach (var hash in (lines ?? []).Where(IsShort).TakeLast(KeptAtMost))
            {
                Remember(hash);
            }
        }
    }

    private int _writing;
    private volatile bool _toWrite;

    /// <summary>Writes the invitations said to the file, off the caller's thread, one write at a time; one stuck on a share holds no one up.</summary>
    private void Save()
    {
        if (_file is null)
        {
            return;
        }

        _toWrite = true;
        if (Interlocked.Exchange(ref _writing, 1) == 0)
        {
            _ = Task.Run(Write);
        }
    }

    private void Write()
    {
        try
        {
            while (_toWrite)
            {
                _toWrite = false;
                string file;
                string text;
                lock (_gate)
                {
                    file = _file!;
                    text = string.Concat(_saidInOrder.Select(h => h + "\n"));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(file)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var staged = file + ".new";
                using (var stream = new FileStream(staged, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                {
                    stream.Write(Encoding.ASCII.GetBytes(text));
                }

                File.Move(staged, file, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not kept: at the next start, what is waiting is said again.
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
            if (_toWrite)
            {
                Save();
            }
        }
    }
}
