// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Agent.Volumes;
using Proton.Drive.Sdk.Sync.Client;
using Proton.Drive.Sdk.Sync.Client.Authentication;
using Proton.Drive.Sdk.Sync.Client.Authentication.Contracts;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Cryptography;
using Proton.Drive.Sdk.Sync.Client.Volumes;
using Proton.Drive.Sdk.Sync.Client.Volumes.Contracts;
using Proton.Drive.Shared.Client;
using Proton.Drive.Shared.Repository;
using DADrive.Secrets;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Signs in to Proton through the browser, resumes the session at startup, and signs out.
/// </summary>
public sealed class ProtonBackendProvider : IBackendProvider
{
    /// <summary>How long Proton's answer to the end of a session is waited for.</summary>
    internal TimeSpan SignOutLimit { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>For ending the session of a sign-in that was cancelled or failed: the user is waiting on it.</summary>
    private static readonly TimeSpan AbandonLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SetUpLimit = TimeSpan.FromMinutes(2);

    private readonly ILoggerFactory _loggerFactory;
    private readonly ProtonApiSettings _settings;
    private readonly ILogger _logger;

    public ProtonBackendProvider(ILoggerFactory loggerFactory)
        : this(loggerFactory, ProtonApiSettings.Proton)
    {
    }

    internal ProtonBackendProvider(ILoggerFactory loggerFactory, ProtonApiSettings settings)
    {
        _loggerFactory = loggerFactory;
        _settings = settings;
        _logger = loggerFactory.CreateLogger<ProtonBackendProvider>();
    }

    public string Kind => "proton";

    /// <summary>
    /// The account signed in last time, without waiting for Proton: the session is resumed in the background, and
    /// the backend says when it is ready. Nothing is stored without the vault, so there is nothing to restore.
    /// </summary>
    public Task<IDriveBackend?> RestoreAsync(SecretVault? vault, CancellationToken cancellationToken)
    {
        if (ProtonAccountRecord.Load(vault) is not { } account)
        {
            return Task.FromResult<IDriveBackend?>(null);
        }

        var api = ProtonApi.Create(vault, _loggerFactory, _settings);
        var backend = new ProtonDriveBackend(api, account, _loggerFactory.CreateLogger<ProtonDriveBackend>());
        backend.ResumeInBackground();

        return Task.FromResult<IDriveBackend?>(backend);
    }

    public async Task<SignInStart> BeginSignInAsync(SecretVault? vault, CancellationToken cancellationToken)
    {
        // A session left over from an account whose session ended is not used again. What the account's items were
        // last seen as is kept: it is dropped if another account signs in.
        ForgetSession(vault);

        var api = ProtonApi.Create(vault, _loggerFactory, _settings);
        try
        {
            var auth = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.AuthHttpClientName);
            var pending = await ForkSignIn.StartAsync(auth, cancellationToken).ConfigureAwait(false);

            return new SignInStart(pending.Url, CompleteSignInAsync(api, auth, pending, vault, cancellationToken));
        }
        catch
        {
            await api.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> SignOutAsync(IDriveBackend backend, SecretVault? vault, CancellationToken cancellationToken)
    {
        var ended = true;
        if (backend is ProtonDriveBackend proton)
        {
            // Before the vault is cleared: closing the backend afterwards would otherwise save the record again.
            proton.Api.SignatureTimes.Discard();
            ended = await proton.SignOutAsync(SignOutLimit).ConfigureAwait(false);
            proton.Api.LetGoOfVault();
        }

        Forget(vault);

        return ended;
    }

    public async Task SessionEndedAsync(IDriveBackend backend, SecretVault? vault, CancellationToken cancellationToken)
    {
        if (backend is ProtonDriveBackend proton)
        {
            // What was seen signed up to now is saved first, before anything waits on Proton: it is what a server that
            // ends sessions on purpose would have this computer forget, and the goodbye below is the server's to delay.
            try
            {
                await proton.Api.SignatureTimes.SaveAsync(CancellationToken.None).WaitAsync(AbandonLimit, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("The record of signature times was not saved in time as the session ended");
            }

            await proton.SignOutAsync(SignOutLimit).ConfigureAwait(false);
            proton.Api.LetGoOfVault();
        }

        ForgetSession(vault);
    }

    /// <summary>Removes everything stored for the account: the session, the key passphrase, the account record.</summary>
    internal static void Forget(SecretVault? vault)
    {
        if (vault is null)
        {
            return;
        }

        // Every item of the account's: the session, keys, the record of the account, the signature times, and the client
        // ID, which Proton sees on uploads and would link the next account signed in here to this one.
        vault.DeleteAll(VaultRepositoryFactory.ItemPrefix);
        SealedCache.Clear(vault);
    }

    /// <summary>
    /// Removes the session and everything that opens the account (keys, the account record, the client ID), but keeps
    /// when the account's items were last seen signed (<see cref="SignatureTimes"/>): the server can end a session, and
    /// must not wipe that record by doing so.
    /// </summary>
    internal static void ForgetSession(SecretVault? vault) => vault?.DeleteAllBut(VaultRepositoryFactory.ItemPrefix, [SignatureTimes.ItemName, PinnedKeys.ItemName]);

    private async Task<IDriveBackend> CompleteSignInAsync(ProtonApi api, HttpClient auth, ForkSignIn.Pending pending, SecretVault? vault, CancellationToken cancellationToken)
    {
        var authentication = api.Services.GetRequiredService<IAuthenticationService>();
        var forked = false;
        try
        {
            var fork = await ForkSignIn.WaitAsync(auth, pending, _settings.SignInPollInterval, cancellationToken).ConfigureAwait(false);
            forked = true;

            using var setUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            setUp.CancelAfter(SetUpLimit);

            var account = await SetUpSessionAsync(api, authentication, fork, setUp.Token).ConfigureAwait(false);
            account.Save(vault);

            _logger.LogInformation("Signed in to Proton; main volume {VolumeId}", account.VolumeId);

            var backend = new ProtonDriveBackend(api, account, _loggerFactory.CreateLogger<ProtonDriveBackend>());
            backend.SetReady();

            return backend;
        }
        catch (Exception ex)
        {
            if (forked)
            {
                // Proton made a session for DA Drive; it is ended rather than left behind.
                try
                {
                    await authentication.EndSessionAsync().WaitAsync(AbandonLimit, CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning("Proton did not answer the sign-out of the unfinished session in time");
                }
            }

            api.LetGoOfVault();
            ForgetSession(vault);
            await api.DisposeAsync().ConfigureAwait(false);

            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new SignInException("Proton took too long to answer while setting up the account");
            }

            throw;
        }
    }

    /// <summary>
    /// Hands the forked session to Proton's session handling, unlocks the account's keys with the key password, and
    /// finds "My files".
    /// </summary>
    private static async Task<ProtonAccountRecord> SetUpSessionAsync(ProtonApi api, IAuthenticationService authentication, ForkedSession fork, CancellationToken cancellationToken)
    {
        var sessions = api.Services.GetRequiredService<IProtectedRepository<Session>>();
        var passphrases = api.Services.GetRequiredService<IProtectedRepository<KeyPassphrases>>();
        var keyPassword = Encoding.UTF8.GetBytes(fork.KeyPassword);

        // Proton tries every passphrase it has on a key it cannot match by ID, so one entry is enough to start;
        // it is filed under the user's key IDs once they are known.
        passphrases.Set(new KeyPassphrases(new Dictionary<string, ReadOnlyMemory<byte>> { ["fork"] = keyPassword }));
        sessions.Set(new Session
        {
            Id = fork.SessionId,
            AccessToken = fork.AccessToken,
            RefreshToken = fork.RefreshToken,
            Scopes = fork.Scopes.ToImmutableList(),
            UserId = fork.UserId,
            PasswordMode = PasswordMode.Single,
        });

        var started = await authentication.StartSessionAsync(cancellationToken).ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            // Proton's own words are not shown at sign-in; its code is, as a number.
            throw new SignInException($"Proton did not accept the new session (its answer: {(int)started.Response.Code})");
        }

        var user = await api.Services.GetRequiredService<IUserClient>().GetUserAsync(cancellationToken).ConfigureAwait(false);
        if (user.Keys.Count > 0)
        {
            passphrases.Set(new KeyPassphrases(user.Keys.ToDictionary(key => key.Id, _ => (ReadOnlyMemory<byte>)keyPassword)));
        }

        return await AccountOfAsync(api, "The account's keys could not be unlocked with what the browser handed over. Sign in again.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The signed-in account, once its keys are unlocked: checks that they open, and finds "My files" (made if the
    /// account has never used Drive).
    /// </summary>
    private static async Task<ProtonAccountRecord> AccountOfAsync(ProtonApi api, string notUnlocked, CancellationToken cancellationToken)
    {
        var user = await api.Services.GetRequiredService<IUserClient>().GetUserAsync(cancellationToken).ConfigureAwait(false);

        bool unlocked;
        try
        {
            var address = await api.Services.GetRequiredService<IAddressKeyProvider>().GetUserDefaultAddressAsync(cancellationToken).ConfigureAwait(false);
            unlocked = address.GetPrimaryKey().PrivateKeyIsUnlocked;
        }
        catch (Exception ex) when (ex is KeyPassphraseUnavailableException or System.Security.Cryptography.CryptographicException)
        {
            unlocked = false;
        }

        if (!unlocked)
        {
            throw new SignInException(notUnlocked);
        }

        var volume = await MainVolumeAsync(api, cancellationToken).ConfigureAwait(false);

        return new ProtonAccountRecord(user.Id, ShownName(user.EmailAddress), volume.Id, volume.RootShareId, volume.RootLinkId);
    }

    /// <summary>
    /// The account's Drive. A new account may not have one yet: Proton's apps make it on first use, and so does
    /// DA Drive. One that exists but is not active (locked after a password reset) is left for Proton's own apps.
    /// </summary>
    private static async Task<VolumeInfo> MainVolumeAsync(ProtonApi api, CancellationToken cancellationToken)
    {
        var volumes = api.Services.GetRequiredService<IActiveVolumeService>();
        if (await volumes.GetMainVolumeAsync(cancellationToken).ConfigureAwait(false) is { } main)
        {
            return main;
        }

        var all = await api.Services.GetRequiredService<IVolumeClient>().GetVolumesAsync(cancellationToken).ConfigureAwait(false);
        if (all.Any(v => v.Type == VolumeType.Main))
        {
            throw new SignInException("The account's Drive is not active (it may be locked after a password reset). Open Proton Drive in the browser to restore it, then sign in again.");
        }

        return await volumes.CreateMainVolumeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The account's name as shown: the address the server gives, unsigned, so taken only if it looks like one. Anything
    /// else (text of the server's choosing, or one too long to be an address) is not shown.
    /// </summary>
    internal static string ShownName(string? address)
    {
        var plausible = address is { Length: > 2 and <= 254 }
            && address.Count(c => c == '@') == 1
            && address.IndexOf('@') is > 0 and var at && at < address.Length - 1
            && !address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c > '\u007E' && !char.IsLetterOrDigit(c));

        return plausible ? address! : "Your Proton account";
    }
}
