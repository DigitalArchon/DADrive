// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>What the browser sign-in hands over: a session of DA Drive's own, and the key password to unlock the Drive.</summary>
internal sealed record ForkedSession(
    string SessionId,
    string AccessToken,
    string RefreshToken,
    IReadOnlyList<string> Scopes,
    string? UserId,
    string KeyPassword);

/// <summary>
/// Signing in through the browser, the way Proton's desktop apps do: DA Drive asks Proton for a sign-in code, the
/// user signs in on Proton's own page (password, second factor, CAPTCHA: all there, never in DA Drive), and the
/// signed-in browser session "forks" a new session for DA Drive. The key password comes along encrypted to a
/// random key that only ever travels in the page address's fragment, which browsers do not send to any server.
/// </summary>
internal static class ForkSignIn
{
    /// <summary>The kind of app the browser is told it is signing in.</summary>
    public const string ClientId = "external-drive";

    public static readonly Uri AccountSite = new("https://account.proton.me/");

    private const int NonceLength = 12;
    private const int TagLength = 16;

    /// <summary>How often Proton is asked whether the user has finished signing in.</summary>
    internal static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A fork that has been asked for, waiting for the user.</summary>
    /// <param name="Url">The sign-in page. Holds the key to the key password: treat it like a password.</param>
    public sealed record Pending(string Url, string Selector, byte[] Key);

    /// <param name="auth">Proton's "Auth" API client (https://…/auth/).</param>
    public static async Task<Pending> StartAsync(HttpClient auth, CancellationToken cancellationToken)
    {
        using var response = await auth.GetAsync("v4/sessions/forks", cancellationToken).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, "Proton did not give a sign-in code", cancellationToken).ConfigureAwait(false);

        using var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var selector = RequiredString(json.RootElement, "Selector");
        var userCode = RequiredString(json.RootElement, "UserCode");

        var key = RandomNumberGenerator.GetBytes(32);

        return new Pending(SignInUrl(userCode, key), selector, key);
    }

    /// <summary>Waits until the user has signed in on the page, then collects the new session.</summary>
    public static async Task<ForkedSession> WaitAsync(HttpClient auth, Pending pending, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);

                using var response = await auth.GetAsync($"v4/sessions/forks/{Uri.EscapeDataString(pending.Selector)}", cancellationToken).ConfigureAwait(false);

                // Not signed in yet.
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    continue;
                }

                await ThrowIfFailedAsync(response, "Proton refused the sign-in", cancellationToken).ConfigureAwait(false);

                using var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);

                return Read(json.RootElement, pending.Key);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pending.Key);
        }
    }

    internal static string SignInUrl(string userCode, byte[] key)
    {
        var payload = $"0:{userCode}:{Convert.ToBase64String(key)}:{ClientId}";

        return new Uri(AccountSite, $"desktop/login?app=drive&pv=3#payload={Uri.EscapeDataString(payload)}").AbsoluteUri;
    }

    internal static ForkedSession Read(JsonElement fork, byte[] key)
    {
        var scopes = fork.TryGetProperty("Scopes", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(s => s.GetString()).OfType<string>().ToList()
            : [];

        var payload = fork.TryGetProperty("Payload", out var p) ? p.GetString() : null;
        if (string.IsNullOrEmpty(payload))
        {
            throw new SignInException("The browser did not share the keys needed to read the Drive. Sign in again.");
        }

        return new ForkedSession(
            RequiredString(fork, "UID"),
            fork.TryGetProperty("AccessToken", out var access) ? access.GetString() ?? string.Empty : string.Empty,
            RequiredString(fork, "RefreshToken"),
            scopes,
            fork.TryGetProperty("UserID", out var user) ? user.GetString() : null,
            DecryptKeyPassword(key, payload));
    }

    /// <summary>base64( nonce[12] | ciphertext | tag[16] ), AES-256-GCM, additional data "fork"; inside, JSON with "keyPassword".</summary>
    internal static string DecryptKeyPassword(byte[] key, string encodedPayload)
    {
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(encodedPayload);
        }
        catch (FormatException)
        {
            throw new SignInException("The sign-in answer could not be read");
        }

        if (blob.Length < NonceLength + TagLength)
        {
            throw new SignInException("The sign-in answer could not be read");
        }

        var plaintext = new byte[blob.Length - NonceLength - TagLength];
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(
                blob.AsSpan(0, NonceLength),
                blob.AsSpan(NonceLength, plaintext.Length),
                blob.AsSpan(blob.Length - TagLength),
                plaintext,
                "fork"u8);

            using var json = JsonDocument.Parse(plaintext);

            return RequiredString(json.RootElement, "keyPassword");
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw new SignInException("The sign-in answer could not be decrypted");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        // Proton's own words are never shown: at the sign-in prompt above all, a server's "sign in again at ..." must not
        // reach the user. Its code is, as a number.
        int? code = null;
        try
        {
            using var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            code = json.RootElement.TryGetProperty("Code", out var c) && c.TryGetInt32(out var value) ? value : null;
        }
        catch (JsonException)
        {
            // No JSON body; the status code is all there is.
        }

        throw new SignInException($"{what} (Proton's answer: {code ?? (int)response.StatusCode})");
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text
            ? text
            : throw new SignInException($"The sign-in answer has no {name}");
}

/// <summary>Signing in failed, for a reason the user can be told.</summary>
public sealed class SignInException(string message) : Exception(message);
