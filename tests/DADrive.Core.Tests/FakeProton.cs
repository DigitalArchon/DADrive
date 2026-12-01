// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// Stands in for Proton's servers underneath Proton's own HTTP pipeline (its handlers for sessions, retries and
/// the rest all run): the browser sign-in, the session, the account and its keys, the volume list and the change
/// feed, and (once the client has made its volume) the Drive itself, in <see cref="Drive"/>. The keys are real,
/// locked with the key password the browser hands over.
/// </summary>
internal sealed class FakeProton : HttpMessageHandler
{
    public const string Email = "dadrive-test@proton.invalid";
    public const string SessionId = "session-1";
    public const string UserId = "user-1";

    /// <summary>The account's password (in two-password mode, its second password, which unlocks the keys).</summary>
    public const string Password = "correct horse battery staple";

    /// <summary>The password to sign in with in two-password mode.</summary>
    public const string LoginPasswordWhenDual = "the first of two passwords";

    /// <summary>The code an authenticator app would show.</summary>
    public const string TotpCode = "123456";

    /// <summary>The salt the key password is worked out with, from <see cref="Password"/>.</summary>
    public static readonly byte[] KeySalt = "salty-salty-salt"u8.ToArray();

    /// <summary>The password the account's keys are locked with: worked out from <see cref="Password"/> as Proton's apps do.</summary>
    public static readonly string KeyPassword = Encoding.ASCII.GetString(Proton.Cryptography.Srp.SrpClient.HashPassword(Encoding.UTF8.GetBytes(Password), KeySalt)[29..]);

    /// <summary>
    /// A real SRP modulus, signed by Proton's modulus key (from Proton's dotnet-crypto test data, MIT): the sign-in
    /// checks it against the key built into Proton's code, so it is checked here for real.
    /// </summary>
    public const string SignedModulus = """
        -----BEGIN PGP SIGNED MESSAGE-----
        Hash: SHA256

        UwuGCW/iuoTL1FGO4mOGv/NTEnvJVFU3tVFIN0YZOSy5DAXqNfADJYPZko62MJZCI23w0usAc2vYrMNJroCUyX8zCu4PST520cCSyYxhuIDJQsVNm6CuJIOq1qEl5gFoXs3YvZhMTxXt3sjSH4c8XOL0exYGnZUCP2yvLkwlcD3PLgnGbjkn4Z1MY3fVwx+estiB6CC8uXdHJ0w/Rl3zwXv6ycN99rJVIJaXdVrAaFF6GRNkv316OjtDIWBqVAWQ1woaCu6lgLdzG4nS0v1OxdCrZe2RdXBBweCIq8jEusK5tYbbA28DXwS8ntat4HE8/LhbrlVsTT+ioAuc5V0ExA==
        -----BEGIN PGP SIGNATURE-----
        Version: ProtonMail
        Comment: https://protonmail.com

        wl4EARYIABAFAlwB1j8JEDUFhcTpUY8mAAC19gD/e6Zlyhp7vEvHpSxwO3sA
        W9VEifu7lX6cMzHJERu3UHkBAO8alVbq0yo2Gi1utT506E0oLEFsufIn0Qi0
        XdTwqnEL
        =jJ38
        -----END PGP SIGNATURE-----
        """;

    private static readonly byte[] SrpSalt = "srp-salt-1"u8.ToArray();
    private Proton.Cryptography.Srp.SrpServerHandshake? _srp;

    private readonly string _userKey;
    private readonly string _addressKey;
    private readonly Lock _lock = new();
    private byte[]? _forkKey;

    public FakeProton()
    {
        (_userKey, UserPublicKey) = LockedKeyAndPublicKey("user");
        (_addressKey, AddressPublicKey) = LockedKeyAndPublicKey("address");
        Drive = new FakeDrive(() => Email, () => FeedHead, place => FeedHead = place);
    }

    /// <summary>The Drive: what the client stored, which a test acting as the server can change.</summary>
    public FakeDrive Drive { get; }

    /// <summary>The public half of the account's address key, as Proton gives it out.</summary>
    public string AddressPublicKey { get; }

    /// <summary>The public half of the account's user key: what a server can encrypt to.</summary>
    public string UserPublicKey { get; }

    /// <summary>Keys the server lists for the account's address ahead of its real one (an attack).</summary>
    public List<JsonObject> ExtraAddressKeys { get; } = [];

    /// <summary>The flags the address's own key is listed with: 3 is neither compromised nor obsolete.</summary>
    public int AddressKeyFlags { get; set; } = 3;

    /// <summary>The server's key directory, if it answers for an email itself (an attack): an armored public key, or null.</summary>
    public Func<string, string?>? KeysDirectory { get; set; }

    public sealed record Request(HttpMethod Method, Uri Uri, string? AppVersion, string? UserAgent, string? Authorization, string? Session, string? Body);

    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>Whether requests are kept in <see cref="Requests"/>. Off for a test of size: they hold every block uploaded.</summary>
    public bool RecordRequests { get; set; } = true;

    public ConcurrentQueue<string> Unexpected { get; } = new();

    public string AccessToken { get; private set; } = "access-1";

    public string RefreshToken { get; private set; } = "refresh-1";

    /// <summary>The session has been revoked: every authenticated call and every refresh is refused.</summary>
    public bool SessionRevoked { get; set; }

    /// <summary>The access token has expired: the next authenticated call is refused until the session is refreshed.</summary>
    public bool AccessTokenExpired { get; set; }

    public bool HasVolume { get; set; } = true;

    /// <summary>The key password the browser hands over; normally the one that opens the keys.</summary>
    public string BrowserKeyPassword { get; set; } = KeyPassword;

    public bool LoggedOut { get; private set; }

    /// <summary>The account's second step: 0 none, 1 an authenticator app, 2 a security key, 3 either.</summary>
    public int SecondFactor { get; set; }

    /// <summary>The account has two passwords: one to sign in, and <see cref="Password"/>, which unlocks its keys.</summary>
    public bool DualPassword { get; set; }

    /// <summary>Proton asks for a CAPTCHA before it takes the password.</summary>
    public bool CaptchaAtSignIn { get; set; }

    /// <summary>The server sends an SRP modulus of its own (an attack: one Proton did not sign).</summary>
    public string? ModulusSent { get; set; }

    /// <summary>How many proofs of the password (SRP) the server was sent.</summary>
    public int PasswordProofsChecked { get; private set; }

    public int VolumesCreated { get; private set; }

    /// <summary>The newest place in the volume's change feed. Moves only when the test says something changed.</summary>
    public int FeedHead { get; set; } = 20;

    /// <summary>The next answer from the change feed tells the client to look at everything again (Proton's "Refresh").</summary>
    public bool RefreshOnce { get; set; }

    /// <summary>How long each Drive request waits before it is answered (a slow server); none by default.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>A longer wait for some requests, by path (one slow folder, say; file storage too).</summary>
    public Func<string, TimeSpan>? DelayFor { get; set; }

    /// <summary>An answer of the test's own for a request, instead of the usual one; null to answer as usual.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? AnswerWith { get; set; }

    /// <summary>Every request for the volume's changes: the place in the feed it asked from.</summary>
    public ConcurrentQueue<string> FeedRequests { get; } = new();

    /// <summary>The user signs in on the page at <paramref name="signInUrl"/>.</summary>
    public void SignInInBrowser(string signInUrl)
    {
        var fragment = Uri.UnescapeDataString(new Uri(signInUrl).Fragment);
        var payload = fragment["#payload=".Length..].Split(':');
        lock (_lock)
        {
            _forkKey = Convert.FromBase64String(payload[2]);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var body = request.Content is null ? null : Encoding.UTF8.GetString(bytes);
        if (RecordRequests)
        {
            Requests.Enqueue(new Request(
                request.Method,
                request.RequestUri!,
                Header(request, "x-pm-appversion"),
                Header(request, "User-Agent"),
                request.Headers.Authorization?.ToString(),
                Header(request, "x-pm-uid"),
                body));
        }

        var path = request.RequestUri!.AbsolutePath;
        var route = (request.Method.Method, path);

        var delay = (path.StartsWith("/drive/", StringComparison.Ordinal) ? Delay : TimeSpan.Zero) + (DelayFor?.Invoke(path) ?? TimeSpan.Zero);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        if (AnswerWith?.Invoke(request) is { } own)
        {
            return own;
        }

        HttpResponseMessage response;
        lock (_lock)
        {
            response = route switch
            {
                ("GET", "/auth/v4/sessions/forks") => NewFork(),
                ("POST", "/auth/v4/sessions") => Json(new JsonObject { ["Code"] = 1000, ["UID"] = "unauthenticated-1", ["AccessToken"] = "unauthenticated", ["RefreshToken"] = "unauthenticated", ["Scopes"] = new JsonArray() }),
                ("POST", "/auth/v4/info") => AuthInfo(),
                ("POST", "/auth/v4") => SignInWithProof(body),
                ("POST", "/auth/v4/2fa") => SecondStep(body),
                ("GET", "/core/v4/keys/salts") => Authenticated(request, () => new JsonObject
                {
                    ["Code"] = 1000,
                    ["KeySalts"] = new JsonArray(new JsonObject { ["ID"] = "user-key-1", ["KeySalt"] = Convert.ToBase64String(KeySalt) }),
                }),
                ("GET", "/auth/v4/sessions/forks/selector-1") => Fork(),
                ("POST", "/auth/v4/refresh") => Refresh(body),
                ("DELETE", "/auth/v4") => LogOut(),
                ("GET", "/auth/v4/scopes") => Authenticated(request, () => new JsonObject { ["Code"] = 1000, ["Scopes"] = Scopes() }),
                ("GET", "/core/v4/users") => Authenticated(request, User),
                ("GET", "/core/v4/addresses") => Authenticated(request, Addresses),
                ("GET", "/drive/volumes") => Authenticated(request, Volumes),
                ("POST", "/drive/volumes") => CreateVolume(request, body, bytes),
                ("GET", "/drive/volumes/volume-1/events/latest") => Authenticated(request, () => new JsonObject { ["Code"] = 1000, ["EventID"] = $"event-{FeedHead}" }),
                ("GET", var feed) when feed.StartsWith("/drive/volumes/volume-1/events/", StringComparison.Ordinal) =>
                    Authenticated(request, () => Changes(feed["/drive/volumes/volume-1/events/".Length..])),
                ("GET", "/core/v4/keys/all") => PublicKeys(request),
                _ => DriveAnswer(request, body, bytes) ?? NotHere(request),
            };
        }

        // As a real handler does; Refit reads it when it makes an error.
        response.RequestMessage = request;

        return response;
    }

    /// <summary>
    /// Another key of the user's own for the address, made as Proton's apps make one: its passphrase (the token)
    /// encrypted to the user key and signed with it. Listed before the address's first key, with the given flags.
    /// </summary>
    public void AddOwnAddressKey(string id, int flags, bool primary)
    {
        using var key = PgpPrivateKey.Generate("address", Email, KeyGenerationAlgorithm.Default, timeProviderOverride: TimeProvider.System);
        using var userKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(_userKey), Encoding.UTF8.GetBytes(KeyPassword), PgpEncoding.AsciiArmor);
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var locked = key.Lock(Encoding.UTF8.GetBytes(passphrase));

        ExtraAddressKeys.Add(new JsonObject
        {
            ["ID"] = id,
            ["Version"] = 3,
            ["Primary"] = primary ? 1 : 0,
            ["Active"] = 1,
            ["Flags"] = flags,
            ["PrivateKey"] = Encoding.ASCII.GetString(locked.ToBytes(PgpEncoding.AsciiArmor)),
            ["Token"] = Encoding.ASCII.GetString(PgpEncrypter.EncryptAndSign(Encoding.UTF8.GetBytes(passphrase), userKey.ToPublic(), new PgpPrivateKeyRing([userKey]), PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System)),
            ["Signature"] = Encoding.ASCII.GetString(userKey.Sign(Encoding.UTF8.GetBytes(passphrase), PgpEncoding.AsciiArmor, SigningOutputType.SignatureOnly, timeProviderOverride: TimeProvider.System)),
        });
    }

    /// <summary>
    /// The account's address key, unlocked: what only the user's own apps hold. For making items as an older Proton app
    /// made them (it signed with the address key where newer apps use the item's own key).
    /// </summary>
    public PgpPrivateKey UnlockedAddressKey() =>
        PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(_addressKey), Encoding.UTF8.GetBytes(KeyPassword), PgpEncoding.AsciiArmor);

    private static (string Locked, string Public) LockedKeyAndPublicKey(string name)
    {
        // Made a day ago, as an account's keys are older than what is signed with them: a test can then sign something
        // as if made hours ago (an earlier name or version, as a server can offer again).
        using var key = PgpPrivateKey.Generate(name, Email, KeyGenerationAlgorithm.Default, timeProviderOverride: new DayAgo());
        using var locked = key.Lock(Encoding.UTF8.GetBytes(KeyPassword));

        return (Encoding.ASCII.GetString(locked.ToBytes(PgpEncoding.AsciiArmor)), Encoding.ASCII.GetString(key.ToPublic().ToBytes(PgpEncoding.AsciiArmor)));
    }

    private sealed class DayAgo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(-1);
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static JsonArray Scopes() => ["full", "self", "drive"];

    /// <summary>
    /// How far off the time in the stand-in servers' answers is. Process-wide, as the clock it sets is: a test that
    /// changes it runs on its own (<see cref="ClockCollection"/>).
    /// </summary>
    public static TimeSpan DateOffset { get; set; }

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        // Proton's code takes the time for OpenPGP from here, as from the real servers.
        response.Headers.Date = DateTimeOffset.UtcNow + DateOffset;

        return response;
    }

    private static HttpResponseMessage Error(HttpStatusCode status, int code, string message) =>
        Json(new JsonObject { ["Code"] = code, ["Error"] = message }, status);

    /// <summary>The first half of SRP: the modulus, the salt, and the server's ephemeral value for this password.</summary>
    private HttpResponseMessage AuthInfo()
    {
        var loginPassword = DualPassword ? LoginPasswordWhenDual : Password;
        using var client = Proton.Cryptography.Srp.SrpClient.Create(Email, Encoding.UTF8.GetBytes(loginPassword), SrpSalt, SignedModulus);
        var verifier = client.DeriveVerifier(2048);
        _srp?.Dispose();
        _srp = Proton.Cryptography.Srp.SrpServerHandshake.Generate(ModulusOf(SignedModulus), verifier, 2048);

        return Json(new JsonObject
        {
            ["Code"] = 1000,
            ["Modulus"] = ModulusSent ?? SignedModulus,
            ["ServerEphemeral"] = Convert.ToBase64String(_srp.Value.Ephemeral),
            ["Version"] = 4,
            ["Salt"] = Convert.ToBase64String(SrpSalt),
            ["SRPSession"] = "srp-session-1",
        });
    }

    /// <summary>The second half of SRP: the client's proof checked against the verifier, and the server's own proof.</summary>
    private HttpResponseMessage SignInWithProof(string? body)
    {
        if (CaptchaAtSignIn)
        {
            return Json(new JsonObject { ["Code"] = 9001, ["Error"] = "Human verification required", ["Details"] = new JsonObject { ["HumanVerificationToken"] = "token", ["HumanVerificationMethods"] = new JsonArray("captcha") } }, HttpStatusCode.UnprocessableEntity);
        }

        var request = JsonNode.Parse(body!)!.AsObject();
        PasswordProofsChecked++;
        if (_srp is not { } handshake
            || !handshake.TryComputeSharedKey(Convert.FromBase64String((string)request["ClientProof"]!), Convert.FromBase64String((string)request["ClientEphemeral"]!), out var serverProof))
        {
            return Error(HttpStatusCode.UnprocessableEntity, 8002, "Incorrect login credentials");
        }

        LoggedOut = false;

        return Json(new JsonObject
        {
            ["Code"] = 1000,
            ["UID"] = SessionId,
            ["AccessToken"] = AccessToken,
            ["RefreshToken"] = RefreshToken,
            ["UserID"] = UserId,
            ["Scopes"] = SecondFactor == 0 ? Scopes() : new JsonArray("twofactor"),
            ["ServerProof"] = Convert.ToBase64String(serverProof),
            ["PasswordMode"] = DualPassword ? 2 : 1,
            ["2FA"] = new JsonObject { ["Enabled"] = SecondFactor },
        });
    }

    private HttpResponseMessage SecondStep(string? body)
    {
        var code = (string?)JsonNode.Parse(body!)!["TwoFactorCode"];

        return code == TotpCode
            ? Json(new JsonObject { ["Code"] = 1000, ["Scopes"] = Scopes() })
            : Error(HttpStatusCode.UnprocessableEntity, 8002, "Incorrect login credentials");
    }

    /// <summary>The modulus a signed modulus carries (its signed text, base64).</summary>
    private static byte[] ModulusOf(string signedModulus)
    {
        var lines = signedModulus.Split('\n');

        return Convert.FromBase64String(lines[Array.FindIndex(lines, l => l.Length == 0) + 1].Trim());
    }

    /// <summary>A sign-in in the browser is asked for: nobody has signed in on its page yet, whoever did on an earlier one.</summary>
    private HttpResponseMessage NewFork()
    {
        lock (_lock)
        {
            _forkKey = null;
        }

        return Json(new JsonObject { ["Code"] = 1000, ["Selector"] = "selector-1", ["UserCode"] = "USERCODE" });
    }

    private HttpResponseMessage Fork()
    {
        if (_forkKey is null)
        {
            return Error(HttpStatusCode.UnprocessableEntity, 2501, "Not signed in yet");
        }

        var secret = JsonSerializer.SerializeToUtf8Bytes(new { keyPassword = BrowserKeyPassword, type = "default" });
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[secret.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(_forkKey, 16))
        {
            aes.Encrypt(nonce, secret, ciphertext, tag, "fork"u8);
        }

        return Json(new JsonObject
        {
            ["Code"] = 1000,
            ["UID"] = SessionId,
            ["AccessToken"] = AccessToken,
            ["RefreshToken"] = RefreshToken,
            ["Scopes"] = Scopes(),
            ["UserID"] = UserId,
            ["LocalID"] = 0,
            ["Payload"] = Convert.ToBase64String([.. nonce, .. ciphertext, .. tag]),
        });
    }

    private HttpResponseMessage Refresh(string? body)
    {
        var refreshToken = body is null ? null : JsonNode.Parse(body)?["RefreshToken"]?.GetValue<string>();
        if (SessionRevoked || refreshToken != RefreshToken)
        {
            return Error(HttpStatusCode.BadRequest, 10013, "Invalid refresh token");
        }

        AccessToken = $"access-{int.Parse(AccessToken["access-".Length..], System.Globalization.CultureInfo.InvariantCulture) + 1}";
        RefreshToken = $"refresh-{int.Parse(RefreshToken["refresh-".Length..], System.Globalization.CultureInfo.InvariantCulture) + 1}";
        AccessTokenExpired = false;

        return Json(new JsonObject
        {
            ["Code"] = 1000,
            ["UID"] = SessionId,
            ["AccessToken"] = AccessToken,
            ["RefreshToken"] = RefreshToken,
            ["Scopes"] = Scopes(),
            ["RefreshCounter"] = 1,
        });
    }

    private HttpResponseMessage LogOut()
    {
        LoggedOut = true;

        return Json(new JsonObject { ["Code"] = 1000 });
    }

    private HttpResponseMessage Authenticated(HttpRequestMessage request, Func<JsonNode> answer)
    {
        if (SessionRevoked || AccessTokenExpired
            || request.Headers.Authorization?.ToString() != $"Bearer {AccessToken}"
            || Header(request, "x-pm-uid") != SessionId)
        {
            return Error(HttpStatusCode.Unauthorized, 401, "Invalid access token");
        }

        return Json(answer());
    }

    private JsonNode User() => new JsonObject
    {
        ["Code"] = 1000,
        ["User"] = new JsonObject
        {
            ["ID"] = UserId,
            ["Name"] = "dadrive-test",
            ["Email"] = Email,
            ["Type"] = 1,
            ["UsedSpace"] = 1234,
            ["MaxSpace"] = 5_368_709_120L,
            ["Currency"] = "EUR",
            ["Keys"] = new JsonArray(new JsonObject
            {
                ["ID"] = "user-key-1",
                ["Version"] = 3,
                ["Primary"] = 1,
                ["Active"] = 1,
                ["PrivateKey"] = _userKey,
                ["Fingerprint"] = "fingerprint",
            }),
        },
    };

    private JsonNode Addresses() => new JsonObject
    {
        ["Code"] = 1000,
        ["Addresses"] = new JsonArray(new JsonObject
        {
            ["ID"] = "address-1",
            ["Email"] = Email,
            ["Status"] = 1,
            ["Order"] = 1,
            ["Keys"] = new JsonArray([.. ExtraAddressKeys.Select(k => (JsonNode)k.DeepClone()), new JsonObject
            {
                ["ID"] = "address-key-1",
                ["Version"] = 3,
                ["Primary"] = 1,
                ["Active"] = 1,
                ["Flags"] = AddressKeyFlags,
                ["PrivateKey"] = _addressKey,
            }]),
        }),
    };

    /// <summary>The changes since a place in the feed: none are described, but the place moves on to the head.</summary>
    private JsonNode Changes(string anchor)
    {
        FeedRequests.Enqueue(anchor);

        var from = int.TryParse(anchor.StartsWith("event-", StringComparison.Ordinal) ? anchor["event-".Length..] : anchor, out var place) ? place : 0;

        return new JsonObject
        {
            ["Code"] = 1000,
            ["EventID"] = $"event-{FeedHead}",
            ["Events"] = Drive.EventsAfter(from),
            ["More"] = 0,
            ["Refresh"] = TakeRefresh() ? 1 : 0,
        };
    }

    private bool TakeRefresh()
    {
        var refresh = RefreshOnce;
        RefreshOnce = false;

        return refresh;
    }

    private JsonNode Volumes() => new JsonObject
    {
        ["Code"] = 1000,
        ["Volumes"] = Drive.HasVolume ? new JsonArray(Drive.VolumeAnswer()) : HasVolume ? new JsonArray(Volume()) : [],
    };

    /// <summary>The client makes its volume (a new account): from then on the Drive is real, with the client's keys.</summary>
    private HttpResponseMessage CreateVolume(HttpRequestMessage request, string? body, byte[] bytes)
    {
        var answer = DriveAnswer(request, body, bytes)!;
        if (answer.IsSuccessStatusCode)
        {
            VolumesCreated++;
            HasVolume = true;
        }

        return answer;
    }

    /// <summary>The Drive's answer, for a signed-in request (or, for file storage, one carrying its token).</summary>
    private HttpResponseMessage? DriveAnswer(HttpRequestMessage request, string? body, byte[] bytes)
    {
        var storage = request.RequestUri!.Host == FakeDrive.StorageHost;
        if (!storage && (SessionRevoked || AccessTokenExpired
            || request.Headers.Authorization?.ToString() != $"Bearer {AccessToken}"
            || Header(request, "x-pm-uid") != SessionId))
        {
            return Error(HttpStatusCode.Unauthorized, 401, "Invalid access token");
        }

        return Drive.Answer(
            request.Method.Method,
            request.RequestUri,
            storage ? null : body,
            bytes,
            request.Content?.Headers.ContentType?.ToString(),
            Header(request, "pm-storage-token"));
    }

    /// <summary>Public keys for an address: the account's own, or "no such address" (Proton's 33102).</summary>
    private HttpResponseMessage PublicKeys(HttpRequestMessage request)
    {
        var email = request.RequestUri!.Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2)).Where(p => p[0] == "Email").Select(p => Uri.UnescapeDataString(p[1])).FirstOrDefault();
        var key = email is null ? null : KeysDirectory?.Invoke(email);
        if (key is null && !string.Equals(email, Email, StringComparison.OrdinalIgnoreCase))
        {
            return Error(HttpStatusCode.UnprocessableEntity, 33102, "Address does not exist");
        }

        return Json(new JsonObject
        {
            ["Code"] = 1000,
            ["Address"] = new JsonObject { ["Keys"] = new JsonArray(new JsonObject { ["Flags"] = 3, ["PublicKey"] = key ?? AddressPublicKey }) },
            ["Unverified"] = null,
            ["CatchAll"] = null,
            ["Warnings"] = new JsonArray(),
            ["ProtonMX"] = true,
            ["IsProton"] = 1,
        });
    }

    private static JsonObject Volume() => new()
    {
        ["VolumeID"] = "volume-1",
        ["State"] = 1,
        ["Type"] = 1,
        ["UsedSpace"] = 0,
        ["Share"] = new JsonObject { ["ShareID"] = "share-1", ["LinkID"] = "root-1" },
    };

    private HttpResponseMessage NotHere(HttpRequestMessage request)
    {
        Unexpected.Enqueue($"{request.Method} {request.RequestUri}");

        return Error(HttpStatusCode.NotFound, 2501, "Not in the fake");
    }
}
