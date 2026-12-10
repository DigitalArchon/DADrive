// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;

namespace DADrive.Core.Tests;

/// <summary>
/// What is taken for an address when the server gives one (who an invitation is from): shown in the app and in a
/// desktop notification, so nothing that reads as a sentence, and nothing that is not seen. Found by the second review
/// of 10 December: the check went by half characters and by category alone, and let through blanks that count as
/// letters, everything outside the first 65,536 characters, and piles of combining marks.
/// </summary>
public sealed class InvitationAddressTests
{
    /// <summary>What must not pass, each by what it is: the texts hold characters a test's name is better without.</summary>
    private static readonly Dictionary<string, string> Refused = new(StringComparer.Ordinal)
    {
        ["a sentence with a Hangul filler for a space"] = "Your session ended.\u3164Sign in at evil.example/@x",
        ["a Hangul choseong filler"] = "friend\u115F@proton.me",
        ["a Hangul jungseong filler"] = "friend\u1160@proton.me",
        ["a halfwidth Hangul filler"] = "friend\uFFA0@proton.me",
        ["a blank Braille pattern"] = "Sign\u2800in\u2800at@evil.example",
        ["an invisible tag character"] = "friend" + char.ConvertFromUtf32(0xE0041) + "@proton.me",
        ["a tag space"] = "friend" + char.ConvertFromUtf32(0xE0020) + "@proton.me",
        ["the last tag character"] = "friend" + char.ConvertFromUtf32(0xE007F) + "@proton.me",
        ["a private use character outside the first plane"] = "friend" + char.ConvertFromUtf32(0xF0000) + "@proton.me",
        ["a character not assigned outside the first plane"] = "friend" + char.ConvertFromUtf32(0x3FFFD) + "@proton.me",
        ["half a character, the first"] = "friend\uD83D@proton.me",
        ["half a character, the second"] = "friend\uDE00@proton.me",
        ["half a character at the end"] = "friend@proton.me\uD83D",
        ["a combining grapheme joiner"] = "fri\u034Fend@proton.me",
        ["a variation selector"] = "friend\uFE0F@proton.me",
        ["the first variation selector"] = "friend\uFE00@proton.me",
        ["a variation selector outside the first plane"] = "friend" + char.ConvertFromUtf32(0xE0100) + "@proton.me",
        ["the last variation selector outside the first plane"] = "friend" + char.ConvertFromUtf32(0xE01EF) + "@proton.me",
        ["a Mongolian variation selector"] = "friend\u180B@proton.me",
        ["three marks on a letter"] = "frie\u0301\u0302\u0303nd@proton.me",
        ["a pile of marks that hides the lines around it"] = "f" + string.Concat(Enumerable.Repeat("\u0316", 40)) + "@proton.me",
        ["a space"] = "my friend@proton.me",
        ["a no-break space"] = "my\u00A0friend@proton.me",
        ["an ideographic space"] = "my\u3000friend@proton.me",
        ["an en quad"] = "my\u2000friend@proton.me",
        ["a line separator"] = "friend\u2028@proton.me",
        ["a paragraph separator"] = "friend\u2029@proton.me",
        ["a line break"] = "Your session has ended.\nSign in again at proton.example@evil.example",
        ["a tab"] = "friend\t@proton.me",
        ["a zero width space"] = "friend\u200B@proton.me",
        ["a right-to-left override"] = "friend\u202E@proton.me",
        ["a soft hyphen"] = "fri\u00ADend@proton.me",
        ["a word joiner"] = "friend\u2060@proton.me",
        ["a byte order mark"] = "\uFEFFfriend@proton.me",
        ["a private use character"] = "friend\uE000@proton.me",
        ["a control character"] = "friend\u0007@proton.me",
        ["no at sign"] = "no-address-at-all",
        ["two at signs"] = "friend@proton.me@evil.example",
        ["an at sign first"] = "@proton.me",
        ["an at sign last"] = "friend@",
        ["too short"] = "a@",
        ["too long"] = new string('a', 320) + "@proton.me",
        ["empty"] = string.Empty,
    };

    /// <summary>What must pass as it is: addresses people have, in their own writing too.</summary>
    private static readonly Dictionary<string, string> Taken = new(StringComparer.Ordinal)
    {
        ["plain"] = "friend@proton.me",
        ["with a tag and dots"] = "first.last+drive@pm.me",
        ["Latin with accents"] = "j\u00FCrgen.m\u00FCller@ex\u00E4mple.de",
        ["Latin with an accent as a mark of its own"] = "rene\u0301@example.fr",
        ["Vietnamese with two marks on a letter"] = "vie\u0323\u0302t@example.vn",
        ["Cyrillic"] = "\u0438\u0432\u0430\u043D@\u043F\u0440\u0438\u043C\u0435\u0440.\u0440\u0444",
        ["Chinese"] = "\u7528\u6237@\u4F8B\u5B50.\u4E2D\u56FD",
        ["Japanese"] = "\u305F\u308D\u3046@\u4F8B\u3048.jp",

        // ka, virama, ssa, ta, virama, ra, i, ya: the virama is a mark between the letters it joins.
        ["Devanagari with a virama"] = "\u0915\u094D\u0937\u0924\u094D\u0930\u093F\u092F@\u0909\u0926\u093E\u0939\u0930\u0923.\u092D\u093E\u0930\u0924",

        // ka with the vowel sign ii and an anusvara: two marks in a row.
        ["Devanagari with two marks in a row"] = "\u0915\u0940\u0902@\u0909\u0926\u093E\u0939\u0930\u0923.\u092D\u093E\u0930\u0924",

        // tho thahan with sara ii and mai ek: two marks in a row.
        ["Thai with two marks in a row"] = "\u0E17\u0E35\u0E48@\u0E15\u0E31\u0E27\u0E2D\u0E22\u0E48\u0E32\u0E07.\u0E44\u0E17\u0E22",
        ["Arabic"] = "\u0645\u0633\u062A\u062E\u062F\u0645@\u0645\u062B\u0627\u0644.\u0645\u0635\u0631",
        ["an internationalised domain as it is sent"] = "friend@xn--mller-kva.example",
        ["a letter outside the first plane"] = "friend" + char.ConvertFromUtf32(0x20000) + "@proton.me",
        ["the longest"] = new string('a', 310) + "@proton.me",
    };

    public static TheoryData<string> RefusedNames => [.. Refused.Keys];

    public static TheoryData<string> TakenNames => [.. Taken.Keys];

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void What_is_not_seen_or_reads_as_a_sentence_is_no_address(string what) =>
        Assert.Equal(string.Empty, ProtonDriveSharing.AddressOrNone(Refused[what]));

    [Theory]
    [MemberData(nameof(TakenNames))]
    public void An_address_people_have_is_taken_as_it_is(string what) =>
        Assert.Equal(Taken[what], ProtonDriveSharing.AddressOrNone(Taken[what]));

    [Fact]
    public void Nothing_at_all_is_no_address() => Assert.Equal(string.Empty, ProtonDriveSharing.AddressOrNone(null));
}
