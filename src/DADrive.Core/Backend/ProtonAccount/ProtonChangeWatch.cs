// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>What kind of change of Proton's this build cannot follow.</summary>
public enum ProtonChangeKind
{
    /// <summary>Items in a form of encryption this build does not know (Proton's announced change of its encryption model).</summary>
    NewEncryption,

    /// <summary>Proton asks for a newer Drive library than this build has (it may still take this one, for now).</summary>
    UpdateRequired,

    /// <summary>Proton says a client needs something this build does not have.</summary>
    NewRequirement,

    /// <summary>
    /// Proton refuses this version of the app (its answers 5002 and 5003): nothing goes through until it is updated.
    /// Proton's own engine stops every request on it too.
    /// </summary>
    AppRefused,
}

/// <summary>A change of Proton's this build cannot follow, as seen.</summary>
/// <param name="What">What was seen, in words for the user: never the server's own words.</param>
public sealed record ProtonChangeSignal(ProtonChangeKind Kind, string What, DateTime SeenUtc);

/// <summary>
/// Looks at Proton's answers for signs that Proton has changed something this build of DA Drive cannot follow, above
/// all the change of the Drive's encryption model that Proton announced for the end of 2026 or early 2027, after which
/// "old SDKs will not interoperate". What is looked for, from Proton's published code (studied 2026-12-05):
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>
/// An item whose key is not an armoured OpenPGP key: the new model's items carry their keys as plain binary, with no
/// passphrase (Proton's API schema, <c>CreateFolderCryptoV2Dto</c>). The Drive library this build is made with cannot
/// read such an item, and a listing that holds one fails whole.
/// </item>
/// <item>A folder with a "hybrid" key: one that holds items of both models (<c>HybridFolderKey</c>).</item>
/// <item>A field that names a crypto version other than the first.</item>
/// <item>
/// Proton's answers 5002 ("invalid app") and 5003 ("outdated app"), which Proton's own Windows app takes for "update
/// required" and stops on.
/// </item>
/// <item>
/// The headers Proton's command-line tool reads: <c>x-pm-drive-platform-requirements</c> with a <c>required</c>
/// library version above this build's, and <c>x-pm-drive-requirements</c> with a feature this build does not have.
/// </item>
/// </list>
/// <para>
/// None of this is sent today, as far as is known; nothing here changes a request or an answer. The first sign is
/// kept, unless a stronger one follows: Proton refusing this app outweighs every other sign (the user may sync on past
/// the others, never past a refusal). A refusal is let go of once Proton answers, as it does when it takes an app, a
/// request sent after it. Proton's library sends nothing more once it is refused, until it is started again (its own
/// Windows app stops on a refusal so, and tries again when started anew): in practice that request is one of the next
/// start's.
/// </para>
/// </remarks>
internal sealed class ProtonChangeWatch(TimeProvider? clock = null)
{
    /// <summary>The armour every OpenPGP key of the present model starts with (a private one, as items' keys are).</summary>
    private static readonly byte[] KeyArmour = "-----BEGIN PGP "u8.ToArray();

    /// <summary>The features of <c>x-pm-drive-requirements</c> this build has: only Proton's test bit, as their tool.</summary>
    private const long KnownFeatures = 1;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();

    /// <summary>Proton's refusal of this app, until a request sent after it is answered as Proton answers an app it takes.</summary>
    private ProtonChangeSignal? _refused;

    /// <summary>The first sign of any other kind.</summary>
    private ProtonChangeSignal? _other;

    /// <summary>How many requests have been sent; each is numbered by it as it goes.</summary>
    private long _sent;

    /// <summary>The number of the last request sent when the last refusal came; 0 when none came.</summary>
    private long _refusedAt;

    /// <summary>The number of the latest request answered as Proton answers an app it takes; 0 when none was.</summary>
    private long _taken;

    /// <summary>The version of Proton's Drive library this build is made with, as the library tells Proton.</summary>
    public static string LibraryVersion { get; } = VersionOf(typeof(Proton.Drive.Sdk.ProtonDriveClient).Assembly);

    /// <summary>The strongest sign seen and still standing, or null: a refusal of this app, else the first other sign.</summary>
    public ProtonChangeSignal? Seen
    {
        get
        {
            lock (_lock)
            {
                return _refused ?? _other;
            }
        }
    }

    /// <summary>
    /// Proton answered, as it answers an app it takes, a request sent after the last refusal this process saw (or after
    /// it started, when it saw none): evidence that it takes this app now.
    /// </summary>
    public bool TakesThisApp
    {
        get
        {
            lock (_lock)
            {
                return _taken > _refusedAt;
            }
        }
    }

    /// <summary>
    /// <see cref="Seen"/> or <see cref="TakesThisApp"/> changed: a stronger sign, a refusal let go of, or the first answer
    /// taking this app. Raised on whatever thread saw it.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>Whether a sign of <paramref name="kind"/> speaks more strongly than one of <paramref name="than"/>.</summary>
    public static bool Outweighs(ProtonChangeKind kind, ProtonChangeKind than) => Weight(kind) > Weight(than);

    private static int Weight(ProtonChangeKind kind) => kind == ProtonChangeKind.AppRefused ? 2 : 1;

    /// <summary>A request is being sent: its number, for <see cref="LookAt(ReadOnlySpan{byte}, long, bool)"/>.</summary>
    public long Sending() => Interlocked.Increment(ref _sent);

    /// <summary>For a sign of the test's own.</summary>
    internal void Report(ProtonChangeKind kind, string what)
    {
        var signal = new ProtonChangeSignal(kind, what, _clock.GetUtcNow().UtcDateTime);
        bool changed;
        lock (_lock)
        {
            var before = _refused ?? _other;
            if (kind == ProtonChangeKind.AppRefused)
            {
                // Every refusal moves the mark: only a request sent after the latest one shows that Proton takes this app.
                _refusedAt = Interlocked.Read(ref _sent);
                _refused ??= signal;
            }
            else
            {
                _other ??= signal;
            }

            changed = !ReferenceEquals(before, _refused ?? _other);
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The request numbered <paramref name="sent"/> was answered as Proton answers an app it takes.</summary>
    private void Taken(long sent)
    {
        bool changed;
        lock (_lock)
        {
            var before = _taken > _refusedAt;
            if (sent <= _taken)
            {
                return;
            }

            _taken = sent;
            if (_taken <= _refusedAt)
            {
                return;
            }

            changed = !before || _refused is not null;
            _refused = null;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Looks at an answer's headers.</summary>
    public void LookAt(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("x-pm-drive-platform-requirements", out var platform)
            && Fields(platform).TryGetValue("required", out var required)
            && IsBelow(LibraryVersion, required))
        {
            Report(ProtonChangeKind.UpdateRequired, $"Proton asks for version {Shown(required)} or newer of its Drive library; this build has {Shown(LibraryVersion)}");
        }

        if (headers.TryGetValues("x-pm-drive-requirements", out var features)
            && Fields(features).TryGetValue("drive", out var drive)
            && long.TryParse(drive, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var mask)
            && (mask & ~KnownFeatures) != 0)
        {
            Report(ProtonChangeKind.NewRequirement, $"Proton says a Drive client needs features this build does not have ({mask})");
        }
    }

    /// <summary>Looks at an answer's JSON body, of a request not numbered. A body that is not JSON is passed over.</summary>
    public void LookAt(ReadOnlySpan<byte> json) => LookAt(json, sent: 0, succeeded: false);

    /// <summary>
    /// Looks at an answer's JSON body. A body that is not JSON is passed over. An answer to a request numbered by
    /// <see cref="Sending"/> that <paramref name="succeeded"/> (its status) and says so in its code (Proton's 1000 and
    /// 1001) shows that Proton takes this app.
    /// </summary>
    public void LookAt(ReadOnlySpan<byte> json, long sent, bool succeeded)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, MaxDepth = 256 });
        string? property = null;
        var taken = false;
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        property = reader.GetString();
                        continue;

                    case JsonTokenType.Number when property == "Code" && reader.CurrentDepth == 1 && reader.TryGetInt32(out var code) && code is 5002 or 5003:
                        Report(ProtonChangeKind.AppRefused, $"Proton answered that this app must be updated (code {code})");
                        break;

                    case JsonTokenType.Number when property == "Code" && reader.CurrentDepth == 1 && reader.TryGetInt32(out var code) && code is 1000 or 1001:
                        taken = true;
                        break;

                    case JsonTokenType.String when property == "NodeKey" && !IsArmouredKey(ref reader):
                        Report(ProtonChangeKind.NewEncryption, "an item on the Drive has a key in a form this build does not know");
                        break;

                    case JsonTokenType.String or JsonTokenType.StartObject when property == "HybridFolderKey":
                        Report(ProtonChangeKind.NewEncryption, "a folder on the Drive holds items of Proton's new encryption");
                        break;

                    case JsonTokenType.Number when property is { } name && name.Contains("CryptoVersion", StringComparison.Ordinal) && reader.TryGetInt64(out var version) && version > 1:
                        Report(ProtonChangeKind.NewEncryption, $"an item on the Drive is of crypto version {version}");
                        break;

                    case JsonTokenType.String when property is { } name && name.Contains("CryptoVersion", StringComparison.Ordinal) && reader.GetString() is { Length: > 0 } text && text is not ("1" or "V1" or "v1"):
                        Report(ProtonChangeKind.NewEncryption, "an item on the Drive is of a new crypto version");
                        break;
                }

                property = null;
            }
        }
        catch (JsonException)
        {
            // Not JSON, or cut short: whoever reads it says so.
            return;
        }

        if (taken && succeeded && sent > 0)
        {
            Taken(sent);
        }
    }

    /// <summary>Whether a string value is an armoured OpenPGP key, or empty (no key given).</summary>
    private static bool IsArmouredKey(ref Utf8JsonReader reader)
    {
        if (reader.HasValueSequence || reader.ValueIsEscaped)
        {
            var text = reader.GetString();

            return string.IsNullOrEmpty(text) || text.StartsWith("-----BEGIN PGP ", StringComparison.Ordinal);
        }

        return reader.ValueSpan.Length == 0 || reader.ValueSpan.StartsWith(KeyArmour);
    }

    private static Dictionary<string, string> Fields(IEnumerable<string> values)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in string.Join(' ', values).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = token.Split('=');
            if (pair.Length == 2 && pair[0].Length > 0 && pair[1].Length > 0)
            {
                fields[pair[0].Trim()] = pair[1].Trim();
            }
        }

        return fields;
    }

    /// <summary>Whether a version is below another, by their first three numbers; false where either cannot be read.</summary>
    internal static bool IsBelow(string version, string minimum) =>
        Numbers(version) is { } have && Numbers(minimum) is { } need && Compare(have, need) < 0;

    private static int Compare(int[] a, int[] b)
    {
        for (var i = 0; i < 3; i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }

        return 0;
    }

    private static int[]? Numbers(string version)
    {
        // "dotnet@1.2.3+abc", "js@1.0.0-beta.1": the stack's name and anything after the numbers are left out.
        var at = version.LastIndexOf('@');
        var core = version[(at + 1)..].Split('+', '-')[0];
        var parts = core.Split('.');
        if (parts.Length is < 1 or > 3)
        {
            return null;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        return numbers;
    }

    /// <summary>A version as said to the user: digits and dots only, and short (it may come from the server).</summary>
    private static string Shown(string version)
    {
        var shown = new StringBuilder();
        foreach (var c in version)
        {
            if (shown.Length >= 20 || !(char.IsAsciiDigit(c) || c == '.'))
            {
                break;
            }

            shown.Append(c);
        }

        return shown.Length > 0 ? shown.ToString() : "?";
    }

    private static string VersionOf(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";
}

/// <summary>Shows every answer from Proton to the <see cref="ProtonChangeWatch"/>, as it is; changes nothing.</summary>
internal sealed class ProtonChangeHandler(ProtonChangeWatch watch) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var sent = watch.Sending();
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        watch.LookAt(response.Headers);

        // Proton's API answers in JSON; file blocks come as bytes and are not looked at. The body is read whole, as its
        // reader does anyway, and stays there for it.
        if (response.Content.Headers.ContentType?.MediaType is "application/json")
        {
            await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            watch.LookAt(body, sent, response.IsSuccessStatusCode);
        }

        return response;
    }
}
