// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// An answer longer than a line may be is not sent: the app drops its connection over such a line, and with it every
/// request it has out. Found by the second review of 10 December: a list whose length the Drive's server sets (a few
/// invitations with names of megabytes) cut the app off each time it was asked for.
/// </summary>
public sealed class IpcAnswerLengthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Large_lines_do_not_replace_the_small_receive_buffer_or_lose_the_next_message()
    {
        var large = new string('x', 5 * 1024 * 1024);
        var data = System.Text.Encoding.UTF8.GetBytes("one\n" + large + "\ntwo\nthree\n");
        using var stream = new MemoryStream(data);
        var reader = new LineReader(stream);
        var first = (await reader.ReadLineAsync(Ct))!.Value;
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(first, out var buffer));
        Assert.Equal("one", System.Text.Encoding.UTF8.GetString(first.Span));
        var payload = (await reader.ReadLineAsync(Ct))!.Value;
        Assert.Equal(large, System.Text.Encoding.UTF8.GetString(payload.Span));
        var next = (await reader.ReadLineAsync(Ct))!.Value;
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(next, out var current));
        Assert.Same(buffer.Array, current.Array);
        Assert.Equal("two", System.Text.Encoding.UTF8.GetString(next.Span));
        Assert.Equal("three", System.Text.Encoding.UTF8.GetString((await reader.ReadLineAsync(Ct))!.Value.Span));
        Assert.Null(await reader.ReadLineAsync(Ct));
    }

    [Fact]
    public async Task An_answer_longer_than_a_line_may_be_is_told_as_such_and_the_connection_stays()
    {
        var socket = Path.Combine(Path.GetTempPath(), "dad-" + Guid.NewGuid().ToString("N")[..10] + ".sock");

        // {"id":N,"result":"..."} with a one-digit N: what is around the text is 20 bytes, so this is the longest that fits.
        var fits = Protocol.MaxLineBytes - 20;
        await using var server = new IpcServer(
            socket,
            (method, _, _) => Task.FromResult<JsonNode?>(method switch
            {
                "too long" => JsonValue.Create(new string('n', fits + 1)),
                "longest" => JsonValue.Create(new string('n', fits)),
                _ => JsonValue.Create(method),
            }),
            NullLogger.Instance);
        server.Start();
        try
        {
            await using var client = await IpcClient.ConnectAsync(socket, TimeSpan.FromSeconds(5), Ct);
            var disconnected = false;
            client.Disconnected += (_, _) => disconnected = true;

            Assert.Equal(fits, (await client.CallAsync<string>("longest", cancellationToken: Ct))!.Length);
            var refused = await Assert.ThrowsAsync<ServiceException>(() => client.CallAsync<string>("too long", cancellationToken: Ct));
            Assert.Equal(Protocol.AnswerTooLongText, refused.Message);

            // Asked after it on the same connection, and answered: the connection is as good as before.
            Assert.Equal("quick", (await client.CallAsync<string>("quick", cancellationToken: Ct))!);
            Assert.True(client.IsConnected);
            Assert.False(disconnected);
        }
        finally
        {
            File.Delete(socket);
        }
    }
}
