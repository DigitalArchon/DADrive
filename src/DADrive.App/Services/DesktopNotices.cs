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
    }

    internal string Export() => (_protonChange ? "1" : "0") + _reminderDigest;

    internal void Restore(string? saved)
    {
        if (saved is not { Length: 1 or 65 }) return;
        _protonChange = saved[0] == '1';
        _reminderDigest = saved.Length > 1 ? saved[1..] : null;
    }
}
