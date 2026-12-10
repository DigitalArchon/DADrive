// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

/// <summary>
/// The app's notifications, and what clicking one opens in DA Drive. They are sent on a connection to the session bus
/// kept for as long as the app runs, on which the desktop says which notification was clicked: one sent on a connection
/// closed at once cannot be told of, and a desktop that ties a notification to its sender (GNOME Shell does, for an
/// application it knows) takes it away when the sender leaves the bus. As every call to the desktop, each step is given
/// a few seconds and never waits on the window's thread. A window returned to the tray is a new process, and what it
/// said before is not clicked through.
/// </summary>
/// <param name="address">The session bus's address; another in tests.</param>
internal sealed class ClickableNotices(Func<string?> address)
{
    internal static ClickableNotices Session { get; } = new(() => Address.Session);

    private const string Notifications = "org.freedesktop.Notifications";

    private const string NotificationsPath = "/org/freedesktop/Notifications";

    /// <summary>The most notifications whose click is remembered: the oldest is let go of first.</summary>
    private const int RememberedAtMost = 20;

    /// <summary>
    /// How long each step is given: connecting to the session bus, asking it to pass on what the desktop says of
    /// notifications, and each call to the desktop. The connecting had no limit of its own: one that never returned
    /// was given up by its notice, but went on holding the turn to connect, and every later notice of the app was
    /// dropped after waiting for that turn (second review of 10 December).
    /// </summary>
    internal TimeSpan StepLimit { get; init; } = SessionDesktop.CallLimit;

    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly ConcurrentDictionary<uint, Action> _opens = new();
    private readonly ConcurrentQueue<uint> _sent = new();
    private Connection? _connection;
    private Task? _disconnected;

    /// <summary>The notifications whose click is remembered now.</summary>
    internal int Remembered => _opens.Count;

    /// <summary>
    /// Shows a passing notification, which calls <paramref name="open"/> when it is clicked, if that is given. The body
    /// is shown as the text it is: where the desktop reads it as markup (most do), it is escaped, as it may hold what
    /// came from the Drive's server (a reason it gave, an address), which must never become a link, or an image
    /// fetched from somewhere.
    /// </summary>
    /// <returns>
    /// Whether the desktop took it (it gave the notification an ID). Not, if it has no notifications, or did not answer
    /// in time: nothing more can be done then, and whoever must know that it was not shown is told.
    /// </returns>
    internal async Task<bool> NotifyAsync(string summary, string body, Action? open = null)
    {
        try
        {
            return await Task.Run(async () =>
            {
                var connection = await ConnectionAsync().ConfigureAwait(false);
                var markup = await connection.CallMethodAsync(
                    SessionDesktop.CapabilitiesMessage(connection),
                    static (message, _) => message.GetBodyReader().ReadArrayOfString().Contains("body-markup", StringComparer.Ordinal)).WaitAsync(StepLimit).ConfigureAwait(false);
                var id = await connection.CallMethodAsync(
                    SessionDesktop.NotifyMessage(connection, summary, markup ? SessionDesktop.EscapeMarkup(body) : body, open is null ? null : "Open DA Drive"),
                    static (message, _) => message.GetBodyReader().ReadUInt32()).WaitAsync(StepLimit).ConfigureAwait(false);
                if (open is not null)
                {
                    _opens[id] = open;
                    _sent.Enqueue(id);
                    while (_sent.Count > RememberedAtMost && _sent.TryDequeue(out var old))
                    {
                        _opens.TryRemove(old, out _);
                    }
                }

                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // No notifications here, or no answer in time.
            return false;
        }
    }

    /// <summary>
    /// The connection kept, or a new one if it has gone: told of every notification clicked (<c>ActionInvoked</c>) and
    /// closed (<c>NotificationClosed</c>), and of the desktop's notification service changing hands. One that cannot be
    /// set up within its limits is let go of, and the next notice sets up another.
    /// </summary>
    private async Task<Connection> ConnectionAsync()
    {
        // Longer than whoever holds the turn can take: it is free again by then.
        if (!await _connecting.WaitAsync(StepLimit * 3).ConfigureAwait(false))
        {
            throw new TimeoutException("The session bus did not answer");
        }

        try
        {
            if (_connection is { } kept && _disconnected is { IsCompleted: false })
            {
                return kept;
            }

            // Whatever was remembered was said on a connection that is gone: its clicks can no longer be heard.
            _connection?.Dispose();
            _connection = null;
            Forget();
            var connection = new Connection(address() ?? throw new InvalidOperationException("No session bus"));
            try
            {
                await Limited(connection.ConnectAsync().AsTask()).ConfigureAwait(false);
                await Limited(Task.WhenAll(
                    WatchAsync(connection, "ActionInvoked", static reader => (Id: reader.ReadUInt32(), Action: reader.ReadString()), invoked =>
                    {
                        // Only the notifications sent here: the signal goes to everyone, for every application's.
                        if (invoked.Action == "default" && _opens.TryRemove(invoked.Id, out var open))
                        {
                            open();
                        }
                    }),

                    // Closed (it passed, or was dismissed): its ID is no longer this notification's, and the desktop
                    // may give it to another.
                    WatchAsync(connection, "NotificationClosed", static reader => reader.ReadUInt32(), closed => _opens.TryRemove(closed, out _)),
                    WatchOwnerAsync(connection))).ConfigureAwait(false);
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

    /// <summary>A step of setting the connection up, given <see cref="StepLimit"/>; what it comes to after that is not used.</summary>
    private async Task Limited(Task step)
    {
        _ = step.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await step.WaitAsync(StepLimit).ConfigureAwait(false);
    }

    /// <summary>Has the bus pass on one of the signals of the desktop's notifications.</summary>
    private static Task WatchAsync<T>(Connection connection, string signal, Func<Reader, T> read, Action<T> heard) =>
        connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Notifications, Path = NotificationsPath, Interface = Notifications, Member = signal },
            (message, state) => ((Func<Reader, T>)state!)(message.GetBodyReader()),
            (error, value, _, state) =>
            {
                if (error is null)
                {
                    ((Action<T>)state!)(value);
                }
            },
            ObserverFlags.None,
            readerState: read,
            handlerState: heard,
            emitOnCapturedContext: false).AsTask();

    /// <summary>
    /// Has the bus say when the desktop's notification service changes hands (it was restarted, or another took its
    /// place): the new one numbers its notifications from the start again, so an ID remembered here would soon be
    /// another application's notification, and a click on that one would open DA Drive (second review of 10 December).
    /// </summary>
    private Task WatchOwnerAsync(Connection connection) =>
        connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Path = "/org/freedesktop/DBus", Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Notifications },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadString();

                return (Old: reader.ReadString(), New: reader.ReadString());
            },
            (error, owner, _, _) =>
            {
                if (error is null && owner.Old != owner.New)
                {
                    Forget();
                }
            },
            ObserverFlags.None,
            emitOnCapturedContext: false).AsTask();

    /// <summary>Lets go of every notification remembered: none of them is clicked through any more.</summary>
    private void Forget()
    {
        _opens.Clear();
        _sent.Clear();
    }
}
