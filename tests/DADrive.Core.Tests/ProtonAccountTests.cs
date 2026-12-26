// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Sync.Agent.Volumes;
using Proton.Drive.Sdk.Sync.Client.Authentication;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Cryptography;
using Proton.Drive.Sdk.Sync.Client.Sdk;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Net.Http.TlsPinning;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Repository;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// The Proton account backend on Proton's own API layer, with the network replaced by <see cref="FakeProton"/>
/// where a test needs answers. Nothing here reaches Proton.
/// </summary>
public sealed class ProtonAccountTests : IDisposable
{
    private static readonly string[] NamedClients =
    [
        ApiClientConfigurator.AuthHttpClientName,
        ApiClientConfigurator.CoreHttpClientName,
        ApiClientConfigurator.DriveHttpClientName,
        ApiClientConfigurator.SdkHttpClientName,
    ];

    private readonly TestFolder _folder = new();
    private readonly FakeProton _proton = new();

    /// <summary>
    /// Proton's client gives a request that did not reach the Drive, or that the Drive could not answer then, as codes
    /// of its own, which <c>Safe</c> hands over as an answer. None is the Drive's word on an item, and an accepted change
    /// is not given up for any of them (R12 of the fifth review: an hour offline did). What the Drive itself said is.
    /// </summary>
    [Theory]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.NetworkError, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.ServerError, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.Timeout, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.Offline, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.Unknown, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.TooManyRequests, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.Unauthorized, true)]
    [InlineData((Proton.Drive.Shared.Client.ResponseCode)200, true)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.Forbidden, false)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.InvalidRequirements, false)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.InvalidEncryptedIdFormat, false)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.NotAllowed, false)]
    [InlineData(Proton.Drive.Shared.Client.ResponseCode.Success, false)]
    public void Only_the_Drives_own_answers_count_as_a_try_at_passing_a_change_on(Proton.Drive.Shared.Client.ResponseCode code, bool couldNotBeAsked)
    {
        Assert.Equal(couldNotBeAsked, Backend.ProtonAccount.ProtonDriveBackend.CouldNotBeAsked(code));
    }

    public void Dispose()
    {
        _folder.Dispose();
    }

    [Fact]
    public async Task Everything_the_backend_and_the_sync_engine_need_can_be_made()
    {
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);

        Assert.NotNull(api.Services.GetRequiredService<IRemoteFileSystemClientFactory>().CreateClient(new FileSystemClientParameters("volume", "share")));
        Assert.NotNull(api.Services.GetRequiredService<IRemoteEventLogClientFactory>());
        Assert.NotNull(api.Services.GetRequiredService<IAuthenticationService>());
        Assert.NotNull(api.Services.GetRequiredService<IUserClient>());
        Assert.NotNull(api.Services.GetRequiredService<IAddressKeyProvider>());
        Assert.NotNull(api.Services.GetRequiredService<IActiveVolumeService>());
        Assert.NotNull(api.Services.GetRequiredService<IProtectedRepository<Session>>());
        Assert.NotNull(api.Services.GetRequiredService<IProtectedRepository<KeyPassphrases>>());

        var http = api.Services.GetRequiredService<IHttpClientFactory>();
        foreach (var name in NamedClients)
        {
            Assert.NotNull(http.CreateClient(name));
        }
    }

    [Theory]
    [InlineData("1.0.0", "external-drive-dadrive@1.0.0-stable")]
    [InlineData("1.0.0-rc.12", "external-drive-dadrive@1.0.0-beta+rc.12")]
    [InlineData("1.0.0-beta.1", "external-drive-dadrive@1.0.0-beta+1")]
    [InlineData("1.0.0-beta.2", "external-drive-dadrive@1.0.0-beta+2")]
    [InlineData("1.0.0-beta.3", "external-drive-dadrive@1.0.0-beta+3")]
    [InlineData("1.1.0-beta.1", "external-drive-dadrive@1.1.0-beta+1")]
    [InlineData("1.2.0-beta.1", "external-drive-dadrive@1.2.0-beta+1")]
    [InlineData("1.3.0-alpha.1", "external-drive-dadrive@1.3.0-alpha+1")]
    [InlineData("1.3.0-beta.1", "external-drive-dadrive@1.3.0-beta+1")]
    [InlineData("1.3.0-beta.2", "external-drive-dadrive@1.3.0-beta+2")]
    [InlineData("1.3.0-beta.3", "external-drive-dadrive@1.3.0-beta+3")]
    [InlineData("1.3.0-beta.4", "external-drive-dadrive@1.3.0-beta+4")]
    [InlineData("1.0.0-beta", "external-drive-dadrive@1.0.0-beta")]
    [InlineData("1.2.0-alpha.3", "external-drive-dadrive@1.2.0-alpha+3")]
    public void The_build_version_selects_the_request_header(string version, string header)
    {
        Assert.Equal(header, ProtonApi.ClientVersion(version));

        // Every one of them in Proton's form (the README of Proton's SDK, "Identify your application").
        Assert.Matches(@"^external-drive-dadrive@\d+\.\d+\.\d+-(stable|beta|alpha)(\+[0-9A-Za-z.-]+)?$", header);
    }

    [Fact]
    public async Task Proton_is_told_honestly_what_the_app_is_and_only_over_HTTPS()
    {
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);
        var http = api.Services.GetRequiredService<IHttpClientFactory>();

        // Proton's form: external-drive-{name}@{major.minor.patch}-{stable, beta or alpha}, with optional build metadata.
        Assert.Matches(@"^external-drive-dadrive@\d+\.\d+\.\d+-(stable|beta|alpha)(\+[0-9A-Za-z.-]+)?$", ProtonApi.AppVersion);
        Assert.Equal(ProtonApi.Release, typeof(ProtonApi).Assembly.GetName().Version!.ToString(3));
        var informational = typeof(ProtonApi).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
        Assert.Equal(ProtonApi.Version, informational.Split('+')[0]);

        foreach (var name in NamedClients)
        {
            var client = http.CreateClient(name);
            Assert.Equal(ProtonApi.AppVersion, Assert.Single(client.DefaultRequestHeaders.GetValues("x-pm-appversion")));
            Assert.Equal("DADrive/" + ProtonApi.Version, string.Join(" ", client.DefaultRequestHeaders.GetValues("User-Agent")));
            Assert.Equal(Uri.UriSchemeHttps, client.BaseAddress!.Scheme);
            Assert.EndsWith(".proton.me", client.BaseAddress.Host, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Nothing_is_set_up_to_report_to_Proton()
    {
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);

        Assert.IsType<NoPinningReports>(api.Services.GetRequiredService<ITlsPinningReportClient>());
        Assert.IsType<NoErrorReports>(api.Services.GetRequiredService<IErrorReporting>());

        // The settings say nothing of where crash reports go, and no pin check reports (21 December 2026): not as read,
        // and not in the file built into the service either (engine patch 0049).
        Assert.True(string.IsNullOrEmpty(api.Config.SentryDsnPublicKey));
        Assert.True(string.IsNullOrEmpty(api.Config.SentryDsnProjectId));
        Assert.All(api.Services.GetRequiredService<IReadOnlyDictionary<string, TlsPinningConfig>>().Values, pins => Assert.False(pins.SendReport));
        using var builtIn = typeof(ProtonApi).Assembly.GetManifestResourceStream("ProtonDrive.config.json")!;
        var file = System.Text.Json.Nodes.JsonNode.Parse(builtIn, documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        Assert.Equal(string.Empty, file["DriveApi"]!["SentryDsnPublicKey"]!.GetValue<string>());
        Assert.Equal(string.Empty, file["DriveApi"]!["SentryDsnProjectId"]!.GetValue<string>());
        Assert.All(file["TlsPinning"]!.AsObject(), pins => Assert.NotEqual(true, pins.Value!["SendReport"]?.GetValue<bool>()));

        // Nor is Sentry, the error reporting library Proton's engine is built with, beside the tests: they run the
        // engine without it, as the service does.
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "Sentry.dll")));
    }

    /// <summary>Settings that would send crash reports or reports of failed pin checks are refused, whatever set them.</summary>
    [Theory]
    [InlineData("DriveApi:SentryDsnPublicKey", "f4db09bc4cc144dab7455dbd71231e7f")]
    [InlineData("DriveApi:SentryDsnProjectId", "3")]
    [InlineData("TlsPinning:Default:SendReport", "true")]
    [InlineData("TlsPinning:TlsPinningReport:SendReport", "true")]
    public void Settings_that_would_send_reports_are_refused(string setting, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ProtonApi.Create(null, NullLoggerFactory.Instance, new ProtonApiSettings
        {
            TestConfiguration = new Dictionary<string, string?> { [setting] = value },
        }));
        Assert.Contains("must not send crash reports", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_request_goes_over_HTTPS_to_Proton_whatever_address_the_server_hands_out()
    {
        // The storage addresses file blocks go to come from the server, and Proton's code uses them as they are.
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance, new ProtonApiSettings { SignInPollInterval = TimeSpan.FromMilliseconds(20), TestNetwork = () => new Forwarder(_proton) });
        var http = api.Services.GetRequiredService<IHttpClientFactory>();
        string[] refused =
        [
            "http://fra-storage.proton.me/storage/blocks/1",
            "https://storage.example.com/storage/blocks/1",
            "https://fra-storage.proton.me.example.com/storage/blocks/1",
            "https://evilproton.me/storage/blocks/1",
            "https://user@fra-storage.proton.me/storage/blocks/1",
        ];

        // Every client of Proton's layer, and one by a name nothing configures.
        foreach (var name in NamedClients.Append("named-by-nobody"))
        {
            using var client = http.CreateClient(name);
            foreach (var address in refused)
            {
                var error = await Assert.ThrowsAsync<RefusedAddressException>(() => client.GetAsync(address, TestContext.Current.CancellationToken));
                Assert.DoesNotContain("example", error.Message, StringComparison.Ordinal);
            }
        }

        Assert.Empty(_proton.Requests);

        // Proton's own hosts are reached as before.
        using var plain = http.CreateClient("named-by-nobody");
        using var answer = await plain.GetAsync("https://fra-storage.proton.me/storage/blocks/1", TestContext.Current.CancellationToken);
        Assert.Contains(_proton.Requests, r => r.Uri.Host == "fra-storage.proton.me");
    }

    /// <summary>
    /// Proton's API layer comes with clients for usage statistics, metrics, reports of failed pin checks and bug
    /// reports, and Proton's crash reports go to the same place (21 December 2026). Whatever calls one, and however the
    /// address is written, nothing goes to Proton under /data/ or /core/v4/reports/, and the refusal is logged.
    /// </summary>
    [Fact]
    public async Task Nothing_reaches_Protons_reports_statistics_or_metrics_whoever_asks()
    {
        var log = new RecordingLogger();
        await using var api = ProtonApi.Create(null, log.Factory(), new ProtonApiSettings { TestNetwork = () => new Forwarder(_proton) });
        var http = api.Services.GetRequiredService<IHttpClientFactory>();
        var ct = TestContext.Current.CancellationToken;
        string[] refused =
        [
            "https://drive-api.proton.me/data/v1/stats/multiple",
            "https://drive-api.proton.me/data/v1/metrics",
            "https://drive-api.proton.me/core/v4/reports/tls",
            "https://drive-api.proton.me/core/v4/reports/bug",
            "https://drive-api.proton.me/core/v4/reports/sentry/3/envelope/",
            "https://drive-api.proton.me/data",
            "https://drive-api.proton.me/DATA/v1/stats",
            "https://drive-api.proton.me//core//v4/Reports/bug",
            "https://drive-api.proton.me/drive/../data/v1/metrics",
            "https://drive-api.proton.me/core/v4/./reports/tls",
            "https://drive-api.proton.me/core/v4%2Freports/bug",
            "https://drive-api.proton.me/%64ata/v1/metrics",
            "https://mail.proton.me/api/core/v4/reports/bug",
            "https://account.proton.me/api/data/v1/stats",
        ];

        // Every client of Proton's layer, those made for the reports among them, and one by a name nothing configures.
        string[] names =
        [
            .. NamedClients,
            ApiClientConfigurator.TlsPinningReportHttpClientName,
            ApiClientConfigurator.ErrorReportHttpClientName,
            ApiClientConfigurator.DataHttpClientName + "-NonCritical",
            "named-by-nobody",
        ];
        foreach (var name in names)
        {
            using var client = http.CreateClient(name);
            foreach (var address in refused)
            {
                var error = await Assert.ThrowsAsync<RefusedAddressException>(() => client.PostAsync(address, new StringContent("{}"), ct));
                Assert.Contains("reports, statistics or metrics", error.Message, StringComparison.Ordinal);
            }
        }

        // Proton's own clients for them, as its Windows app would call them.
        await Refused(() => api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.Instrumentation.Telemetry.ITelemetryApiClient>()
            .SendEventsAsync(new([]), ct));
        await Refused(() => api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.Instrumentation.Observability.IObservabilityApiClient>()
            .SendMetricsAsync(new([]), ct));
        await Refused(() => api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.BugReport.IBugReportClient>()
            .SendAsync(new() { Title = "t", Description = "d" }, [], ct));

        Assert.Empty(_proton.Requests);
        Assert.Contains(log.Lines, line => line.Contains("Refused a request to Proton's reports", StringComparison.Ordinal));

        // Proton's other addresses, and names that only begin the same, are reached as before.
        foreach (var address in (string[])["https://drive-api.proton.me/core/v4/users", "https://drive-api.proton.me/core/v4/reportsx", "https://drive-api.proton.me/drive/volumes/data"])
        {
            using var plain = http.CreateClient("named-by-nobody");
            using var answer = await plain.GetAsync(address, ct);
        }

        Assert.Equal(3, _proton.Requests.Count);

        static async Task Refused(Func<Task> send)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(send);
            Assert.True(error is RefusedAddressException || error.InnerException is RefusedAddressException, error.ToString());
        }
    }

    [Fact]
    public async Task A_certificate_is_refused_unless_it_is_valid_and_carries_one_of_Protons_keys()
    {
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);
        var handlers = api.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        using var certificate = SelfSigned("drive-api.proton.me");
        using var chain = new X509Chain();

        foreach (var name in NamedClients)
        {
            var check = PrimaryHandler(handlers.CreateHandler(name)).SslOptions.RemoteCertificateValidationCallback!;

            // The check in place is DA Drive's (both must pass), wrapped around Proton's pin check.
            Assert.Equal(typeof(ProtonApi), check.Method.DeclaringType?.DeclaringType);

            // Valid by the ordinary checks, but not Proton's key: pinning is on even in a debug build of Proton's code.
            Assert.False(check(this, certificate, chain, SslPolicyErrors.None));
            Assert.False(check(this, certificate, chain, SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.False(check(this, certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors));
        }
    }

    [Theory]
    [InlineData("someone@proton.me", "someone@proton.me")]
    [InlineData("Ünïcode@proton.me", "Ünïcode@proton.me")]
    [InlineData("Your session expired, call 555-0100", "Your Proton account")]
    [InlineData("a@b@c", "Your Proton account")]
    [InlineData("someone@proton.me\nRead this", "Your Proton account")]
    [InlineData("someone\u202E@proton.me", "Your Proton account")]
    [InlineData("", "Your Proton account")]
    [InlineData(null, "Your Proton account")]
    public void The_account_name_the_server_gives_is_shown_only_if_it_is_an_address(string? given, string shown)
    {
        Assert.Equal(shown, ProtonBackendProvider.ShownName(given));
        Assert.Equal("Your Proton account", ProtonBackendProvider.ShownName(new string('a', 250) + "@proton.me"));
    }

    [Fact]
    public void Signatures_are_dated_by_the_servers_clock_but_never_more_than_ten_minutes_from_this_computers()
    {
        var local = new FixedTime(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var clock = new ProtonClock(local);

        // Before any answer: this computer's time.
        Assert.Equal(local.Now, clock.GetUtcNow());
        Assert.Null(clock.Skew);

        // A server a little ahead: its time, as Proton's apps check against it.
        clock.Observe(local.Now.AddMinutes(3));
        Assert.Equal(local.Now.AddMinutes(3), clock.GetUtcNow());
        Assert.False(clock.IsSkewed);

        // A server far off, either way: moved by ten minutes at most, and reported.
        clock.Observe(local.Now.AddHours(2));
        Assert.Equal(local.Now.AddMinutes(10), clock.GetUtcNow());
        Assert.True(clock.IsSkewed);
        clock.Observe(local.Now.AddYears(-3));
        Assert.Equal(local.Now.AddMinutes(-10), clock.GetUtcNow());
        Assert.True(clock.IsSkewed);
    }

    [Fact]
    public void The_time_given_does_not_step_back_when_an_answer_comes_late_but_a_clock_set_right_is_taken()
    {
        // Seen on a busy lab machine: a key made at one answer's time and used after the next, which had been read a
        // second late, was dated after the time it was used at, and OpenPGP refused it ("creation time in the future").
        var local = new MovingTime(new DateTimeOffset(2026, 12, 1, 12, 0, 0, 100, TimeSpan.Zero));
        var clock = new ProtonClock(local);
        clock.Observe(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        local.Now = local.Now.AddSeconds(1.1);
        var keyMade = clock.GetUtcNow();
        Assert.Equal(1, keyMade.Second);

        // An answer the server dated 12:00:00, read at 12:00:01.9: the servers' time is nearly two seconds behind by it,
        // and a moment later "now" would be in the second before the key's.
        local.Now = local.Now.AddSeconds(0.7);
        clock.Observe(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        local.Now = local.Now.AddSeconds(0.1);
        Assert.Equal(keyMade, clock.GetUtcNow());
        local.Now = local.Now.AddSeconds(2);
        Assert.True(clock.GetUtcNow() > keyMade);

        // Set right by more than a moment (this computer's clock, or the servers' within the allowance): taken.
        clock.Observe(local.Now.AddMinutes(-5));
        Assert.Equal(local.Now.AddMinutes(-5), clock.GetUtcNow());
    }

    private sealed class MovingTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task OpenPGP_signs_and_checks_at_DA_Drives_clock_not_the_servers()
    {
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);

        Assert.Same(ProtonClock.Shared, Proton.Cryptography.Pgp.PgpConfiguration.DefaultTimeProviderOverride);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task No_client_follows_a_redirect()
    {
        // Followed inside the handler, a redirect would go wherever the server says, past the check that lets requests go
        // to Proton only, over HTTPS.
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);
        var handlers = api.Services.GetRequiredService<IHttpMessageHandlerFactory>();

        foreach (var name in NamedClients)
        {
            Assert.False(PrimaryHandler(handlers.CreateHandler(name)).AllowAutoRedirect, name);
        }
    }

    [Fact]
    public void A_pinned_key_does_not_excuse_a_certificate_that_fails_the_ordinary_checks()
    {
        // Proton's own check passes a pinned key whatever else is wrong; here that alone is not enough.
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        ProtonApi.RequireValidCertificates(handler);
        var check = handler.SslOptions.RemoteCertificateValidationCallback;

        using var certificate = SelfSigned("drive-api.proton.me");
        Assert.True(check(this, certificate, null, SslPolicyErrors.None));
        Assert.False(check(this, certificate, null, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(check(this, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(check(this, certificate, null, SslPolicyErrors.RemoteCertificateNotAvailable));
    }

    [Fact]
    public void The_sign_in_page_carries_the_key_only_in_the_part_browsers_keep_to_themselves()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var url = new Uri(ForkSignIn.SignInUrl("USERCODE", key));

        Assert.Equal("https", url.Scheme);
        Assert.Equal("account.proton.me", url.Host);
        Assert.DoesNotContain(Convert.ToBase64String(key), Uri.UnescapeDataString(url.PathAndQuery), StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(key), Uri.UnescapeDataString(url.Fragment), StringComparison.Ordinal);
        Assert.EndsWith(":external-drive", Uri.UnescapeDataString(url.Fragment), StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_password_encrypted_to_another_key_is_refused()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var other = RandomNumberGenerator.GetBytes(32);
        var payload = Encrypt(other, """{"keyPassword":"secret"}"""u8.ToArray(), "fork"u8.ToArray());

        Assert.Throws<SignInException>(() => ForkSignIn.DecryptKeyPassword(key, payload));
        Assert.Throws<SignInException>(() => ForkSignIn.DecryptKeyPassword(key, Encrypt(key, """{"keyPassword":"secret"}"""u8.ToArray(), "not fork"u8.ToArray())));
        Assert.Throws<SignInException>(() => ForkSignIn.DecryptKeyPassword(key, "not base64!"));
        Assert.Equal("secret", ForkSignIn.DecryptKeyPassword(key, Encrypt(key, """{"keyPassword":"secret"}"""u8.ToArray(), "fork"u8.ToArray())));
    }

    [Fact]
    public async Task Signing_in_through_the_browser_unlocks_the_account_and_finds_my_files()
    {
        var vault = await OpenVaultAsync();
        var provider = Provider();

        var start = await provider.BeginSignInAsync(vault, TestContext.Current.CancellationToken);
        Assert.NotNull(start.Url);
        Assert.False(start.Completion.IsCompleted);

        _proton.SignInInBrowser(start.Url!);
        await using var backend = await start.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Equal(FakeProton.Email, backend.AccountName);
        Assert.Equal(FakeProton.UserId, backend.AccountId);
        Assert.Equal("volume-1", backend.VolumeId);
        Assert.Equal("share-1", backend.ShareId);
        Assert.Equal("root-1", backend.RootFolderId);
        await backend.WaitUntilReadyAsync(TestContext.Current.CancellationToken);

        var storage = await backend.GetStorageUseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1234, storage.UsedBytes);

        Assert.Empty(_proton.Unexpected);
        Assert.All(_proton.Requests, r =>
        {
            Assert.Equal(ProtonApi.AppVersion, r.AppVersion);
            Assert.Equal(Uri.UriSchemeHttps, r.Uri.Scheme);
        });

        // Asking for and collecting the fork carry no credentials; everything after uses DA Drive's own session.
        Assert.All(_proton.Requests.Where(r => r.Uri.AbsolutePath.StartsWith("/auth/v4/sessions/forks", StringComparison.Ordinal)), r => Assert.Null(r.Authorization));
        Assert.All(_proton.Requests.Where(r => r.Uri.AbsolutePath.StartsWith("/core/", StringComparison.Ordinal)), r =>
        {
            Assert.Equal("Bearer access-1", r.Authorization);
            Assert.Equal(FakeProton.SessionId, r.Session);
        });

        // What is needed next time is in the vault, and only there.
        Assert.NotNull(vault.Read("proton-Session"));
        Assert.NotNull(vault.Read("proton-KeyPassphrases"));
        Assert.NotNull(vault.Read("proton-account"));
        Assert.Equal(0, _proton.VolumesCreated);
    }

    [Fact]
    public async Task A_new_account_gets_its_Drive_made_like_Protons_apps_do()
    {
        _proton.HasVolume = false;
        var vault = await OpenVaultAsync();

        await using var backend = await SignInAsync(Provider(), vault);

        Assert.Equal(1, _proton.VolumesCreated);
        Assert.Equal("volume-1", backend.VolumeId);
    }

    [Fact]
    public async Task The_session_is_resumed_at_the_next_start_and_refreshed_tokens_are_kept()
    {
        var vault = await OpenVaultAsync();
        await (await SignInAsync(Provider(), vault)).DisposeAsync();

        // The access token has expired since: Proton's session handling refreshes it, and the new tokens must be
        // stored, or the next start would present a refresh token Proton has already replaced.
        _proton.AccessTokenExpired = true;

        await using (var restored = await Provider().RestoreAsync(vault, TestContext.Current.CancellationToken))
        {
            Assert.NotNull(restored);
            await restored.WaitUntilReadyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.Equal(FakeProton.UserId, restored.AccountId);
        }

        Assert.Equal("refresh-2", _proton.RefreshToken);

        await using var again = await Provider().RestoreAsync(vault, TestContext.Current.CancellationToken);
        await again!.WaitUntilReadyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Contains(_proton.Requests, r => r.Uri.AbsolutePath == "/auth/v4/scopes" && r.Authorization == "Bearer access-2");
    }

    [Fact]
    public async Task Drive_clients_are_taken_only_once_the_session_has_started()
    {
        // Found against the real Drive: after a restart, every upload and download from the browser failed with
        // "SQLite Error 1: no such table: Entries". Proton's API layer replaces its Drive client, and closes that
        // client's cache, when a session starts; the browser had taken its client before the stored session was
        // started again.
        var vault = await OpenVaultAsync();
        await (await SignInAsync(Provider(), vault)).DisposeAsync();

        var clients = new WatchedDriveClients();
        var provider = new ProtonBackendProvider(_log.Factory(), new ProtonApiSettings
        {
            SignInPollInterval = TimeSpan.FromMilliseconds(20), TestNetwork = () => new Forwarder(_proton),
            TestServices = services => services.AddSingleton<ISdkClientFactory>(p =>
                clients.Watch(p.GetRequiredService<SdkClientFactory>(), p.GetRequiredService<IAuthenticationService>())),
        });

        await using var restored = await provider.RestoreAsync(vault, TestContext.Current.CancellationToken);
        Assert.NotNull(restored);
        await restored.WaitUntilReadyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        // A sync folder starts (its engine takes a client), and the browser is used. The fake keeps no folders, so
        // the listing itself fails; what matters is when the client behind it was taken.
        _ = restored.FileSystemClients.CreateClient(new FileSystemClientParameters(restored.VolumeId, restored.ShareId));
        await Record.ExceptionAsync(() => restored.Browser.ListAsync(restored.RootFolderId, TestContext.Current.CancellationToken));

        Assert.True(clients.SessionStarted);
        Assert.Equal(0, clients.TakenBeforeTheSession);
        Assert.Equal(2, clients.TakenAfterIt);
    }

    [Fact]
    public async Task A_session_revoked_on_Protons_side_ends_and_says_so()
    {
        var vault = await OpenVaultAsync();
        await (await SignInAsync(Provider(), vault)).DisposeAsync();
        _proton.SessionRevoked = true;

        await using var restored = await Provider().RestoreAsync(vault, TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<SignInException>(() => restored!.WaitUntilReadyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
        Assert.Contains("Sign in again", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_at_Proton_and_forgets_it_here()
    {
        var vault = await OpenVaultAsync();
        var provider = Provider();
        await using var backend = await SignInAsync(provider, vault);

        // The client ID is made the first time it is needed (the first upload); here as if it had been.
        vault.WriteString("proton-client-id", Guid.NewGuid().ToString());
        vault.WriteString("unrelated", "kept");

                Assert.True(await provider.SignOutAsync(backend, vault, TestContext.Current.CancellationToken));

        Assert.True(_proton.LoggedOut);
        Assert.Null(vault.Read("proton-Session"));
        Assert.Null(vault.Read("proton-KeyPassphrases"));
        Assert.Null(vault.Read("proton-account"));
        Assert.Null(await Provider().RestoreAsync(vault, TestContext.Current.CancellationToken));

        // Proton sees the client ID on uploads: the next account signed in here must not carry it too.
        Assert.Null(vault.Read("proton-client-id"));
        Assert.Equal("kept", vault.ReadString("unrelated"));
    }

    /// <summary>
    /// The access token has expired since it was last used (a computer that slept, say). Proton's code refreshed the
    /// session for any other request but not for the one that ends it: that was refused, and the session stayed valid at
    /// Proton (engine patch 0052, Proton's own fix).
    /// </summary>
    [Fact]
    public async Task Signing_out_with_an_expired_access_token_ends_the_session_at_Proton_too()
    {
        var vault = await OpenVaultAsync();
        var provider = Provider();
        await using var backend = await SignInAsync(provider, vault);
        await backend.WaitUntilReadyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        _proton.AccessTokenExpired = true;

        Assert.True(await provider.SignOutAsync(backend, vault, TestContext.Current.CancellationToken));

        Assert.True(_proton.LoggedOut);
        Assert.Null(vault.Read("proton-Session"));
        Assert.Contains(_proton.Requests, r => r.Method == HttpMethod.Delete && r.Uri.AbsolutePath == "/auth/v4" && r.Authorization == "Bearer access-2");
    }

    /// <summary>
    /// The same, with Proton slower than the wait: the new tokens came after everything was forgotten here, and were
    /// written to the vault, where the next session may be by then (review of 26 December 2026).
    /// </summary>
    [Fact]
    public async Task Tokens_that_come_after_signing_out_gave_up_waiting_are_not_kept()
    {
        var vault = await OpenVaultAsync();
        var provider = Provider(TimeSpan.FromMilliseconds(200));
        await using var backend = await SignInAsync(provider, vault);
        await backend.WaitUntilReadyAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.EndsWith("/refresh", StringComparison.Ordinal) ? answer.Task : null;
        _proton.AccessTokenExpired = true;

        Assert.False(await provider.SignOutAsync(backend, vault, TestContext.Current.CancellationToken));
        Assert.Null(vault.Read("proton-Session"));
        vault.WriteString("proton-Session", "the next one");
        answer.TrySetResult();

        // The session is ended with the new token, after which Proton's code forgets it once more.
        for (var i = 0; i < 6000 && !_proton.LoggedOut; i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.True(_proton.LoggedOut);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal("the next one", vault.ReadString("proton-Session"));
    }

        [Fact]
    public async Task Signing_out_while_Proton_cannot_be_reached_forgets_everything_here_and_says_Proton_did_not_confirm()
    {
        var vault = await OpenVaultAsync();
        var provider = Provider();
        await using var backend = await SignInAsync(provider, vault);
        vault.WriteString("proton-client-id", Guid.NewGuid().ToString());

                // The sign-out request fails at once, as with no network: not slow, which the time limit covers, but not sent.
        // Proton's code turns that into a failed answer and drops it, and the sign-out was taken as confirmed: nothing
        // said that the session may still be valid at Proton (review of the manual, 19 December).
        _proton.FailWith = request => request.Method == HttpMethod.Delete && request.RequestUri!.AbsolutePath == "/auth/v4"
            ? new HttpRequestException("Name or service not known")
            : null;

                var ended = await provider.SignOutAsync(backend, vault, TestContext.Current.CancellationToken);

        Assert.False(ended);
        Assert.Null(vault.Read("proton-Session"));
        Assert.Null(vault.Read("proton-KeyPassphrases"));
        Assert.Null(vault.Read("proton-account"));
        Assert.Null(vault.Read("proton-client-id"));
        Assert.Null(await Provider().RestoreAsync(vault, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_sign_in_that_cannot_unlock_the_keys_fails_and_leaves_nothing_behind()
    {
        var vault = await OpenVaultAsync();

        // The browser hands over a key password that does not open the account's keys.
        _proton.BrowserKeyPassword = "not the key password";

        var start = await Provider().BeginSignInAsync(vault, TestContext.Current.CancellationToken);
        _proton.SignInInBrowser(start.Url!);

        var failure = await Assert.ThrowsAsync<SignInException>(() => start.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
        Assert.Contains("could not be unlocked", failure.Message, StringComparison.Ordinal);

        // The session Proton made for the attempt is ended, and nothing of it is kept.
        Assert.True(_proton.LoggedOut);
        Assert.Null(vault.Read("proton-Session"));
        Assert.Null(vault.Read("proton-KeyPassphrases"));
        Assert.Null(vault.Read("proton-account"));
    }

    [Fact]
    public async Task Through_the_service_signing_in_and_out_reaches_Proton_and_the_vault()
    {
        var keyring = new MemoryKeyring();
        var paths = Paths();
        await using (var service = new DADriveService(paths, Provider(), keyring, _log.Factory()))
        {
            await service.StartAsync(TestContext.Current.CancellationToken);
            Assert.False(service.GetState().Account.SignedIn);

            await service.BeginSignInAsync();
            _proton.SignInInBrowser(await WaitForAsync(() => service.GetState().Account.SignInUrl));
            await WaitForAsync(() => service.GetState().Account.SignedIn ? "yes" : null);

            var account = service.GetState().Account;
            Assert.Equal(FakeProton.Email, account.Name);
            Assert.Equal("proton", account.BackendKind);
            Assert.Null(account.SignInError);
            Assert.Equal("root-1", service.DriveRoot());

            await service.SignOutAsync(TestContext.Current.CancellationToken);
            Assert.False(service.GetState().Account.SignedIn);
        }

        Assert.True(_proton.LoggedOut);
        var vault = await SecretVault.OpenAsync(keyring, paths.VaultDirectory, NullLogger.Instance, TestContext.Current.CancellationToken);
        Assert.Null(vault.Read("proton-Session"));
        Assert.Null(vault.Read("proton-account"));
    }

        [Fact]
    public async Task Through_the_service_signing_out_while_Proton_cannot_be_reached_signs_out_here_and_says_so()
    {
        var keyring = new MemoryKeyring();
        var paths = Paths();
        await using (var service = new DADriveService(paths, Provider(), keyring, _log.Factory()))
        {
            await service.StartAsync(TestContext.Current.CancellationToken);
            await service.BeginSignInAsync();
            _proton.SignInInBrowser(await WaitForAsync(() => service.GetState().Account.SignInUrl));
            await WaitForAsync(() => service.GetState().Account.SignedIn ? "yes" : null);

            _proton.FailWith = request => request.Method == HttpMethod.Delete && request.RequestUri!.AbsolutePath == "/auth/v4"
                ? new HttpRequestException("Name or service not known")
                : null;

            await service.SignOutAsync(TestContext.Current.CancellationToken);

            var account = service.GetState().Account;
            Assert.False(account.SignedIn);
                        Assert.Contains("Proton did not confirm", account.SignInError, StringComparison.Ordinal);
        }

        var vault = await SecretVault.OpenAsync(keyring, paths.VaultDirectory, NullLogger.Instance, TestContext.Current.CancellationToken);
        Assert.Null(vault.Read("proton-Session"));
        Assert.Null(vault.Read("proton-KeyPassphrases"));
        Assert.Null(vault.Read("proton-account"));
    }

    [Fact]
    public async Task A_session_that_ended_while_away_is_reported_at_the_next_start_and_the_folders_stay()
    {
        var keyring = new MemoryKeyring();
        var paths = Paths();
        await using (var service = new DADriveService(paths, Provider(), keyring, _log.Factory()))
        {
            await service.StartAsync(TestContext.Current.CancellationToken);
            await service.BeginSignInAsync();
            _proton.SignInInBrowser(await WaitForAsync(() => service.GetState().Account.SignInUrl));
            await WaitForAsync(() => service.GetState().Account.SignedIn ? "yes" : null);
        }

        // A sync folder of this account, as left by an earlier run.
        var local = Directory.CreateDirectory(_folder.Combine("Documents")).FullName;
        JsonFile.Write(paths.FoldersFile, new SyncFolderList(2, [new SyncFolder(1, local, 42, "folder-1", "Documents")], FakeProton.UserId));

        // Signed out on another device, or the password changed.
        _proton.SessionRevoked = true;

        await using (var service = new DADriveService(paths, Provider(), keyring, _log.Factory()))
        {
            await service.StartAsync(TestContext.Current.CancellationToken);

            var error = await WaitForAsync(() => service.GetState().Account.SignInError);
            Assert.Contains("Sign in again", error, StringComparison.Ordinal);

            var state = service.GetState();
            Assert.False(state.Account.SignedIn);
            Assert.Equal("folder-1", Assert.Single(state.Folders).RemoteFolderId);

            // Found against the real Drive: with the session gone, the service said it was up to date.
            Assert.Equal(OverallStatus.NeedsAttention, state.Status);
            Assert.Equal(error, state.Problem);
        }

        Assert.Contains("folder-1", await File.ReadAllTextAsync(paths.FoldersFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    private static async Task<string> WaitForAsync(Func<string?> value)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            if (value() is { } found)
            {
                return found;
            }

            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private DADrivePaths Paths() => new(_folder.Combine("config"), _folder.Combine("data"), _folder.Combine("run"));

    private async Task<SecretVault> OpenVaultAsync()
    {
        return await SecretVault.OpenAsync(new MemoryKeyring(), Path.Combine(_folder.Path, "vault"), NullLogger.Instance, TestContext.Current.CancellationToken);
    }

    private static SocketsHttpHandler PrimaryHandler(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        return Assert.IsType<SocketsHttpHandler>(handler);
    }

    private static X509Certificate2 SelfSigned(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static string Encrypt(byte[] key, byte[] plaintext, byte[] associatedData)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

        return Convert.ToBase64String([.. nonce, .. ciphertext, .. tag]);
    }

    private readonly RecordingLogger _log = new();

    private ProtonBackendProvider Provider(TimeSpan? signOutLimit = null) =>
        new(_log.Factory(), new ProtonApiSettings { SignInPollInterval = TimeSpan.FromMilliseconds(20), TestNetwork = () => new Forwarder(_proton) })
        {
            SignOutLimit = signOutLimit ?? TimeSpan.FromSeconds(10),
        };

    private async Task<Backend.IDriveBackend> SignInAsync(ProtonBackendProvider provider, SecretVault vault)
    {
        var start = await provider.BeginSignInAsync(vault, TestContext.Current.CancellationToken);
        _proton.SignInInBrowser(start.Url!);

        return await start.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
    }

    /// <summary>Notes, each time a Drive client is taken from Proton's API layer, whether the session had started.</summary>
    private sealed class WatchedDriveClients
    {
        private int _before;
        private int _after;
        private volatile bool _started;

        public bool SessionStarted => _started;

        public int TakenBeforeTheSession => Volatile.Read(ref _before);

        public int TakenAfterIt => Volatile.Read(ref _after);

        public ISdkClientFactory Watch(SdkClientFactory proton, IAuthenticationService authentication)
        {
            authentication.SessionStarted += (_, _) => _started = true;

            return new Watcher(proton, this);
        }

        private sealed class Watcher(SdkClientFactory proton, WatchedDriveClients owner) : ISdkClientFactory
        {
            public ProtonDriveClient GetOrCreateClient()
            {
                if (owner._started)
                {
                    Interlocked.Increment(ref owner._after);
                }
                else
                {
                    Interlocked.Increment(ref owner._before);
                }

                return proton.GetOrCreateClient();
            }
        }
    }
}
