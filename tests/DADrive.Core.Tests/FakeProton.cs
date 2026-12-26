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
internal sealed partial class FakeProton : HttpMessageHandler
{
    public const string Email = "dadrive-test@proton.invalid";
    public const string KeyPassword = "key-password-from-the-browser";
    public const string SessionId = "session-1";
    public const string UserId = "user-1";

    private readonly string _userKey;
    private readonly string _addressKey;
    private readonly Lock _lock = new();
    private byte[]? _forkKey;

    public FakeProton()
    {
        (_userKey, UserPublicKey) = LockedKeyAndPublicKey("user");
        (_addressKey, AddressPublicKey) = LockedKeyAndPublicKey("address");
        Drive = new FakeDrive(() => Email, () => FeedHead, place => FeedHead = place, _lock);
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

    public sealed record Request(HttpMethod Method, Uri Uri, string? AppVersion, string? UserAgent, string? Authorization, string? Session, string? Body)
    {
        /// <summary>Every header the request came with, its content's included: name, and the values joined.</summary>
        public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    }

    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>Whether requests are kept in <see cref="Requests"/>. Off for a test of size: they hold every block uploaded.</summary>
    public bool RecordRequests { get; set; } = true;

    public ConcurrentQueue<string> Unexpected { get; } = new();

    public string AccessToken { get; private set; } = "access-1";

    public string RefreshToken { get; private set; } = "refresh-1";

    /// <summary>The session has been revoked: every authenticated call and every refresh is refused.</summary>
    public bool SessionRevoked { get; set; }

    /// <summary>
    /// The account the stand-in says a sign-in is for. Another one than <see cref="UserId"/>: the user's browser was
    /// signed in to another account of theirs; or a server that says so, which is all "which account" ever is.
    /// </summary>
    public string AnswersAsUser { get; set; } = UserId;

    /// <summary>The access token has expired: the next authenticated call is refused until the session is refreshed.</summary>
    public bool AccessTokenExpired { get; set; }

    public bool HasVolume { get; set; } = true;

    /// <summary>The key password the browser hands over; normally the one that opens the keys.</summary>
    public string BrowserKeyPassword { get; set; } = KeyPassword;

    public bool LoggedOut { get; private set; }

    public int VolumesCreated { get; private set; }

    /// <summary>The newest place in the volume's change feed. Moves only when the test says something changed.</summary>
    public int FeedHead { get; set; } = 20;

    /// <summary>The next answer from the change feed tells the client to look at everything again (Proton's "Refresh").</summary>
    public bool RefreshOnce { get; set; }

    /// <summary>How long each Drive request waits before it is answered (a slow server); none by default.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>A longer wait for some requests, by path (one slow folder, say; file storage too).</summary>
    public Func<string, TimeSpan>? DelayFor { get; set; }

    /// <summary>
    /// A slow line for some answers, by path: the time over which the answer's body is sent, piece by piece, where
    /// <see cref="DelayFor"/> says nothing for a while and then sends all of it at once. Null for at once.
    /// </summary>
    public Func<string, TimeSpan?>? SentSlowlyFor { get; set; }

        /// <summary>An answer of the test's own for a request, instead of the usual one; null to answer as usual.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? AnswerWith { get; set; }

    /// <summary>
    /// A request that never reaches Proton, as with no network or a name that does not resolve: the exception given is
    /// thrown as the network stack throws its own, before the stand-in does anything with the request. Null for none.
    /// </summary>
    public Func<HttpRequestMessage, Exception?>? FailWith { get; set; }

    /// <summary>
    /// Holds an answer back until the task it gives ends: the request has been taken by then, and done what it does,
    /// but its sender does not know yet. Null to answer at once.
    /// </summary>
    public Func<HttpRequestMessage, Task?>? HoldAnswer { get; set; }

    /// <summary>
    /// As <see cref="HoldAnswer"/>, for a hold that depends on the answer (which changes it held for the volume, say):
    /// the request has been done, its answer made from the Drive as it was then, and its sender waits.
    /// </summary>
    public Func<HttpRequestMessage, HttpResponseMessage, Task?>? HoldMadeAnswer { get; set; }

    /// <summary>The paths of the requests whose senders stopped them while their answers were held (<see cref="HoldAnswer"/>).</summary>
    public ConcurrentQueue<string> StoppedWhileHeld { get; } = new();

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
        // Block storage consumes the binary body. Only request recording needs a text copy of it.
        var record = RecordRequests;
        var needsText = record || request.RequestUri!.Host != FakeDrive.StorageHost;
        var body = request.Content is not null && needsText ? Encoding.UTF8.GetString(bytes) : null;
        if (record)
        {
            Requests.Enqueue(new Request(
                request.Method,
                request.RequestUri!,
                Header(request, "x-pm-appversion"),
                Header(request, "User-Agent"),
                request.Headers.Authorization?.ToString(),
                Header(request, "x-pm-uid"),
                body)
            {
                Headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                    .ToDictionary(
                        header => header.Key,
                        header => string.Join(header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ? " " : ", ", header.Value),
                        StringComparer.OrdinalIgnoreCase),
            });
        }

        var path = request.RequestUri!.AbsolutePath;
        var route = (request.Method.Method, path);

        var delay = (path.StartsWith("/drive/", StringComparison.Ordinal) ? Delay : TimeSpan.Zero) + (DelayFor?.Invoke(path) ?? TimeSpan.Zero);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

                if (FailWith?.Invoke(request) is { } failure)
        {
            throw failure;
        }

        if (AnswerWith?.Invoke(request) is { } own)
        {
            // As a real handler does (and the usual answers below): without it, Refit's error for a failed answer ran
            // into a null reference, and the engine took a failed request for its own state broken (Status Failed).
            own.RequestMessage ??= request;

            return own;
        }

        HttpResponseMessage response;
        lock (_lock)
        {
            response = route switch
            {
                ("GET", "/auth/v4/sessions/forks") => NewFork(),
                ("GET", "/auth/v4/sessions/forks/selector-1") => Fork(),
                ("POST", "/auth/v4/refresh") => Refresh(body),
                ("DELETE", "/auth/v4") => LogOut(request),
                ("GET", "/auth/v4/scopes") => Authenticated(request, () => new JsonObject { ["Code"] = 1000, ["Scopes"] = Scopes() }),
                ("GET", "/core/v4/users") => Authenticated(request, User),
                ("GET", "/core/v4/addresses") => Authenticated(request, Addresses),
                ("GET", "/drive/volumes") => Authenticated(request, Volumes),
                ("POST", "/drive/volumes") => CreateVolume(request, body, bytes),
                ("GET", "/drive/volumes/volume-1/events/latest") => Authenticated(request, () => new JsonObject { ["Code"] = 1000, ["EventID"] = $"event-{FeedHead}" }),
                ("GET", var feed) when feed.StartsWith("/drive/volumes/volume-1/events/", StringComparison.Ordinal) =>
                    Authenticated(request, () => Changes(feed["/drive/volumes/volume-1/events/".Length..])),
                ("GET", "/core/v4/keys/all") => PublicKeys(request),
                ("GET", "/core/v4/auth/modulus") => Authenticated(request, () => new JsonObject { ["Code"] = 1000, ["Modulus"] = SignedModulus, ["ModulusID"] = ModulusId }),
                (_, var visitor) when visitor.StartsWith("/drive/urls/", StringComparison.Ordinal) || visitor.StartsWith("/drive/unauth/", StringComparison.Ordinal) =>
                    Drive.VisitorAnswer(request.Method.Method, request.RequestUri!, body, Header(request, "x-pm-uid"), request.Headers.Authorization?.ToString(), bytes, request.Content?.Headers.ContentType?.ToString(), Header(request, "pm-storage-token")) ?? NotHere(request),
                _ => DriveAnswer(request, body, bytes) ?? NotHere(request),
            };
        }

        // As a real handler does; Refit reads it when it makes an error.
        response.RequestMessage = request;
        if ((HoldAnswer?.Invoke(request) ?? HoldMadeAnswer?.Invoke(request, response)) is { } held)
        {
            try
            {
                await held.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                StoppedWhileHeld.Enqueue(path);
                throw;
            }
        }

        if (response.IsSuccessStatusCode && response.Content is { } whole && SentSlowlyFor?.Invoke(path) is { } over)
        {
            var slow = new StreamContent(new SlowBody(await whole.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false), over));
            foreach (var header in whole.Headers)
            {
                slow.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content = slow;
        }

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

    /// <summary>Further addresses of the account (an alias, a second address), as Proton lists addresses.</summary>
    public List<JsonObject> OtherAddresses { get; } = [];

    /// <summary>
    /// Another address of the user's own, with a key of its own made as Proton's apps make one (its passphrase encrypted
    /// to the user key and signed with it). Returns that key, unlocked: what only the user's apps hold.
    /// </summary>
    public PgpPrivateKey AddOtherAddress(string id, string email)
    {
        var key = PgpPrivateKey.Generate("address", email, KeyGenerationAlgorithm.Default, timeProviderOverride: TimeProvider.System);
        using var userKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(_userKey), Encoding.UTF8.GetBytes(KeyPassword), PgpEncoding.AsciiArmor);
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var locked = key.Lock(Encoding.UTF8.GetBytes(passphrase));
        OtherAddresses.Add(new JsonObject
        {
            ["ID"] = id,
            ["Email"] = email,
            ["Status"] = 1,
            ["Order"] = OtherAddresses.Count + 2,
            ["Keys"] = new JsonArray(new JsonObject
            {
                ["ID"] = id + "-key",
                ["Version"] = 3,
                ["Primary"] = 1,
                ["Active"] = 1,
                ["Flags"] = 3,
                ["PrivateKey"] = Encoding.ASCII.GetString(locked.ToBytes(PgpEncoding.AsciiArmor)),
                ["Token"] = Encoding.ASCII.GetString(PgpEncrypter.EncryptAndSign(Encoding.UTF8.GetBytes(passphrase), userKey.ToPublic(), new PgpPrivateKeyRing([userKey]), PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System)),
                ["Signature"] = Encoding.ASCII.GetString(userKey.Sign(Encoding.UTF8.GetBytes(passphrase), PgpEncoding.AsciiArmor, SigningOutputType.SignatureOnly, timeProviderOverride: TimeProvider.System)),
            }),
        });

        return key;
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

    /// <summary>A clock a day behind, for keys that are to be older than what is signed with them.</summary>
    internal sealed class DayAgo : TimeProvider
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
            ["UserID"] = AnswersAsUser,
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

    private HttpResponseMessage LogOut(HttpRequestMessage request)
    {
        // Refused, as every request is, with an access token that is not valid (any more).
        if (SessionRevoked || AccessTokenExpired || request.Headers.Authorization?.ToString() != $"Bearer {AccessToken}")
        {
            return Error(HttpStatusCode.Unauthorized, 401, "Invalid access token");
        }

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

    /// <summary>How much of the account's storage the server says is used.</summary>
    public long UsedSpace { get; set; } = 1234;

    /// <summary>What it says first, answer by answer, before it says <see cref="UsedSpace"/>: a figure that lags behind what was done.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<long> UsedSpaceFirst { get; } = new();

    private JsonNode User() => new JsonObject
    {
        ["Code"] = 1000,
        ["User"] = new JsonObject
        {
            ["ID"] = AnswersAsUser,
            ["Name"] = "dadrive-test",
            ["Email"] = AnswersAsUser == UserId ? Email : $"{AnswersAsUser}@proton.invalid",
            ["Type"] = 1,
            ["UsedSpace"] = UsedSpaceFirst.TryDequeue(out var lagging) ? lagging : UsedSpace,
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
        ["Addresses"] = new JsonArray([new JsonObject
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
        }, .. OtherAddresses.Select(a => (JsonNode)a.DeepClone())]),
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

    /// <summary>The armored keys in a text that may hold several, one after another.</summary>
    private static IEnumerable<string> ArmoredKeys(string text)
    {
        const string End = "-----END PGP PUBLIC KEY BLOCK-----";
        foreach (var part in text.Split(End, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return part + "\n" + End + "\n";
        }
    }

    /// <summary>
    /// Public keys for an address: the account's own, or "no such address" (Proton's 33102). <see cref="KeysDirectory"/>
    /// may give several armored keys in one text: each is listed.
    /// </summary>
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
            ["Address"] = new JsonObject { ["Keys"] = new JsonArray([.. ArmoredKeys(key ?? AddressPublicKey).Select(k => (JsonNode)new JsonObject { ["Flags"] = 3, ["PublicKey"] = k })]) },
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

/// <summary>A body that arrives over a given time, a twentieth at a time: a slow line.</summary>
internal sealed class SlowBody(byte[] content, TimeSpan over) : Stream
{
    private readonly int _piece = Math.Max(1, content.Length / 20);
    private int _sent;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => content.Length;

    public override long Position
    {
        get => _sent;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_sent >= content.Length)
        {
            return 0;
        }

        await Task.Delay(over / 20, cancellationToken).ConfigureAwait(false);
        var count = Math.Min(Math.Min(_piece, buffer.Length), content.Length - _sent);
        content.AsMemory(_sent, count).CopyTo(buffer);
        _sent += count;

        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

