// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Ipc;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private const string AppLockItem = "app-lock-v1";
    private readonly SemaphoreSlim _authentication = new(1, 1);
    private volatile bool _appLocked;
    private volatile bool _hasLock;
    private long _accessGeneration;
    private long _retryUnlock;
    internal long AccessGeneration => Interlocked.Read(ref _accessGeneration);
    internal bool AppLocked => _appLocked;

    internal void LockApp()
    {
        if (!_hasLock) return;
        _appLocked = true;
        Interlocked.Increment(ref _accessGeneration);
        ForgetListings();
        OnChanged();
    }

    internal static byte[] Derive(string password, byte[] salt)
    {
        if (password.Length is < 10 or > 256 || string.IsNullOrWhiteSpace(password))
            throw new ServiceException("Use a passphrase of 10 to 256 characters.");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
    }

    internal async Task AuthenticateAsync(string action, string password, CancellationToken token)
    {
        if (!await _authentication.WaitAsync(0, token).ConfigureAwait(false)) throw new ServiceException("Authentication is in progress.");
        var generation = AccessGeneration;
        try
        {
            var vault = _vault ?? throw new ServiceException("Unlock the desktop keyring and try again.");
            if (Environment.TickCount64 < _retryUnlock) throw new ServiceException("Wait a moment before trying again.");
            var saved = vault.ReadLimited(AppLockItem, 1024);
            var setup = action == Methods.EnableAppLock;
            if (setup ? _hasLock || saved != null || _backend is null : saved?.Length != 48)
                throw new ServiceException("The app lock cannot be changed in its current state.");
            var salt = setup ? RandomNumberGenerator.GetBytes(16) : saved![..16];
            var hash = await Task.Run(() => Derive(password, salt), token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (AccessGeneration != generation) throw new ServiceException("The lock changed. Please try again.");
                if (setup)
                {
                    vault.Write(AppLockItem, [.. salt, .. hash]);
                    _hasLock = true;
                }
                else if (!CryptographicOperations.FixedTimeEquals(hash, saved.AsSpan(16)))
                {
                    _retryUnlock = Environment.TickCount64 + 1500;
                    throw new ServiceException("The passphrase did not match.");
                }
                else if (action == Methods.DisableAppLock && !_appLocked)
                {
                    vault.Delete(AppLockItem);
                    _hasLock = false;
                }
                else if (action == Methods.UnlockApp) _appLocked = false;
            }
            finally { CryptographicOperations.ZeroMemory(hash); }
        }
        finally { _authentication.Release(); }
        OnChanged();
    }
}
