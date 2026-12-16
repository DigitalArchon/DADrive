// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using DADrive.Secrets;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private readonly SemaphoreSlim _album = new(1, 1);
    private sealed record KeptPhoto(PrivatePhoto Info, int Blocks, string Digest, string Exif, bool Preview);
    private const int CatalogLimit = 4 * 1024 * 1024;

    /// <summary>When a passphrase last did not open the albums (<see cref="Environment.TickCount64"/>); 0 if none has.</summary>
    private long _albumRefusedAt;

    /// <summary>How long after a passphrase that did not open the albums none is tried.</summary>
    internal TimeSpan AlbumRetryAfter { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>The albums' key, from their passphrase: never saved, and slow to make on purpose.</summary>
    internal static byte[] Derive(string password, byte[] salt)
    {
        if (password.Length is < 10 or > 256 || string.IsNullOrWhiteSpace(password))
            throw new ServiceException("Use a passphrase of 10 to 256 characters.");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
    }

    // A transfer can take longer than an IPC call. Keep no passphrase, album name or
    // file name in the transfer list. Only the open dialog can renew its own save.
    private (Guid Session, int Transfer)? _privateSave;
    internal TimeSpan PrivateSaveLease { get; set; } = TimeSpan.FromSeconds(15);

    internal Guid StartPrivateSave(PrivatePhotoRequest request)
    {
        if (request.Action != "save") throw new ServiceException("Choose a photo to save.");
        lock (_lock)
        {
            if (_backend is not { } account || _vault is null || _otherAccount is not null)
                throw new ServiceException("Sign in to the account that owns these albums.");
            if (_privateSave is { } current && _transferCancels.ContainsKey(current.Transfer))
                throw new ServiceException("A private copy is already being saved.");
            var session = Guid.NewGuid();
            var id = StartTransfer("Saving a private copy", TransferDirection.Other, async (progress, token) =>
            {
                await PrivatePhotosAsync(request, token, progress, account).ConfigureAwait(false);
            });
            _privateSave = (session, id);
            _transferCancels[id].CancelAfter(PrivateSaveLease);
            return session;
        }
    }

    internal TransferInfo PrivateSaveStatus(PrivateSaveRequest request)
    {
        int id;
        TransferInfo before;
        lock (_lock)
        {
            if (_privateSave is not { } save || save.Session != request.Session ||
                !_transfers.TryGetValue(save.Transfer, out var transfer))
                throw new ServiceException("Reopen the private album to check which copies were saved.");
            id = save.Transfer;
            before = transfer;
            if (!request.Stop)
            {
                if (_transferCancels.TryGetValue(id, out var cancel)) cancel.CancelAfter(PrivateSaveLease);
                return transfer;
            }
        }
        CancelTransfer(id);
        lock (_lock) return _transfers.GetValueOrDefault(id, before);
    }

    // The vault alone cannot open a private album. The passphrase
    // and derived key are never saved. The index is published last, after all verified blocks.
    internal async Task<PrivatePhotoReply> PrivatePhotosAsync(PrivatePhotoRequest request, CancellationToken token,
        IProgress<double>? progress = null, IDriveBackend? owner = null)
    {
        if (_vault is not { } vault || _backend is not { } session || _otherAccount is not null || (owner is not null && owner != session))
            throw new ServiceException("Sign in to the account that owns these albums.");
        if (!await _album.WaitAsync(0, token).ConfigureAwait(false)) throw new ServiceException("An album operation is already running.");
        var prefix = "private-photo-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session.AccountId)))[..32] + "-";
        var catalog = prefix + "catalog";
        var pending = prefix + "pending";
        byte[]? key = null;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (session != _backend || _stopping.IsCancellationRequested)
                throw new ServiceException("The private album was closed.");
        }
        try
        {
            // As after any passphrase that did not match: not tried again at once (review of 15 December).
            if (Interlocked.Read(ref _albumRefusedAt) is var refused and not 0 && Environment.TickCount64 - refused < AlbumRetryAfter.TotalMilliseconds)
                throw new ServiceException("Wait a moment before trying again.");
            var stored = vault.ReadLimited(catalog, CatalogLimit + 44);
            var create = request.Action == "create";
            if (create && (stored is not null || File.Exists(Path.Combine(_paths.VaultDirectory, catalog + ".bin"))))
                throw new ServiceException("Private albums already exist. Open them with their passphrase.");
            if (!create && stored is not { Length: >= 44 }) throw new ServiceException("No readable private albums here. Create them first.");
            var salt = create ? RandomNumberGenerator.GetBytes(16) : stored![..16];
            key = await Task.Run(() => Derive(request.Password, salt), token).ConfigureAwait(false);
            using var aes = new AesGcm(key, 16);
            List<KeptPhoto> photos = create ? [] :
                JsonSerializer.Deserialize<List<KeptPhoto>>(Decrypt(catalog, stored!.AsSpan(16))) ?? throw new InvalidDataException();
            Check();
            if (request.Action is "open" or "save" or "remove") FinishInterruptedWrite();
            switch (request.Action)
            {
                case "create": Publish(); break;
                case "open": break;
                case "save":
                    if (photos.Count >= 2000) throw new ServiceException("These private albums already hold 2,000 photos.");
                    if (request.Album?.Trim() is not { Length: > 0 and <= 80 } album || album.Any(char.IsControl) ||
                        request.Id is not { } remote || !remote.StartsWith(PhotosIds.PhotoPrefix, StringComparison.Ordinal))
                        throw new ServiceException("Choose a photo and a local album name of up to 80 characters.");
                    await SaveAsync(remote, album).ConfigureAwait(false);
                    break;
                case "preview":
                    var selected = Find();
                    return new PrivatePhotoReply([], selected.Preview ? ReadPart(selected, "preview") : null, selected.Exif);
                case "export":
                    if (request.Path is not { } path || !Path.IsPathFullyQualified(path)) throw new ServiceException("Choose a destination first.");
                    ThrowIfBadName(Path.GetFileName(path));
                    await ExportAsync(Find(), path).ConfigureAwait(false);
                    break;
                case "remove":
                    var photo = Find();
                    vault.Write(pending, Guid.ParseExact(photo.Info.Id, "N").ToByteArray());
                    photos.Remove(photo);
                    Publish();
                    vault.DeleteAll(prefix + photo.Info.Id + "-");
                    ForgetPending();
                    break;
                default: throw new ServiceException("Unknown private photo action.");
            }
            Check();
            return new PrivatePhotoReply([.. photos.Select(p => p.Info)]);

            KeptPhoto Find() => photos.FirstOrDefault(p => p.Info.Id == request.Id) ?? throw new ServiceException("This photo is no longer saved here.");

            // A crash can leave complete vault items on either side of the catalog rename. Only the
            // authenticated catalog decides whether this operation's parts still belong to a photo.
            void FinishInterruptedWrite()
            {
                try
                {
                    if (vault.ReadLimited(pending, 16) is not { Length: 16 } bytes) return;
                    var id = new Guid(bytes).ToString("N");
                    if (!photos.Any(p => p.Info.Id == id)) vault.DeleteAll(prefix + id + "-");
                    vault.Delete(pending);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultItemUnreadableException)
                {
                    _logger.LogWarning("Could not finish an interrupted private album operation ({ExceptionType})", ex.GetType().Name);
                }
            }

            void ForgetPending()
            {
                // A failed cleanup after publication must not turn a completed save into a failed one.
                try { vault.Delete(pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("Could not clear the private album operation marker ({ExceptionType})", ex.GetType().Name);
                }
            }

            byte[] Encrypt(string name, ReadOnlySpan<byte> plain)
            {
                var data = new byte[28 + plain.Length];
                RandomNumberGenerator.Fill(data.AsSpan(0, 12));
                aes.Encrypt(data.AsSpan(0, 12), plain, data.AsSpan(28), data.AsSpan(12, 16), Encoding.UTF8.GetBytes(name));
                return data;
            }

            byte[] Decrypt(string name, ReadOnlySpan<byte> data)
            {
                if (data.Length < 28) throw new InvalidDataException();
                var plain = new byte[data.Length - 28];
                aes.Decrypt(data[..12], data[28..], data.Slice(12, 16), plain, Encoding.UTF8.GetBytes(name));
                return plain;
            }

            byte[] ReadPart(KeptPhoto item, string part)
            {
                Check();
                var name = prefix + item.Info.Id + "-" + part;
                return Decrypt(name, vault.ReadLimited(name, 4194304 + 28) ?? throw new InvalidDataException());
            }

            // writing: told just before the catalog is written, from when its parts may be referred to.
            void Publish(Action? writing = null)
            {
                var data = JsonSerializer.SerializeToUtf8Bytes(photos);
                if (data.Length > CatalogLimit) throw new ServiceException("The private album catalog is full.");
                Check();
                writing?.Invoke();
                vault.Write(catalog, [.. salt, .. Encrypt(catalog, data)]);
            }

            async Task SaveAsync(string remote, string album)
            {
                Check();
                var drive = MediaBrowser(Browser());
                Check();
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
                async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read)
                {
                    Check();
                    stall.CancelAfter(DownloadStallLimit);
                    try
                    {
                        return await read(stall.Token).WaitAsync(stall.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && stall.IsCancellationRequested)
                    {
                        throw new ServiceException("The private copy stopped because nothing came from the Drive for a while.");
                    }
                    finally { stall.CancelAfter(Timeout.InfiniteTimeSpan); }
                }

                var reader = await ReadAsync(ct => drive.OriginalAsync(remote, ct)).ConfigureAwait(false);
                var operation = Guid.NewGuid();
                var id = operation.ToString("N");
                var start = prefix + id + "-";
                var publishing = false;
                try
                {
                    var name = await ReadAsync(ct => drive.PhotoNameAsync(remote, ct)).ConfigureAwait(false);
                    var size = reader.OpenFile(null, remote).Size;
                    if (size > 512L * 1024 * 1024) throw new ServiceException("Private copies are limited to 512 MiB per photo.");
                    vault.Write(pending, operation.ToByteArray());
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var exif = "";
                    var count = 0;
                    byte[]? preview = await ReadAsync(ct => drive.PreviewAsync(remote, ct)).ConfigureAwait(false) ??
                        await ReadAsync(ct => drive.ThumbnailAsync(remote, ct)).ConfigureAwait(false);
                    for (long offset = 0; offset < size;)
                    {
                        var block = await ReadAsync(ct => reader.ReadAsync(offset, ct)).ConfigureAwait(false);
                        Check();
                        if (offset == 0)
                        {
                            exif = PhotoCaptureTime.Describe(block.Bytes);
                            if (size <= 1048576 && block.Bytes.Length == size) preview ??= block.Bytes;
                        }
                        hash.AppendData(block.Bytes);
                        var part = start + count++;
                        vault.Write(part, Encrypt(part, block.Bytes));
                        offset += block.Bytes.Length;
                        progress?.Report((double)offset / size);
                    }
                    var digest = Convert.ToHexString(hash.GetHashAndReset());
                    if (photos.Any(p => p.Digest == digest && p.Info.Album == album))
                        throw new ServiceException("This exact photo is already in that private album.");
                    var hasPreview = preview is { Length: > 0 and <= 1048576 };
                    if (hasPreview) vault.Write(start + "preview", Encrypt(start + "preview", preview));
                    photos.Add(new KeptPhoto(new PrivatePhoto(id, album, name, size), count, digest, exif, hasPreview));

                    // Only once the catalog is being written: a save stopped before that (cancelled, signed out, the
                    // catalog full) left its parts in the vault with nothing pointing at them (review of 15 December).
                    Publish(() => publishing = true);
                    ForgetPending();
                }
                finally
                {
                    reader.Close();
                    // A directory flush can fail after a successful catalog rename. Never delete
                    // blocks that a published index might already reference.
                    if (!publishing)
                    {
                        vault.DeleteAll(start);
                        ForgetPending();
                    }
                }
            }

            async Task ExportAsync(KeptPhoto kept, string path)
            {
                var temporary = DownloadTemporary.For(path);
                var created = false;
                try
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using (var output = new FileStream(temporary, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew, Share = FileShare.None, Access = FileAccess.Write,
                        Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    }))
                    {
                        created = true;
                        for (var index = 0; index < kept.Blocks; index++)
                        {
                            var bytes = ReadPart(kept, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            hash.AppendData(bytes);
                            await output.WriteAsync(bytes, token).ConfigureAwait(false);
                        }
                        if (output.Length != kept.Info.Size || Convert.ToHexString(hash.GetHashAndReset()) != kept.Digest)
                            throw new InvalidDataException();
                        output.Flush(true);
                    }
                    Check();
                    DownloadTemporary.GiveName(temporary, path, () => created = false);
                }
                finally { if (created) File.Delete(temporary); }
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or VaultItemUnreadableException)
        {
            Interlocked.Exchange(ref _albumRefusedAt, Environment.TickCount64);
            throw new ServiceException("The passphrase is incorrect or the private photo data could not be verified.");
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            _album.Release();
        }
    }
}
