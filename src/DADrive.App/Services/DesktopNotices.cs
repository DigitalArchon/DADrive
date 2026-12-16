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

    /// <summary>Invitations being said just now: the desktop has not answered yet, and they are not said a second time meanwhile. Under <see cref="_gate"/>.</summary>
    private readonly HashSet<string> _saying = new(StringComparer.Ordinal);

    /// <summary>
    /// Invitations the desktop did not take the notice of, each with the look it was tried at: tried again at the next
    /// look, not at every state in between (there are several a second while syncing). Under <see cref="_gate"/>.
    /// </summary>
    private readonly Dictionary<string, int> _triedAt = new(StringComparer.Ordinal);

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
    /// DA Drive on Shared with me when clicked, and tells whether the desktop took it. None in most tests: the notice
    /// given to <see cref="Update"/> is then used, and taken as shown once it returns.
    /// </summary>
    internal Func<string, string, Task<bool>>? SayShared { get; set; }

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
        SayReminder(state.Reminder, remind);

        if (state.ProtonChange is { SyncAnyway: false } change && notify is not null)
        {
            bool offer;
            lock (_gate)
            {
                offer = !_protonChange && MayOffer(_protonChangeOffer);
            }

            if (offer)
            {
                Offer(_protonChangeOffer, Send(notify, "DA Drive: " + MainWindowViewModel.ProtonChangeWords(change).Message,
                    "Syncing has stopped on this computer, and nothing here was changed. It starts again by itself once DA Drive is updated."),
                    () => _protonChange = true);
            }
        }

        SayHeldPrograms(state.HeldPrograms, notify);
        SayOpenFailures(state.OpenFailures, notify);
        SayRefusedMoves(state.RefusedMoves, notify);
        SayMovedExclusions(state.Folders, notify);
        SayRefusedDeletions(state.RefusedDeletions, notify);

        if (state.Invitations is { } invitations)
        {
            SayInvitations(invitations, state.InvitationsLooked, state.Settings.InvitationNotices, notify is null ? null : SayShared ?? (async (summary, body) =>
            {
                await notify(summary, body).ConfigureAwait(false);

                return true;
            }));
        }
    }

    /// <summary>
    /// One kind of notice that counts as said once the desktop has taken it, and is offered again otherwise: no sooner
    /// than <see cref="NoticeTriedAgainAfter"/> later, at the next word from the service. Most were taken for said as soon
    /// as they were sent, so one sent while the desktop had no notification service, or one that did not answer, was
    /// never said (review of 16 December, A4; the refused deletions, and the invitations, were offered again already).
    /// Its fields are under <see cref="_gate"/>.
    /// </summary>
    private sealed class Offering
    {
        /// <summary>A notice of it is with the desktop just now, unanswered: none is sent beside it.</summary>
        public bool Saying;

        /// <summary>When the desktop last did not take one (<see cref="System.Diagnostics.Stopwatch"/>), or 0.</summary>
        public long NotTaken;
    }

    /// <summary>How long after the desktop did not take a notice it is offered again, at the next word from the service.</summary>
    internal TimeSpan NoticeTriedAgainAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether a notice of this kind may be sent now; if so, it is taken to be on its way. Under <see cref="_gate"/>.</summary>
    private bool MayOffer(Offering offering)
    {
        if (offering.Saying || (offering.NotTaken != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(offering.NotTaken) < NoticeTriedAgainAfter))
        {
            return false;
        }

        offering.Saying = true;

        return true;
    }

    /// <summary>Once the desktop has answered: <paramref name="taken"/> (under <see cref="_gate"/>) if it took the notice.</summary>
    private void Offer(Offering offering, Task<bool> saying, Action taken) =>
        _ = saying.ContinueWith(
            done =>
            {
                lock (_gate)
                {
                    offering.Saying = false;
                    if (done.IsCompletedSuccessfully && done.Result)
                    {
                        offering.NotTaken = 0;
                        taken();
                    }
                    else
                    {
                        _ = done.Exception;
                        offering.NotTaken = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// Sends a notice, and says whether the desktop took it: the notice's own answer where it gives one (the app's
    /// connection for notices does, <see cref="SessionDesktop.NotifyAsync"/>), else taken once it is sent.
    /// </summary>
    private static Task<bool> Send(Func<string, string, Task> notify, string summary, string body)
    {
        try
        {
            return Taken(notify(summary, body));
        }
        catch (Exception ex)
        {
            return Task.FromException<bool>(ex);
        }

        static async Task<bool> Taken(Task sent)
        {
            await sent.ConfigureAwait(false);

            return sent is not Task<bool> answered || answered.Result;
        }
    }

    private readonly Offering _reminderOffer = new();
    private readonly Offering _protonChangeOffer = new();
    private readonly Offering _openFailureOffer = new();
    private readonly Offering _refusedMoveOffer = new();
    private readonly Offering _movedExclusionOffer = new();

    /// <summary>The digest of the reminder last read (<see cref="_lastText"/>'s), worked out once for each new text.</summary>
    private string? _lastDigest;

    /// <summary>Says on the desktop why DA Drive is not syncing, once for each reminder, once the desktop has taken it.</summary>
    private void SayReminder(string? text, Func<string, string, Task> remind)
    {
        if (text is null)
        {
            lock (_gate)
            {
                _lastText = _lastDigest = _reminderDigest = null;
            }

            return;
        }

        if (_lastText != text)
        {
            _lastText = text;
            _lastDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }

        var digest = _lastDigest!;
        lock (_gate)
        {
            if (_reminderDigest == digest || !MayOffer(_reminderOffer))
            {
                return;
            }
        }

        Offer(_reminderOffer, Send(remind, "DA Drive is not syncing", text), () => _reminderDigest = digest);
    }

    /// <summary>The newest file that could not be opened that was said; older ones are not said again.</summary>
    private DateTime _openFailureSaid = DateTime.MinValue;

    /// <summary>
    /// Says on the desktop why a file of a folder with files on demand could not be opened: the program that opened it
    /// was given an error, and would not say why. The newest only, when several came at once.
    /// </summary>
    private void SayOpenFailures(IReadOnlyList<OpenFailureInfo>? failures, Func<string, string, Task>? notify)
    {
        if (notify is null)
        {
            return;
        }

        OpenFailureInfo? newest;
        lock (_gate)
        {
            newest = (failures ?? []).Where(f => f.AtUtc > _openFailureSaid).MaxBy(f => f.AtUtc);
            if (newest is null || !MayOffer(_openFailureOffer))
            {
                return;
            }
        }

        Offer(_openFailureOffer, Send(notify, $"DA Drive could not open \"{Path.GetFileName(newest.Path)}\"", "It is on your Drive only, and " + newest.Why), () =>
        {
            if (newest.AtUtc > _openFailureSaid)
            {
                _openFailureSaid = newest.AtUtc;
            }
        });
    }

    private DateTime _movedExclusionSaid;

    private void SayMovedExclusions(IReadOnlyList<FolderInfo> folders, Func<string, string, Task>? notify)
    {
        if (notify is null) return;
        FolderInfo[] changed;
        lock (_gate)
        {
            changed = [.. folders.Where(f => f.MovedExclusion is { } move && move.AtUtc > _movedExclusionSaid)];
            if (changed.Length == 0 || !MayOffer(_movedExclusionOffer)) return;
        }

        // Said once all of them were taken; offered again, all of them, otherwise.
        var newest = changed.Max(f => f.MovedExclusion!.AtUtc);
        var saying = Task.WhenAll(changed.Select(folder => MovedExclusionWords(folder)).Select(words => Send(notify, words.Summary, words.Body)))
            .ContinueWith(done => done.IsCompletedSuccessfully && done.Result.All(taken => taken), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Offer(_movedExclusionOffer, saying, () =>
        {
            if (newest > _movedExclusionSaid)
            {
                _movedExclusionSaid = newest;
            }
        });
    }

    internal static (string Summary, string Body) MovedExclusionWords(FolderInfo folder) => (
        $"A folder move changed what syncs in \"{DisplayText.Name(Path.GetFileName(folder.LocalPath))}\"",
        $"Your rules now exclude items such as \"{DisplayText.Name(folder.MovedExclusion!.Example)}\". DA Drive kept the existing copies here and on Drive. Changes to excluded items won’t sync.");

    /// <summary>The newest refused rename that was said; older ones are not said again.</summary>
    private DateTime _refusedMoveSaid = DateTime.MinValue;

    /// <summary>
    /// Says on the desktop why a rename, move or hard link in a folder with files on demand was refused: the program that
    /// made it was told only "permission denied". The newest only, when several came at once.
    /// </summary>
    private void SayRefusedMoves(IReadOnlyList<RefusedMoveInfo>? refused, Func<string, string, Task>? notify)
    {
        if (notify is null)
        {
            return;
        }

        RefusedMoveInfo? newest;
        lock (_gate)
        {
            newest = (refused ?? []).Where(r => r.AtUtc > _refusedMoveSaid).MaxBy(r => r.AtUtc);
            if (newest is null || !MayOffer(_refusedMoveOffer))
            {
                return;
            }
        }

        var (summary, body) = RefusedMoveWords(newest);
        Offer(_refusedMoveOffer, Send(notify, summary, body), () =>
        {
            if (newest.AtUtc > _refusedMoveSaid)
            {
                _refusedMoveSaid = newest.AtUtc;
            }
        });
    }

    internal static (string Summary, string Body) RefusedMoveWords(RefusedMoveInfo refused) => (
        refused.Link
            ? $"DA Drive did not give \"{Path.GetFileName(refused.Path)}\" a second name"
            : $"DA Drive did not rename or move \"{Path.GetFileName(refused.Path)}\"",
        refused.Why);

    /// <summary>The newest refused request to delete for good that the desktop took a notice of; older ones are not said again. Under <see cref="_gate"/>.</summary>
    private DateTime _refusedDeletionSaid = DateTime.MinValue;

    /// <summary>Whether a notice of a refused deletion is with the desktop just now, unanswered: none is sent beside it. Under <see cref="_gate"/>.</summary>
    private bool _sayingRefusedDeletion;

    /// <summary>When the desktop last did not take such a notice (<see cref="System.Diagnostics.Stopwatch"/>), or 0: it is not tried again at once. Under <see cref="_gate"/>.</summary>
    private long _refusedDeletionNotTaken;

    /// <summary>How long after the desktop did not take a notice of a refused deletion it is offered again, at the next word from the service.</summary>
    internal TimeSpan RefusedDeletionTriedAgainAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Sends a notice of a refused deletion and says whether the desktop took it; what <see cref="Update"/> is given to
    /// notify with, taken for taking it, unless this is set (the app's own connection for notices says).
    /// </summary>
    internal Func<string, string, Task<bool>>? SayRefused { get; set; }

    /// <summary>
    /// Says on the desktop that DA Drive was asked to delete items in the Drive's trash for good and did not, and why.
    /// Whoever asked: the sync service takes that request from any program running as the user, and one that asks
    /// behind their back is told why in its answer, which the user never sees. Asked in the app, the Drive page says
    /// the same. The newest only, when several came at once.
    /// </summary>
    /// <remarks>
    /// Review of 15 December: it was taken for said as soon as it was sent. A desktop that did not take it (no
    /// notification service just then, or none that answered) left it unsaid for good. It counts as said once the
    /// desktop has taken it, and is offered again otherwise, no sooner than <see cref="RefusedDeletionTriedAgainAfter"/>;
    /// the window shows it too, until the user has seen it there.
    /// </remarks>
    private void SayRefusedDeletions(IReadOnlyList<RefusedDeletionInfo>? refused, Func<string, string, Task>? notify)
    {
        if (notify is null)
        {
            return;
        }

        RefusedDeletionInfo? newest;
        lock (_gate)
        {
            newest = (refused ?? []).Where(r => r.AtUtc > _refusedDeletionSaid).MaxBy(r => r.AtUtc);
            if (newest is null || _sayingRefusedDeletion
                || (_refusedDeletionNotTaken != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_refusedDeletionNotTaken) < RefusedDeletionTriedAgainAfter))
            {
                return;
            }

            _sayingRefusedDeletion = true;
        }

        var (summary, body) = RefusedDeletionWords(newest);
        Task<bool> saying;
        try
        {
            saying = SayRefused is { } say ? say(summary, body) : Taken(notify(summary, body));
        }
        catch (Exception ex)
        {
            saying = Task.FromException<bool>(ex);
        }

        _ = saying.ContinueWith(
            done =>
            {
                lock (_gate)
                {
                    _sayingRefusedDeletion = false;
                    if (done.IsCompletedSuccessfully && done.Result)
                    {
                        _refusedDeletionNotTaken = 0;
                        if (newest.AtUtc > _refusedDeletionSaid)
                        {
                            _refusedDeletionSaid = newest.AtUtc;
                        }
                    }
                    else
                    {
                        _ = done.Exception;
                        _refusedDeletionNotTaken = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        static async Task<bool> Taken(Task sent)
        {
            await sent.ConfigureAwait(false);

            return true;
        }
    }

    /// <summary>What is said of a refused request to delete for good: how many items were kept, why, and that a program may have asked.</summary>
    internal static (string Summary, string Body) RefusedDeletionWords(RefusedDeletionInfo refused) => (
        refused.Items == 1 ? "DA Drive did not delete an item for good" : $"DA Drive did not delete {refused.Items:N0} items for good",
        $"It was asked to delete {(refused.Items == 1 ? "it" : "them")} from your Drive's trash. {refused.Why} If it was not you who asked, a program on this computer did.");

    /// <summary>
    /// Says that a program is held, as a notice that opens the window at the question when clicked (set by the app); when
    /// not set, as any notice. Without a tray, the notice is the only way the question reaches the user while the window
    /// is closed.
    /// </summary>
    internal Func<string, string, Task<bool>>? SayHeld { get; set; }

    /// <summary>The programs held by the brake that were said, each once while it is held. Under <see cref="_gate"/>.</summary>
    private readonly HashSet<string> _heldProgramsSaid = new(StringComparer.Ordinal);

    /// <summary>The notices of held programs being offered, by program. Under <see cref="_gate"/>.</summary>
    private readonly Dictionary<string, Offering> _heldProgramOffers = new(StringComparer.Ordinal);

    /// <summary>
    /// Says on the desktop that a program is held by the brake of folders with files on demand: its opens wait for the
    /// user's answer, which the window asks for. Once for each time it is held.
    /// </summary>
    private void SayHeldPrograms(IReadOnlyList<HeldProgramInfo>? held, Func<string, string, Task>? notify)
    {
        if (notify is null)
        {
            return;
        }

        List<(HeldProgramInfo Program, Offering Offering)> fresh;
        lock (_gate)
        {
            var now = (held ?? []).Select(h => h.Key ?? h.Program).ToHashSet(StringComparer.Ordinal);
            _heldProgramsSaid.IntersectWith(now);
            foreach (var gone in _heldProgramOffers.Keys.Where(program => !now.Contains(program)).ToList())
            {
                _heldProgramOffers.Remove(gone);
            }

            fresh = [];
            foreach (var program in (held ?? []).Where(h => !_heldProgramsSaid.Contains(h.Key ?? h.Program)))
            {
                if (!_heldProgramOffers.TryGetValue(program.Key ?? program.Program, out var offering))
                {
                    _heldProgramOffers[program.Key ?? program.Program] = offering = new Offering();
                }

                if (MayOffer(offering))
                {
                    fresh.Add((program, offering));
                }
            }
        }

        var say = SayHeld;
        foreach (var (program, offering) in fresh)
        {
            const string Title = "DA Drive: a program is waiting for your answer";
            var opening = $"\"{program.Program}\" is opening many files that are on your Drive only.";
            var saying = say is not null
                ? Answered(say, Title, opening + " Click here to allow or block it in DA Drive.")
                : Send(notify, Title, opening + " Open DA Drive to allow or block it.");
            Offer(offering, saying, () => _heldProgramsSaid.Add(program.Key ?? program.Program));
        }

        static Task<bool> Answered(Func<string, string, Task<bool>> say, string summary, string body)
        {
            try
            {
                return say(summary, body);
            }
            catch (Exception ex)
            {
                return Task.FromException<bool>(ex);
            }
        }
    }

    /// <summary>
    /// Says on the desktop, once each, that something was shared with the user. An invitation answered, or withdrawn, is
    /// forgotten once it has been missing for a few looks, so the list of those said stays short. The sender's address
    /// is the server's word unless it was checked, and goes in the body, which is never read as markup.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An invitation is remembered as said (and kept as such across starts) only once the desktop has taken its notice:
    /// it was remembered first, so one that could not be shown (no notification service at that moment, or none that
    /// answered in time) was never said, also not after the app started again (second review of 10 December). One not
    /// taken is tried again at the next look.
    /// </para>
    /// <para>
    /// One the Drive page's own list found (<see cref="InvitationNoticeInfo.Listed"/>) is before the user in the
    /// window: it is taken as said, and not said. So is every one the service knows of while the notice is turned off:
    /// turned on again, it does not say those. (The service does not look for invitations while it is off: one that
    /// came meanwhile, and was not listed in the window, is said by the first look after it is turned on.)
    /// </para>
    /// </remarks>
    private void SayInvitations(IReadOnlyList<InvitationNoticeInfo> invitations, int looked, bool on, Func<string, string, Task<bool>>? say)
    {
        var fresh = new List<(string Hash, InvitationNoticeInfo Invitation)>();
        lock (_gate)
        {
            var listed = invitations.Select(i => Short(i.Id)).ToHashSet(StringComparer.Ordinal);
            var changed = false;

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
                        changed = true;
                    }
                }
            }

            _looked = looked;
            foreach (var gone in _triedAt.Keys.Where(tried => !listed.Contains(tried)).ToList())
            {
                _triedAt.Remove(gone);
            }

            foreach (var invitation in invitations)
            {
                var hash = Short(invitation.Id);
                if (_invitationsSaid.Contains(hash))
                {
                    continue;
                }

                if (invitation.Listed || (say is not null && !on))
                {
                    changed |= Remember(hash);
                }
                else if (say is not null && !(_triedAt.TryGetValue(hash, out var tried) && tried == looked) && _saying.Add(hash))
                {
                    fresh.Add((hash, invitation));
                }
            }

            if (changed)
            {
                Save();
            }
        }

        if (fresh.Count == 0 || say is null)
        {
            return;
        }

        const string Where = "Accept or decline it in DA Drive, on the Drive page, under Shared with me.";
        if (fresh.Count > SaidOneByOne)
        {
            // The list is cut at its length: there may be more than it holds.
            var more = invitations.Count >= ServiceState.ListedAtMost ? " or more" : string.Empty;
            Say(say, [.. fresh.Select(f => f.Hash)], looked, $"{fresh.Count}{more} items were shared with you. Accept or decline them in DA Drive, on the Drive page, under Shared with me.");

            return;
        }

        foreach (var (hash, invitation) in fresh)
        {
            var who = invitation.From is { Length: > 0 } from
                ? invitation.Verified ? from : $"Someone giving the address {from} (not checked)"
                : "Someone";
            Say(say, [hash], looked, invitation.Readable
                ? $"{who} shared {(invitation.IsFolder ? "a folder" : "a file")} with you. {Where}"
                : $"{who} shared something with you that cannot be read here: whether it is a file or a folder is not known. It can only be declined, in DA Drive, on the Drive page, under Shared with me.");
        }
    }

    /// <summary>
    /// Sends one notice for the invitations given, and remembers them as said once the desktop has taken it; not
    /// taken, they are tried again at the next look. Never waited for here: the desktop answers when it does.
    /// </summary>
    private void Say(Func<string, string, Task<bool>> say, IReadOnlyList<string> hashes, int looked, string body)
    {
        Task<bool> saying;
        try
        {
            saying = say("DA Drive: shared with you", body);
        }
        catch (Exception ex)
        {
            saying = Task.FromException<bool>(ex);
        }

        if (saying.IsCompleted)
        {
            Said(saying, hashes, looked);
        }
        else
        {
            _ = saying.ContinueWith(done => Said(done, hashes, looked), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void Said(Task<bool> saying, IReadOnlyList<string> hashes, int looked)
    {
        var taken = saying.IsCompletedSuccessfully && saying.Result;
        _ = saying.Exception;
        lock (_gate)
        {
            var added = false;
            foreach (var hash in hashes)
            {
                _saying.Remove(hash);
                if (taken)
                {
                    _triedAt.Remove(hash);
                    added |= Remember(hash);
                }
                else
                {
                    _triedAt[hash] = looked;
                }
            }

            if (added)
            {
                Save();
            }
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
            // After the invitations said: the newest refused deletion, file that did not open and refused rename said,
            // when there are: the tray does not say them again. (Only the refused deletion was handed on: a tray that took
            // over from the window said the last file that did not open again.)
            static string Ticks(DateTime said) => said == DateTime.MinValue ? string.Empty : said.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            List<string> parts = [string.Join(",", _saidInOrder.TakeLast(ServiceState.ListedAtMost)), Ticks(_refusedDeletionSaid), Ticks(_openFailureSaid), Ticks(_refusedMoveSaid), Ticks(_movedExclusionSaid)];
            while (parts.Count > 0 && parts[^1].Length == 0)
            {
                parts.RemoveAt(parts.Count - 1);
            }

            return (_protonChange ? "1" : "0") + _reminderDigest + string.Concat(parts.Select(part => "|" + part));
        }
    }

    internal void Restore(string? saved)
    {
        var parts = saved?.Split('|', 6);
        if (parts is null || parts[0] is not { Length: 1 or 65 } head) return;
        _protonChange = head[0] == '1';
        _reminderDigest = head.Length > 1 ? head[1..] : null;
        lock (_gate)
        {
            _refusedDeletionSaid = Said(2) ?? _refusedDeletionSaid;
            _openFailureSaid = Said(3) ?? _openFailureSaid;
            _refusedMoveSaid = Said(4) ?? _refusedMoveSaid;
            _movedExclusionSaid = Said(5) ?? _movedExclusionSaid;
            if (parts.Length >= 2)
            {
                foreach (var hash in parts[1].Split(',').Where(IsShort).Take(ServiceState.ListedAtMost))
                {
                    Remember(hash);
                }
            }
        }

        DateTime? Said(int index) =>
            parts.Length > index && long.TryParse(parts[index], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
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
            var reading = Task.Run(() => ReadKept(file));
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

    /// <summary>The most that is read of the file: several times what the most invitations kept come to.</summary>
    internal const int ReadAtMost = 64 * 1024;

    /// <summary>
    /// The lines of the file, as far as <see cref="ReadAtMost"/>, and only if it is a plain file: it was read whole,
    /// whatever its length, and whatever stood in its place (a pipe never ends, and a link leads anywhere).
    /// </summary>
    private static string[] ReadKept(string file)
    {
        using var stream = DADrive.Encryption.FolderRecovery.OpenRegularFile(file);
        var buffer = new byte[ReadAtMost];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);

        return Encoding.ASCII.GetString(buffer, 0, read).Split('\n');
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
            Writing = Task.Run(Write);
        }
    }

    /// <summary>The write to the file last started, if any: for a test to wait for before it removes the folder.</summary>
    internal Task Writing { get; private set; } = Task.CompletedTask;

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
