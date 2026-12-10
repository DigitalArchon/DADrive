// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

/// <summary>
/// Notifications that open something in DA Drive when clicked. They are sent on a connection to the session bus kept
/// for as long as the app runs, on which the desktop says which notification was clicked: one sent on a connection
/// closed at once cannot be told of. As every call to the desktop, each is given a few seconds and never waits on the
/// window's thread. A window returned to the tray is a new process, and what it said before is not clicked through.
/// </summary>
/// <param name="address">The session bus's address; another in tests.</param>
internal sealed class ClickableNotices(Func<string?> address)
{
    internal static ClickableNotices Session { get; } = new(() => Address.Session);

    private const string Notifications = "org.freedesktop.Notifications";

    /// <summary>The most notifications whose click is remembered: the oldest is let go of first.</summary>
    private const int RememberedAtMost = 20;

    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly ConcurrentDictionary<uint, Action> _opens = new();
    private readonly ConcurrentQueue<uint> _sent = new();
    private Connection? _connection;
    private Task? _disconnected;

    /// <summary>
    /// Shows a passing notification that calls <paramref name="open"/> when it is clicked; nothing happens if the
    /// desktop has no notifications. The body is escaped where the desktop reads it as markup, as
    /// <see cref="SessionDesktop.NotifyAsync"/> does.
    /// </summary>
    internal async Task NotifyAsync(string summary, string body, Action open)
    {
        try
        {
            await Task.Run(async () =>
            {
                var connection = await ConnectionAsync().ConfigureAwait(false);
                var markup = await connection.CallMethodAsync(
                    SessionDesktop.CapabilitiesMessage(connection),
                    static (message, _) => message.GetBodyReader().ReadArrayOfString().Contains("body-markup", StringComparer.Ordinal)).ConfigureAwait(false);
                var id = await connection.CallMethodAsync(
                    SessionDesktop.NotifyMessage(connection, summary, markup ? SessionDesktop.EscapeMarkup(body) : body, "Open DA Drive"),
                    static (message, _) => message.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
                _opens[id] = open;
                _sent.Enqueue(id);
                while (_sent.Count > RememberedAtMost && _sent.TryDequeue(out var old))
                {
                    _opens.TryRemove(old, out _);
                }
            }).WaitAsync(SessionDesktop.CallLimit).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // No notifications here: nothing more can be done.
        }
    }

    /// <summary>The connection kept, or a new one if it has gone: told of every notification clicked (<c>ActionInvoked</c>).</summary>
    private async Task<Connection> ConnectionAsync()
    {
        if (!await _connecting.WaitAsync(SessionDesktop.CallLimit).ConfigureAwait(false))
        {
            throw new TimeoutException("The session bus did not answer");
        }

        try
        {
            if (_connection is { } kept && _disconnected is { IsCompleted: false })
            {
                return kept;
            }

            _connection?.Dispose();
            _connection = null;
            var connection = new Connection(address() ?? throw new InvalidOperationException("No session bus"));
            try
            {
                await connection.ConnectAsync().ConfigureAwait(false);
                await connection.AddMatchAsync(
                    new MatchRule { Type = MessageType.Signal, Sender = Notifications, Path = "/org/freedesktop/Notifications", Interface = Notifications, Member = "ActionInvoked" },
                    static (message, _) =>
                    {
                        var reader = message.GetBodyReader();

                        return (Id: reader.ReadUInt32(), Action: reader.ReadString());
                    },
                    (error, invoked, _, _) =>
                    {
                        // Only the notifications sent here: the signal goes to everyone, for every application's.
                        if (error is null && invoked.Action == "default" && _opens.TryRemove(invoked.Id, out var open))
                        {
                            open();
                        }
                    },
                    ObserverFlags.None,
                    emitOnCapturedContext: false).ConfigureAwait(false);
                _disconnected = connection.DisconnectedAsync();
                _connection = connection;

                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
        finally
        {
            _connecting.Release();
        }
    }
}
