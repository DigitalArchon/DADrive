// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Diagnostics;
using DADrive.Ipc;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

internal static class BrowserPortal
{
    internal const string Command = "--open-browser-portal";
    private const string Portal = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    // A portal that has accepted the URL may now be waiting for the user to choose a browser.
    private static readonly TimeSpan BrowserChoiceLimit = TimeSpan.FromMinutes(2);

    // An exec starts with fresh memory. The helper has no URL in its arguments or environment.
    internal static Task<bool> TryOpenAsync(string url) => Task.Run(async () =>
    {
        using var timeout = new CancellationTokenSource(BrowserChoiceLimit + TimeSpan.FromSeconds(25));
        var host = Environment.ProcessPath!;
        var start = Path.GetFileName(host) == "dotnet"
            ? new ProcessStartInfo(host, [typeof(BrowserPortal).Assembly.Location, Command])
            : new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "dadrive"), [Command]);
        start.UseShellExecute = false;
        start.RedirectStandardInput = true;
        try
        {
            using var child = Process.Start(start)!;
            try
            {
                await child.StandardInput.WriteLineAsync(url.AsMemory(), timeout.Token).ConfigureAwait(false);
                child.StandardInput.Close();
                await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return child.ExitCode == 0;
            }
            finally
            {
                if (!child.HasExited) child.Kill();
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
    });

    internal static async Task<int> RunAsync()
    {
        try
        {
            if (!Console.IsInputRedirected || Address.Session is not { } address) return 1;
            using var connection = new Connection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(Limit).ConfigureAwait(false);

            // The portal checks /proc on the first request from a bus connection and caches that
            // identity. Ask for a desktop setting while this helper still contains no private data.
            try
            {
                await connection.CallMethodAsync(SettingsMessage(connection)).WaitAsync(Limit).ConfigureAwait(false);
            }
            catch (DBusException)
            {
                // Older portals may support OpenURI without a Settings backend.
            }
            if (!ProcessProtection.DisableCoreDumps()) return 1;
            var url = await Console.In.ReadLineAsync().WaitAsync(Limit).ConfigureAwait(false);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return 1;
            // Keep the connection alive until the portal has dispatched the request. Disconnecting
            // as soon as OpenURI returns its handle can cancel a browser launch that is still queued.
            const string token = "browser";
            var sender = connection.UniqueName![1..].Replace('.', '_');
            var response = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = await connection.AddMatchAsync(new MatchRule
            {
                Type = MessageType.Signal, Sender = Portal, Interface = "org.freedesktop.portal.Request",
                Member = "Response", Path = $"/org/freedesktop/portal/desktop/request/{sender}/{token}",
            }, static (message, _) => message.GetBodyReader().ReadUInt32(), (error, code, _, _) =>
            {
                if (error is null) response.TrySetResult(code);
                else response.TrySetException(error);
            }, ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(Limit).ConfigureAwait(false);
            await connection.CallMethodAsync(OpenUriMessage(connection, url!, token)).WaitAsync(Limit).ConfigureAwait(false);
            try
            {
                // A cancellation (1) is final. A portal failure (2) allows the document-opening fallback.
                return await response.Task.WaitAsync(BrowserChoiceLimit).ConfigureAwait(false) <= 1 ? 0 : 1;
            }
            catch (TimeoutException)
            {
                // The portal already accepted this request. A second launch could open the same page twice.
                return 0;
            }
        }
        catch (Exception)
        {
            // The sign-in window offers the link for manual opening. Never include it in diagnostics.
            return 1;
        }
    }

    private static MessageBuffer SettingsMessage(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, PortalPath, "org.freedesktop.portal.Settings", "ReadAll", "as");
        var namespaces = writer.WriteArrayStart(DBusType.String);
        writer.WriteString("org.freedesktop.appearance");
        writer.WriteArrayEnd(namespaces);
        return writer.CreateMessage();
    }

    private static MessageBuffer OpenUriMessage(Connection connection, string url, string token)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, PortalPath, "org.freedesktop.portal.OpenURI", "OpenURI", "ssa{sv}");
        writer.WriteString(string.Empty);
        writer.WriteString(url);
        var options = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("handle_token");
        writer.WriteVariantString(token);
        writer.WriteDictionaryEnd(options);
        return writer.CreateMessage();
    }
}
