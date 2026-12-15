// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>Turns requests from the app into calls on the service.</summary>
public sealed class RequestDispatcher(DADriveService service, Action quit)
{
    /// <summary>The longest any one request may take; most take milliseconds.</summary>
    private static readonly TimeSpan RequestLimit = TimeSpan.FromMinutes(2);

    public async Task<JsonNode?> HandleAsync(string method, JsonNode? parameters, CancellationToken connectionClosed)
    {
        var allowed = method is Methods.GetState or Methods.Ping or Methods.Quit or Methods.LockApp or Methods.UnlockApp
            or Methods.StopListing or Methods.VideoClose or Methods.CancelTransfer or Methods.RetryKeyring;
        var generation = service.AccessGeneration;
        if (!allowed && service.AppLocked) throw new ServiceException("Unlock DA Drive first.");
        var result = await DispatchAsync(method, parameters, connectionClosed).ConfigureAwait(false);
        if (!allowed && (service.AppLocked || generation != service.AccessGeneration)) throw new ServiceException("DA Drive was locked.");
        return result;
    }

    private async Task<JsonNode?> DispatchAsync(string method, JsonNode? parameters, CancellationToken connectionClosed)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(connectionClosed);
        limit.CancelAfter(RequestLimit);
        var ct = limit.Token;

        T Params<T>() => Protocol.FromNode<T>(parameters) ?? throw new ServiceException("The request was not understood");

        switch (method)
        {
            case Methods.LockApp:
                service.LockApp();
                return null;

            case Methods.EnableAppLock:
            case Methods.DisableAppLock:
            case Methods.UnlockApp:
                await service.AuthenticateAsync(method, Params<string>(), ct);
                return null;

            case Methods.GetState:
                return Protocol.ToNode(service.GetState());

            case Methods.Ping:
                return null;

            case Methods.TimersInfo:
                return Protocol.ToNode(MemoryUse.Timers());

            case Methods.MountsInfo:
                return Protocol.ToNode(service.MountsReport());

            case Methods.MemoryInfo:
            {
                var asked = parameters is null ? new MemoryRequest() : Params<MemoryRequest>();
                return Protocol.ToNode(MemoryUse.Report(asked.Compact, asked.Trim));
            }

            case Methods.StartSearch:
                return Protocol.ToNode(service.StartSearch(Params<RemoteIdRequest>().Id));
            case Methods.RegisterComputer:
                return Protocol.ToNode(await service.RegisterComputerAsync(Params<RemoteIdRequest>().Id, ct));
            case Methods.StartListing:
                return Protocol.ToNode(service.StartListing(Params<RemoteIdRequest>().Id));

            case Methods.ListingPage:
            {
                var request = Params<ListingPageRequest>();
                return Protocol.ToNode(service.ListingPage(request.ListingId, request.From));
            }

            case Methods.StopListing:
                service.StopListing(Params<ListingIdRequest>().ListingId);
                return null;

            case Methods.SignIn:
                await service.BeginSignInAsync();
                return null;

            case Methods.CancelSignIn:
                service.CancelSignIn();
                return null;

            case Methods.StartAfresh:
                await service.StartAfreshAsync();
                return null;

            case Methods.RetryKeyring:
                await service.RetryKeyringAsync();
                return null;

            case Methods.SyncDespiteProtonChange:
                await service.SyncDespiteProtonChangeAsync(ct);
                return null;

            case Methods.SignOut:
                await service.SignOutAsync(parameters is null ? false : Params<SignOutRequest>().ForgetFolders, ct);
                return null;

            case Methods.PreviewFolder:
            {
                var request = Params<FolderRequest>();
                return Protocol.ToNode(await service.PreviewFolderAsync(request.LocalPath, request.RemoteFolderId, ct));
            }

            case Methods.AddFolder:
            {
                var request = Params<FolderRequest>();
                return Protocol.ToNode(request.OnDemand
                    ? await service.AddOnDemandFolderAsync(request.LocalPath, request.RemoteFolderId, request.RemoteFolderName, ct, request.Exclusions)
                    : await service.AddFolderAsync(request.LocalPath, request.RemoteFolderId, request.RemoteFolderName, ct, exclusions: request.Exclusions));
            }

            case Methods.RemoveFolder:
            {
                var request = Params<FolderIdRequest>();
                await service.RemoveFolderAsync(request.FolderId, ct, request.KeepFetched);
                return null;
            }

            case Methods.CheckCache:
                return Protocol.ToNode(await service.CheckCacheAsync(Params<CacheRequest>(), ct));

            case Methods.MountAgain:
                await service.MountAgainAsync(Params<FolderIdRequest>().FolderId, ct);
                return null;

            case Methods.SetAvailability:
            {
                var request = Params<AvailabilityRequest>();
                await service.SetAvailabilityAsync(request.Paths, request.Availability, ct);
                return null;
            }

            case Methods.AnswerProgram:
            {
                var request = Params<ProgramAnswerRequest>();
                await service.AnswerProgramAsync(request.Program, request.Allow, ct);
                return null;
            }

            case Methods.SetFolderPaused:
            {
                var request = Params<FolderPausedRequest>();
                await service.SetFolderPausedAsync(request.FolderId, request.Paused, ct);
                return null;
            }

            case Methods.SyncNow:
                service.SyncNow();
                return null;

            case Methods.ConfirmFolderRemoval:
                service.ConfirmFolderRemoval(Params<RemoteIdRequest>().Id);
                return null;

            case Methods.ConfirmMassRemoval:
                var release = Params<MassRemovalRequest>();
                service.ConfirmMassRemoval(release.Direction, release.FolderId, release.Items, release.Shown);
                return null;

            case Methods.DeclineFolderRemoval:
                service.DeclineFolderRemoval(Params<RemoteIdRequest>().Id);
                return null;

            case Methods.DeclineMassRemoval:
                var keep = Params<MassRemovalRequest>();
                service.DeclineMassRemoval(keep.Direction, keep.FolderId, keep.Items, keep.Shown);
                return null;

            case Methods.AskAgain:
                service.AskAgain(Params<FolderIdRequest>().FolderId);
                return null;

            case Methods.RecheckHeldItems:
                service.RecheckHeldItemsOnUsersWord();
                return null;

            case Methods.AcceptHeldDriveItem:
                service.AcceptHeldDriveItem(Params<RemoteIdRequest>().Id);
                return null;

            case Methods.CreateCode:
                return Protocol.ToNode(new CodeAnswer(await service.CreateCodeAsync(ct)));

            case Methods.EnterCode:
                var entered = Params<CodeRequest>();
                await service.EnterCodeAsync(entered.Code, ct, entered.Passphrase, entered.NewPassphrase);
                return null;

            case Methods.ShowCode:
                return Protocol.ToNode(new CodeAnswer(service.ShowCode()));

            case Methods.ForgetCode:
                await service.ForgetCodeAsync(ct);
                return null;

            case Methods.AddNewEncryptedFolder:
                var made = Params<NewEncryptedFolderRequest>();
                return Protocol.ToNode(await service.AddNewEncryptedFolderAsync(made.LocalPath, made.Name, ct));

            case Methods.PreviewArchive:
            {
                var request = Params<ArchivePreviewRequest>();
                return Protocol.ToNode(await service.PreviewArchiveAsync(request.LocalPath, request.Name, request.Encryption, ct));
            }

            case Methods.ArchiveFolder:
                return Protocol.ToNode(await service.ArchiveFolderAsync(Params<ArchiveRequest>(), ct));

            case Methods.UpdateArchive:
            {
                var request = Params<ArchiveCodeRequest>();
                await service.UpdateArchiveAsync(request.FolderId, request.Code, request.Passphrase, ct);
                return null;
            }

            case Methods.UnlockArchive:
            {
                var request = Params<ArchiveCodeRequest>();
                await service.UnlockArchiveAsync(request.FolderId, request.Code ?? string.Empty, request.Passphrase, request.Keep, ct);
                return null;
            }

            case Methods.LockArchive:
                service.LockArchive(Params<FolderIdRequest>().FolderId);
                return null;

            case Methods.KeepArchiveKey:
                await service.KeepArchiveKeyAsync(Params<FolderIdRequest>().FolderId, ct);
                return null;

            case Methods.ForgetArchiveKey:
                await service.ForgetArchiveKeyAsync(Params<FolderIdRequest>().FolderId, ct);
                return null;

            case Methods.RemoveArchive:
                await service.RemoveArchiveAsync(Params<FolderIdRequest>().FolderId, ct);
                return null;

            case Methods.ArchiveSheet:
                return Protocol.ToNode(service.ArchiveSheetOf(Params<FolderIdRequest>().FolderId));

            case Methods.ListDriveArchives:
                return Protocol.ToNode(await service.ListDriveArchivesAsync(ct));

            case Methods.UnlockDriveFolder:
            {
                var request = Params<UnlockDriveFolderRequest>();
                await service.UnlockDriveFolderAsync(request.Id, request.Code, request.Passphrase, ct);
                return null;
            }

            case Methods.AddEncryptedFolder:
                var existing = Params<FolderRequest>();
                return Protocol.ToNode(await service.AddExistingEncryptedFolderAsync(existing.LocalPath, existing.RemoteFolderId, existing.RemoteFolderName, ct, existing.RecoveryHeader));

            case Methods.ShowRecoverySheet:
                return Protocol.ToNode(service.ShowRecoverySheet());

            case Methods.StartRecords:
                await service.StartRecordsAsync(ct);
                return null;

            case Methods.JoinRecords:
                await service.JoinRecordsAsync(ct);
                return null;

            case Methods.StopRecords:
                await service.StopRecordsAsync(ct);
                return null;

            case Methods.AcceptHeldChange:
                var change = Params<HeldChangeRequest>();
                await service.AcceptHeldChangeAsync(change.Id, change.Token, ct);
                return null;

            case Methods.AcceptHeldChanges:
                await service.AcceptHeldChangesAsync([.. Params<HeldChangesRequest>().Changes.Select(c => (c.Id, c.Token))], ct);
                return null;

            case Methods.LookForCopy:
            case Methods.LookForRestore:
            {
                var request = Params<RestoreRequest>();
                if ((method == Methods.LookForCopy) != (request.CopyTo is not null))
                {
                    throw new ServiceException("Choose the folder to make the copy in and preview it again.");
                }

                service.LookForRestore(request.FolderId, request.MomentUtc, request.CopyTo);
                return null;
            }

            case Methods.SaveRestoreReport:
            {
                var request = Params<ReportSaveRequest>();
                return Protocol.ToNode(await service.SaveRestoreReportAsync(request.Path, request.ReportId, ct));
            }

            case Methods.LookForDriveCopy:
            {
                var request = Params<DriveCopyRequest>();
                service.LookForDriveCopy(request.FolderId, request.MomentUtc, request.CopyTo);
                return null;
            }

            case Methods.StartCopy:
            {
                var request = Params<CopyStartRequest>();
                service.StartCopy(request.FolderId, request.MomentUtc, request.CopyTo, request.OldestIfGone);
                return null;
            }

            case Methods.StartRestore:
                {
                    var request = Params<RestoreStartRequest>();
                    service.StartRestore(request.FolderId, request.OldestIfGone);
                }

                return null;

            case Methods.StopRestore:
                service.StopRestore();
                return null;

            case Methods.DismissRestore:
                service.DismissRestore();
                return null;

            case Methods.GetDriveLink:
                return await service.GetDriveLinkAsync(Params<RemoteIdRequest>().Id, ct) is { } link ? Protocol.ToNode(link) : null;

            case Methods.CreateDriveLink:
            {
                var request = Params<DriveLinkRequest>();
                return Protocol.ToNode(await service.CreateDriveLinkAsync(request.Id, request.ExpiresUtc, request.Password, ct));
            }

            case Methods.UpdateDriveLink:
            {
                var request = Params<DriveLinkRequest>();
                return Protocol.ToNode(await service.UpdateDriveLinkAsync(request.Id, request.ExpiresUtc, request.Password, ct, request.KeepExpiry, request.KeepPassword));
            }

            case Methods.RemoveDriveLink:
                await service.RemoveDriveLinkAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.StopSharing:
                await service.StopSharingAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.TopFolderQuestion:
                return Protocol.ToNode(await service.TopFolderQuestionAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.AnswerTopFolder:
            {
                var request = Params<TopFolderAnswer>();
                await service.AnswerTopFolderAsync(request.Id, request.Encrypted, ct);
                return null;
            }

            case Methods.ListSharedIds:
                return Protocol.ToNode(await service.ListSharedIdsAsync(ct));

            case Methods.ListShared:
                return Protocol.ToNode(await service.ListSharedAsync(ct));

            case Methods.ListPeople:
                return Protocol.ToNode(await service.ListPeopleAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.ShareWith:
            {
                var request = Params<ShareWithRequest>();
                return Protocol.ToNode(await service.ShareWithAsync(request.Id, request.Email, request.Editor, ct));
            }

            case Methods.RemovePerson:
            {
                var request = Params<PersonRequest>();
                await service.RemovePersonAsync(request.Id, request.PersonId, request.Pending, ct);
                return null;
            }

            case Methods.ChangeRole:
            {
                var request = Params<RoleRequest>();
                await service.ChangeRoleAsync(request.Id, request.PersonId, request.Pending, request.Editor, ct, request.Email);
                return null;
            }

            case Methods.ResendInvitation:
            {
                var request = Params<PersonRequest>();
                await service.ResendInvitationAsync(request.Id, request.PersonId, ct);
                return null;
            }

            case Methods.ListInvitations:
                return Protocol.ToNode(await service.ListInvitationsAsync(ct));

            case Methods.AcceptInvitation:
            {
                var request = Params<InvitationAnswer>();
                await service.AcceptInvitationAsync(request.Id, request.Token, ct);
                return null;
            }

            case Methods.AnswerAboutEditor:
            {
                var answer = Params<EditorAnswer>();
                await service.AnswerAboutEditorAsync(answer.Email, answer.Editor, ct);
                return null;
            }

            case Methods.TrustChangedKeys:
                await service.TrustChangedKeysAsync(Params<AddressRequest>().Email, ct);
                return null;

            case Methods.DeclineInvitation:
                await service.DeclineInvitationAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.ListSharedWithMe:
                return Protocol.ToNode(await service.ListSharedWithMeAsync(ct));

            case Methods.LeaveShared:
                await service.LeaveSharedAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.VersionLimits:
                return Protocol.ToNode(await service.VersionLimitsAsync(ct));

            case Methods.HistoryBegins:
                return await service.HistoryBeginsAsync(ct) is { } begins ? JsonValue.Create(begins) : null;

            case Methods.SyncWithoutRecordsCheck:
                await service.SyncWithoutRecordsCheckAsync(ct);
                return null;

            case Methods.ReadRecordsNow:
                service.ReadRecordsNow();
                return null;

            case Methods.UpdateSettings:
                await service.UpdateSettingsAsync(Params<SettingsInfo>(), ct);
                return null;

            case Methods.ForgetEncryptedInside:
                var found = Params<FoundEncryptedRequest>();
                await service.ForgetEncryptedInsideAsync(found.FolderId, found.RemoteId, ct);
                return null;

            case Methods.WipeDamageRecords:
                await service.WipeDamageRecordsAsync(ct);
                return null;

            case Methods.WipeJournal:
                await service.WipeJournalAsync(ct);
                return null;

            case Methods.PrivatePhotos:
                return Protocol.ToNode(await service.PrivatePhotosAsync(Params<PrivatePhotoRequest>(), ct));
            case Methods.ReadExif:
                return JsonValue.Create(await service.ReadExifAsync(Params<RemoteIdRequest>().Id, ct));
            case Methods.ComparePhotos:
                return JsonValue.Create(await service.ComparePhotosAsync(Params<string[]>(), ct));
            case Methods.DrivePreview:
                return Protocol.ToNode(await service.PreviewAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.VideoOpen:
                return Protocol.ToNode(await service.OpenVideoAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.VideoRead:
                return Protocol.ToNode(await service.ReadVideoAsync(Params<VideoRead>(), ct));

            case Methods.VideoClose:
                service.CloseVideo(Params<Guid>());
                return null;

            case Methods.DriveThumbnail:
                return await service.GetThumbnailAsync(Params<RemoteIdRequest>().Id, ct) is { } thumb
                    ? JsonValue.Create(Convert.ToBase64String(thumb)) : null;

            case Methods.DriveRoot:
                return JsonValue.Create(service.DriveRoot());

            case Methods.ListDrive:
                return Protocol.ToNode(await service.ListDriveAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.CreateDriveFolder:
            {
                var request = Params<CreateFolderRequest>();
                return JsonValue.Create(await service.CreateDriveFolderAsync(request.ParentId, request.Name, ct));
            }

            case Methods.RenameDriveItem:
            {
                var request = Params<RenameRequest>();
                await service.RenameDriveItemAsync(request.Id, request.NewName, ct);
                return null;
            }

            case Methods.MoveDriveItem:
            {
                var request = Params<MoveRequest>();
                await service.MoveDriveItemAsync(request.Id, request.NewParentId, ct, request.IsFolder);
                return null;
            }

            case Methods.TrashDriveItem:
                await service.TrashDriveItemAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.StartTrashListing:
                return Protocol.ToNode(service.StartTrashListing());

            case Methods.RestoreFromTrash:
                return Protocol.ToNode(await service.RestoreFromTrashAsync(Params<RemoteIdsRequest>().Ids, ct));

            case Methods.DeleteFromTrash:
                return Protocol.ToNode(await service.DeleteFromTrashAsync(Params<RemoteIdsRequest>().Ids, ct));

            case Methods.UploadSharedVersion:
                var replacement = Params<UploadSharedVersionRequest>();
                return JsonValue.Create(service.StartUploadSharedVersion(replacement.LocalPath, replacement.FileId));

            case Methods.Upload:
            {
                var request = Params<UploadRequest>();
                return JsonValue.Create(service.StartUpload(request.LocalPath, request.ParentId));
            }

            case Methods.Download:
            {
                var request = Params<DownloadRequest>();
                return JsonValue.Create(service.StartDownload(request.Id, request.Name, request.LocalFolder));
            }

            case Methods.DownloadFolder:
            {
                var request = Params<DownloadRequest>();
                return JsonValue.Create(service.StartDownloadFolder(request.Id, request.Name, request.LocalFolder));
            }

            case Methods.SignInAsSetUpAccount:
                await service.SignInAsSetUpAccountAsync(ct);
                return null;

            case Methods.UseThisAccount:
                await service.UseThisAccountAsync(ct);
                return null;

            case Methods.PreviewEncryptedFolder:
                {
                    var request = Params<FolderRequest>();

                    return Protocol.ToNode(await service.PreviewEncryptedFolderAsync(request.RemoteFolderId, request.LocalPath, ct, request.RecoveryHeader));
                }

            case Methods.DrivePath:
                return Protocol.ToNode(await service.DrivePathAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.EncryptIntoFolder:
            {
                var request = Params<NotEncryptedRequest>();
                return JsonValue.Create(service.StartEncryptIntoFolder(request.Id, request.Name, request.Shown));
            }

            case Methods.SurveyNotEncrypted:
                return Protocol.ToNode(await service.SurveyNotEncryptedAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.DownloadNotEncrypted:
            {
                var request = Params<DownloadRequest>();
                return JsonValue.Create(service.StartDownloadNotEncrypted(request.Id, request.Name, request.LocalFolder));
            }

            case Methods.MoveNotEncryptedOut:
            {
                var request = Params<MoveRequest>();
                await service.MoveNotEncryptedOutAsync(request.Id, request.NewParentId, ct);
                return null;
            }

            case Methods.TrashNotEncrypted:
                await service.TrashNotEncryptedAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.DocumentAddress:
                return JsonValue.Create(await service.DocumentAddressAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.DocumentKind:
                return JsonValue.Create(await service.DocumentKindAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.DocumentAddressOfPath:
                return JsonValue.Create(await service.DocumentAddressOfPathAsync(Params<LocalPathRequest>().Path, ct));

            case Methods.ExportDocument:
            {
                var request = Params<DocumentExportRequest>();
                return Protocol.ToNode(await service.ExportDocumentAsync(request.Id, request.LocalPath, ct));
            }

            case Methods.OpenPublicLink:
            {
                var request = Params<PublicLinkRequest>();
                return Protocol.ToNode(await service.OpenPublicLinkAsync(request.Url, request.Password, ct));
            }

            case Methods.DownloadPublicLink:
            {
                var request = Params<PublicLinkDownloadRequest>();
                return JsonValue.Create(await service.StartDownloadPublicLinkAsync(request.Url, request.Password, request.LocalFolder, ct));
            }

            case Methods.SetPhotosFavourite:
            {
                var request = Params<PhotosFavouriteRequest>();
                return Protocol.ToNode(await service.SetPhotosFavouriteAsync(request.Ids, request.Favourite, ct));
            }

            case Methods.CreateAlbum:
                return JsonValue.Create(await service.CreateAlbumAsync(Params<AlbumNameRequest>().Name, ct));

            case Methods.RenameAlbum:
            {
                var request = Params<AlbumNameRequest>();
                await service.RenameAlbumAsync(request.Id ?? "", request.Name, ct);
                return null;
            }

            case Methods.DeleteAlbum:
                await service.DeleteAlbumAsync(Params<RemoteIdRequest>().Id, ct);
                return null;

            case Methods.AddToAlbum:
            {
                var request = Params<AlbumPhotosRequest>();
                return Protocol.ToNode(await service.AddToAlbumAsync(request.AlbumId, request.PhotoIds, ct));
            }

            case Methods.RemoveFromAlbum:
            {
                var request = Params<AlbumPhotosRequest>();
                return Protocol.ToNode(await service.RemoveFromAlbumAsync(request.AlbumId, request.PhotoIds, ct));
            }

            case Methods.ImportPhotos:
            {
                var request = Params<PhotosImportRequest>();
                return JsonValue.Create(service.StartImportPhotos(request.Paths, request.AlbumId));
            }

            case Methods.SyncRoots:
                return Protocol.ToNode(await service.SyncRootsAsync(ct));

            case Methods.ItemStates:
                return Protocol.ToNode(await service.ItemStatesAsync(Params<LocalPathRequest>().Path, ct));

            case Methods.DriveItemOfPath:
                return Protocol.ToNode(await service.DriveItemOfPathAsync(Params<LocalPathRequest>().Path, ct));

            case Methods.ListVersions:
                return Protocol.ToNode(await service.ListDriveVersionsAsync(Params<RemoteIdRequest>().Id, ct));

            case Methods.DownloadVersion:
            {
                var request = Params<VersionDownloadRequest>();
                return JsonValue.Create(service.StartDownloadVersion(request.Id, request.VersionId, request.Name, request.LocalFolder));
            }

            case Methods.RestoreVersion:
            {
                var request = Params<VersionRestoreRequest>();
                return JsonValue.Create(service.StartRestoreVersion(request.Id, request.VersionId, request.Name));
            }

            case Methods.AnswerEarlierCopy:
            {
                var request = Params<EarlierCopyAnswer>();
                await service.AnswerEarlierCopyAsync(request.FolderId, request.Choice, request.FilesToTrash, ct);
                return null;
            }

            case Methods.PauseTransfer:
            {
                var request = Params<PauseTransferRequest>();
                service.PauseTransfer(request.Id, request.Paused);
                return null;
            }

            case Methods.CancelTransfer:
                service.CancelTransfer(Params<TransferIdRequest>().Id);
                return null;

            case Methods.ResumeTransfer:
                return JsonValue.Create(service.ResumeTransfer(Params<TransferIdRequest>().Id));

            case Methods.ClearTransfers:
                service.ClearTransfers();
                return null;

            case Methods.StartDriveCheck:
                service.StartDriveCheck();
                return null;

            case Methods.StopDriveCheck:
                service.StopDriveCheck();
                return null;

            case Methods.RestoreDamagedFile:
            {
                var request = Params<DamagedFileRequest>();
                return JsonValue.Create(service.StartRestoreDamagedFile(request.FolderId, request.Path));
            }

            case Methods.CheckForDamageNow:
                service.CheckForDamageNow(Params<FolderIdRequest>().FolderId);
                return null;

            case Methods.CompareWithDrive:
                service.CompareWithDrive(Params<FolderIdRequest>().FolderId);
                return null;

            case Methods.KeepDamagedFile:
            {
                var request = Params<DamagedFileRequest>();
                await service.KeepDamagedFileAsync(request.FolderId, request.Path, ct);
                return null;
            }

            case Methods.Quit:
                quit();
                return null;

            default:
                throw new ServiceException($"Unknown request \"{method}\"");
        }
    }
}
