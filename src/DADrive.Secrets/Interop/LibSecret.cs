// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace DADrive.Secrets.Interop;

/// <summary>
/// The parts of libsecret (and of GLib, which it is built on) needed to keep one secret in the desktop's
/// keyring. libsecret speaks the freedesktop.org Secret Service protocol, which GNOME Keyring and KDE's
/// secret service both provide, so this one path covers Mint, Ubuntu, Fedora, CachyOS and the rest.
/// </summary>
/// <remarks>
/// Only the non-variadic entry points are used (the "v" functions taking a hash table of attributes),
/// because variadic C functions cannot be called reliably from .NET.
/// </remarks>
internal static unsafe partial class LibSecret
{
    public const int SchemaAttributeString = 0;

    /// <summary>The <c>SecretSchema</c> struct on 64-bit Linux: name, flags, 32 attributes, then reserved fields.</summary>
    public const int SchemaSize = 8 + 8 + (32 * 16) + 8 + (7 * 8);

    public const int SchemaAttributesOffset = 16;

    private const string Secret = "libsecret-1.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string Gio = "libgio-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";

    private static readonly Lazy<(nint Hash, nint Equal)> StringFunctions = new(() =>
    {
        var glib = NativeLibrary.Load(GLib);

        return (NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
    });

    public static bool IsAvailable()
    {
        return NativeLibrary.TryLoad(Secret, out _) && NativeLibrary.TryLoad(GLib, out _) && NativeLibrary.TryLoad(Gio, out _);
    }

    /// <summary>A new hash table of UTF-8 string keys and values, compared by content.</summary>
    public static nint NewStringTable()
    {
        var (hash, equal) = StringFunctions.Value;

        return HashTableNew(hash, equal);
    }

    [LibraryImport(Secret, EntryPoint = "secret_password_storev_sync", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int StoreSync(nint schema, nint attributes, string? collection, string label, string password, nint cancellable, GError** error);

    [LibraryImport(Secret, EntryPoint = "secret_password_lookupv_sync")]
    public static partial nint LookupSync(nint schema, nint attributes, nint cancellable, GError** error);

    [LibraryImport(Secret, EntryPoint = "secret_password_clearv_sync")]
    public static partial int ClearSync(nint schema, nint attributes, nint cancellable, GError** error);

    /// <summary>The keyring's service, connected to (and started, where the session can start it); 0 with an error if there is none.</summary>
    [LibraryImport(Secret, EntryPoint = "secret_service_get_sync")]
    public static partial nint ServiceGetSync(int flags, nint cancellable, GError** error);

    /// <summary>Overwrites and frees a password returned by libsecret.</summary>
    [LibraryImport(Secret, EntryPoint = "secret_password_free")]
    public static partial void PasswordFree(nint password);

    [LibraryImport(GLib, EntryPoint = "g_hash_table_new")]
    public static partial nint HashTableNew(nint hashFunction, nint equalFunction);

    [LibraryImport(GLib, EntryPoint = "g_hash_table_insert")]
    public static partial int HashTableInsert(nint table, nint key, nint value);

    [LibraryImport(GLib, EntryPoint = "g_hash_table_unref")]
    public static partial void HashTableUnref(nint table);

    [LibraryImport(GLib, EntryPoint = "g_error_free")]
    public static partial void ErrorFree(GError* error);

    [LibraryImport(Gio, EntryPoint = "g_cancellable_new")]
    public static partial nint CancellableNew();

    [LibraryImport(Gio, EntryPoint = "g_cancellable_cancel")]
    public static partial void CancellableCancel(nint cancellable);

    [LibraryImport(GObject, EntryPoint = "g_object_unref")]
    public static partial void ObjectUnref(nint instance);

    [StructLayout(LayoutKind.Sequential)]
    public struct GError
    {
        public uint Domain;
        public int Code;
        public byte* Message;
    }
}
