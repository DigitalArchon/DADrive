// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Agent.Volumes;
using Proton.Drive.Sdk.Sync.Client;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Cryptography;
using Proton.Drive.Sdk.Sync.Client.Cryptography.TimeProvision;
using Proton.Drive.Sdk.Sync.Client.Volumes.Events;
using Proton.Drive.Shared;
using Proton.Drive.Shared.Caching;
using Proton.Drive.Shared.Configuration;
using Proton.Drive.Shared.Devices;
using Proton.Drive.Shared.Features;
using Proton.Drive.Shared.HumanVerification;
using Proton.Drive.Shared.Localization;
using Proton.Drive.Shared.Net.Http;
using Proton.Drive.Shared.Net.Http.TlsPinning;
using Proton.Drive.Shared.Offline;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Repository;
using Proton.Drive.Shared.Security.Cryptography;
using Proton.Drive.Shared.Telemetry;
using Proton.Drive.Shared.Update;
using DADrive.Secrets;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>Where the API layer talks to. Only tests change it.</summary>
internal sealed record ProtonApiSettings
{
    public static ProtonApiSettings Proton { get; } = new();

    /// <summary>Replaces the network for tests: every request goes to this handler instead.</summary>
    public Func<HttpMessageHandler>? TestNetwork { get; init; }

    /// <summary>How often Proton is asked whether the user has finished signing in in the browser. Shorter in tests.</summary>
    public TimeSpan SignInPollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Changes to Proton's settings file for tests (timings). They cannot weaken the connection: the checks of
    /// pinning, HTTPS and the app's name come after them.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? TestConfiguration { get; init; }

    /// <summary>Lets tests watch Proton's services (wrap one to see how it is used). Applied last.</summary>
    public Action<IServiceCollection>? TestServices { get; init; }

    /// <summary>
    /// How long one answer from the change feed is shared between the sync folders that ask for it; ten seconds if
    /// not given. Tests, which look at the feed every second or less instead of every ninety, shorten it in
    /// proportion: left at ten seconds, every change on the Drive would reach them up to ten seconds late.
    /// </summary>
    public TimeSpan? EventsShareWindow { get; init; }

    /// <summary>
    /// How far apart two looks through the user's shares for editors are at least (<see cref="TrustedAddressKeys"/>); a
    /// minute if not given. Tests of a second look shorten it, rather than wait a minute.
    /// </summary>
    public TimeSpan? EditorLooksApart { get; init; }
}

/// <summary>
/// Proton's own API layer, the one its Windows app runs on: the session and its token refresh, the core and Drive
/// API clients, TLS pinning, retries and back-off, and the remote file system and event clients the sync engine
/// uses. It is put together here without the parts that report to Proton (telemetry, error reports, reports of
/// failed pin checks), so the only requests made are the ones the work needs.
/// </summary>
internal sealed class ProtonApi : IAsyncDisposable
{
    // The AppImage, HTTP clients and user agent all take their version from the build.
    public static readonly string Version = DADrive.Ipc.BuildInfo.Version.Split('+')[0];
    public static readonly string Release = Version.Split('-')[0];
    public static readonly string AppVersion = ClientVersion(Version);
    // DA Drive's name and version, and nothing of the computer: not even the system, which every copy shares anyway.
    public static readonly string UserAgent = $"DADrive/{Version}";

    /// <summary>
    /// The x-pm-appversion Proton asks of third-party apps: external-drive-{name}@{major.minor.patch}-{channel}, with
    /// optional build metadata after a +, the channel one of stable, beta and alpha. A release is stable; "1.0.0-beta.1"
    /// is 1.0.0-beta+1 and "1.0.0-alpha.2" 1.0.0-alpha+2; a release candidate is a beta, "1.0.0-rc.12" 1.0.0-beta+rc.12.
    /// </summary>
    internal static string ClientVersion(string version)
    {
        var parts = version.Split('-', 2);
        if (parts.Length == 1)
        {
            return $"external-drive-dadrive@{parts[0]}-stable";
        }

        var prerelease = parts[1].Split('.', 2);
        return prerelease[0] is "alpha" or "beta"
            ? $"external-drive-dadrive@{parts[0]}-{prerelease[0]}" + (prerelease.Length == 2 ? $"+{prerelease[1]}" : string.Empty)
            : $"external-drive-dadrive@{parts[0]}-beta+{parts[1]}";
    }

    /// <summary>
    /// Proton's own clock for OpenPGP: the servers' time, as it comes. Proton's code needs one registered, and makes it
    /// the process-wide default when the API layer starts; DA Drive then puts its <see cref="ProtonClock"/> in its place.
    /// </summary>
    private static readonly CryptographyTimeProvider ServerTime = new();

    private readonly ServiceProvider _services;
    private readonly SignatureTimes _signatureTimes;

    private ProtonApi(ServiceProvider services, HeldDriveItems heldItems, SignatureTimes signatureTimes, CommitGate commits, ReachWatch reach, ProtonChangeWatch changes, PinnedKeys pins)
    {
        _services = services;
        Pins = pins;
        Changes = changes;
        HeldItems = heldItems;
        _signatureTimes = signatureTimes;
        Commits = commits;
        Reach = reach;
    }

    /// <summary>Every upload's last request passes here, so that a stop does not land on it (<see cref="CommitGate"/>).</summary>
    internal CommitGate Commits { get; }

    /// <summary>Every upload's last request is noted here before it is sent, in case DA Drive is stopped without warning.</summary>
    internal CommitNotes? CommitNotes { get; init; }

    /// <summary>Whether Proton answers at all, from what becomes of the requests made.</summary>
    internal ReachWatch Reach { get; }

    /// <summary>Signs that Proton changed something this build cannot follow.</summary>
    internal ProtonChangeWatch Changes { get; }


        internal TransferRates Rates { get; private init; } = null!;

    /// <summary>What became of the last request to end the session at Proton.</summary>
    internal SignOutWitness SignOuts { get; private init; } = null!;


    public IServiceProvider Services => _services;

    /// <summary>The session is ended here: nothing it still does is written to the vault (see <see cref="VaultRepositoryFactory.Close"/>).</summary>
    internal void LetGoOfVault() => ((VaultRepositoryFactory)_services.GetRequiredService<IRepositoryFactory>()).Close();

    /// <summary>When each item's name and version were signed, the latest seen (kept across sessions of one account).</summary>
    internal SignatureTimes SignatureTimes => _signatureTimes;

    /// <summary>Items Proton's client code could not read and held.</summary>
    public HeldDriveItems HeldItems { get; }

    /// <summary>Parts of held items the user accepted although their signatures do not check out.</summary>
    internal AcceptedParts AcceptedParts { get; private init; } = new();

    /// <summary>Other people's keys, as first seen: what is shared with the user is checked against these.</summary>
    internal PinnedKeys Pins { get; }

    public DriveApiConfig Config => _services.GetRequiredService<DriveApiConfig>();

    /// <param name="vault">Where the session and the key passphrase are kept between runs; null keeps them in memory only.</param>
    public static ProtonApi Create(SecretVault? vault, ILoggerFactory loggerFactory, ProtonApiSettings? settings = null)
    {
        settings ??= ProtonApiSettings.Proton;

        var configuration = LoadConfiguration(settings.TestConfiguration);
        var appConfig = configuration.Get<AppConfig>(options => options.BindNonPublicProperties = true)
            ?? throw new InvalidOperationException("The API settings could not be read");
        var apiConfig = configuration.GetSection("DriveApi").Get<DriveApiConfig>(options => options.BindNonPublicProperties = true)
            ?? throw new InvalidOperationException("The API settings could not be read");
        var pinning = configuration.GetSection("TlsPinning").Get<Dictionary<string, TlsPinningConfig>>(options => options.BindNonPublicProperties = true)
            ?? throw new InvalidOperationException("The TLS pinning settings could not be read");

        CheckSettings(appConfig, apiConfig, pinning);

        var services = new ServiceCollection();

        services
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(loggerFactory)
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
            .AddSingleton(appConfig)
            .AddSingleton(apiConfig)
            .AddSingleton<IReadOnlyDictionary<string, TlsPinningConfig>>(pinning)

            .AddSingleton<IClock, SystemClock>()
            .AddSingleton<IClearableMemoryCache>(new ClearableMemoryCache(new MemoryCache(new MemoryCacheOptions())))
            .AddSingleton<IMemoryCache>(provider => provider.GetRequiredService<IClearableMemoryCache>())
            .AddSingleton<IRepositoryFactory>(new VaultRepositoryFactory(vault, loggerFactory.CreateLogger<VaultRepositoryFactory>()))
            .AddSingleton<IDataProtectionProvider, VaultProtection>()
            .AddSingleton<IFeatureFlagProvider, ProtonDefaultFeatures>()
            .AddSingleton<ILanguageProvider, EnglishLanguage>()
            .AddSingleton<IClientInstanceIdentityProvider>(new ClientInstance(vault))
            .AddSingleton<IHumanVerifier, NoHumanVerification>()
            .AddSingleton<IErrorReporting, NoErrorReports>()
            .AddSingleton<IErrorCounter, NoErrorReports>()
            .AddSingleton<SharedWithMeItemCounters>()
            .AddSingleton(_ => new Lazy<IEnumerable<IOfflineStateAware>>(() => []))
            .AddSingleton(_ => new Lazy<IEnumerable<IUpdateRequiredAware>>(() => []))
            .AddSingleton<TooManyRequestsBlockedEndpoints>()
            .AddTransient<TooManyRequestsHandler>()
            .AddTransient<HumanVerificationHandler>()

            .AddApiClients()
            .AddFileSystemClient()

            .AddSingleton<IActiveVolumeService, ActiveVolumeService>();

        // Registered after Proton's own, so these win.
        services.AddSingleton<ITlsPinningReportClient, NoPinningReports>();
        services.AddSingleton(ServerTime);

        // Items that cannot be read are held, and DA Drive is told of them (a DA Drive addition to Proton's code).
        var heldItems = new HeldDriveItems();
        services.AddSingleton<IHeldItems>(heldItems);

        // Parts of held items the user accepted as they are, asked by both of Proton's readers of items.
        var acceptedParts = new AcceptedParts();
        services.AddSingleton<Proton.Drive.Sdk.Nodes.IUnverifiedItemAcceptance>(acceptedParts);

        // What others share with the user is read through an SDK client and cache of its own: a share read with other
        // people's keys must not serve the user's own Drive (review of 01a6a8d, finding 1).
        services.AddSingleton(provider => new SharedContentClients(ActivatorUtilities.CreateInstance<Proton.Drive.Sdk.Sync.Client.Sdk.SdkClientFactory>(provider)));

        // A name or version signed before one seen earlier for the same item is an old one offered again: held.
        var signatureTimes = new SignatureTimes(vault, loggerFactory.CreateLogger<SignatureTimes>());
        services.AddSingleton<ISignatureTimes>(signatureTimes);

        // Every signature check in both of Proton's clients gets its keys here: only keys DA Drive can trust. Other
        // people's only for what they share with the user, and only as first seen.
        var pins = new PinnedKeys(vault, loggerFactory.CreateLogger<PinnedKeys>());
        services.AddSingleton<IAddressKeyProvider>(provider => new TrustedAddressKeys(
            ActivatorUtilities.CreateInstance<AddressKeyProvider>(provider),
            provider.GetRequiredService<IAddressApiClient>(),
            provider.GetRequiredService<IKeyApiClient>(),
            pins)
        {
            ProofsApart = settings.EditorLooksApart ?? TimeSpan.FromMinutes(1),
        });

        // One request to Proton's change feed answers every sync folder's engine that asks the same at once.
        services.AddSingleton<IVolumeEventClient>(provider => new SharedVolumeEventClient(
            provider.GetRequiredService<VolumeEventClient>(),
            settings.EventsShareWindow,
            logger: provider.GetService<ILoggerFactory>()?.CreateLogger<SharedVolumeEventClient>()));
        var commits = new CommitGate();
        var commitNotes = new CommitNotes(vault, loggerFactory.CreateLogger<CommitNotes>());
        var rates = new TransferRates();
                var reach = new ReachWatch();
        var changes = new ProtonChangeWatch();
        var signOuts = new SignOutWitness();
        var refusals = loggerFactory.CreateLogger<HttpsToProtonOnly>();
        services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(builder =>
        {
            // Outermost, in tests as well: a request to anything but Proton over HTTPS goes no further, whoever
            // supplied the address (the server does, for file storage); nor does one to Proton's reports.
            builder.AdditionalHandlers.Insert(0, new HttpsToProtonOnly(refusals));

            // Every answer's time, for the clock OpenPGP uses (within an allowance of this computer's).
            builder.AdditionalHandlers.Insert(1, new ProtonClockHandler(ProtonClock.Shared));

            // An upload's last request is not sent while a sync folder's engine is being stopped, and one on its way
            // is waited for briefly before the stop.
                        builder.AdditionalHandlers.Insert(2, new CommitGateHandler(commits, commitNotes));

            // Above Proton's own handlers too: whether the request to end the session came to anything, after any tries
            // again (Proton's code drops the answer, and a request that never got there is a dropped answer as well).
            builder.AdditionalHandlers.Insert(3, new SignOutWitnessHandler(signOuts));


            // Innermost, below Proton's own handlers (which try again, and may put an error of their own in a failure's
            // place): what becomes of each request as it is sent, for saying that Proton cannot be reached.
            builder.AdditionalHandlers.Add(new ReachHandler(reach));

            // Below Proton's own handlers too, so that every answer is seen as it came: signs that Proton changed
            // something this build cannot follow (its encryption model, above all).
            builder.AdditionalHandlers.Add(new ProtonChangeHandler(changes));
            builder.AdditionalHandlers.Add(new TransferRateHandler(rates));

            if (settings.TestNetwork is { } network)
            {
                builder.PrimaryHandler = network();

                return;
            }

            if (builder.PrimaryHandler is SocketsHttpHandler handler)
            {
                RequireValidCertificates(handler);

                // A redirect is never followed: followed inside the handler, it would go wherever the server says,
                // below the check above that lets requests go to Proton only, over HTTPS.
                handler.AllowAutoRedirect = false;
            }
            else
            {
                throw new InvalidOperationException($"Unexpected HTTP handler {builder.PrimaryHandler.GetType().Name} for {builder.Name}");
            }
        }));

        settings.TestServices?.Invoke(services);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        provider.InitializeApiClients();

        // Proton's code has just made its server clock the time OpenPGP signs and checks at, for the whole process; DA
        // Drive's takes its place: the servers' time, but never more than an allowance from this computer's.
        Proton.Cryptography.Pgp.PgpConfiguration.DefaultTimeProviderOverride = ProtonClock.Shared;

        return new ProtonApi(provider, heldItems, signatureTimes, commits, reach, changes, pins) { CommitNotes = commitNotes, AcceptedParts = acceptedParts, Rates = rates, SignOuts = signOuts };
    }

    public async ValueTask DisposeAsync()
    {
        // Stopped in order: the engines have stopped, and recorded every answer they had.
        CommitNotes?.Stopping();
        await _services.DisposeAsync().ConfigureAwait(false);

        // Given to the container made, so not disposed by it.
        await _signatureTimes.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The extended key usage of a certificate for a TLS server.</summary>
    internal const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>
    /// Proton's pin check accepts a certificate whose key is pinned even when the ordinary checks fail (expired,
    /// or for another name). Here both have to pass: the certificate must be valid for the name in the ordinary
    /// way, and its key must be one of Proton's.
    /// </summary>
    /// <remarks>
    /// The chain is built from what the server sends and this computer's trusted roots, and nothing else. .NET on Linux
    /// would otherwise download a certificate missing from it from the address the certificate itself names (its
    /// Authority Information Access), usually over plain HTTP and from a host of the certificate's choosing, before
    /// any check of DA Drive's or Proton's runs: a contact DA Drive did not choose. Proton's hosts send their whole
    /// chain (drive-api and the storage hosts, checked 21 December 2026), so nothing is missing. Revocation stays
    /// unchecked, as it was: a chain policy of one's own would otherwise check it online (OCSP, CRL lists). The
    /// certificate must be one for a server, as before; said here, whatever the runtime adds of its own.
    /// </remarks>
    internal static void RequireValidCertificates(SocketsHttpHandler handler)
    {
        var pinCheck = handler.SslOptions.RemoteCertificateValidationCallback
            ?? throw new InvalidOperationException("Proton's pin check is missing");

        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck,
            ApplicationPolicy = { new System.Security.Cryptography.Oid(ServerAuthentication) },
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
            errors == SslPolicyErrors.None && pinCheck(sender, certificate, chain, errors);
    }

    private static IConfigurationRoot LoadConfiguration(IReadOnlyDictionary<string, string?>? testConfiguration)
    {
        using var settings = Assembly.GetExecutingAssembly().GetManifestResourceStream("ProtonDrive.config.json")
            ?? throw new InvalidOperationException("The API settings are missing from the build");

        var overrides = new Dictionary<string, string?>
        {
            // Proton's code reads this as a plain major.minor.patch number.
            ["AppVersion"] = Release,

            // Proton's code turns pinning off in debug builds of it (which is what is built here), and has a switch
            // to ignore certificate errors. Both are set explicitly, whatever the build.
            ["TlsPinningEnabled"] = "true",
            ["RemoteCertificateErrorsIgnored"] = "false",

            ["DriveApi:ClientVersion"] = AppVersion,
            ["DriveApi:UserAgent"] = UserAgent,
        };

        return new ConfigurationBuilder()
            .AddJsonStream(settings)
            .AddInMemoryCollection(testConfiguration ?? new Dictionary<string, string?>())
            .AddInMemoryCollection(overrides)
            .Build();
    }

    /// <summary>Refuses to start with settings that would weaken the connection or send reports, whatever the settings file says.</summary>
    private static void CheckSettings(AppConfig app, DriveApiConfig api, IReadOnlyDictionary<string, TlsPinningConfig> pinning)
    {
        if (!app.TlsPinningEnabled || app.RemoteCertificateErrorsIgnored)
        {
            throw new InvalidOperationException("TLS pinning must be on");
        }

        Uri?[] addresses = [api.AuthBaseUrl, api.CoreBaseUrl, api.DataBaseUrl, api.DriveBaseUrl, api.DriveSdkBaseUrl, api.PaymentsBaseUrl, api.FeatureBaseUrl, api.ContactsBaseUrl];
        foreach (var address in addresses)
        {
            if (address is null || address.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException($"API addresses must be HTTPS: {address}");
            }
        }

        if (!pinning.TryGetValue("Default", out var pins) || !pins.Enforce || pins.PublicKeyHashes.Count == 0 || pins.IgnoreRemoteCertificateErrors)
        {
            throw new InvalidOperationException("The default TLS pinning must be enforced");
        }

        if (api.ClientVersion != AppVersion)
        {
            throw new InvalidOperationException("The app must identify itself as DA Drive");
        }

        // Nothing here sends reports, and the settings say so too: no key or project for Proton's crash reports
        // (Sentry), and no pin check that reports a certificate failing it. Engine patch 0049 blanks the one and turns
        // the other off in the settings file built in; an engine upgrade that brought either back stops here.
        if (!string.IsNullOrEmpty(api.SentryDsnPublicKey) || !string.IsNullOrEmpty(api.SentryDsnProjectId) || pinning.Values.Any(pins => pins.SendReport))
        {
            throw new InvalidOperationException("The settings must not send crash reports or reports of failed pin checks");
        }
    }
}
