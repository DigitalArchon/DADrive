// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DADrive.Encryption;

namespace DADrive.Core.Tests;

/// <summary>
/// The formats of encrypted folders, against vectors from outside DA Drive: RFC 5297 and Project Wycheproof for
/// AES-SIV, and Google's Tink for names and content as a whole. What DA Drive writes must be, byte for byte, what
/// Tink writes for the same keys, so that a phone app can read it with Tink, and nothing altered may open.
/// </summary>
public sealed class EncryptionFormatTests
{
    private static readonly FolderKey Folder = EncryptionVectors.Folder;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AES_SIV_gives_what_RFC_5297_gives()
    {
        // A.1: one string of associated data.
        using (var siv = new AesSiv(Convert.FromHexString("fffefdfcfbfaf9f8f7f6f5f4f3f2f1f0f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff")))
        {
            var associated = Convert.FromHexString("101112131415161718191a1b1c1d1e1f2021222324252627");
            var plain = Convert.FromHexString("112233445566778899aabbccddee");
            var sealed_ = siv.Encrypt(plain, associated);

            Assert.Equal("85632d07c6e8f37f950acd320a2ecc9340c02b9690c4dc04daef7f6afe5c", Convert.ToHexStringLower(sealed_));
            Assert.True(siv.TryDecrypt(sealed_, associated, out var opened));
            Assert.Equal(plain, opened);
        }

        // A.2: two strings and a nonce, and a plaintext longer than a block.
        using (var siv = new AesSiv(Convert.FromHexString("7f7e7d7c7b7a79787776757473727170404142434445464748494a4b4c4d4e4f")))
        {
            byte[][] associated =
            [
                Convert.FromHexString("00112233445566778899aabbccddeeffdeaddadadeaddadaffeeddccbbaa99887766554433221100"),
                Convert.FromHexString("102030405060708090a0"),
                Convert.FromHexString("09f911029d74e35bd84156c5635688c0"),
            ];
            var plain = Convert.FromHexString("7468697320697320736f6d6520706c61696e7465787420746f20656e6372797074207573696e67205349562d414553");
            var sealed_ = siv.Encrypt(plain, associated);

            Assert.Equal(
                "7bdb6e3b432667eb06f4d14bff2fbd0fcb900f2fddbe404326601965c889bf17dba77ceb094fa663b7a3f748ba8af829ea64ad544a272e9c485b62a3fd5c0d",
                Convert.ToHexStringLower(sealed_));
            Assert.True(siv.TryDecrypt(sealed_, associated, out var opened));
            Assert.Equal(plain, opened);
        }
    }

    [Fact]
    public void AES_SIV_passes_every_Wycheproof_vector_for_each_key_size()
    {
        var vectors = EncryptionVectors.Load("vectors/wycheproof-aes_siv_cmac_test.json");
        var seen = new Dictionary<int, int>();
        var checkedInvalid = 0;
        foreach (var group in vectors.GetProperty("testGroups").EnumerateArray())
        {
            var keySize = group.GetProperty("keySize").GetInt32();
            foreach (var test in group.GetProperty("tests").EnumerateArray())
            {
                var id = test.GetProperty("tcId").GetInt32();
                var message = EncryptionVectors.Hex(test, "msg");
                var associated = EncryptionVectors.Hex(test, "aad");
                var expected = EncryptionVectors.Hex(test, "ct");
                using var siv = new AesSiv(EncryptionVectors.Hex(test, "key"));
                seen[keySize] = seen.GetValueOrDefault(keySize) + 1;

                if (test.GetProperty("result").GetString() == "valid")
                {
                    Assert.True(siv.Encrypt(message, associated).AsSpan().SequenceEqual(expected), $"vector {id}: not what it should encrypt to");
                    Assert.True(siv.TryDecrypt(expected, associated, out var opened), $"vector {id}: did not open");
                    Assert.Equal(message, opened);
                }
                else
                {
                    Assert.False(siv.TryDecrypt(expected, associated, out _), $"vector {id}: opened, and must not");
                    checkedInvalid++;
                }
            }
        }

        Assert.Equal([256, 384, 512], seen.Keys.Order());
        Assert.True(seen.Values.Sum() >= 400 && checkedInvalid >= 100, $"{seen.Values.Sum()} vectors, {checkedInvalid} of them to refuse");
    }

    [Fact]
    public void The_dense_form_reads_back_every_length_one_way_only()
    {
        var random = new Random(7);
        for (var length = 0; length <= 300; length++)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            var text = DenseText.Encode(bytes);

            Assert.Equal(DenseText.EncodedLength(length), text.Length);
            Assert.All(text, c => Assert.InRange(c, (char)0x4E00, (char)0x8DFF));
            Assert.True(DenseText.TryDecode(text, out var back));
            Assert.Equal(bytes, back);

            // Normalisation leaves it alone, in every form: a name stays what was written whatever handles it.
            Assert.Equal(text, text.Normalize(NormalizationForm.FormC));
            Assert.Equal(text, text.Normalize(NormalizationForm.FormD));
            Assert.Equal(text, text.Normalize(NormalizationForm.FormKC));
            Assert.Equal(text, text.Normalize(NormalizationForm.FormKD));
        }

        // The longest name (255 bytes, 271 once encrypted) fits Proton's 255 characters with room to spare.
        Assert.Equal(155, DenseText.EncodedLength(255 + AesSiv.IvSize));

        // Not what Encode gives: nothing, other characters, no closing bit, a character of padding more.
        var whole = DenseText.Encode([1, 2, 3, 4, 5, 6, 7]);
        Assert.False(DenseText.TryDecode(string.Empty, out _));
        Assert.False(DenseText.TryDecode("abc", out _));
        Assert.False(DenseText.TryDecode(whole[..^1] + "x", out _));
        Assert.False(DenseText.TryDecode(whole + (char)0x4E00, out _));
        Assert.False(DenseText.TryDecode(whole[..^1] + (char)0x4E00, out _));
        Assert.False(DenseText.TryDecode(whole + (char)0x8E00, out _));

        // Stray bits after the content: the same bytes must not have a second spelling. (Seven bytes end 2 bits into the
        // last character; the closing bit follows, then 11 zeros. A bit set among those zeros is another text.)
        Assert.Equal(0, (whole[^1] - 0x4E00) & 0x7ff);
        foreach (var stray in new[] { 1, 2, 4, 0x400 })
        {
            Assert.False(DenseText.TryDecode(whole[..^1] + (char)(0x4E00 + ((whole[^1] - 0x4E00) | stray)), out _), $"stray bit {stray}");
        }

        // Two contents never share a text: one byte more or less is another text.
        Assert.NotEqual(DenseText.Encode([0]), DenseText.Encode([0, 0]));
        Assert.NotEqual(DenseText.Encode([]), DenseText.Encode([0]));
    }

    [Fact]
    public void A_folders_header_opens_with_the_code_only_and_not_once_anything_in_it_is_changed()
    {
        var code = EncryptionVectors.Code;
        var header = EncryptionVectors.Hex(EncryptionVectors.Tink, "header");

        // Made outside DA Drive (plain AES-256-GCM under the key the code gives): it opens to the folder's key.
        Assert.Equal(FolderHeader.Size, header.Length);
        Assert.True(FolderHeader.IsHeader(header));
        var key = FolderHeader.Open(code, header, TestContext.Current.CancellationToken);
        Assert.True(key.Matches(Folder));
        Assert.Equal(EncryptionVectors.Hex(EncryptionVectors.Tink, "contentKey"), key.ContentKey);
        Assert.Equal(EncryptionVectors.Hex(EncryptionVectors.Tink, "namesKey"), key.NamesKey);

        // Another code opens nothing.
        Assert.Equal(FolderHeaderProblem.NotOpened, Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(DADriveCode.New(), header, TestContext.Current.CancellationToken)).Problem);

        // No byte can be changed: not the folder's ID, not the version, not the key.
        for (var i = 0; i < header.Length; i++)
        {
            var changed = (byte[])header.Clone();
            changed[i] ^= 0x01;
            var problem = Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(code, changed, TestContext.Current.CancellationToken)).Problem;
            Assert.Equal(i < 5 ? FolderHeaderProblem.NotAHeader : i == 5 ? FolderHeaderProblem.NewerVersion : FolderHeaderProblem.NotOpened, problem);
        }

        Assert.Equal(FolderHeaderProblem.NotAHeader, Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(code, header.AsSpan(0, 81), TestContext.Current.CancellationToken)).Problem);
        Assert.Equal(FolderHeaderProblem.NotAHeader, Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(code, [.. header, 0], TestContext.Current.CancellationToken)).Problem);
        Assert.Equal(FolderHeaderProblem.NotAHeader, Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(code, [], TestContext.Current.CancellationToken)).Problem);

        // A new folder: its header differs each time it is locked, and opens to the same key each time.
        var made = FolderKey.New();
        Assert.False(made.Matches(FolderKey.New()));
        var first = FolderHeader.Seal(code, made);
        var second = FolderHeader.Seal(code, made);
        Assert.NotEqual(first, second);
        Assert.True(FolderHeader.Open(code, first, TestContext.Current.CancellationToken).Matches(made));
        Assert.True(FolderHeader.Open(code, second, TestContext.Current.CancellationToken).Matches(made));
        Assert.DoesNotContain(Convert.ToHexString(made.Secret), Convert.ToHexString(first), StringComparison.Ordinal);

        // As text for a recovery sheet, and back; line breaks and spaces a sheet may add are no matter.
        var text = FolderHeader.ToText(first);
        Assert.Equal(110, text.Length);
        Assert.Equal(first, FolderHeader.FromText(text));
        Assert.Equal(first, FolderHeader.FromText($"  {text[..40]}\n{text[40..80]} \r\n{text[80..]}\n"));
        Assert.Null(FolderHeader.FromText(text[..^1]));
        Assert.Null(FolderHeader.FromText(text + "A"));
        Assert.Null(FolderHeader.FromText("not a header"));
        Assert.Null(FolderHeader.FromText(null));
        Assert.Null(FolderHeader.FromText(Base64Url.EncodeToString(new byte[FolderHeader.Size])));
    }

    [Fact]
    public void Every_encrypted_name_has_the_encrypted_form_and_ordinary_names_do_not()
    {
        using var names = new NameCipher(Folder);
        foreach (var vector in EncryptionVectors.Tink.GetProperty("names").EnumerateArray())
        {
            Assert.True(NameCipher.HasEncryptedForm(vector.GetProperty("encrypted").GetString()));
        }

        Assert.True(NameCipher.HasEncryptedForm(names.Encrypt(new string('n', 255))));

        // A dot, a space, a length base64 never has, stray bits, padding, or too short to hold the IV and a byte.
        var seventeen = Base64Url.EncodeToString(new byte[17]);
        foreach (var name in new[] { "Holiday photos", "notes.txt", "Projects", seventeen[..^1], seventeen + "=", Base64Url.EncodeToString(new byte[16]), string.Empty, null })
        {
            Assert.False(NameCipher.HasEncryptedForm(name), name);
        }

        Assert.True(NameCipher.HasEncryptedForm(seventeen));
    }

    [Fact]
    public void Names_encrypt_to_what_Tink_gives_in_the_one_form_their_length_has()
    {
        using var names = new NameCipher(Folder);
        var count = 0;
        foreach (var vector in EncryptionVectors.Tink.GetProperty("names").EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString()!;
            var expected = vector.GetProperty("encrypted").GetString()!;
            var bytes = vector.GetProperty("bytes").GetInt32();
            var encrypted = names.Encrypt(name);

            Assert.Equal(expected, encrypted);
            Assert.True(names.TryDecrypt(expected, out var back));
            Assert.Equal(name, back);

            // Proton's limit, in the units Proton counts; and nothing in the text that a name could not have.
            Assert.InRange(encrypted.Length, 1, 255);
            Assert.DoesNotContain('.', encrypted);
            Assert.DoesNotContain('/', encrypted);
            Assert.Equal(bytes > NameCipher.LongestInBase64Url, DenseText.IsDense(encrypted[0]));
            Assert.Equal(bytes > NameCipher.LongestInBase64Url ? DenseText.EncodedLength(bytes + 16) : Base64Url.GetEncodedLength(bytes + 16), encrypted.Length);
            count++;
        }

        Assert.True(count >= 15);

        // The form changes between 175 and 176 bytes, and the longest name a computer holds is 255.
        Assert.Equal(255, names.Encrypt(new string('n', 175)).Length);
        Assert.Equal(110, names.Encrypt(new string('n', 176)).Length);
        Assert.Equal(155, names.Encrypt(new string('n', 255)).Length);
        Assert.False(NameCipher.CanEncrypt(new string('n', 256)));
        Assert.False(NameCipher.CanEncrypt(new string('é', 128)));
        Assert.True(NameCipher.CanEncrypt(new string('é', 127)));
        Assert.Throws<ArgumentException>(() => names.Encrypt(new string('n', 256)));

        // Not names: nothing, the two a folder has of itself, a path, a NUL, half a character.
        foreach (var bad in new[] { string.Empty, ".", "..", "a/b", "a\0b", "broken \ud800 text" })
        {
            Assert.False(NameCipher.CanEncrypt(bad), bad);
            Assert.Throws<ArgumentException>(() => names.Encrypt(bad));
        }

        Assert.True(NameCipher.CanEncrypt("..."));
        Assert.True(NameCipher.CanEncrypt(".dadrive-encrypted"));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public void A_name_that_is_not_exactly_what_DA_Drive_wrote_for_this_folder_does_not_decrypt()
    {
        using var names = new NameCipher(Folder);
        using var other = new NameCipher(FolderKey.New());
        var shortName = names.Encrypt("report.pdf");
        var longName = names.Encrypt(new string('n', 200));

        // Another folder's key: the same name looks different there, and neither opens the other's.
        Assert.NotEqual(shortName, other.Encrypt("report.pdf"));
        Assert.False(other.TryDecrypt(shortName, out _));
        Assert.False(other.TryDecrypt(longName, out _));

        // The same name, the same text, every time (Proton's duplicate check and the engine's conflicts rely on it).
        Assert.Equal(shortName, names.Encrypt("report.pdf"));
        Assert.NotEqual(shortName, names.Encrypt("Report.pdf"));

        // Any character changed.
        for (var i = 0; i < shortName.Length; i++)
        {
            var changed = shortName[..i] + (shortName[i] == 'A' ? 'B' : 'A') + shortName[(i + 1)..];
            Assert.False(names.TryDecrypt(changed, out _), $"character {i} changed");
        }

        for (var i = 0; i < longName.Length; i += 7)
        {
            var changed = longName[..i] + (char)(longName[i] == 0x4E00 ? 0x4E01 : 0x4E00) + longName[(i + 1)..];
            Assert.False(names.TryDecrypt(changed, out _), $"character {i} changed");
        }

        // Plain names and other text someone could put there on the web.
        foreach (var plain in new[] { "report.pdf", "Documents", ".dadrive-encrypted", "kA3x0", string.Empty, "一二三", new string('A', 300) })
        {
            Assert.False(names.TryDecrypt(plain, out _), plain);
        }

        Assert.False(names.TryDecrypt(null, out _));

        // The same sealed bytes in another spelling: padded, with a space, with the other alphabet, with stray bits.
        Assert.False(names.TryDecrypt(shortName + "=", out _));
        Assert.False(names.TryDecrypt(shortName + " ", out _));
        Assert.False(names.TryDecrypt(" " + shortName, out _));
        var ownCharacters = Enumerable.Range(0, 1000).Select(i => names.Encrypt($"name {i}")).First(text => text.AsSpan().ContainsAny('-', '_'));
        Assert.False(names.TryDecrypt(ownCharacters.Replace('-', '+').Replace('_', '/'), out _));

        // And in the other form: a short name written densely, though its sealed bytes are right.
        var sealedShort = Base64Url.DecodeFromChars(shortName);
        Assert.False(names.TryDecrypt(DenseText.Encode(sealedShort), out _));

        // Nor with a stray bit after the sealed bytes: those would still check out, so the spelling itself is checked.
        Assert.Equal(0, (longName[^1] - 0x4E00) & 1);
        Assert.False(names.TryDecrypt(longName[..^1] + (char)(longName[^1] | 1), out _));

        // A long name cannot be written in base64url within 255 characters at all; the text for it is refused as a name.
        Assert.True(DenseText.TryDecode(longName, out var sealedLong));
        Assert.False(names.TryDecrypt(Base64Url.EncodeToString(sealedLong), out _));

        // Sealed with the right key, but not text, or not a name: only DA Drive seals, yet it is checked all the same.
        using var siv = new AesSiv(Folder.NamesKey);
        foreach (var bytes in new byte[][] { [0xff, 0xfe], [(byte)'a', (byte)'/', (byte)'b'], [(byte)'.', (byte)'.'], [(byte)'a', 0], [] })
        {
            Assert.False(names.TryDecrypt(Base64Url.EncodeToString(siv.Encrypt(bytes, Folder.NameAssociated)), out _));
        }

        // Bound to names: content's associated data, or none, does not open as a name.
        Assert.False(names.TryDecrypt(Base64Url.EncodeToString(siv.Encrypt("report.pdf"u8, Folder.ContentAssociated)), out _));
        Assert.False(names.TryDecrypt(Base64Url.EncodeToString(siv.Encrypt("report.pdf"u8, ReadOnlySpan<byte>.Empty)), out _));
    }

    [Fact]
    public void Plain_and_encrypted_sizes_follow_from_each_other_exactly()
    {
        Assert.Equal(40, ContentFormat.HeaderSize);
        Assert.Equal(1_048_576, ContentFormat.SegmentSize);
        Assert.Equal(1_048_560, ContentFormat.PlainSegmentSize);
        Assert.Equal(1_048_520, ContentFormat.FirstPlainSegmentSize);

        foreach (var vector in EncryptionVectors.Tink.GetProperty("content").EnumerateArray())
        {
            var plain = vector.GetProperty("plainSize").GetInt64();
            var encrypted = vector.GetProperty("encryptedSize").GetInt64();
            Assert.Equal(encrypted, ContentFormat.EncryptedSize(plain));
            Assert.True(ContentFormat.TryPlainSize(encrypted, out var back));
            Assert.Equal(plain, back);
        }

        // Every plain size has its encrypted size, and that one gives it back; around each segment's edge, and far out.
        long[] around = [0, 1_048_520, 2_097_080, 3_145_640, 1_048_560L * 1000 - 40, 50L * 1024 * 1024 * 1024];
        foreach (var edge in around)
        {
            for (var plain = Math.Max(0, edge - 20); plain <= edge + 20; plain++)
            {
                var encrypted = ContentFormat.EncryptedSize(plain);
                Assert.True(ContentFormat.TryPlainSize(encrypted, out var back), $"{plain} -> {encrypted}");
                Assert.Equal(plain, back);
                Assert.True(ContentFormat.EncryptedSize(plain + 1) > encrypted);
            }
        }

        // Sizes no content gives: shorter than an empty file's, or ending inside a tag (or on an empty last segment).
        for (var size = -1L; size < 56; size++)
        {
            Assert.False(ContentFormat.TryPlainSize(size, out _), size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        foreach (var segments in new long[] { 1, 2, 7 })
        {
            for (var inside = 1; inside <= 16; inside++)
            {
                Assert.False(ContentFormat.TryPlainSize((segments * ContentFormat.SegmentSize) + inside, out _));
            }

            Assert.True(ContentFormat.TryPlainSize((segments * ContentFormat.SegmentSize) + 17, out _));
            Assert.True(ContentFormat.TryPlainSize(segments * ContentFormat.SegmentSize, out _));
        }

        // Every encrypted size that passes is the size of exactly one plain size.
        for (var encrypted = 56L; encrypted < 56 + 4000; encrypted++)
        {
            Assert.True(ContentFormat.TryPlainSize(encrypted, out var plain));
            Assert.Equal(encrypted, ContentFormat.EncryptedSize(plain));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ContentFormat.EncryptedSize(-1));

        // The far end: a segment's number is 32 bits, which sets the largest file; sizes past it, up to the largest
        // number there is, are no file's (and wrap nothing round to a size that passes).
        var largest = ContentFormat.EncryptedSize(ContentFormat.LargestPlainSize);
        Assert.Equal(ContentFormat.MostSegments * ContentFormat.SegmentSize, largest);
        Assert.True(ContentFormat.TryPlainSize(largest, out var most));
        Assert.Equal(ContentFormat.LargestPlainSize, most);
        Assert.Throws<ArgumentOutOfRangeException>(() => ContentFormat.EncryptedSize(ContentFormat.LargestPlainSize + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ContentFormat.EncryptedSize(long.MaxValue));
        foreach (var size in new[] { largest + 1, largest + 17, largest + ContentFormat.SegmentSize, long.MaxValue - ContentFormat.SegmentSize, long.MaxValue - 1, long.MaxValue, long.MinValue })
        {
            Assert.False(ContentFormat.TryPlainSize(size, out var none), $"{size} passed as the size of {none} bytes");
        }
    }

    [Fact]
    public async Task Content_encrypts_to_what_Tink_gives_and_what_Tink_gave_opens()
    {
        foreach (var vector in EncryptionVectors.Tink.GetProperty("content").EnumerateArray())
        {
            var size = vector.GetProperty("plainSize").GetInt64();
            var plain = EncryptionVectors.Pattern(size);

            // With the salt and nonce prefix Tink happened to choose, the bytes are Tink's.
            var encrypted = await EncryptAsync(plain, Folder, EncryptionVectors.Hex(vector, "header"));
            Assert.Equal(vector.GetProperty("encryptedSize").GetInt64(), encrypted.Length);
            Assert.Equal(vector.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(encrypted)));
            if (vector.TryGetProperty("encrypted", out var whole))
            {
                // And Tink's own bytes, as it wrote them, open here.
                var tinks = Convert.FromHexString(whole.GetString()!);
                Assert.Equal(tinks, encrypted);
                Assert.Equal(plain, await DecryptByReadingAsync(tinks, Folder));
            }

            Assert.True(Same(plain, await DecryptByReadingAsync(encrypted, Folder)), $"{size} bytes read back differ");
            Assert.True(Same(plain, await DecryptByWritingAsync(encrypted, Folder, 70_001)), $"{size} bytes written through differ");
        }
    }

    [Fact]
    public async Task Each_upload_has_its_own_salt_and_reads_the_same_in_pieces_of_any_size()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + 5000);

        using var one = new EncryptingReadStream(new MemoryStream(plain), Folder, plain.Length);
        using var two = new EncryptingReadStream(new MemoryStream(plain), Folder, plain.Length);
        var first = await ReadAllAsync(one, 81_920);
        var second = await ReadAllAsync(two, 1);
        Assert.Equal(first.Length, second.Length);
        Assert.NotEqual(first.AsSpan(0, 40).ToArray(), second.AsSpan(0, 40).ToArray());
        Assert.Equal(40, first[0]);

        // Nothing of the plain content shows, and both open to it.
        Assert.Equal(-1, first.AsSpan().IndexOf(plain.AsSpan(0, 32)));
        Assert.True(Same(plain, await DecryptByReadingAsync(first, Folder)));
        Assert.True(Same(plain, await DecryptByWritingAsync(second, Folder, 1_048_577)));

        // Read with the synchronous calls, in odd pieces: the same bytes as in one go.
        var header = first.AsSpan(0, 40).ToArray();
        using var again = new EncryptingReadStream(new MemoryStream(plain), Folder, plain.Length, leaveOpen: false, header);
        var pieces = new MemoryStream();
        var buffer = new byte[4099];
        for (int read; (read = again.Read(buffer, 0, 1 + (int)(pieces.Length % buffer.Length))) > 0;)
        {
            pieces.Write(buffer, 0, read);
        }

        Assert.Equal(again.Length, again.Position);
        Assert.True(first.AsSpan().SequenceEqual(pieces.ToArray()));
        Assert.Equal(0, again.Read(buffer, 0, buffer.Length));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Content_changed_moved_dropped_repeated_or_cut_short_does_not_open()
    {
        // Three segments: a full first, a full second, a short last.
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize + 3000);
        var encrypted = await EncryptAsync(plain, Folder);
        var segment = ContentFormat.SegmentSize;
        Assert.Equal((2 * segment) + 3016, encrypted.Length);
        Assert.True(Same(plain, await DecryptByReadingAsync(encrypted, Folder)));

        var attacks = new Dictionary<string, byte[]>
        {
            ["another folder's content"] = await EncryptAsync(plain, FolderKey.New()),
            ["the last segment dropped"] = encrypted[..(2 * segment)],
            ["cut inside the last segment"] = encrypted[..^1],
            ["cut inside the second segment"] = encrypted[..(segment + 500_000)],
            ["cut to the first segment"] = encrypted[..segment],
            ["cut inside the first segment"] = encrypted[..50_000],
            ["cut to the header"] = encrypted[..40],
            ["cut to nothing"] = [],
            ["a byte added"] = [.. encrypted, 0],
            ["a few bytes after two whole segments"] = [.. encrypted[..(2 * segment)], 1, 2, 3, 4, 5],
            ["a tag's worth of bytes after two whole segments"] = [.. encrypted[..(2 * segment)], .. new byte[16]],
            ["the second segment twice"] = [.. encrypted[..(2 * segment)], .. encrypted[segment..]],
            ["the second segment dropped"] = [.. encrypted[..segment], .. encrypted[(2 * segment)..]],
            ["the first two segments swapped"] = [.. encrypted[..40], .. encrypted[segment..(2 * segment)], .. encrypted[40..segment], .. encrypted[(2 * segment)..]],
            ["the last segment put after itself"] = [.. encrypted, .. encrypted[(2 * segment)..]],
        };

        // One bit, in each part of the file: the length byte, the salt, the nonce prefix, content and tags of each segment.
        foreach (var at in new[] { 0, 1, 32, 33, 39, 40, 5000, segment - 16, segment - 1, segment, segment + 5000, (2 * segment) - 1, 2 * segment, encrypted.Length - 17, encrypted.Length - 16, encrypted.Length - 1 })
        {
            var changed = (byte[])encrypted.Clone();
            changed[at] ^= 0x04;
            attacks[$"a bit changed at {at}"] = changed;
        }

        foreach (var (what, content) in attacks)
        {
            Assert.True(await IsRefusedAsync(() => DecryptByReadingAsync(content, Folder)), $"{what}: opened when read");
            Assert.True(await IsRefusedAsync(() => DecryptByWritingAsync(content, Folder, 65_536)), $"{what}: opened when written through");
        }

        // Two files of the folder: one's segment does not open in the other, even at the same place.
        var otherFile = await EncryptAsync(plain, Folder);
        byte[] mixed = [.. encrypted[..segment], .. otherFile[segment..]];
        await Assert.ThrowsAsync<ContentNotOpenedException>(() => DecryptByReadingAsync(mixed, Folder));

        // A whole file cut to a whole number of segments is the classic way to shorten one unnoticed: the last-segment
        // flag in the nonce is what refuses it. An empty file, and one of exactly one segment, still open.
        Assert.Empty(await DecryptByReadingAsync(await EncryptAsync([], Folder), Folder));
        var exact = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize);
        var exactEncrypted = await EncryptAsync(exact, Folder);
        Assert.Equal(segment, exactEncrypted.Length);
        Assert.True(Same(exact, await DecryptByWritingAsync(exactEncrypted, Folder, 4096)));

        // What a reader was given before the failure is genuine content from the start of the file, never anything else;
        // only reaching the end says it is whole.
        using var reading = new DecryptingReadStream(new MemoryStream(encrypted[..(2 * segment)]), Folder);
        var got = new MemoryStream();
        var buffer = new byte[65_536];
        await Assert.ThrowsAsync<ContentNotOpenedException>(async () =>
        {
            for (int read; (read = await reading.ReadAsync(buffer, Ct)) > 0;)
            {
                got.Write(buffer, 0, read);
            }
        });
        Assert.True(plain.AsSpan(0, (int)got.Length).SequenceEqual(got.ToArray()));
        Assert.True(got.Length < plain.Length);

        // The size said beforehand must be one a file can have, and the content must turn out that long.
        Assert.Throws<ContentNotOpenedException>(() => new DecryptingReadStream(new MemoryStream(encrypted), Folder, encryptedLength: 55));
        using var sized = new DecryptingReadStream(new MemoryStream(encrypted), Folder, encrypted.Length);
        Assert.Equal(plain.Length, sized.Length);
        using var wrongSize = new DecryptingReadStream(new MemoryStream(encrypted), Folder, encrypted.Length + 100);
        await Assert.ThrowsAsync<ContentNotOpenedException>(() => ReadAllAsync(wrongSize, 65_536));

        // Once refused, nothing more is given out, however often it is asked: not the last segment, and not a clean end.
        await Assert.ThrowsAsync<ContentNotOpenedException>(async () => _ = await wrongSize.ReadAsync(buffer, Ct));
        Assert.Throws<ContentNotOpenedException>(() => wrongSize.Read(buffer, 0, buffer.Length));
        await Assert.ThrowsAsync<ContentNotOpenedException>(async () => _ = await reading.ReadAsync(buffer, Ct));

        // The same for content written through: after a segment that did not open, no more is taken.
        var destination = new MemoryStream();
        using var writing = new DecryptingWriteStream(destination, Folder);
        var oneBitOff = (byte[])encrypted.Clone();
        oneBitOff[5000] ^= 1;
        await Assert.ThrowsAsync<ContentNotOpenedException>(async () => await writing.WriteAsync(oneBitOff, Ct));
        Assert.True(writing.HasRefused);
        Assert.Equal(0, destination.Length);
        await Assert.ThrowsAsync<ContentNotOpenedException>(async () => await writing.WriteAsync(new byte[10], Ct));
        await Assert.ThrowsAsync<ContentNotOpenedException>(() => writing.CompleteAsync(Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_upload_read_again_never_seals_a_segment_twice_with_different_content()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize + 3000);
        var file = new MemoryStream();
        file.Write(plain);
        file.Position = 0;
        using var upload = new EncryptingReadStream(file, Folder, plain.Length, leaveOpen: true);
        Assert.True(upload.CanSeek);
        Assert.Equal(ContentFormat.EncryptedSize(plain.Length), upload.Length);

        // An uploader that fails part-way and starts over, as Proton's does for a small upload: the same bytes again.
        var first = new byte[ContentFormat.SegmentSize + 70_000];
        await upload.ReadExactlyAsync(first, Ct);
        upload.Seek(0, SeekOrigin.Begin);
        Assert.Equal(0, upload.Position);
        var whole = await ReadAllAsync(upload, 81_920);
        Assert.True(first.AsSpan().SequenceEqual(whole.AsSpan(0, first.Length)));
        Assert.True(Same(plain, await DecryptByReadingAsync(whole, Folder)));

        // And once more from the start, by setting the position: still the same.
        upload.Position = 0;
        Assert.True(Same(whole, await ReadAllAsync(upload, 300_000)));

        // The file is written to between two reads, inside the second segment. Sealing that segment again would put two
        // contents under one key and nonce: the read fails instead, and nothing of the new sealing comes out.
        file.Position = ContentFormat.FirstPlainSegmentSize + 100_000;
        file.WriteByte((byte)(plain[ContentFormat.FirstPlainSegmentSize + 100_000] ^ 0xff));
        upload.Position = 0;
        var again = new MemoryStream();
        var buffer = new byte[50_000];
        var failure = await Assert.ThrowsAsync<IOException>(async () =>
        {
            for (int read; (read = await upload.ReadAsync(buffer, Ct)) > 0;)
            {
                again.Write(buffer, 0, read);
            }
        });
        Assert.Contains("changed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(ContentFormat.SegmentSize, again.Length);
        Assert.True(whole.AsSpan(0, ContentFormat.SegmentSize).SequenceEqual(again.ToArray()));

        // It stays failed: the next try is a new upload, with a new salt.
        upload.Position = 0;
        await Assert.ThrowsAsync<IOException>(async () => _ = await upload.ReadAsync(buffer, Ct));
        Assert.Throws<IOException>(() => upload.Read(buffer, 0, buffer.Length));

        // Going anywhere but the start is refused, as is a source that cannot go back at all.
        using var forward = new EncryptingReadStream(new MemoryStream(plain), Folder, plain.Length);
        Assert.Throws<NotSupportedException>(() => forward.Seek(40, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => forward.Seek(0, SeekOrigin.End));
        Assert.Throws<NotSupportedException>(() => forward.SetLength(1));
        using var oneWay = new EncryptingReadStream(new ForwardOnly(plain), Folder, plain.Length);
        Assert.False(oneWay.CanSeek);
        await oneWay.ReadExactlyAsync(new byte[100], Ct);
        Assert.Throws<NotSupportedException>(() => oneWay.Seek(0, SeekOrigin.Begin));
        Assert.Equal(oneWay.Length - 100, (await ReadAllAsync(oneWay, 81_920)).Length);
    }

    [Fact]
    public async Task A_source_that_gives_little_at_a_time_or_fails_part_way_never_puts_content_out_of_place()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize + 3000);
        var header = EncryptionVectors.Hex(EncryptionVectors.Tink.GetProperty("content")[0], "header");
        var expected = await EncryptAsync(plain, Folder, header);

        // A few bytes at a time, as a pipe or a slow share gives them: the same bytes come out.
        using (var slow = new EncryptingReadStream(new Unsteady(plain) { AtMost = 4097 }, Folder, plain.Length, leaveOpen: false, header))
        {
            Assert.True(Same(expected, await ReadAllAsync(slow, 81_920)));
        }

        // The source fails in the middle of the second segment, with part of it already taken. Going on from there
        // would seal content out of place: the stream refuses to, until it is read again from its start.
        var source = new Unsteady(plain) { FailAt = ContentFormat.FirstPlainSegmentSize + 500_000 };
        using var upload = new EncryptingReadStream(source, Folder, plain.Length, leaveOpen: false, header);
        var got = new MemoryStream();
        var buffer = new byte[60_000];
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            for (int read; (read = await upload.ReadAsync(buffer, Ct)) > 0;)
            {
                got.Write(buffer, 0, read);
            }
        });
        Assert.False(upload.HasFailed, "the file did not change: the source failed");
        Assert.Equal(ContentFormat.SegmentSize, got.Length);
        source.FailAt = null;
        var again = await Assert.ThrowsAsync<IOException>(async () => _ = await upload.ReadAsync(buffer, Ct));
        Assert.Contains("from its start", again.Message, StringComparison.Ordinal);
        upload.Position = 0;
        Assert.True(Same(expected, await ReadAllAsync(upload, 81_920)));

        // The same when the very first read fails, with nothing handed out yet: "back to the start" still has to move the source.
        var early = new Unsteady(plain) { FailAt = 1000 };
        using var second = new EncryptingReadStream(early, Folder, plain.Length, leaveOpen: false, header);
        Assert.Throws<IOException>(() => second.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, second.Position);
        early.FailAt = null;
        second.Seek(0, SeekOrigin.Begin);
        Assert.True(Same(expected, await ReadAllAsync(second, 81_920)));

        // Without the synchronous calls ever crossing a segment the tests above would say nothing of them.
        using var reading = new DecryptingReadStream(new MemoryStream(expected), Folder);
        var readBack = new MemoryStream();
        for (int read; (read = reading.Read(buffer, 0, buffer.Length)) > 0;)
        {
            readBack.Write(buffer, 0, read);
        }

        Assert.True(Same(plain, readBack.ToArray()));
        var written = new MemoryStream();
        using var writing = new DecryptingWriteStream(written, Folder);
        for (var offset = 0; offset < expected.Length; offset += 300_000)
        {
            writing.Write(expected, offset, Math.Min(300_000, expected.Length - offset));
        }

        await writing.CompleteAsync(Ct);
        Assert.True(Same(plain, written.ToArray()));
        Assert.False(writing.HasRefused);
    }

    [Theory]
    [InlineData(1000, 999)]
    [InlineData(1000, 1001)]
    [InlineData(0, 1)]
    [InlineData(1_048_520, 1_048_519)]
    [InlineData(1_048_520, 1_048_521)]
    [InlineData(1_048_521, 1_048_520)]
    [InlineData(2_097_080, 2_097_081)]
    [InlineData(2_097_080, 1_500_000)]
    public async Task A_file_shorter_or_longer_than_the_size_told_ends_the_upload(int told, int actual)
    {
        using var upload = new EncryptingReadStream(new MemoryStream(EncryptionVectors.Pattern(actual)), Folder, told);
        await Assert.ThrowsAsync<IOException>(() => ReadAllAsync(upload, 81_920));

        // The synchronous way too.
        using var sync = new EncryptingReadStream(new MemoryStream(EncryptionVectors.Pattern(actual)), Folder, told);
        var buffer = new byte[81_920];
        Assert.Throws<IOException>(() =>
        {
            while (sync.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        });

        // Read from where the source stands, not from its start: a source that is part-way holds that much less.
        var source = new MemoryStream(EncryptionVectors.Pattern(told + 10)) { Position = 10 };
        using var partWay = new EncryptingReadStream(source, Folder, told);
        var encrypted = await ReadAllAsync(partWay, 81_920);
        Assert.True(Same(EncryptionVectors.Pattern(told + 10)[10..], await DecryptByReadingAsync(encrypted, Folder)));
    }

    [Fact]
    public async Task A_download_written_through_is_whole_only_once_completed()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + 3000);
        var encrypted = await EncryptAsync(plain, Folder);

        var destination = new MemoryStream();
        using var writing = new DecryptingWriteStream(destination, Folder);
        await writing.WriteAsync(encrypted.AsMemory(0, encrypted.Length - 10), Ct);

        // Not yet: the last segment waits until it is known to be the last.
        Assert.True(destination.Length < plain.Length);
        writing.Write(encrypted.AsSpan(encrypted.Length - 10));
        Assert.True(destination.Length < plain.Length);
        await writing.CompleteAsync(Ct);
        Assert.Equal(plain, destination.ToArray());
        Assert.True(destination.CanWrite, "the destination is the caller's to close");

        await Assert.ThrowsAsync<InvalidOperationException>(() => writing.CompleteAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await writing.WriteAsync(new byte[1], Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1_000)]
    [InlineData(100_000)]
    public void A_small_file_is_encrypted_and_opened_without_buffers_for_a_whole_segment(int size)
    {
        // Two megabytes of buffers used to be made for every file encrypted, and two more for every one opened,
        // whatever its size: most of what a small file cost, and work for the collector at every file.
        var plain = EncryptionVectors.Pattern(size);
        var buffer = new byte[81_920];
        var encrypted = new MemoryStream();
        var opened = new MemoryStream();
        encrypted.SetLength(ContentFormat.EncryptedSize(size));
        opened.SetLength(size);
        encrypted.Position = 0;
        opened.Position = 0;

        var before = GC.GetAllocatedBytesForCurrentThread();
        using (var encrypting = new EncryptingReadStream(new MemoryStream(plain), Folder, plain.Length))
        {
            for (int read; (read = encrypting.Read(buffer, 0, buffer.Length)) > 0;)
            {
                encrypted.Write(buffer, 0, read);
            }
        }

        encrypted.Position = 0;
        using (var decrypting = new DecryptingReadStream(encrypted, Folder, encrypted.Length, leaveOpen: true))
        {
            for (int read; (read = decrypting.Read(buffer, 0, buffer.Length)) > 0;)
            {
                opened.Write(buffer, 0, read);
            }
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(Same(plain, opened.ToArray()));
        Assert.True(allocated < (4L * size) + 400_000, $"{allocated} bytes allocated for a file of {size}");
    }

    [Theory]
    [InlineData(ContentFormat.FirstPlainSegmentSize - 1)]
    [InlineData(ContentFormat.FirstPlainSegmentSize)]
    [InlineData(ContentFormat.FirstPlainSegmentSize + 1)]
    [InlineData(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize)]
    [InlineData(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize + 1)]
    [InlineData((3 * ContentFormat.PlainSegmentSize) + 12_345)]
    public async Task Files_at_and_around_whole_segments_encrypt_and_open_through_every_path(int size)
    {
        // The buffers are as large as the file needs: at the edges of a segment that is exactly a segment, and a byte.
        var plain = EncryptionVectors.Pattern(size);
        var encrypted = await EncryptAsync(plain, Folder);
        Assert.Equal(ContentFormat.EncryptedSize(size), encrypted.Length);
        Assert.True(Same(plain, await DecryptByReadingAsync(encrypted, Folder)));
        Assert.True(Same(plain, await DecryptByWritingAsync(encrypted, Folder, 1)));
        Assert.True(Same(plain, await DecryptByWritingAsync(encrypted, Folder, 70_001)));
        Assert.True(Same(plain, await DecryptByWritingAsync(encrypted, Folder, encrypted.Length)));

        using var inPieces = new EncryptingReadStream(new MemoryStream(plain), Folder, plain.Length);
        Assert.True(Same(plain, await DecryptByReadingAsync(await ReadAllAsync(inPieces, 7), Folder)));
    }

    private static bool Same(byte[] expected, byte[] actual) => expected.AsSpan().SequenceEqual(actual);

    private static async Task<bool> IsRefusedAsync(Func<Task<byte[]>> open)
    {
        try
        {
            await open();

            return false;
        }
        catch (ContentNotOpenedException)
        {
            return true;
        }
    }

    internal static async Task<byte[]> EncryptAsync(byte[] plain, FolderKey key, byte[]? header = null)
    {
        using var stream = header is null
            ? new EncryptingReadStream(new MemoryStream(plain), key, plain.Length)
            : new EncryptingReadStream(new MemoryStream(plain), key, plain.Length, leaveOpen: false, header);
        Assert.Equal(ContentFormat.EncryptedSize(plain.Length), stream.Length);

        return await ReadAllAsync(stream, 81_920);
    }

    internal static async Task<byte[]> DecryptByReadingAsync(byte[] encrypted, FolderKey key)
    {
        using var stream = new DecryptingReadStream(new MemoryStream(encrypted), key);

        return await ReadAllAsync(stream, 100_003);
    }

    private static async Task<byte[]> DecryptByWritingAsync(byte[] encrypted, FolderKey key, int pieces)
    {
        var destination = new MemoryStream();
        using var stream = new DecryptingWriteStream(destination, key);
        for (var offset = 0; offset < encrypted.Length; offset += pieces)
        {
            await stream.WriteAsync(encrypted.AsMemory(offset, Math.Min(pieces, encrypted.Length - offset)), Ct);
        }

        await stream.CompleteAsync(Ct);

        return destination.ToArray();
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, int pieces)
    {
        var all = new MemoryStream();
        var buffer = new byte[pieces];
        for (int read; (read = await stream.ReadAsync(buffer, Ct)) > 0;)
        {
            all.Write(buffer, 0, read);
        }

        return all.ToArray();
    }

    /// <summary>A file that gives no more than so much at a time, and can be made to fail when reading reaches a place.</summary>
    private sealed class Unsteady(byte[] content) : MemoryStream(content, writable: false)
    {
        public int AtMost { get; init; } = int.MaxValue;

        public long? FailAt { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Allowed(count));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Allowed(buffer.Length)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Allowed(buffer.Length)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Allowed(count), cancellationToken);

        private int Allowed(int count)
        {
            if (FailAt is { } place && Position + Math.Min(count, AtMost) > place)
            {
                // Part of what was asked is given first, as a disk does before it fails.
                if (Position < place)
                {
                    return (int)(place - Position);
                }

                throw new IOException("The disk stopped answering");
            }

            return Math.Min(count, AtMost);
        }
    }

    /// <summary>A source that can only be read forward, as a pipe is.</summary>
    private sealed class ForwardOnly(byte[] content) : Stream
    {
        private readonly MemoryStream _inner = new(content);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
