// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Shared.Devices;
using Proton.Drive.Shared.Features;
using Proton.Drive.Shared.HumanVerification;
using Proton.Drive.Shared.Localization;
using Proton.Drive.Shared.Net.Http.TlsPinning;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Repository;
using Proton.Drive.Shared.Security.Cryptography;
using Proton.Drive.Shared.Telemetry;
using Proton.Drive.Shared.Text.Serialization;
using DADrive.Secrets;

namespace DADrive.Core.Backend.ProtonAccount;

// What Proton's API layer expects from the app around it. On Windows these come from the Windows app; these are
// DA Drive's.

/// <summary>
/// Where the API layer keeps what must survive a restart (the session and the key passphrase): in the vault,
/// encrypted with the key from the desktop keyring. The service signs nobody in without a vault; made without one (as
/// tests of this layer alone do), it keeps them in memory only.
/// </summary>
internal sealed class VaultRepositoryFactory(SecretVault? vault, ILogger logger) : IRepositoryFactory
{
    private readonly Lock _writing = new();
    private bool _closed;

    /// <summary>Vault items that belong to the API layer start with this, so signing out can remove all of them.</summary>
    public const string ItemPrefix = "proton-";

    public ICollectionRepository<T> GetCachingCollectionRepository<T>(string fileName) =>
        new CollectionRepository<T>(GetCachingRepository<IEnumerable<T>>(fileName));

    public ICollectionRepository<T> GetCollectionRepository<T>(string fileName) =>
        new CollectionRepository<T>(GetRepository<IEnumerable<T>>(fileName));

    public IRepository<T> GetCachingRepository<T>(string fileName) => new CachingRepository<T>(GetRepository<T>(fileName));

    public IRepository<T> GetRepository<T>(string fileName)
    {
        var name = ItemPrefix + new string(Path.GetFileNameWithoutExtension(fileName).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

        return vault is null ? new MemoryRepository<T>() : new VaultRepository<T>(this, vault, name, logger);
    }

    /// <summary>
    /// From here on this session's API layer writes nothing to the vault, and removes nothing from it: what it held is
    /// about to be forgotten. Ending the session at Proton is not waited for beyond a limit, and an answer that comes
    /// after it (new tokens for a session whose own had expired) was written over what had just been forgotten; or,
    /// signed in again by then, over the next session's.
    /// </summary>
    public void Close()
    {
        lock (_writing)
        {
            _closed = true;
        }
    }

    private sealed class VaultRepository<T>(VaultRepositoryFactory owner, SecretVault vault, string name, ILogger logger) : IRepository<T>
    {
        private static readonly JsonUtf8Serializer Serializer = new();

        public T? Get()
        {
            try
            {
                if (vault.Read(name) is not { } bytes)
                {
                    return default;
                }

                using var stream = new MemoryStream(bytes, writable: false);

                return Serializer.Deserialize<T>(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultItemUnreadableException || Serializer.IsExpectedException(ex))
            {
                logger.LogWarning("Could not read {Name} from the vault: {ExceptionType}", name, ex.GetType().Name);

                return default;
            }
        }

        public void Set(T? value)
        {
            try
            {
                using var stream = new MemoryStream();
                if (value is not null)
                {
                    Serializer.Serialize(value, stream);
                }

                lock (owner._writing)
                {
                    if (owner._closed)
                    {
                        return;
                    }

                    if (value is null)
                    {
                        vault.Delete(name);
                    }
                    else
                    {
                        vault.Write(name, stream.GetBuffer().AsSpan(0, (int)stream.Length));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || Serializer.IsExpectedException(ex))
            {
                // Like Proton's own file store: the value is kept in memory; it is lost at the next restart.
                logger.LogWarning("Could not write {Name} to the vault: {ExceptionType}", name, ex.GetType().Name);
            }
        }
    }

    private sealed class MemoryRepository<T> : IRepository<T>
    {
        private T? _value;

        public T? Get() => _value;

        public void Set(T? value) => _value = value;
    }
}

/// <summary>
/// On Windows the tokens are protected with the user's Windows credentials before they are stored. Here the
/// whole stored item is encrypted by the vault, so there is nothing more to do.
/// </summary>
internal sealed class VaultProtection : IDataProtectionProvider
{
    public string Protect(string data) => data;

    public ReadOnlyMemory<byte> Protect(ReadOnlyMemory<byte> data) => data;

    public string Unprotect(string data) => data;

    public ReadOnlyMemory<byte> Unprotect(ReadOnlyMemory<byte> data) => data;
}

/// <summary>
/// Proton's feature flags are kill switches its servers can turn on for its own apps. DA Drive does not ask for them
/// (that would be another request on a timer); all of them stay off, which is Proton's normal state: checksums of
/// uploads and downloads verified, nothing disabled.
/// </summary>
internal sealed class ProtonDefaultFeatures : IFeatureFlagProvider
{
    public Task<bool> IsEnabledAsync(Feature feature, CancellationToken cancellationToken) => Task.FromResult(false);
}

internal sealed class EnglishLanguage : ILanguageProvider
{
    public string GetCulture() => "en-US";
}

/// <summary>
/// Which copy of the app a file upload in progress belongs to, so that an unfinished upload can be told apart from
/// another device's. It stays the same between runs if the vault can be used.
/// </summary>
internal sealed class ClientInstance(SecretVault? vault) : IClientInstanceIdentityProvider
{
    private const string ItemName = VaultRepositoryFactory.ItemPrefix + "client-id";

    private readonly Lazy<string> _id = new(() =>
    {
        try
        {
            if (vault?.ReadString(ItemName) is { Length: > 0 } stored)
            {
                return stored;
            }

            var id = Guid.NewGuid().ToString();
            vault?.WriteString(ItemName, id);

            return id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultItemUnreadableException)
        {
            return Guid.NewGuid().ToString();
        }
    });

    public string GetClientInstanceId() => _id.Value;
}

/// <summary>
/// When Proton asks a request to prove a human is behind it (a CAPTCHA), the request fails; the user is told to
/// open Proton Drive in the browser. Sign-in itself happens in the browser, where Proton shows its checks.
/// </summary>
internal sealed class NoHumanVerification : IHumanVerifier
{
    public Task<string?> VerifyAsync(string captchaToken, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

/// <summary>Nothing is reported to Proton about errors; they are written to the log on this computer.</summary>
internal sealed class NoErrorReports : IErrorReporting, IErrorCounter
{
    public bool IsEnabled { get; set; }

    public void CaptureException(Exception ex, params ErrorTag[] tags)
    {
    }

    public void CaptureException(Exception ex)
    {
    }

    public void CaptureError(string message)
    {
    }

    public void CaptureWarning(string message)
    {
    }

    public void Add(ErrorScope scope, Exception exception)
    {
    }
}

/// <summary>A failed pin check stops the connection; it is not reported to Proton.</summary>
internal sealed class NoPinningReports : ITlsPinningReportClient
{
    public Task SendAsync(TlsPinningReportContent content) => Task.CompletedTask;
}
