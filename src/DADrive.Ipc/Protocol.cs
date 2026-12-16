// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DADrive.Ipc;

/// <summary>A request the service could not carry out, with a message meant for the user.</summary>
public sealed class ServiceException : Exception
{
    public ServiceException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// The wire format: one JSON object per line, in UTF-8.
/// <list type="bullet">
/// <item>request: <c>{"id":1,"method":"addFolder","params":{...}}</c></item>
/// <item>reply: <c>{"id":1,"result":...}</c> or <c>{"id":1,"error":"message for the user"}</c></item>
/// <item>event, from the service unasked: <c>{"event":"state","data":{...}}</c>; a connection that asked with
/// <c>{"id":1,"method":"watchItems"}</c> is sent <c>{"event":"items","data":{...}}</c> instead</item>
/// </list>
/// </summary>
public static class Protocol
{
    /// <summary>The longest line either end accepts. The state with a full activity list is well under this.</summary>
    public const int MaxLineBytes = 8 * 1024 * 1024;

    /// <summary>
    /// What the app is answered in place of an answer longer than <see cref="MaxLineBytes"/>: sent, such a line would
    /// have the app drop its connection to the service.
    /// </summary>
    public const string AnswerTooLongText = "There is more of it than the sync service can hand to the app at once.";

    /// <summary>Whether a line as <see cref="Encode"/> makes it (its line break included) is one the other end reads.</summary>
    public static bool Fits(byte[] line) => line.Length - 1 <= MaxLineBytes;

    public const string StateEvent = "state";

    /// <summary>
    /// What a file manager's extension is sent (<see cref="ItemsChangedInfo"/>), once it has asked for it with
    /// <see cref="WatchItems"/>. A connection that has is sent nothing else unasked: not the state the app is sent.
    /// </summary>
    public const string ItemsEvent = "items";

    /// <summary>The request, answered by the socket itself, with which a connection asks for <see cref="ItemsEvent"/> and no other events.</summary>
    public const string WatchItems = "watchItems";

    /// <summary>
    /// What a connection that asked for <see cref="WatchItems"/> (a file manager's extension, living in the file
    /// manager's process) may ask: where the sync folders are and how items stand, nothing that changes anything. It
    /// could make every request the app may, quit and sign-out included.
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedWhileWatchingItems = new HashSet<string>(StringComparer.Ordinal)
    {
        Methods.SyncRoots,
        Methods.ItemStates,
        Methods.Ping,
    };

    /// <summary>What a file manager's connection is answered when it asks for anything else.</summary>
    public const string NotForFileManagersText = "A file manager's connection may only ask how items stand.";

    /// <summary>
    /// A line from the app holding only this, with a request's ID: the app no longer waits for that request (its time
    /// limit passed, or the user cancelled), and the service is to give it up if it has not been carried out yet.
    /// </summary>
    public const string GivenUp = "givenUp";

    public static readonly JsonSerializerOptions Json = CreateOptions();

    public static byte[] Encode(JsonObject message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var line = new byte[bytes.Length + 1];
        bytes.CopyTo(line, 0);
        line[^1] = (byte)'\n';

        return line;
    }

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Json);

    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Json);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());

        return options;
    }
}

/// <summary>Reads lines from a stream, refusing any longer than <see cref="Protocol.MaxLineBytes"/>.</summary>
internal sealed class LineReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    /// <returns>The next line without its newline, or null at the end of the stream.</returns>
    /// <remarks>Consume the result before the next read. An ordinary message is a slice
    /// of the fixed buffer. A multi-megabyte reply never enlarges that buffer.</remarks>
    public async ValueTask<ReadOnlyMemory<byte>?> ReadLineAsync(CancellationToken cancellationToken)
    {
        MemoryStream? partial = null;

        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                if (_end == 0)
                {
                    return null;
                }
            }

            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            var take = (newline < 0 ? _end : newline) - _start;

            if ((partial?.Length ?? 0) + take > Protocol.MaxLineBytes)
            {
                throw new InvalidDataException("A message is longer than the protocol allows");
            }

            var piece = _buffer.AsMemory(_start, take);
            _start += take;
            if (newline >= 0)
            {
                _start++;
                if (partial is null) return piece;
                partial.Write(piece.Span);
                return partial.GetBuffer().AsMemory(0, (int)partial.Length);
            }

            partial ??= new MemoryStream(_buffer.Length);
            partial.Write(piece.Span);
        }
    }
}
