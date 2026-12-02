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
/// Signs in to Proton (with the password typed into DA Drive, or through the browser), resumes the session at startup,
/// and signs out.
/// </summary>
public sealed class ProtonBackendProvider : IBackendProvider
{
    private static readonly TimeSpan SignOutLimit = TimeSpan.FromSeconds(10);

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

    /// <summary>
    /// Signs in with the password typed into DA Drive, with Proton's own sign-in code (as its desktop apps sign in): the
    /// password is proved to Proton by SRP, never sent, and the key password is worked out from it here. So no page the
    /// server sends ever has the password, which would otherwise be enough to work out the account's keys.
    /// </summary>
    public async Task<PasswordSignInStep> SignInWithPasswordAsync(SecretVault? vault, string username, string password, CancellationToken cancellationToken)
    {
        ForgetSession(vault);

        var api = ProtonApi.Create(vault, _loggerFactory, _settings);
        var signIn = new PasswordSignIn(this, api, vault);
        try
        {
            var authentication = api.Services.GetRequiredService<IAuthenticationService>();
            StartSessionResult result;
            try
            {
                result = await authentication.AuthenticateWithPasswordAsync(new System.Net.NetworkCredential(username, password), cancellationToken).ConfigureAwait(false);
            }
            catch (Proton.Cryptography.Srp.SrpException)
            {
                // The SRP parameters the server sent did not check out (the modulus is not one Proton signed): no proof
                // of the password was made from them.
                throw new SignInException(PasswordSignIn.Refusal(ResponseCode.SrpError));
            }

            return await signIn.StepAsync(result, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await signIn.DisposeAsync().ConfigureAwait(false);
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
    }

    /// <summary>
    /// Removes the session and everything that opens the account (keys, the account record, the client ID), but keeps
    /// when the account's items were last seen signed (<see cref="SignatureTimes"/>): the server can end a session, and
    /// must not wipe that record by doing so.
    /// </summary>
    internal static void ForgetSession(SecretVault? vault) => vault?.DeleteAll(VaultRepositoryFactory.ItemPrefix, except: SignatureTimes.ItemName);

    private async Task<IDriveBackend> CompleteSignInAsync(ProtonApi api, HttpClient auth, ForkSignIn.Pending pending, SecretVault? vault, CancellationToken cancellationToken)
    {
        var authentication = api.Services.GetRequiredService<IAuthenticationService>();
        var forked = false;
        try
        {
            var fork = await ForkSignIn.WaitAsync(auth, pending, cancellationToken).ConfigureAwait(false);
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

    /// <summary>A sign-in with the password, step by step, over Proton's own sign-in code.</summary>
    private sealed class PasswordSignIn(ProtonBackendProvider provider, ProtonApi api, SecretVault? vault) : IPasswordSignInContinuation
    {
        private PasswordSignInNext _next;
        private bool _finished;

        public async Task<PasswordSignInStep> ContinueAsync(string answer, CancellationToken cancellationToken)
        {
            var authentication = api.Services.GetRequiredService<IAuthenticationService>();

            switch (_next)
            {
                case PasswordSignInNext.Code:
                    return await StepAfterAsync(authentication.AuthenticateWithTotpAsync(answer.Trim(), cancellationToken), cancellationToken).ConfigureAwait(false);

                case PasswordSignInNext.MailboxPassword:
                    // Checked here first: given to Proton's code, a wrong one would end the sign-in rather than be asked again.
                    bool opens;
                    try
                    {
                        opens = await OpensTheKeysAsync(answer, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // The check could not be made (Proton did not answer, or the sign-in was cancelled): the sign-in
                        // is over, and the half-made session is ended at Proton like any that is given up.
                        await DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    if (!opens)
                    {
                        return new PasswordSignInStep(_next, null, this, "That is not the account's second password. Try again.");
                    }

                    return await StepAfterAsync(authentication.UnlockDataAsync(Secure(answer), cancellationToken), cancellationToken).ConfigureAwait(false);

                default:
                    throw new InvalidOperationException("Nothing is asked for");
            }
        }

        /// <summary>Whether a second password opens the account's primary key, worked out here as Proton's apps work it out.</summary>
        private async Task<bool> OpensTheKeysAsync(string password, CancellationToken cancellationToken)
        {
            var user = await api.Services.GetRequiredService<IUserClient>().GetUserAsync(cancellationToken).ConfigureAwait(false);
            var salts = await api.Services.GetRequiredService<IKeyApiClient>().GetKeySaltsAsync(cancellationToken).ThrowOnFailure().ConfigureAwait(false);
            if (user.Keys.FirstOrDefault(k => k.IsPrimary) is not { } key || salts.KeySalts.FirstOrDefault(s => s.KeyId == key.Id)?.Value is not { } salt)
            {
                // Nothing to check against here: Proton's code checks it.
                return true;
            }

            byte[] saltBytes;
            try
            {
                saltBytes = Convert.FromBase64String(salt);
            }
            catch (FormatException)
            {
                // Not a salt: nothing to check against here either.
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var passphrase = Proton.Cryptography.Srp.SrpClient.HashPassword(Encoding.UTF8.GetBytes(password), saltBytes)[29..];
            try
            {
                using var unlocked = Proton.Cryptography.Pgp.PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(key.PrivateKey), passphrase, Proton.Cryptography.Pgp.PgpEncoding.AsciiArmor);

                return true;
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return false;
            }
        }

        /// <summary>What Proton's answer means for the user: signed in, the next thing to ask, or why not.</summary>
        public async Task<PasswordSignInStep> StepAsync(StartSessionResult result, CancellationToken cancellationToken)
        {
            switch (result.Code)
            {
                case StartSessionResultCode.Success:
                    return new PasswordSignInStep(PasswordSignInNext.Done, await FinishAsync(cancellationToken).ConfigureAwait(false), null);

                case StartSessionResultCode.SecondFactorRequired:
                    if (result.MultiFactor is { } methods && !methods.Methods.HasFlag(MultiFactorAuthenticationMethods.Totp))
                    {
                        // A security key alone: DA Drive cannot use one yet.
                        throw new SignInException("Your account's second step is a security key, which DA Drive cannot use yet. Sign in with your browser instead.");
                    }

                    _next = PasswordSignInNext.Code;

                    return new PasswordSignInStep(_next, null, this, result.Response.Code == ResponseCode.IncorrectLoginCredentials ? "That code is not right. Try again." : null);

                case StartSessionResultCode.DataPasswordRequired:
                    _next = PasswordSignInNext.MailboxPassword;

                    return new PasswordSignInStep(_next, null, this, result.Response.Code == ResponseCode.IncorrectLoginCredentials ? "That is not the account's second password. Try again." : null);

                default:
                    throw new SignInException(Refusal(result.Response.Code));
            }
        }

        /// <summary>Gives the sign-in up, ending the half-made session at Proton (briefly: the user is waiting).</summary>
        public async ValueTask DisposeAsync()
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            try
            {
                // A session waiting for its second step is one Proton's code only drops here; it is ended at Proton too.
                var authentication = api.Services.GetRequiredService<IAuthenticationService>();
                if (await api.Services.GetRequiredService<ISessionProvider>().GetSessionAsync(CancellationToken.None).ConfigureAwait(false) is { Session: { } session })
                {
                    var auth = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.AuthHttpClientName);
                    using var logout = new HttpRequestMessage(HttpMethod.Delete, "v4");
                    logout.Headers.Add("x-pm-uid", session.Id);
                    logout.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.AccessToken);
                    using var answered = await auth.SendAsync(logout, CancellationToken.None).WaitAsync(AbandonLimit).ConfigureAwait(false);
                }

                await authentication.EndSessionAsync().WaitAsync(AbandonLimit, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Giving up never fails: the half-made session lapses at Proton on its own.
                provider._logger.LogWarning("The unfinished session could not be ended at Proton: {ExceptionType}", ex.GetType().Name);
            }

            ForgetSession(vault);
            await api.DisposeAsync().ConfigureAwait(false);
        }

        public static string Refusal(ResponseCode code) => code switch
        {
            ResponseCode.IncorrectLoginCredentials => "The email or password is not right.",
            ResponseCode.HumanVerificationRequired => "Proton asks for a CAPTCHA for this sign-in, which DA Drive does not show. You can sign in with your browser instead: your password is then typed into a page Proton's servers send, which is what signing in here avoids. It is Proton's server that decides when to ask for one.",
            ResponseCode.SrpError => "Proton's answer to the password check did not check out, so the sign-in was stopped.",
            ResponseCode.AccountDeleted or ResponseCode.AccountDisabled => "The Proton account is disabled or deleted.",

            // "Operation not allowed", to the first request of a password sign-in. Other unofficial clients report the
            // same answer to that request: it seems to be what Proton's servers say to an app that states honestly
            // that it is not Proton's own (as DA Drive does, and as Proton asks). Seen on a real account, 2026-12-02.
            (ResponseCode)8004 => "Proton refused to start a sign-in with a password from this app (its answer: 8004). It seems to refuse that to apps that are not its own. Sign in with your browser instead: your password is then typed into a page Proton's servers send, which is what signing in here avoids. It is Proton's server that decides this.",

            // Proton's own words are not shown; its code is, as a number.
            _ => $"Proton refused the sign-in (its answer: {(int)code}).",
        };

        private static System.Security.SecureString Secure(string text)
        {
            var secure = new System.Security.SecureString();
            foreach (var c in text)
            {
                secure.AppendChar(c);
            }

            secure.MakeReadOnly();

            return secure;
        }

        private async Task<PasswordSignInStep> StepAfterAsync(Task<StartSessionResult> answer, CancellationToken cancellationToken)
        {
            try
            {
                return await StepAsync(await answer.ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>Signed in, keys unlocked: the account is set up as after the browser sign-in.</summary>
        private async Task<IDriveBackend> FinishAsync(CancellationToken cancellationToken)
        {
            using var setUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            setUp.CancelAfter(SetUpLimit);
            ProtonAccountRecord account;
            try
            {
                account = await AccountOfAsync(api, "The account's keys could not be unlocked. Sign in again.", setUp.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SignInException("Proton took too long to answer while setting up the account");
            }

            account.Save(vault);
            provider._logger.LogInformation("Signed in to Proton with the password; main volume {VolumeId}", account.VolumeId);

            var backend = new ProtonDriveBackend(api, account, provider._loggerFactory.CreateLogger<ProtonDriveBackend>());
            backend.SetReady();
            _finished = true;

            return backend;
        }
    }
}
