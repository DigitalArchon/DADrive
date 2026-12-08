// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Tests;

/// <summary>
/// Passphrases with their exact strength estimates, checked in the service's tests (invariant globalization, as the
/// service runs) and in the app's (ICU, in the user's language, as the app runs): the two must agree.
/// </summary>
internal static class EstimateSamples
{
    public static TheoryData<string, int, int> All => new()
    {
        { "passwordpasswordpassword", 24, 3 },
        { "INTERNATIONAL dictionary", 24, 27 },
        { "İstanbul ışık ılık süt sabahı", 29, 94 },
        { "ΣΊΣΥΦΟΣ ΚΑΙ ΤΟ ΒΟΥΝΟ ΠΑΝΤΑ", 26, 86 },
        { "Café 苔虹 random 2G9SpT8Q 🌿", 25, 75 },
        { "correct horse battery staple ünïcödé", 36, 96 },
    };
}
