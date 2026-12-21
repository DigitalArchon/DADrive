// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using DADrive.Core.Backend.ProtonAccount;

namespace DADrive.Core.Tests;

/// <summary>
/// A server whose certificate chain lacks a certificate is refused as it is (21 December 2026): nothing is fetched from
/// the address the certificate names for the missing one, or for its revocation, and nothing is sent. .NET on Linux
/// would otherwise download it, usually over plain HTTP, from a host of the certificate's choosing, before any check
/// of DA Drive's ran. Proton's own hosts send their whole chain.
/// </summary>
public sealed class CertificateDownloadTests : IDisposable
{
    private static readonly string[] NamedClients =
    [
        ApiClientConfigurator.AuthHttpClientName,
        ApiClientConfigurator.CoreHttpClientName,
        ApiClientConfigurator.DriveHttpClientName,
        ApiClientConfigurator.SdkHttpClientName,
    ];

    private readonly CancellationTokenSource _stop = new(TimeSpan.FromMinutes(2));
    private readonly TcpListener _downloads = new(IPAddress.Loopback, 0);
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);

    /// <summary>Every request the stand-in for the certificate's addresses was sent: its first line.</summary>
    private readonly ConcurrentQueue<string> _fetched = new();

    /// <summary>For each connection to the server, how many bytes came after the handshake, if it was made.</summary>
    private readonly ConcurrentQueue<int> _received = new();

    private CancellationToken Ct => _stop.Token;

    public void Dispose()
    {
        _stop.Cancel();
        _downloads.Stop();
        _server.Stop();
        _stop.Dispose();
    }

    [Fact]
    public async Task A_chain_missing_its_intermediate_is_refused_with_nothing_fetched_and_nothing_sent()
    {
        _downloads.Start();
        _server.Start();
        var standIn = $"http://127.0.0.1:{((IPEndPoint)_downloads.LocalEndpoint).Port}";
        using var leaf = Chain(standIn);
        _ = AnswerDownloadsAsync();
        _ = ServeAsync(leaf);

        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);
        var handlers = api.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        foreach (var name in NamedClients)
        {
            var primary = PrimaryHandler(handlers.CreateHandler(name));
            var policy = primary.SslOptions.CertificateChainPolicy!;
            Assert.True(policy.DisableCertificateDownloads, name);
            Assert.Equal(X509RevocationMode.NoCheck, policy.RevocationMode);
            Assert.Contains(policy.ApplicationPolicy.Cast<Oid>(), oid => oid.Value == ProtonApi.ServerAuthentication);

            primary.ConnectCallback = ToServerAsync;
            using var invoker = new HttpMessageInvoker(primary, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://drive-api.proton.me/core/v4/tests/ping");
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => invoker.SendAsync(request, Ct));
            Assert.IsType<AuthenticationException>(error.InnerException);
        }

        await WaitForAsync(() => _received.Count >= NamedClients.Length, "the server to see every connection end");
        Assert.All(_received, bytes => Assert.Equal(0, bytes));
        Assert.Empty(_fetched);

        // The same certificate, checked as .NET does by itself: the missing one is asked for. So the test would see it.
        using var plain = new SocketsHttpHandler { ConnectCallback = ToServerAsync };
        plain.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => false;
        using var unprotected = new HttpMessageInvoker(plain);
        using var again = new HttpRequestMessage(HttpMethod.Get, "https://drive-api.proton.me/core/v4/tests/ping");
        await Assert.ThrowsAsync<HttpRequestException>(() => unprotected.SendAsync(again, Ct));
        await WaitForAsync(() => !_fetched.IsEmpty, "the runtime's own check to ask for the missing certificate");
        Assert.Contains(_fetched, line => line.StartsWith("GET /intermediate.cer ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A root, an intermediate it signed, and a certificate for drive-api.proton.me the intermediate signed, which names
    /// the stand-in as where the intermediate, its revocation status (OCSP) and a revocation list are to be had. The
    /// server's certificate, with its key.
    /// </summary>
    private static X509Certificate2 Chain(string standIn)
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=DA Drive test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        using var root = rootRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));

        using var intermediateKey = RSA.Create(2048);
        var intermediateRequest = new CertificateRequest("CN=DA Drive test intermediate", intermediateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        intermediateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        intermediateRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(intermediateRequest.PublicKey, false));
        intermediateRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        using var intermediatePublic = intermediateRequest.Create(root, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(8));
        using var intermediate = intermediatePublic.CopyWithPrivateKey(intermediateKey);

        var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=drive-api.proton.me", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("drive-api.proton.me");
        leafRequest.CertificateExtensions.Add(names.Build());
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(ProtonApi.ServerAuthentication) }, false));
        leafRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(intermediate, true, false));
        leafRequest.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension([standIn + "/ocsp"], [standIn + "/intermediate.cer"]));
        leafRequest.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([standIn + "/intermediate.crl"]));
        using var leafPublic = leafRequest.Create(intermediate, now.AddHours(-1), now.AddHours(12), RandomNumberGenerator.GetBytes(8));

        return leafPublic.CopyWithPrivateKey(leafKey);
    }

    /// <summary>The stand-in for the certificate's addresses: notes each request and has nothing to give.</summary>
    private async Task AnswerDownloadsAsync()
    {
        try
        {
            while (true)
            {
                using var connection = await _downloads.AcceptTcpClientAsync(Ct);
                var stream = connection.GetStream();
                var head = new StringBuilder();
                var buffer = new byte[1024];
                while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal) && head.Length < 16_384)
                {
                    var read = await stream.ReadAsync(buffer, Ct);
                    if (read == 0)
                    {
                        break;
                    }

                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                _fetched.Enqueue(head.ToString().Split("\r\n")[0]);
                await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), Ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException)
        {
            // The test is over.
        }
    }

    /// <summary>The server: presents its certificate alone, without the intermediate, and counts what comes after.</summary>
    private async Task ServeAsync(X509Certificate2 certificate)
    {
        var context = SslStreamCertificateContext.Create(certificate, new X509Certificate2Collection(), offline: true);
        try
        {
            while (true)
            {
                var connection = await _server.AcceptTcpClientAsync(Ct);
                _ = Task.Run(async () =>
                {
                    using (connection)
                    {
                        await using var tls = new SslStream(connection.GetStream());
                        var received = 0;
                        try
                        {
                            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = context }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
                            var buffer = new byte[4096];
                            int read;
                            while ((read = await tls.ReadAsync(buffer, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct)) > 0)
                            {
                                received += read;
                            }
                        }
                        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
                        {
                            // The client refused the certificate.
                        }

                        _received.Enqueue(received);
                    }
                }, Ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    /// <summary>Every connection, whatever the address asked for, goes to the test's server.</summary>
    private async ValueTask<Stream> ToServerAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync((IPEndPoint)_server.LocalEndpoint, cancellationToken);

            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task WaitForAsync(Func<bool> condition, string what)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(60), "Timed out waiting for " + what);
            await Task.Delay(20, Ct);
        }
    }

    private static SocketsHttpHandler PrimaryHandler(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        return Assert.IsType<SocketsHttpHandler>(handler);
    }
}
