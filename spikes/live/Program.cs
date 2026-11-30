// SPDX-License-Identifier: GPL-3.0-or-later
//
// Feasibility probe: does the Linux build of Proton's Drive SDK work against the real
// service when it identifies itself honestly as a third-party app?
//
// What it does:
//   1. Signs in through Proton's own page in your browser. This program never sees the
//      account password, 2FA code or security key.
//   2. Lists the first entries of "My files" and reads the Drive event cursor. Read-only.
//   3. Only with --write-test: uploads one 5 MiB file of random bytes, downloads it again,
//      compares the bytes, then moves it to Proton's trash.
//   4. Signs the session out again.
//
// Nothing is saved to disk. Tokens and keys live in memory for the life of the process and
// are never printed. USE A THROWAWAY ACCOUNT.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Account;
using Proton.Drive.Sdk.Account.Authentication;
using Proton.Drive.Sdk.Account.Users;
using Proton.Drive.Sdk.Nodes;
using Proton.Sdk.Caching;
using Proton.Sdk.Configuration;
using Proton.Sdk.Telemetry;

const string AppVersion = "external-drive-dadrive@0.0.1-alpha";
const string AuthClientId = "external-drive";
const string UserAgent = "DADrive/0.0.1 (Linux)";
const int ListLimit = 20;
const int WriteTestSize = 5 * 1024 * 1024;

var apiBase = new Uri("https://drive-api.proton.me/");
var accountSite = new Uri("https://account.proton.me/");

var writeTest = args.Contains("--write-test");
var printUrl = args.Contains("--print-url");

using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(20));
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
var ct = cancellation.Token;

Console.WriteLine("DA Drive live probe");
Console.WriteLine("This is a third-party application not officially supported by Proton.");
Console.WriteLine($"Identifying as: {AppVersion}");
Console.WriteLine();

using var http = new HttpClient { BaseAddress = apiBase, Timeout = TimeSpan.FromSeconds(30) };
http.DefaultRequestHeaders.Add("x-pm-appversion", AppVersion);
http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

// ---- 1. Browser sign-in -------------------------------------------------------------

Step("Asking Proton for a sign-in code");
using var init = await GetJsonAsync(http, "auth/v4/sessions/forks", null, ct);
var selector = RequiredString(init.RootElement, "Selector");
var userCode = RequiredString(init.RootElement, "UserCode");

var forkKey = RandomNumberGenerator.GetBytes(32);
var payload = $"0:{userCode}:{Convert.ToBase64String(forkKey)}:{AuthClientId}";
var signInUrl = new Uri(accountSite, $"desktop/login?app=drive&pv=3#payload={Uri.EscapeDataString(payload)}").AbsoluteUri;

var opened = !printUrl && TryOpenInBrowser(signInUrl);
if (opened)
{
    Console.WriteLine("   A sign-in page should have opened in your browser. Sign in there with the TEST account.");
    Console.WriteLine("   (If nothing opened, run again with --print-url.)");
}
else
{
    Console.WriteLine("   Open this address in your browser and sign in with the TEST account.");
    Console.WriteLine("   Treat it like a password until you have signed in: do not paste it anywhere else.");
    Console.WriteLine($"   {signInUrl}");
}

Step("Waiting for you to finish signing in (up to 10 minutes)");
JsonDocument? fork = null;
var deadline = DateTime.UtcNow.AddMinutes(10);
await Task.Delay(TimeSpan.FromSeconds(5), ct);
while (fork is null)
{
    if (DateTime.UtcNow > deadline)
    {
        return Fail("Timed out waiting for the browser sign-in.");
    }

    using var response = await http.GetAsync($"auth/v4/sessions/forks/{Uri.EscapeDataString(selector)}", ct);
    if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        continue;
    }

    if (!response.IsSuccessStatusCode)
    {
        return Fail($"Sign-in status check failed: {await DescribeErrorAsync(response, ct)}");
    }

    fork = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
}

string uid, accessToken, refreshToken, keyPassword;
using (fork)
{
    uid = RequiredString(fork.RootElement, "UID");
    accessToken = RequiredString(fork.RootElement, "AccessToken");
    refreshToken = RequiredString(fork.RootElement, "RefreshToken");
    keyPassword = DecryptKeyPassword(forkKey, RequiredString(fork.RootElement, "Payload"));
}

CryptographicOperations.ZeroMemory(forkKey);
Ok("Signed in");

// ---- 2. Build the SDK clients -------------------------------------------------------

ProtonApiSession? session = null;
try
{
    Step("Reading the account");
    string userId, username;
    var userKeyIds = new List<string>();
    using (var user = await GetJsonAsync(http, "core/v4/users", (uid, accessToken), ct))
    {
        var u = user.RootElement.GetProperty("User");
        userId = RequiredString(u, "ID");
        username = u.TryGetProperty("Name", out var name) ? name.GetString() ?? string.Empty : string.Empty;
        foreach (var key in u.GetProperty("Keys").EnumerateArray())
        {
            userKeyIds.Add(RequiredString(key, "ID"));
        }
    }

    Ok($"Account has {userKeyIds.Count} user key(s)");

    session = ProtonApiSession.Resume(
        (SessionId)uid,
        username,
        (UserId)userId,
        accessToken,
        refreshToken,
        scopes: [],
        isWaitingForSecondFactorCode: false,
        PasswordMode.Single,
        accountBaseUrl: null,
        AppVersion,
        new ProtonClientOptions { UserAgent = UserAgent });

    var passphrase = Encoding.UTF8.GetBytes(keyPassword);
    foreach (var keyId in userKeyIds)
    {
        await session.SetAccountKeyPassphraseAsync(keyId, passphrase, ct);
    }

    await session.RefreshScopesAsync(ct);

    var httpFactory = session.CreateHttpClientFactory();
    var account = new ProtonAccountClient(
        httpFactory,
        session.ClientConfiguration.CacheRepository,
        session.SessionSecretCache,
        NullTelemetry.Instance);

    var drive = new ProtonDriveClient(
        httpFactory,
        account,
        new InMemoryCacheRepository(),
        AlwaysDisabledFeatureFlagProvider.Instance,
        NullTelemetry.Instance);

    // ---- 3. Read-only checks --------------------------------------------------------

    Step("Opening My files (this decrypts the account, share and root folder keys)");
    var root = await drive.GetMyFilesFolderAsync(ct);
    Ok("My files opened");

    Step($"Listing up to {ListLimit} entries");
    var listed = 0;
    var undecryptable = 0;
    await foreach (var node in drive.EnumerateNodesAsync(drive.EnumerateFolderChildrenNodeUidsAsync(root.Uid, ct), ct))
    {
        var kind = node is FolderNode ? "folder" : "file  ";
        if (node.Name.TryGetValueElseError(out var nodeName, out _))
        {
            Console.WriteLine($"     {kind}  {nodeName}");
        }
        else
        {
            undecryptable++;
            Console.WriteLine($"     {kind}  <name could not be decrypted>");
        }

        if (++listed >= ListLimit)
        {
            break;
        }
    }

    if (undecryptable > 0)
    {
        return Fail($"{undecryptable} of {listed} names could not be decrypted.");
    }

    Ok($"Listed {listed} entries, all names decrypted");

    Step("Reading the Drive event cursor");
    var eventCount = 0;
    await foreach (var driveEvent in drive.EnumerateEventsAsync(root.TreeEventScopeId, null, ct))
    {
        Console.WriteLine($"     {driveEvent.GetType().Name}");
        if (++eventCount >= 5)
        {
            break;
        }
    }

    Ok($"Event stream answered ({eventCount} entries)");

    // ---- 4. Optional write test -----------------------------------------------------

    if (!writeTest)
    {
        Console.WriteLine();
        Console.WriteLine("Read-only checks passed. Run again with --write-test to also upload, download,");
        Console.WriteLine("compare and trash one 5 MiB test file.");
        return 0;
    }

    var testName = $"dadrive-live-test-{DateTime.UtcNow:yyyyMMdd-HHmmss}.bin";
    var original = RandomNumberGenerator.GetBytes(WriteTestSize);
    var sha1 = SHA1.HashData(original);

    Step($"Uploading {testName} ({WriteTestSize / 1024 / 1024} MiB of random bytes)");
    Proton.Drive.Sdk.Nodes.Upload.UploadResult uploaded;
    using (var uploader = await drive.GetFileUploaderAsync(
               root.Uid,
               testName,
               "application/octet-stream",
               original.Length,
               new FileUploadMetadata { LastModificationTime = DateTimeOffset.UtcNow },
               overrideExistingDraftByOtherClient: false,
               ct))
    {
        using var source = new MemoryStream(original, writable: false);
        await using var upload = uploader.UploadFromStream(source, [], null, () => sha1, ct);
        uploaded = await upload.Completion;
    }

    Ok("Uploaded");

    try
    {
        Step("Downloading it again");
        using var target = new MemoryStream();
        bool verificationIssue;
        using (var downloader = await drive.GetFileDownloaderAsync(uploaded.RevisionUid, ct))
        {
            await using var download = downloader.DownloadToStream(target, (_, _) => { }, ct);
            await download.Completion;
            verificationIssue = download.GetIsDownloadCompleteWithVerificationIssue();
        }

        if (verificationIssue)
        {
            return Fail("The SDK reported a signature or manifest verification problem on download.");
        }

        if (!target.ToArray().AsSpan().SequenceEqual(original))
        {
            return Fail("Downloaded bytes differ from what was uploaded.");
        }

        Ok("Downloaded bytes are identical and the SDK verified them");
    }
    finally
    {
        Step("Moving the test file to Proton's trash");
        await foreach (var result in drive.TrashNodesAsync([uploaded.NodeUid], CancellationToken.None))
        {
            if (result.Result.TryGetError(out var error))
            {
                Console.WriteLine($"   !! Could not trash the test file: {error.GetType().Name}. Remove {testName} by hand.");
            }
            else
            {
                Ok("Test file is in the trash");
            }
        }
    }

    Console.WriteLine();
    Console.WriteLine("All checks passed.");
    return 0;
}
catch (OperationCanceledException)
{
    return Fail("Cancelled or timed out.");
}
catch (Exception e)
{
    // Type and message only: an exception could carry request details, never print more.
    return Fail($"{e.GetType().FullName}: {e.Message}");
}
finally
{
    if (session is not null)
    {
        try
        {
            await session.EndAsync();
            Console.WriteLine("   Signed out; the session has been ended on Proton's side.");
        }
        catch (Exception e)
        {
            Console.WriteLine($"   !! Could not end the session ({e.GetType().Name}). Remove it under account security settings.");
        }
    }
}

static void Step(string text) => Console.WriteLine($"-> {text}");

static void Ok(string text) => Console.WriteLine($"   ok: {text}");

static int Fail(string text)
{
    Console.WriteLine($"   FAILED: {text}");
    return 1;
}

static string RequiredString(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text
        ? text
        : throw new InvalidOperationException($"Proton's response has no '{name}' field");

static async Task<JsonDocument> GetJsonAsync(HttpClient http, string path, (string Uid, string AccessToken)? auth, CancellationToken ct)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, path);
    if (auth is { } credentials)
    {
        request.Headers.Add("x-pm-uid", credentials.Uid);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
    }

    using var response = await http.SendAsync(request, ct);
    if (!response.IsSuccessStatusCode)
    {
        throw new InvalidOperationException($"GET {path} failed: {await DescribeErrorAsync(response, ct)}");
    }

    return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
}

// Proton's error bodies look like {"Code": 1234, "Error": "text"}. Only those two fields are shown.
static async Task<string> DescribeErrorAsync(HttpResponseMessage response, CancellationToken ct)
{
    var description = $"HTTP {(int)response.StatusCode}";
    try
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (body.RootElement.TryGetProperty("Code", out var code))
        {
            description += $", Proton code {code}";
        }

        if (body.RootElement.TryGetProperty("Error", out var error))
        {
            description += $": {error.GetString()}";
        }
    }
    catch (JsonException)
    {
        // Not a JSON body; the status code is all there is to report.
    }

    return description;
}

// The browser encrypts the key password to the random key carried in the sign-in address:
// base64( nonce[12] | ciphertext | tag[16] ), AES-256-GCM, additional data "fork".
static string DecryptKeyPassword(byte[] key, string encodedPayload)
{
    const int NonceLength = 12;
    const int TagLength = 16;

    var blob = Convert.FromBase64String(encodedPayload);
    if (blob.Length < NonceLength + TagLength)
    {
        throw new InvalidOperationException("Sign-in payload is too short");
    }

    var nonce = blob.AsSpan(0, NonceLength);
    var tag = blob.AsSpan(blob.Length - TagLength);
    var ciphertext = blob.AsSpan(NonceLength, blob.Length - NonceLength - TagLength);
    var plaintext = new byte[ciphertext.Length];

    using var aes = new AesGcm(key, TagLength);
    aes.Decrypt(nonce, ciphertext, tag, plaintext, "fork"u8);

    using var json = JsonDocument.Parse(plaintext);
    return RequiredString(json.RootElement, "keyPassword");
}

static bool TryOpenInBrowser(string url)
{
    try
    {
        var start = new ProcessStartInfo("xdg-open") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(url);
        using var process = Process.Start(start);
        return process is not null && process.WaitForExit(TimeSpan.FromSeconds(10)) && process.ExitCode == 0;
    }
    catch (Exception)
    {
        return false;
    }
}
