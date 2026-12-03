# How sync goes wrong: Proton Drive, Seafile and other clients

Gathered on 2026-12-03 by web research, to see how people lose data or trust with file sync
software and what DA Drive should do about it. This part covers Proton Drive (its own apps and the unofficial ones), Seafile, Nextcloud, Syncthing and others.

Read it for what it is: a list of reports found on public pages, each with its source. Items
marked (R) were read on the page itself; items marked (S) are known only from a search
result's summary of the page, and are less certain. How often something happens is an
impression from how often it turned up, not a count. Nothing here was tested against the
products named. What DA Drive does about these is in the [manual](../../MANUAL.md); this is
the evidence that work started from, kept so it can be checked and added to. Where the text
says "I", that is the researcher speaking of what was and was not read.

---

## Limits of this research

- Reddit could not be reached: the search and fetch tools are refused by reddit.com. Nothing here comes from r/ProtonDrive, r/seafile etc. directly; I only saw Reddit threads second-hand (blogs or reviews citing them).
- Proton has almost no public bug record for its own desktop apps. ProtonDriveApps/windows-drive shows 0 issues. The Proton evidence comes from Proton's own support pages, a Lemmy thread, Trustpilot reviews, Proton's UserVoice board, the rclone tracker and forum, ProtonDriveApps/sdk issues, and the trackers of unofficial Linux clients.
- Many of the unofficial-client items are maintainer self-review findings or changelog entries, not user incident reports. I label them "maintainer-found".
- Source tags: (R) = I read the page itself; (S) = I only saw a search-result summary of it, so details are less certain.
- Frequency notes are my impressions, not counts.

## (a) User misunderstanding of what sync means

1. Deleting local copies "to free space" or "for privacy", expecting the cloud copy to stay.
- What happens: the deletion propagates. On Proton Drive, a delete on Windows/Mac sends the file to Drive Trash; a Mac Trash move removes it from the cloud on all devices.
- Outcome: recoverable from trash while trash lasts; trash still counts against quota.
- Impression: the most common complaint class across every product. Developers' stock reply is "sync is not backup".
- https://proton.me/support/proton-drive-delete-restore-synced-files (R); https://forum.syncthing.net/t/syncthing-deleted-all-files-on-every-device/20518 (R)

2. "Stop syncing this folder" assumed to be harmless.
- Proton Windows: "Remove folder" stops sync and moves the cloud copy to Drive Trash (support page is about 3 years old).
- Nextcloud: unticking a folder in "Choose what to sync" deletes the local copy, including content not yet uploaded; one user lost a confidential folder that was never meant to go to the server.
- Seafile: a user unsynced libraries and deleted the local folders; four libraries then vanished server-side, one (70 GB) not in trash, unexplained.
- Impression: recurring.
- https://proton.me/support/proton-drive-windows-sync-folder (R); https://github.com/nextcloud/desktop/issues/6169 (S); https://forum.seafile.com/t/lost-datas-on-seafile-6-3-4/10654 (R)

3. Restoring a deleted file from the OS recycle bin instead of the cloud trash.
- Proton treats it as a new upload, so it duplicates the original still in Drive Trash. Online-only files skip the recycle bin entirely.
- Impression: documented behaviour; probably common but low harm.
- https://proton.me/support/proton-drive-delete-restore-synced-files (R)

4. One-way folder types and their "revert" buttons (Syncthing).
- "Revert Local Changes" on a Receive Only folder deletes locally added files and the local .sync-conflict copies the user thought were a safety net.
- Impression: occasional.
- https://docs.syncthing.net/v1.22.0/users/foldertypes.html (S); https://forum.syncthing.net/t/failsafe-transition-from-receive-only-to-send-and-receive/14166 (S)

5. "Ignoring" a path is assumed to delete it remotely, or to protect it locally.
- Syncthing: adding an ignore pattern never deletes on peers; a remote directory deletion fails where ignored files remain ("directory has been deleted on a remote device but contains ignored files").
- Opposite failure (maintainer-found, unofficial Proton client): a folder deleted on another device also removed local files that never reached Drive, including an ignored .git.
- Impression: recurring confusion.
- https://forum.syncthing.net/t/send-only-receive-only-not-removing-orphaned-files/25487 (S); https://github.com/narrrl/proton-drive-linux/releases/tag/v3.5.0 (R)

6. Asymmetric deletion semantics confuse users (Proton).
- A 554-vote UserVoice idea says local deletions reach the cloud but cloud-side deletions leave the local copy, which is re-uploaded as a new file once edited or renamed. This is the users' description, not verified by me.
- Impression: widely felt.
- https://protonmail.uservoice.com/forums/932839-proton-drive/suggestions/47548172-sync-file-deletion-between-local-and-cloud-storage (S)

## (b) Moving, renaming or unmounting the sync folder or its disk

7. Disk not mounted when the client starts; the empty mount point is read as "user deleted everything".
- Nextcloud on Linux: encrypted external drive not mounted, the client wiped the server (issue #2350). The thread says Windows notices the missing drive.
- Seafile: USB or network drive disconnected; 70,226 files deleted server-side, then 200 GB re-uploaded on reconnect. Community members call it "exactly the designed behavior".
- Syncthing on Android: encrypted SD card slower to unlock than the app; deletions propagated to the PC. Versioning did not help; the user paid for recovery software.
- Impression: the classic catastrophic scenario; recurring in every product.
- Safeguards:
  - Syncthing's .stfolder marker stops the folder when missing. It is defeated when the marker sits on the bare mount point, or with nested mounts.
  - Unofficial Proton client protondrive4linux now holds deletions back when the root looks empty and 5 or more files are on record.
- https://help.nextcloud.com/t/sync-client-catastrophic-difference-between-windows-and-linux-all-files-deleted/90982 (R); https://forum.seafile.com/t/why-is-seafile-deleting-my-files/5099 (R)

8. User "fixes" the safety stop by hand.
- Syncthing reported "folder marker missing"; the user copied a .stfolder into the now-empty folder. Syncthing took the emptiness as intentional and mass-deleted thousands of files on the source PC. Restore from versions hung.
- Impression: recurring; developers admit the message is unclear to non-technical users.
- https://forum.syncthing.net/t/folder-marker-missing-re-created-it-file-mass-deletion/14346 (R)

9. Synced folder moved to another disk and symlinked back.
- Unofficial Proton client Kation saw the path as "deleted locally" and trashed the Proton copy.
- Related (kosidhar/proton-drive): replacing a previously synced link with a real folder trashed the cloud copies. They were restorable, but share links broke.
- Impression: niche but real; maintainer-found.
- https://github.com/hleroy/kation/pull/7 (R); https://github.com/kosidhar/proton-drive/issues/578 (R)

10. Pointing an existing sync pair at a different folder, or reusing old sync state on a new location.
- Old state is keyed by name or path, so every known path looks deleted on the changed side.
- Seen in protondrive4linux and justinsloan/proton-drive-sync ("changing folders reused the old sync history and deleted files").
- Nextcloud: a restored Windows profile carried the old sync DB and triggered "Remove all files?". Nextcloud now refuses a folder "already being used as a sync folder", citing data loss.
- Impression: recurring across products.
- https://github.com/Murillofilho86/protondrive4linux/pull/86 (R); https://github.com/nextcloud/desktop/issues/7995 (S)

11. Folder unreadable (permissions) treated as empty.
- Seafile seaf-cli recorded an unreadable existing folder as synchronized-and-empty; after permissions were fixed it deleted the library contents on the server.
- protondrive4linux had the same class of bug.
- Impression: one-off reports.
- https://github.com/haiwen/seafile/issues/2172 (S); https://github.com/Murillofilho86/protondrive4linux/pull/86 (R)

12. Folder moved or renamed while the client is configured for the old path.
- Syncthing: "folder path missing", sync stops (safe), but it may recreate empty directories at the old place.
- Seafile auto-unsyncs a library whose local directory cannot be found.
- Outcome: stuck or confusing rather than lossy.
- https://github.com/syncthing/syncthing/issues/4903 (S); https://github.com/haiwen/seafile/issues/730 (S)

## (c) Account/device changes, re-linking, reinstalling

13. Uninstall, wipe local files, reinstall on the same PC (Proton Drive Windows).
- Root folders were deleted locally and in the cloud; the root filled with "Delete conflict" items with no version history. About 100 files had to be rebuilt by hand.
- Support, as quoted by the poster: "This is expected: Proton Drive is designed to synchronize ALL changes, even after long periods of not syncing ... we are unable to revert this behavior."
- Commenters suspect the sync identity or state survives uninstall, so the emptied folder looks like deletions.
- Impression: one well-documented thread; the mechanism suggests it is repeatable.
- https://lemmy.world/post/19006601 (R)

14. Pre-seeding or re-adding an already-populated folder.
- Proton: a user copied files into the Proton folder from Dropbox before first sync on a second machine. Every file and folder was duplicated with a "(# Name clash …)" suffix. Community cleanup scripts exist. A gist author says Proton "can tell that the file is the same, it will still create a duplicate file".
- Nextcloud: re-creating a folder sync gave per-file conflicts, with older server files winning and local ones becoming "conflicted copy".
- Seafile: SFConflict copies after re-attaching restored folders.
- Impression: recurring; for Proton it looks like the best-attested duplicate scenario.
- https://wpexplainer.com/proton-tutorials/proton-review-why-and-how-i-switched-to-proton (R); https://gist.github.com/kayra1/e4872262463bf297e54dbfe1b444ce35 (R)

15. Same files delivered to several machines by another tool, each running the cloud client.
- Syncthing plus Proton Drive: Proton does not recognise the Syncthing-delivered files as the ones already in Drive and creates "(# Name Clash 823da3ff #)" duplicates.
- Impression: niche but clearly reproducible.
- https://github.com/ClockVapor/proton_drive_files_fix (R)

16. Removing and re-adding a folder, or restoring a device with an old database, makes stale data win.
- Syncthing #3876: re-add reset version counters, so a peer's older files overwrote newer ones with no conflict (fixed in 1.6.0).
- #10216: /home restored after an OS reinstall carried the old DB; stale copies beat newer ones on the PC and phone.
- Forum: old config plus empty folders wiped a three-device swarm that had no versioning.
- Impression: recurring.
- https://github.com/syncthing/syncthing/issues/3876 (R); https://forum.syncthing.net/t/copying-old-syncthing-config-led-to-data-loss/20976 (S)

17. Long-offline device comes back.
- Syncthing: a laptop off for two months pushed outdated files over newer work, twice (cause never found; restored from backup).
- Deleted files can be resurrected. Syncthing 2.x forgets deletions after 15 months (6 in the RCs), so a device away longer can undo them.
- Seafile: "a stale client pushing its outdated state".
- Impression: recurring.
- https://forum.syncthing.net/t/how-to-avoid-data-loss/13147 (R); https://github.com/syncthing/syncthing/pull/10023 (S)

18. Sign-out or reinstall of a virtual-drive client with un-uploaded data.
- SeaDrive: reinstall, or logout with cache clearing, reported to trigger mass deletions.
- Proton macOS: sign-out removes the Finder location; files that failed to upload remain only in a timestamped folder under ~/Library/CloudStorage that the user must find by hand. Each sign-out makes another.
- Impression: SeaDrive recurring in its era; Proton documented, with no incident thread found.
- https://forum.seafile.com/t/urgent-files-is-deleted-automatically-when-re-install-seadrive-v-1-0-11-or-1-0-12/12741 (S); https://proton.me/support/drive-macos-guide (R)

19. Switching account or server on the same folder.
- Nextcloud Windows VFS user lost server data when moving the same account from local to remote host (#7425).
- Seafile 9.0.16 fixed auto-unsync when switching between accounts that share a user name.
- Safeguard: the unofficial tool lafontaj/proton-drive-cli-sync aborts a pass on account mismatch.
- Impression: occasional.
- https://github.com/nextcloud/desktop/issues/7425 (S); https://manual.seafile.com/latest/changelog/client-changelog/ (S)

## (d) Conflicts and concurrent edits

20. Two devices edit offline; the loser is silently buried or the conflict copy goes unnoticed.
- KeePass on Nextcloud: an offline phone uploaded its stale .kdbx and the desktop's entries vanished with no conflict copy.
- Syncthing: conflict copies appeared silently on one device only.
- Unofficial Proton client (maintainer-found): the newer version from the other computer "was left only in the version history".
- Trustpilot on Proton: "file conflicts all over the place" (unverified review).
- Impression: very common.
- https://github.com/Kunzisoft/KeePassDX/issues/650 (S); https://github.com/narrrl/proton-drive-linux/releases/tag/v3.5.0 (R)

21. Edit on one side, delete (or folder delete or rename) on the other.
- Syncthing: the modified file reappears on the deleting device.
- MEGA #571: same-name collision between two clients put the original in rubbish and left a 0-byte replacement.
- Seafile 7.0.3 fixed loss of locally added files when another user removed or renamed the folder.
- Unofficial Proton client: an edit made during a scan was deleted because another device had deleted the file.
- Impression: recurring.
- https://github.com/meganz/MEGAsync/issues/571 (S); https://docs.syncthing.net/users/faq.html (S)

22. Local save while the same path is being downloaded or uploaded.
- All Proton-ecosystem third-party clients, maintainer-found:
  - "A new file downloaded by a sync pass may replace a file saved at the same path while it downloaded" (kosidhar #575, title only).
  - "Local edits saved during a download are overwritten" (obsidian-proton-sync #3, title only).
  - A version saved elsewhere in the same second as an upload could be lost permanently (narrrl B254).
  - A local edit overwritten with no conflict copy (NeutronSync #35).
- Impression: every new engine seems to hit this race.
- https://github.com/kosidhar/proton-drive/issues/575 (S); https://github.com/WilhelmZA/protondrive_linux_sync/issues/35 (S)

23. Reorganising folders while several clients sync live; moves mistaken for delete plus create.
- MEGA #1163: after moving parent folders, 6,000–10,000 files landed in sync debris on every device with the hierarchy gone. No staff reply.
- MEGA #1044: moved files ended in the cloud rubbish bin while the client showed "synced".
- Seafile: restructuring with live clients left 1 GB of an expected 55 GB; moves reverted.
- Nextcloud: a virtual file moved up one folder was deleted after sync.
- Impression: recurring.
- https://github.com/meganz/megasync/issues/1163 (R); https://forum.seafile.com/t/seafile-library-restructure-sync-issues-missing-deleted-reverted-files-need-help-to-fix-this/6155 (S)

24. Office-style co-editing through a sync folder.
- Nextcloud: lock files (~$) drive server locks. Reports of the second machine not going read-only (so conflicts), ETag changes on lock/unlock causing re-downloads and conflict copies, and one user's Excel changes not saved.
- Impression: chronic in offices.
- https://help.nextcloud.com/t/automatic-office-file-locking-does-it-work-next-steps/174735 (S); https://github.com/nextcloud/desktop/issues/11391 (S)

25. Conflict detection that ignores content.
- Seafile: batches of SFConflict files that were byte-identical (hash computed differently by mobile/web and desktop).
- Opposite bug (unofficial Proton client): same name and same size treated as identical although content differed.
- Impression: recurring irritation; the opposite bug is rare but lossy.
- https://github.com/haiwen/seafile-client/issues/860 (S); https://github.com/narrrl/proton-drive-linux/releases/tag/v3.5.0 (R)

26. Conflict copies with their own problems.
- Nextcloud by default does not upload "(conflicted copy …)" files, so they stay local-only (per a third-party tool's README).
- Conflict copies from different computers got identical names (narrrl B251).
- A conflict-copy name exceeded the filesystem name limit "so the conflict never settles" (obsidian-proton-sync #23, title only).
- A "Keep both" choice overwrote the local file with the Proton version; the next run then trashed the Proton copy (justinsloan PR).
- https://github.com/justinsloan/proton-drive-sync/pull/1 (R); https://github.com/frischeDaten/nextcloud-sync-doctor (S)

## (e) Special files and names

27. Names differing only by case, created on Linux or web, synced to Windows/macOS.
- Proton's own CLI (sdk #76): downloading a folder with "main" and "Main" to NTFS exits 0 and reports both downloaded, but only one exists. No warning; open with no maintainer reply.
- Nextcloud: "case clash" conflicts, an infinite retry loop on Windows (client 35.0.0), thousands of conflicts from case-only changes.
- Seafile: chained "(case conflict N)" suffixes until paths became invalid and sync stuck at "initializing".
- Syncthing before 1.9.0 could overwrite one file through two case variants; now it raises a case-conflict error.
- Impression: recurring everywhere; directly relevant to a Linux client paired with Windows/Mac peers.
- https://github.com/ProtonDriveApps/sdk/issues/76 (R); https://github.com/nextcloud/desktop/issues/11157 (S)

28. Unicode normalisation (macOS NFD versus NFC elsewhere).
- Proton UserVoice: Korean names produce conflicts, duplicates or sync errors between macOS and Windows/Linux; no Proton reply.
- Nextcloud macOS (#10087, open): files whose server names are NFD were silently DELETED on the server by the File Provider extension; nothing in the main log.
- obsidian-proton-sync #27 (title only): an NFD name on Drive is written NFC locally and then duplicated on Drive.
- Impression: recurring for non-ASCII users; severe when it hits.
- https://protonmail.uservoice.com/forums/932839-proton-drive/suggestions/51184711-normalize-file-names-to-nfc-unicode-on-sync-to-fix (R); https://github.com/nextcloud/desktop/issues/10087 (R)

29. Names legal on Linux but invalid or awkward elsewhere, and names that break the client's own bookkeeping.
- Proton SDK #86 (title only): "Unable to upload folders with [ ] characters".
- justinsloan: names containing "|", leading/trailing spaces or line breaks "broke the internal file lists"; a move of a.txt turned data.txt into "dat".
- Seafile: "invalid on Windows, skip checkout".
- Syncthing: files "out of sync forever".
- kosidhar #536 (security, title only): names from Drive containing ".." or "/" were not checked before becoming local paths.
- obsidian-proton-sync #22 (title only): trailing-dot clashes on Windows.
- Impression: steady background noise; mostly stuck sync, sometimes worse.
- https://github.com/justinsloan/proton-drive-sync/pull/1 (R); https://github.com/ProtonDriveApps/sdk/issues (R, titles only)

30. Path or name too long, especially after encryption or suffixing.
- Cryptomator replaces long encrypted names with .c9s shortening directories; Cyberduck/Mountain Duck then did not display those items at all.
- OneDrive's 259-character path cap bites ciphertext paths sooner.
- Syncthing temp names and versioning timestamps pushed near-limit names over EncFS/eCryptfs limits (eCryptfs about 143 characters).
- Impression: recurring; outcome is stuck or invisible files, not loss.
- https://github.com/iterate-ch/cyberduck/issues/16478 (S); https://github.com/syncthing/syncthing/issues/3338 (S)

31. Symlinks.
- Followed: linked folders outside the sync root get uploaded, and a collaborator can write through them (kosidhar #540, security).
- Skipped: the user is barely told, believes the linked folder is backed up, and the cloud copy is frozen (kosidhar #579).
- Proton CLI (sdk #75, title only): "filesystem upload skips regular files in directories containing symbolic links".
- Syncthing Android cannot create symlinks, so the device stays "Out of Sync" forever.
- zakkoo/proton-drive-sync: startup cleanup could delete a link target's files.
- Impression: recurring for developers (node_modules, venvs, dotfiles).
- https://github.com/kosidhar/proton-drive/issues/540 (S); https://forum.syncthing.net/t/out-of-sync-because-of-symlinks-and-permission-denied/19063 (S)

32. Temp, partial and lock files.
- Proton Windows never syncs .crdownload, .download, .partial, .part, .temp, .tmp. A real document with such an extension silently stays local.
- Nextcloud: folders left behind because of ignored .DS_Store or ~$ files; temp files with mtime 0 rejected.
- Impression: low harm, frequent confusion.
- https://proton.me/support/proton-drive-windows-sync-folder (R); https://github.com/nextcloud/desktop/issues/11283 (S)

33. Git repositories, databases and app-state files inside a sync folder.
- Syncthing maintainers repeatedly see .git/objects with missing data and repos "blended" from two machines; forum consensus is don't.
- KeePass databases: see scenario 20.
- Obsidian workspace files fight between devices; the Proton Obsidian plugin hard-excludes .git and workspace.json.
- Impression: very common among technical users.
- https://github.com/syncthing/syncthing/issues/6800 (S); https://forum.syncthing.net/t/can-syncthing-reliably-sync-local-git-repos-not-github/8404 (S)

34. Big files.
- Proton: "transferring 6GB files took three attempts"; no delta sync.
- Nextcloud: an 888 MB file in an endless 413 retry loop behind a proxy body limit; large uploads "complete" but are 0 bytes or truncated on the server; bad chunks.
- Unofficial Proton client: a large upload under a low upload limit timed out on every attempt and repeatedly took the drive offline.
- Impression: recurring.
- https://mjtsai.com/blog/2024/06/24/icloud-drive-dropbox-and-proton-drive/ (R); https://help.nextcloud.com/t/sync-upload-completes-but-file-size-is-0-or-only-partially-uploaded-on-server/161944 (S)

35. Many small files or huge trees.
- Proton: per-file encryption makes them slow. A UserVoice user reports a 35-minute scan before anything downloads. An rclone bisync user saw a no-change pass grow from 8 to 23 minutes, with overlapping scheduled runs.
- Impression: recurring Proton complaint ("Show sync progress" has 694 votes).
- https://forum.rclone.org/t/automatic-two-way-proton-drive-sync-on-linux-bisync-systemd-tuned-against-429-rate-limits/54290 (R); https://protonmail.uservoice.com/forums/932839-proton-drive?query=sync%20deleted%20files (R)

36. Online-only placeholders meeting other software.
- Backup tools hydrate every Proton or OneDrive placeholder.
- Cryptomator freezes or shows missing folders when the vault's ciphertext is online-only.
- macOS may evict local copies unless pinned.
- Impression: recurring wherever virtual files exist. Not applicable to a client with no virtual drive, except when users put its folder inside another provider's.
- https://forum.duplicacy.com/t/exclude-online-only-files-on-windows-for-cloud-drives-like-onedrive-and-proton-drive/10491 (S); https://community.cryptomator.org/t/onedrive-on-demand-causes-cryptomator-to-freeze/13225 (S)

Not found: I found no sourced incident about hard links for any of these products. I expect hard links to be broken by replace-on-download, but that is my expectation, unsourced.

## (f) Encryption-specific

37. Password forgotten and no recovery method set beforehand.
- Proton: a password reset locks Drive. Only the old password, the recovery phrase or a recovery file unlocks it; otherwise the user is offered "Delete locked drive".
- MEGA: "park" the account and start empty.
- Cryptomator: "I'm afraid you lost your data"; the .bkup key files still need the password.
- pCloud: resetting the Crypto Pass destroys the encrypted files.
- Syncthing untrusted folders: "you are out of luck".
- Impression: constant, in every E2EE product. Permanent loss by design.
- https://proton.me/support/drive-data-recovery (S); https://community.cryptomator.org/t/forgot-vault-password-what-can-i-do/9475 (S)

38. Password change that did not take, and change/reset confusion (Proton).
- A user changed the passphrase, discarded the old one, and found two days later that the change had not applied. Recovery was via the multi-day signed-in reset.
- Commenters stress users do not understand that "change" keeps the keys and "reset" does not.
- Related advice: do not keep the recovery phrase only in Proton Pass.
- Impression: one-off report; the confusion is common.
- https://discuss.privacyguides.net/t/lost-access-to-my-proton-account-because-of-a-bug/23867 (R)

39. The small key or config file is lost, or gets a conflicted copy.
- Cryptomator: masterkey.cryptomator and vault.cryptomator vanished from a Dropbox vault (trash empty), or were deleted with a Google Drive shortcut folder.
- A sync tool produced "vault (conflict …).cryptomator" and unlock failed with "vault file doesn't match the masterkey file".
- Safeguards: automatic .bkup copies beside the originals; regeneration from the recovery key.
- Impression: recurring on the Cryptomator forum.
- https://community.cryptomator.org/t/lost-vault-on-dropbox/14450 (S); https://community.cryptomator.org/t/vault-cryptomator-not-the-same-like-masterkey-cryptomator/9089 (R)

40. Partial or out-of-order sync of an encrypted directory tree.
- Cryptomator: missing or zero-length dir.c9r makes a folder silently disappear from the decrypted view (#4200, no warning). Health Check "repairs" dump contents into LOST+FOUND with names lost. Rename plus sync delay can leave two folder entries sharing one ID, so deleting one empties the other.
- Impression: recurring; the worst of the "encryption plus someone else's sync" class.
- https://github.com/cryptomator/cryptomator/issues/4200 (S); https://community.cryptomator.org/t/recovering-lost-file-name-and-extension/11295 (S)

41. E2EE metadata corrupted by the client's own races (Nextcloud).
- #11036: a lock race while unlocking an encrypted folder, then HTTP 429 from brute-force throttling; the client "proceeded without metadata" 109 times. The folder was unusable, the user deleted it and disabled E2EE.
- Also: renames inside encrypted folders with virtual files corrupt metadata; desktop and Android ended up with different mnemonics; a folder encrypted on desktop could not be opened on iOS.
- Impression: Nextcloud E2EE has a long, recurring record.
- https://github.com/nextcloud/desktop/issues/11036 (R); https://github.com/nextcloud/desktop/issues/7681 (S)

42. The client loses its local key material and behaves as if the data were gone or locked.
- SeaDrive: antivirus removed internal metadata; the client re-synced and dropped the encrypted-library keys (fixed 3.0.14).
- Seafile: an encrypted library reported "Incorrect Password" after server upgrades (no resolution); a library password change still accepted only the old password on a client.
- Syncthing: a password manager autofilled the folder-encryption field, causing a mismatch.
- Impression: occasional.
- https://forum.seafile.com/t/seadrive-client-key-lost-on-encrypted-library/16922 (R); https://forum.seafile.com/t/encrypted-library-password-not-working-after-update/17762 (R)

43. Items that cannot be decrypted are treated as "not there".
- Unofficial Proton client (maintainer-found): "Files on Drive that could not be decrypted were deleted locally because they appeared deleted on Drive". Now left alone, and a pass that would leave nothing on Drive is refused.
- obsidian-proton-sync #13 (title only): one undecryptable share at the root made the folder picker fail for every folder.
- Impression: rare in reports, but a design trap specific to E2EE clients.
- https://github.com/narrrl/proton-drive-linux/releases/tag/v3.5.0 (R)

44. Proton's crypto and format evolution breaking non-official clients.
- 2024: mandatory upload integrity verification; rclone was exempted temporarily.
- June 2026: revisions in the wrong encryption format are rejected.
- rclone 1.75.0 created files with v6 node keys the web app could not read. Proton's advice: delete and re-upload; no server-side migration.
- rclone #9622 (open): folders made by 3.x clients are unresolvable by path, revision uploads fail with "bad key length", and with bisync "local edits don't reach the remote, and the next sync can restore the stale remote copy". Also 422 "Could not verify the nodeKey".
- A user who enabled post-quantum encryption could no longer sync (unanswered).
- Proton's statement: third-party clients are unsupported; after the SDK ships and a grace period, clients must use it or replicate it; a larger breaking crypto change is planned.
- Impression: recurring and ongoing; the main Proton-specific risk for any unofficial client.
- https://forum.rclone.org/t/proton-drive-x-rclone/53609 (R); https://github.com/rclone/rclone/issues/9622 (R)

45. Orphaned drafts ("zombie files") after failed uploads (Proton API).
- A failed upload leaves a draft. Retries fail with "a draft exist" / Code 2500 "already exists", while the revision lookup says 2501 "not found". The name is reserved and cannot be overwritten.
- Workarounds: --protondrive-replace-existing-draft, or purging the parent (destructive).
- Impression: recurring on the rclone forum since 2023.
- https://github.com/rclone/rclone/issues/9622 (R); https://forum.rclone.org/t/proton-drive-copy-failing-repeatedly/52421 (S)

46. Metadata and local-plaintext complaints.
- Reviews note sizes, timestamps, counts and IPs remain visible for Proton, Tresorit, pCloud and Cryptomator (reviews, not incidents).
- A Proton UserVoice commenter objects that synced files stay readable on the device after sign-out.
- An open SDK issue (#88, title only) says the JS SDK's getSeekableStream() "does not check block hashes or the manifest signature".
- https://www.priviy.com/en/blog/cloud-metadata-zero-knowledge-2026 (S); https://github.com/ProtonDriveApps/sdk/issues (R, title only)

## (g) Silent failure: sync stopped or skipped and nobody noticed

47. Client says "synced" while files are pending or skipped.
- Proton (Trustpilot, 2026): it "reported that synchronization was complete while files still appeared to be waiting"; some new files never appeared online.
- Nextcloud Windows 33.0.3: random files skipped with an all-clear status, found only via the browser.
- Nextcloud macOS File Provider: files saved from apps never uploaded; days of work gone after toggling virtual files.
- Impression: recurring; discovered late, which is what makes it costly.
- https://ca.trustpilot.com/review/proton.me/drive (R); https://github.com/nextcloud/desktop/issues/9928 (S)

48. Sync waiting on a question nobody can see.
- Seafile headless client stuck at "Waiting for confirmation to delete files" (the 500-file confirmation exists only in the GUI).
- rclone against Proton appears "stuck" when Proton serves a CAPTCHA it cannot show.
- rclone bisync refused every run after an interrupted one because of a lock file expiring in the year 2226.
- An unofficial Proton client logged users out after each reboot.
- Impression: recurring for daemons and headless setups.
- https://github.com/haiwen/seafile/issues/2779 (S); https://forum.rclone.org/t/automatic-two-way-proton-drive-sync-on-linux-bisync-systemd-tuned-against-429-rate-limits/54290 (R)

49. A behaviour change quietly stops covering data the user believes is synced.
- kosidhar/proton-drive: after symlinks stopped being followed, old records still showed a "synced" emblem and existing users got no notice that their linked folders' cloud copy was frozen.
- Nextcloud (#8291): an E2EE folder was sometimes unticked for sync after reboot and its local contents vanished.
- https://github.com/kosidhar/proton-drive/issues/578 (R); https://github.com/nextcloud/desktop/issues/8291 (S)

## (h) Clocks and timestamps

50. Bad modification times poison sync (Nextcloud desktop 3.4.0).
- The client wrote mtimes of 1970 (some saw 2106) locally and to the server and kept re-uploading. Later clients refused such files ("Cannot sync due to invalid modification time"), looping forever.
- Original timestamps are unrecoverable even after the official repair scripts. Pre-1970 dates are still refused.
- Impression: a major, widely reported incident with a long tail.
- https://github.com/nextcloud/desktop/issues/4378 (S); https://github.com/nextcloud/desktop/wiki/How-to-fix-the-error-invalid-or-negative-modification-date (S)

51. Clock-based decisions.
- Syncthing uses mtime only to pick the conflict loser (skew picks the "wrong" one, but it is kept). Its developers rejected timestamp-based versions because a clock set backwards would cause loss.
- rclone bisync users choose --conflict-resolve newer, which trusts clocks.
- rclone's Proton backend cannot change mtime after upload and has 1-second precision.
- A same-second save race lost a version in an unofficial Proton client.
- Seafile fsck picks the "newest" commit by file mtime.
- Impression: clock trouble is blamed more often than it is proven.
- https://forum.syncthing.net/t/sync-conflicts/14400 (S); https://github.com/syncthing/syncthing/issues/3876 (R)

## (i) Quota, trash, rate limiting

52. Quota full or plan downgraded.
- Proton: device sync stops when over the plan limit. Trash and old versions count toward quota, and space is freed only when trash is emptied.
- Third-party summaries of Proton's page say over-limit data is at risk of deletion after about 12 months; I did not read the official wording.
- A Trustpilot reviewer's bonus storage reverted to 5 GB and sync stopped on phone and new PC.
- An unofficial client used to resend all quota-refused uploads at every reconnect.
- Impression: recurring.
- https://proton.me/support/free-plan-limits (S); https://ca.trustpilot.com/review/proton.me/drive (R)

53. Trash that does not protect as expected.
- Nextcloud (#11270, open): "Move removed files to trash" is ignored on Linux and non-VFS Windows since 3.16.5/3.17; sync-driven deletions are permanent. The maintainer called trash "a best effort feature not a guarantee".
- MEGA: SyncDebris keeps files but loses the folder structure.
- Proton: restoring from trash does not restore broken share links (kosidhar #578). Free plans keep 10 versions or 7 days (third-party figures).
- Seafile: a library bypassed trash.
- Tresorit: reviewers say free-tier deletions skip trash and folder restore was not possible.
- Impression: recurring.
- https://github.com/nextcloud/desktop/issues/11270 (R); https://github.com/meganz/megasync/issues/1163 (R)

54. Rate limiting and anti-abuse.
- Proton: 429s on the auth endpoint when each scheduled run logs in afresh; 429s on folder listing and revision enumeration; CAPTCHA more likely over VPN and at high request volume.
- Proton engineer: "Official apps back off gradually, whereas rclone does not."
- I found no report of an account disabled for bulk use.
- Impression: recurring for third-party clients.
- https://forum.rclone.org/t/proton-drive-x-rclone/53609 (R); https://forum.rclone.org/t/proton-drive-to-many-requests/43299 (S)

55. Inactive free account deleted (Proton).
- Terms of service: free accounts inactive for 24 consecutive months may be deleted, Drive files included (other sources say 12; I did not read the ToS).
- A second-hand report mentions children's accounts deleted after years unused.
- Impression: rare, but permanent.
- https://proton.me/legal/terms (S)

56. Local disk full.
- Unofficial Proton client: "A full disk while saving a file was not reported to the program doing the save" (maintainer-found).
- Seafile server out of space mid-upload left a library looking empty.
- https://github.com/narrrl/proton-drive-linux/releases/tag/v3.5.0 (R); https://forum.seafile.com/t/ran-out-of-disk-space-possible-corruption-and-need-to-clean-up/837 (S)

## (j) Client bugs and updates

57. Toggling sync mode (Nextcloud virtual files).
- Disabling virtual files made the partial local state authoritative: 18,000 files deleted on the server (#6162). In 4.0.0 most of a folder was lost with nothing in trash (#8953).
- With VFS on, files copied into a new sync folder vanish locally and "Delete all files?" appears (#11044).
- Impression: recurring across years.
- https://github.com/nextcloud/desktop/issues/6162 (S); https://github.com/nextcloud/desktop/issues/8953 (S)

58. Unexplained client-initiated mass deletion.
- Nextcloud #1433/#1625: server access logs show DELETEs from the desktop client, local tree intact, no repro.
- Seafile: "files getting randomly deleted", attributed in history to users who did nothing; one reseller stopped selling Seafile over it.
- Proton (Trustpilot): "You leave one laptop showing the file synced. You open another the file is deleted", near-daily; another reviewer says sync "corrupted many of my files". Both unverified.
- Impression: recurring but rarely root-caused.
- https://github.com/nextcloud/desktop/issues/1433 (S); https://forum.seafile.com/t/why-is-seafile-deleting-my-files/5099 (R)

59. An update changes safety behaviour.
- ownCloud 2.9 lost the journal filename on migration, so sync started from a fresh journal.
- ownCloud 6.0 removed the "all files deleted" confirmation entirely ("the server is the source of truth"; restore from server trash).
- Nextcloud's trash regression (scenario 53).
- Syncthing 2.0 DB migration left folders stuck out of sync on deletions for some.
- Impression: every project has done this at least once.
- https://github.com/owncloud/client/issues/11569 (R); https://owncloud.com/changelog/desktop/ (S)

60. Local state database damaged, reset or half-written.
- Syncthing: a DB wipe made stale files look new, giving conflict files everywhere and broken repos.
- obsidian-proton-sync #7 (title only): a torn write of the state file silently discards all sync state.
- narrrl/proton-drive-linux: rebuilding a damaged DB discarded queued uploads; a change could be lost in a power cut after close.
- justinsloan: after a safety stop the history was replaced with an empty one, so "deleted files came back".
- Impression: recurring.
- https://forum.syncthing.net/t/many-sync-conflicts/5154 (S); https://github.com/justinsloan/proton-drive-sync/pull/1 (R)

61. The safety prompt itself misbehaves.
- ownCloud 1.7: user chose "Keep", files were deleted anyway; another pressed Enter by accident and wiped local copies.
- Nextcloud: "Keep Local files" chosen, local folder deleted anyway (no replies, unverified); the warning re-appears every few minutes; false positives after a server upgrade or a single rename.
- Impression: recurring; prompts are confusingly worded and users click through.
- https://github.com/owncloud/client/issues/2579 (S); https://help.nextcloud.com/t/nextcloud-deleted-all-files-from-local-sincronization-folder/181784 (R)

62. Rename or move detection falling back to delete plus re-upload.
- obsidian-proton-sync #2 (title only): "Local renames missed by the rename event become a Drive delete and re-upload", losing history and share links.
- MEGA moves mistaken for deletions (scenario 23).
- https://github.com/MarckFp/obsidian-proton-sync/issues?q=is%3Aissue (R, titles only)

63. Proton answering with slightly stale state (titles only; I did not read these).
- kosidhar #567: "A pass can undo this computer's own change when Proton Drive still answers with the state from before it".
- kosidhar #574: "A sync pass re-creates a folder that's been trashed in Proton Drive, without checking it's still there".
- kosidhar #591: check the item's current parent before trashing or following a move from a listing.
- rclone docs: its cache assumes rclone is the only writer and has no change feed.
- Impression: maintainer-found, Proton-specific; worth testing.
- https://github.com/kosidhar/proton-drive/issues?q=is%3Aissue+data+loss+OR+trashed+OR+deleted+OR+duplicate+OR+conflict (R, titles only)

## (k) Server-side or restore-from-backup events

64. Server restored from an older backup or snapshot.
- Nextcloud clients treat the server as authoritative and delete or revert files created after the backup. Reported after backup restores, a VM host migration and a Proxmox rollback.
- Seafile: the desktop client stalls on libraries with newer local edits until resync (SFConflict copies); SeaDrive needed whole-account resync and one report lost a folder.
- Impression: recurring among self-hosters.
- Safeguard (Nextcloud): admin runs "occ maintenance:data-fingerprint" after a restore; clients then recover client-only files to the server and raise conflicts instead of deleting.
- https://docs.nextcloud.com/server/29/admin_manual/maintenance/restore.html (S); https://help.nextcloud.com/t/server-restored-and-deletes-overwrites-new-local-files/152981 (S)

65. Storage behind the server temporarily missing.
- Nextcloud: an external or SMB storage that failed to mount was presented as an empty folder with HTTP 200. Desktop clients wiped their local copies, including work created during the outage.
- Fixed for local storage by answering 503 StorageNotAvailable; still open for SMB shares in a 2026 issue.
- Impression: recurring 2017–2026.
- https://github.com/nextcloud/desktop/issues/6099 (S); https://github.com/nextcloud/server/issues/65154 (S)

66. A failed, partial or unauthenticated remote listing read as "everything was deleted".
- justinsloan/proton-drive-sync: "If a Proton folder couldn't be listed, its files appeared deleted, and local copies were moved to the trash". A fork guards against an empty listing from expired auth.
- Seafile #179: a server bug wrongly reported a library as deleted and clients unsynced it.
- Impression: every new client seems to hit it once.
- https://github.com/justinsloan/proton-drive-sync/pull/1 (R); https://github.com/haiwen/seafile/issues/179 (S)

67. Server-side corruption surfacing as empty files.
- Seafile "fsck --repair" replaces damaged files with empty ones and may roll HEAD back to an older commit; clients then need resync.
- Nextcloud on S3: 0 kB files spread to clients.
- Recovery often depends on a client still holding good copies.
- https://manual.seafile.com/13.0/administration/seafile_fsck/ (S); https://github.com/nextcloud/server/issues/22437 (S)

## (l) Anything else

68. Other software touching the sync folder or client state.
- Antivirus deleting client metadata (scenario 42); antivirus or leftover locks causing Excel "sharing violation" saves; backup tools hydrating placeholders (scenario 36).

69. Nested or overlapping sync roots.
- Nextcloud: a subfolder given its own sync connection while the root was synced produced duplicates (#6442).
- Syncthing: a mount nested below the synced root defeats the marker.
- narrrl/proton-drive-linux #67 (title only): "Existing local files are hidden when My files mounts over a non-empty directory".
- Proton Windows requires the Proton Drive folder to be empty, "Otherwise sync will not work".
- https://github.com/nextcloud/desktop/issues/6442 (S); https://github.com/narrrl/proton-drive-linux/issues?q=is%3Aissue (R, titles only)

70. A Drive folder deleted from another client leaves this one retrying forever.
- obsidian-proton-sync #33 (title only): "A Drive folder deleted outside the plugin leaves the vault retrying forever, with no way forward".
- Seafile's equivalent is auto-unsync when the library is gone, with an option "Do not un-sync a library when not found on server".
- https://github.com/MarckFp/obsidian-proton-sync/issues?q=is%3Aissue (R, titles only); https://github.com/haiwen/seafile/issues/730 (S)

## Safeguards seen (design ideas)
- Syncthing: .stfolder marker stops the folder if absent (custom marker name possible). Weak when the marker lands on the mount point. Remove-and-re-add is treated as "new", so files merge. Suggested but not adopted: per-share unique markers.
- Nextcloud/ownCloud: "all files deleted?" prompt (config key promptDeleteAllFiles); "Keep" resets the journal. ownCloud 5.0 made the decision mandatory; ownCloud 6.0 removed the prompt. Also data-fingerprint after restore, and 503 for unavailable storage.
- Seafile: confirmation when one sync would delete more than 500 files (delete_confirm_threshold; it hangs headless clients, and newer seaf-cli overrides it to 1,000,000). Options "do not automatically unsync" and "do not unsync when not found on server". "Sync with an existing folder" merges rather than deletes.
- rclone bisync: --max-delete (default 50%) aborts before changes; --check-access needs matching RCLONE_TEST marker files on both sides; --resync is a deliberate, dangerous mode.
- MEGA: local .debris and remote SyncDebris instead of real deletion (structure not preserved); a "stalled issues" list for conflicts needing a human.
- Cryptomator: .bkup copies of the key files, recovery key, Health Check, conflict suffix carried over to the decrypted name.
- Unofficial Proton clients:
  - hold deletions when the root looks empty with files on record;
  - suppress deletes when a scan or listing was incomplete;
  - never follow symlinks, and forget state under them rather than trash;
  - per-pair state keyed by folder identity, discarded if either folder changes;
  - refuse a pass that would leave nothing on Drive;
  - leave undecryptable items alone;
  - abort on account mismatch;
  - confirm above 50 files or 25% of a pair;
  - keep a locally removed file in a recovery folder until its ID is confirmed in Drive Trash.

## Most likely to hurt careless or non-technical users of an e2ee sync client (the researcher's judgement)
1. Forgetting the password with no recovery phrase or file, or resetting instead of changing it: permanent, by design (37, 38).
2. Sync folder's disk not mounted, or folder missing or empty at start, read as "delete everything" (7, 8).
3. Uninstalling or wiping local files and then reinstalling or re-linking, with old sync state or identity surviving (13, 10).
4. Deleting local files to free space, or "removing a folder from sync", without knowing it trashes the cloud copy (1, 2).
5. Pre-seeding or re-adding a populated folder and getting everything duplicated, or older remote versions winning (14, 15).
6. A stale device or restored backup coming back and overwriting newer work or resurrecting deletions (16, 17).
7. Silent non-sync: client says "synced" or is stuck on an unseen prompt, CAPTCHA, expired session or full quota (47, 48, 52).
8. Undecryptable or unlistable remote content, or a failed or stale listing, treated as deletion (43, 66, 63).
9. Names that collide or cannot exist on the other OS: case-only, NFC/NFD, reserved characters; one file silently dropped or deleted (27, 28, 29).
10. Offline edits on two devices where the loser is silently buried or the conflict copy is never noticed, plus save-during-download races (20, 22).
11. For any unofficial Proton client specifically: Proton changing crypto or format and API behaviour, leaving files unreadable or un-updatable, plus orphaned drafts (44, 45).
12. Trusting trash or versions that turn out limited: local trash skipped, structure lost, short free-tier retention, inactive-account deletion (53, 55).
