// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>Remember notifications across opening the window and returning to the tray.</summary>
internal sealed class DesktopNotices
{
    internal static DesktopNotices Current { get; } = new();
    private string? _lastText;
    private string? _reminderDigest;
    private bool _protonChange;

    /// <summary>Invitations already said on the desktop, by a short hash of their IDs: each is said once.</summary>
    private readonly HashSet<string> _invitationsSaid = new(StringComparer.Ordinal);

    /// <summary>The most invitations said one by one at once; more than that are said together.</summary>
    internal const int SaidOneByOne = 3;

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
            SayInvitations(invitations, notify);
        }
    }

    /// <summary>
    /// Says on the desktop, once each, that something was shared with the user. An invitation answered, or withdrawn, is
    /// forgotten, so the list of those said stays short. The sender's address is the server's word unless it was checked,
    /// and goes in the body, which is never read as markup.
    /// </summary>
    private void SayInvitations(IReadOnlyList<InvitationNoticeInfo> invitations, Func<string, string, Task>? notify)
    {
        var fresh = invitations.Where(i => !_invitationsSaid.Contains(Short(i.Id))).ToList();
        _invitationsSaid.IntersectWith(invitations.Select(i => Short(i.Id)));
        if (fresh.Count == 0 || notify is null)
        {
            return;
        }

        _invitationsSaid.UnionWith(fresh.Select(i => Short(i.Id)));
        const string Where = "Accept or decline it in DA Drive, on the Drive page, under Shared with me.";
        if (fresh.Count > SaidOneByOne)
        {
            _ = notify("DA Drive: shared with you", $"{fresh.Count} items were shared with you. Accept or decline them in DA Drive, on the Drive page, under Shared with me.");

            return;
        }

        foreach (var invitation in fresh)
        {
            var what = invitation.IsFolder ? "a folder" : "a file";
            var who = invitation.From is { Length: > 0 } from
                ? invitation.Verified ? from : $"Someone giving the address {from} (not checked)"
                : "Someone";
            _ = notify("DA Drive: shared with you", $"{who} shared {what} with you. {Where}");
        }
    }

    /// <summary>A short hash of an invitation's ID: what is kept of it, and passed on to the tray, not the ID itself.</summary>
    private static string Short(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 8));

    internal string Export() =>
        (_protonChange ? "1" : "0") + _reminderDigest + (_invitationsSaid.Count > 0 ? "|" + string.Join(",", _invitationsSaid.Order(StringComparer.Ordinal).Take(ServiceState.ListedAtMost)) : string.Empty);

    internal void Restore(string? saved)
    {
        var parts = saved?.Split('|', 2);
        if (parts is null || parts[0] is not { Length: 1 or 65 } head) return;
        _protonChange = head[0] == '1';
        _reminderDigest = head.Length > 1 ? head[1..] : null;
        if (parts.Length == 2)
        {
            _invitationsSaid.UnionWith(parts[1].Split(',').Where(h => h.Length == 16 && h.All(char.IsAsciiHexDigitLower)).Take(ServiceState.ListedAtMost));
        }
    }
}
