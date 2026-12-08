// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using DADrive.Core.Tests;
using DADrive.Encryption;

namespace DADrive.App.Tests;

/// <summary>
/// The strength meter the app shows, in the user's language (the app runs with ICU), gives what the service holds the
/// passphrase to (it runs without: invariant globalization). The same samples are checked in the service's tests.
/// </summary>
public sealed class PassphraseStrengthTests
{
    public static TheoryData<string, int, int> Estimates => EstimateSamples.All;

    [Theory]
    [MemberData(nameof(Estimates))]
    public void The_meter_gives_what_the_service_holds_to_in_every_language(string text, int characters, int bits)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var language in new[] { "tr-TR", "az-Latn-AZ", "el-GR", "de-DE", "ja-JP", "en-US" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(language);
                Assert.Equal(new PassphraseStrength(characters, bits), Passphrase.Estimate(text));
                Assert.Equal(language, CultureInfo.CurrentCulture.Name);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
