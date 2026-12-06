// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Tests;

internal sealed partial class FakeProton
{
    /// <summary>
    /// One of the moduli Proton's servers give for SRP, signed with Proton's modulus key, as its public endpoint gave it
    /// (fetched once, 2026-12-06): the client checks that signature with the key built into Proton's library, so the
    /// stand-in gives a real one, and the code that checks it is the code that runs against Proton.
    /// </summary>
    public const string ModulusId = "-Bpgivr5H2qGDRiUQ4-7gm5YLf215MEgZCdzOtLW5psxgB8oNc8OnoFRykab4Z23EGEW1ka3GtQPF9xwx9-VUA==";

    public const string SignedModulus = """
-----BEGIN PGP SIGNED MESSAGE-----
Hash: SHA256

S5a17Jk2qnMjSSK6LG03dXWOZ0mrLA2/WYxnuBPy0e/IcQDDU+M6vZIwjWJ6Cvd1BtxJCJ/OAzjixpq8Wh5SD/zhrcdZOj1l+f/cwNYX2khal8vAWtIenNyU8/igLFaTmS6uuuMQ4+K0JCGgG3GHBC+5RGYDlZC+mvEV/1cK8wHlJg6GN88aSljk3aXZMmotVUnMHvpzfsIoaPo0V4fo7h2TKdLHR1vEq5RYrQkSZH+Ou7gNNb8Ui5Zy92+vxODMWiA/WuRUV+GmdfbkONtsbAoiwoSAVS0EJi9h0dhFxLLLk0g/PwWhdpF8GawBvSd2794uW00ynNQH+rKldUgKjA==
-----BEGIN PGP SIGNATURE-----
Version: ProtonMail
Comment: https://protonmail.com

wl4EARYIABAFAlwB1jsJEDUFhcTpUY8mAACPHAD9Fq7RVJKQ6zK3F8yUHvdc
lWOxMRcgdKYrDr6eEfIfq8MBAIQ1nyHCqrLOoc4lPbbJ+2nvlx+tdp49Yq/f
GnueL8UI
=Cnio
-----END PGP SIGNATURE-----
""";
}
