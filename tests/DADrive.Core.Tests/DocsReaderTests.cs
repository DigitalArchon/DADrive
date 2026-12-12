// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using System.Text;
using DADrive.Core.Docs;

namespace DADrive.Core.Tests;

/// <summary>
/// Reading Proton Docs: the reader library (src/dadrive-docs) and the Markdown written from what it reads, against
/// documents written by Proton's editor libraries (DocsFixtures, made by tests/tools/docs-fixtures) and the Markdown
/// Proton's own export makes of them.
/// </summary>
public sealed class DocsReaderTests
{
    internal static byte[] Fixture(string name)
    {
        using var stream = typeof(DocsReaderTests).Assembly.GetManifestResourceStream($"docs/{name}")
            ?? throw new InvalidOperationException($"No fixture {name}");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(123)]
    [InlineData(16 * 1024)]
    [InlineData(16 * 1024 + 1)]
    [InlineData(33000)]
    public async Task The_reader_returns_only_the_tree_and_refuses_the_first_byte_beyond_the_limit(int length)
    {
        var bytes = new byte[length + 1];
        new Random(73).NextBytes(bytes);
        var ct = TestContext.Current.CancellationToken;
        using var fits = new MemoryStream(bytes, 0, length);
        var tree = await DocsNative.ReadWithinAsync(fits, length, ct);
        Assert.True(tree.Span.SequenceEqual(bytes.AsSpan(0, length)));
        using var shorter = new MemoryStream(bytes, 0, length);
        Assert.True((await DocsNative.ReadWithinAsync(shorter, length + 400, ct)).Span.SequenceEqual(tree.Span));
        using var tooLong = new MemoryStream(bytes);
        var refused = await Assert.ThrowsAsync<DocsReadException>(() => DocsNative.ReadWithinAsync(tooLong, length, ct));
        Assert.Equal(DocsReadFailure.TooLarge, refused.Failure);
    }

    [Theory]
    [InlineData("rich")]
    [InlineData("concurrent")]
    public void A_document_reads_as_Protons_own_export_writes_it(string name)
    {
        var tree = DocsNative.Tree(Fixture($"{name}.updates"));

        Assert.Equal(Encoding.UTF8.GetString(Fixture($"{name}.md")), DocsMarkdown.Write(tree));
    }

    [Fact]
    public void An_update_opens_only_with_its_own_key_and_context()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var sealedUpdate = DocsNative.Seal(key, "hello"u8, "docs.rts.1.a@b.c.17", new byte[32], new byte[16]);

        Assert.Equal("hello"u8.ToArray(), DocsNative.Open(key, sealedUpdate, "docs.rts.1.a@b.c.17"));

        // Another author or time in its context: refused, so the server cannot move an update to someone else.
        Assert.Equal(DocsReadFailure.NotAuthentic, Assert.Throws<DocsReadException>(() => DocsNative.Open(key, sealedUpdate, "docs.rts.1.x@b.c.17")).Failure);
        Assert.Equal(DocsReadFailure.NotAuthentic, Assert.Throws<DocsReadException>(() => DocsNative.Open(key, sealedUpdate, "docs.rts.1.a@b.c.18")).Failure);

        // Another key, or a byte changed.
        var other = (byte[])key.Clone();
        other[0] ^= 1;
        Assert.Equal(DocsReadFailure.NotAuthentic, Assert.Throws<DocsReadException>(() => DocsNative.Open(other, sealedUpdate, "docs.rts.1.a@b.c.17")).Failure);
        var changed = (byte[])sealedUpdate.Clone();
        changed[^1] ^= 1;
        Assert.Equal(DocsReadFailure.NotAuthentic, Assert.Throws<DocsReadException>(() => DocsNative.Open(key, changed, "docs.rts.1.a@b.c.17")).Failure);

        // A key that is not one.
        Assert.Equal(DocsReadFailure.BadInput, Assert.Throws<DocsReadException>(() => DocsNative.Open(key[..16], sealedUpdate, "docs.rts.1.a@b.c.17")).Failure);
    }

    /// <summary>An update holding one value: lists nested <paramref name="depth"/> deep around a null.</summary>
    private static byte[] NestedLists(int depth) =>
        [1, 1, 1, 0, 8, 1, 4, .. "root"u8, 1, .. Enumerable.Repeat<byte[]>([117, 1], depth).SelectMany(pair => pair), 126, 0];

    /// <summary>
    /// yrs reads a value nested in a value as deep as it is written, and one nested deep enough runs out the stack of
    /// the process that reads it, which no code can catch. That process is the reader's own, not DA Drive's: the
    /// document is refused, and the next one is read. (It was read inside the service, which it ended. Review of
    /// 12 December, finding 6.)
    /// </summary>
    [Fact]
    public async Task A_document_made_to_end_the_reader_is_refused_and_the_next_is_read()
    {
        var deep = DocsNative.Frame([NestedLists(200_000)]);
        var refused = await Assert.ThrowsAsync<DocsReadException>(() => DocsNative.TreeAsync(deep, TestContext.Current.CancellationToken));
        Assert.Equal(DocsReadFailure.TooLarge, refused.Failure);

        // More values than it may hold in memory: its own limit ends it.
        byte[] many = [1, 1, 1, 0, 8, 1, 4, .. "root"u8, 1, 117, 0x80, 0x87, 0xa7, 0x0e, .. new byte[30_000_000].Select(_ => (byte)126), 0];
        refused = await Assert.ThrowsAsync<DocsReadException>(() => DocsNative.TreeAsync(DocsNative.Frame([many, many, many]), TestContext.Current.CancellationToken));
        Assert.Equal(DocsReadFailure.TooLarge, refused.Failure);

        Assert.Equal(Encoding.UTF8.GetString(Fixture("rich.md")), DocsMarkdown.Write(await DocsNative.TreeAsync(Fixture("rich.updates"), TestContext.Current.CancellationToken), out _));
    }

    /// <summary>
    /// A reader that does not answer is ended at its limit, one that answers without end is ended when it has said
    /// more than a tree may be, and one that is not there is said to have failed: none is waited for.
    /// </summary>
    [Fact]
    public async Task A_reader_that_does_not_answer_is_ended_and_one_that_is_missing_is_said()
    {
        using var folder = new DADrive.Sync.Linux.Tests.TestFolder();
        var silent = folder.Combine("silent");
        await File.WriteAllTextAsync(silent, "#!/bin/sh\nsleep 600\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(silent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();

        var stuck = await Assert.ThrowsAsync<DocsReadException>(() => DocsNative.TreeAsync(new byte[] { 0, 0, 0, 0 }, TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(500), silent));
        Assert.Equal(DocsReadFailure.TooLarge, stuck.Failure);

        var endless = await Assert.ThrowsAsync<DocsReadException>(() => DocsNative.TreeAsync(Array.Empty<byte>(), TestContext.Current.CancellationToken, TimeSpan.FromSeconds(60), "/usr/bin/yes"));
        Assert.Equal(DocsReadFailure.TooLarge, endless.Failure);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(30));

        var missing = await Assert.ThrowsAsync<DocsReadException>(() => DocsNative.TreeAsync(Array.Empty<byte>(), TestContext.Current.CancellationToken, null, "/nonexistent/dadrive-docs-reader"));
        Assert.Equal(DocsReadFailure.Failed, missing.Failure);
    }

    [Fact]
    public void What_is_not_a_document_is_refused_not_a_crash()
    {
        Assert.Equal(DocsReadFailure.Unreadable, Assert.Throws<DocsReadException>(() => DocsNative.Tree(DocsNative.Frame([[0xff, 0xff, 0xff]]))).Failure);
        Assert.Equal(DocsReadFailure.BadInput, Assert.Throws<DocsReadException>(() => DocsNative.Tree([0, 0, 0, 9, 1])).Failure);
        Assert.Equal("", DocsMarkdown.Write(DocsNative.Tree([])));
    }

    [Fact]
    public void A_commit_is_read_with_its_updates_in_pieces_put_together()
    {
        var whole = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        byte[] Piece(byte index, byte total, byte[] content) => [.. "update-chunk-header"u8, 0, 7, total, index, .. content];
        var commit = Protobuf.Commit(
            Protobuf.Update([1, 2, 3], 1, 10, "a@example.com"),
            Protobuf.Update(Piece(1, 2, whole[50..]), 1, 11, "b@example.com"),
            Protobuf.Update(Piece(0, 2, whole[..50]), 1, 12, "b@example.com"),
            Protobuf.Update([4], 1, 13, ""));

        var updates = DocsCommit.Updates(commit);

        Assert.Equal(3, updates.Count);
        Assert.Equal("docs.rts.1.a@example.com.10", updates[0].Context);
        Assert.Equal(whole, updates[1].Encrypted);
        Assert.Equal("docs.rts.1.b@example.com.12", updates[1].Context);
        Assert.Equal("docs.rts.1.anonymous.13", updates[2].Context);
    }

    [Fact]
    public void A_commit_whose_pieces_do_not_add_up_is_refused()
    {
        byte[] Piece(byte index, byte total, byte[] content) => [.. "update-chunk-header"u8, 0, 7, total, index, .. content];

        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates(Protobuf.Commit(Protobuf.Update(Piece(0, 2, [1]), 1, 1, "a@b.c"))));
        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates(Protobuf.Commit(
            Protobuf.Update(Piece(0, 2, [1]), 1, 1, "a@b.c"), Protobuf.Update(Piece(0, 2, [2]), 1, 1, "a@b.c"))));
        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates(Protobuf.Commit(Protobuf.Update(Piece(2, 2, [1]), 1, 1, "a@b.c"))));
        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates(Protobuf.Commit(
            Protobuf.Update(Piece(0, 2, [1]), 1, 1, "a@b.c"), Protobuf.Update(Piece(2, 3, [3]), 1, 1, "a@b.c"))));
        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates([0x0a, 0x05, 0x01]));
    }

    [Fact]
    public void A_protobuf_number_or_field_tag_that_overflows_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates([0x08, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02]));
        Assert.Throws<InvalidDataException>(() => DocsCommit.Updates([0x88, 0x80, 0x80, 0x80, 0x10, 0x00]));
        Assert.Empty(DocsCommit.Updates(Protobuf.Varint(2, ulong.MaxValue)));
    }

    private static byte[] Gzipped(byte[] content)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(content);
        }

        return packed.ToArray();
    }

    private static byte[] Framed(params byte[][] updates) =>
        [.. updates.SelectMany(update => (byte[])[(byte)(update.Length >> 24), (byte)(update.Length >> 16), (byte)(update.Length >> 8), (byte)update.Length, .. update])];

    [Fact]
    public void A_gzipped_update_is_unpacked_into_the_frame_and_one_too_large_refused()
    {
        var content = Fixture("concurrent.updates")[4..];
        var frame = new DocsFrame();
        frame.Add(Gzipped(content));
        frame.Add(content);
        frame.Add([]);
        Assert.Equal(Framed(content, content, []), frame.Framed.ToArray());
        Assert.Equal(3, frame.Count);

        // More than one update may be: refused, and the frame is as it was.
        using var bomb = new MemoryStream();
        using (var gzip = new GZipStream(bomb, CompressionLevel.Optimal, leaveOpen: true))
        {
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < 70; i++)
            {
                gzip.Write(zeros);
            }
        }

        Assert.Throws<InvalidDataException>(() => frame.Add(bomb.ToArray()));
        Assert.Throws<InvalidDataException>(() => frame.Add([0x1f, 0x8b, 1, 2, 3]));
        Assert.Equal(Framed(content, content, []), frame.Framed.ToArray());
        Assert.Equal(3, frame.Count);
    }

    /// <summary>
    /// Review of 12 December: each update was unpacked on its own, to 64 MiB at most, and all were kept and copied
    /// before the limit on all of them together was met. The frame is charged as each is added, and as one unpacks.
    /// </summary>
    [Fact]
    public void Updates_that_together_are_more_than_the_library_takes_are_refused_as_they_are_added_gzipped_or_not()
    {
        var update = new byte[300];
        System.Security.Cryptography.RandomNumberGenerator.Fill(update);

        // Room for three of them with their lengths (912 bytes), not for four.
        foreach (var packed in (bool[])[false, true])
        {
            var frame = new DocsFrame(most: 1000, mostEach: 400);
            for (var i = 0; i < 3; i++)
            {
                frame.Add(packed ? Gzipped(update) : update);
            }

            Assert.Equal(DocsReadFailure.TooLarge, Assert.Throws<DocsReadException>(() => frame.Add(packed ? Gzipped(update) : update)).Failure);
            Assert.Equal(Framed(update, update, update), frame.Framed.ToArray());

            // What still fits is still taken, to the last byte; then not even an empty one.
            frame.Add(packed ? Gzipped(update[..84]) : update[..84]);
            Assert.Equal(1000, frame.Framed.Length);
            Assert.Equal(DocsReadFailure.TooLarge, Assert.Throws<DocsReadException>(() => frame.Add([])).Failure);
        }

        // One update larger than one may be, with room in the whole: said as that.
        Assert.Throws<InvalidDataException>(() => new DocsFrame(most: 1000, mostEach: 200).Add(update));
        Assert.Throws<InvalidDataException>(() => new DocsFrame(most: 1000, mostEach: 200).Add(Gzipped(update)));

        // A frame that starts as large as the commit said it was holds the same.
        var sized = new DocsFrame(expected: 5000, most: 1000, mostEach: 400);
        sized.Add(Gzipped(update));
        Assert.Equal(Framed(update), sized.Framed.ToArray());
    }

    /// <summary>
    /// Review of 12 December: each run of text looked for itself among its paragraph's runs, twice. Thousands of runs
    /// in one paragraph are written as a few are.
    /// </summary>
    [Fact]
    public void A_paragraph_of_thousands_of_runs_is_written_with_each_runs_marks_closed_against_its_neighbours()
    {
        const int Runs = 3000;
        var json = new StringBuilder("{\"held\":2,\"root\":{\"a\":{},\"c\":[{\"k\":\"text\",\"a\":{\"__type\":\"paragraph\"},\"c\":[");
        for (var i = 0; i < Runs; i++)
        {
            json.Append(i > 0 ? "," : "").Append("{\"k\":\"map\",\"v\":{\"__type\":\"text\",\"__format\":").Append(i % 2 == 0 ? 1 : 2).Append("}},{\"k\":\"s\",\"v\":\"w \"}");
        }

        json.Append("]}]}}");

        var markdown = DocsMarkdown.Write(Encoding.UTF8.GetBytes(json.ToString()).AsMemory(), out var held);

        Assert.Equal(2, held);
        Assert.Equal(string.Concat(Enumerable.Range(0, Runs).Select(i => i % 2 == 0 ? "**w** " : "*w* ")).TrimEnd(), markdown.TrimEnd());
    }

    [Fact]
    public void Signed_content_is_read_field_by_field()
    {
        var opened = Protobuf.Bytes(1, [1, 2, 3]).Concat(Protobuf.Bytes(2, [9, 9])).Concat(Protobuf.Varint(7, 5)).ToArray();

        var signed = DocsCommit.SignedContent(opened);

        Assert.Equal([1, 2, 3], signed.Content);
        Assert.Equal([9, 9], signed.Signature);
    }

    [Fact]
    public void What_Protons_export_leaves_out_or_passes_through_is_written_as_it_does()
    {
        // A comment's mark and a suggestion are transparent; a picture held in the document is kept as one, and one at
        // an address on the web as a link to it (so that opening the exported file fetches nothing); a page break is a
        // line; an unknown block is its text.
        var tree = """
        {"root":{"k":"text","a":{},"c":[
          {"k":"text","a":{"__type":"paragraph"},"c":[
            {"k":"map","v":{"__type":"text","__format":0}},{"k":"s","v":"Before "},
            {"k":"text","a":{"__type":"comment-thread-mark","__ids":["t1"]},"c":[{"k":"map","v":{"__type":"text","__format":1}},{"k":"s","v":"marked"}]},
            {"k":"map","v":{"__type":"text","__format":0}},{"k":"s","v":" and "},
            {"k":"text","a":{"__type":"proton-node"},"c":[{"k":"map","v":{"__type":"text","__format":0}},{"k":"s","v":"suggested"}]}
          ]},
          {"k":"elem","n":"UNDEFINED","a":{"__type":"image","__src":"https://example.com/a.png","__altText":"A [picture]"},"c":[]},
          {"k":"elem","n":"UNDEFINED","a":{"__type":"image","__src":"https://example.com/b.png","__altText":""},"c":[]},
          {"k":"elem","n":"UNDEFINED","a":{"__type":"image","__src":"data:image/png;base64,iVBORw0KGgo=","__altText":"held here"},"c":[]},
          {"k":"elem","n":"UNDEFINED","a":{"__type":"image","__src":"blob:local","__altText":"gone"},"c":[]},
          {"k":"text","a":{"__type":"some-future-block"},"c":[{"k":"map","v":{"__type":"text","__format":0}},{"k":"s","v":"kept as text"}]}
        ]},"held":0,"roots":["root"]}
        """;

        Assert.Equal(
            "Before **marked** and suggested\n\n[Image: A &#91;picture&#93;](https://example.com/a.png)\n\n[Image](https://example.com/b.png)\n\n![held here](data:image/png;base64,iVBORw0KGgo=)\n\n\n\nkept as text",
            DocsMarkdown.Write(Encoding.UTF8.GetBytes(tree)));
    }

    /// <summary>Just enough protobuf writing to make commits as Proton's Docs service hands them out.</summary>
    internal static class Protobuf
    {
        public static byte[] Varint(int field, ulong value) => [.. Number((ulong)(field << 3)), .. Number(value)];

        public static byte[] Bytes(int field, byte[] value) => [.. Number((ulong)((field << 3) | 2)), .. Number((ulong)value.Length), .. value];

        public static byte[] Update(byte[] encrypted, int version, ulong timestamp, string author) =>
        [
            .. Bytes(1, encrypted),
            .. Varint(2, (ulong)version),
            .. Varint(3, timestamp),
            .. author.Length > 0 ? Bytes(4, Encoding.UTF8.GetBytes(author)) : [],
            .. Bytes(5, Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())),
        ];

        public static byte[] Commit(params byte[][] updates) =>
            [.. Bytes(1, [.. updates.SelectMany(update => Bytes(1, update))]), .. Varint(2, 1)];

        private static byte[] Number(ulong value)
        {
            var bytes = new List<byte>();
            do
            {
                var b = (byte)(value & 0x7f);
                value >>= 7;
                bytes.Add(value != 0 ? (byte)(b | 0x80) : b);
            }
            while (value != 0);

            return [.. bytes];
        }
    }
}
