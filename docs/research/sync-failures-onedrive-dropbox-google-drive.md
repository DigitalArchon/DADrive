# How sync goes wrong: OneDrive, Dropbox and Google Drive

Gathered on 2026-12-03 by web research, to see how people lose data or trust with file sync
software and what DA Drive should do about it. This part covers the three large commercial clients.

Read it for what it is: a list of reports found on public pages, each with its source. Items
marked (R) were read on the page itself; items marked (S) are known only from a search
result's summary of the page, and are less certain. How often something happens is an
impression from how often it turned up, not a count. Nothing here was tested against the
products named. What DA Drive does about these is in the [manual](../../MANUAL.md); this is
the evidence that work started from, kept so it can be checked and added to. Where the text
says "I", that is the researcher speaking of what was and was not read.

---

The search found 50 distinct scenarios, but the evidence is uneven and three gaps matter.

- **Reddit:** it could not be fetched at all, so there are no Reddit sources here.
- **Dropbox forum:** thread pages returned only their titles, so every Dropbox-forum scenario rests on search-result summaries.
- **Clocks and antivirus:** no first-hand case was found for either against the three official clients.

Source markers: **(R)** = the thread or article itself was read; **(S)** = known only from a search-result summary of that page. Frequency labels are impressions, not measurements.

---

### (a) Misunderstanding what sync means

**1. Deleted local files to free disk space, expecting the cloud copy to stay.**
- Outcome: the client deletes the cloud copy too. Recoverable from the cloud bin if noticed in time (about 30 days on personal accounts).
- Frequency: the most common complaint of all; many threads.
- Safeguards: online-only / "Free up space"; OneDrive's confirmation prompt when more than 200 files are deleted at once; the old Google Backup and Sync setting "Ask me before removing items everywhere".
- Sources: https://news.ycombinator.com/item?id=4703943 (R, piyush_soni), https://learn.microsoft.com/en-us/answers/questions/5420679/onedrive-deleted-everything-on-my-desktop-and-i-ca (R)

**2. Deleted the cloud copies to free quota or "undo" an unwanted upload.**
- One user cancelled an upload midway and deleted the uploaded files on the web; an hour later the local files were gone and the bin held folders but no files.
- Another emptied OneDrive because it "kept saying it was almost full".
- Outcome: often permanent.
- Frequency: recurring; went viral in January 2026.
- Sources: https://learn.microsoft.com/en-us/answers/questions/294162/onedrive-deleted-my-computer-files (R), https://news.ycombinator.com/item?id=46493506 (R)

**3. Desktop/Documents "backup" switched on without the user understanding it, then switched off.**
- The files now live under the sync folder; turning backup off leaves empty Desktop/Documents.
- Panicked users then delete the "duplicate" folder or uninstall mid-sync, and that causes the real loss (one user got back 7 GB of 40 GB).
- Dropbox Backup behaves the same way.
- Frequency: very common.
- Safeguards: a "Where are my files?" shortcut; newer Windows builds reportedly offer to move files back.
- Sources: https://learn.microsoft.com/en-us/answers/questions/5420679/onedrive-deleted-everything-on-my-desktop-and-i-ca (R), https://community.dropbox.com/en/discussion/450178/unable-to-stop-or-turn-off-desktop-backup-solved (S)

**4. Treating sync as backup.**
- A deletion or corruption propagates everywhere and is noticed after the retention window.
- Outcome: permanent.
- Frequency: recurring.
- Sources: https://news.ycombinator.com/item?id=41605719 (R), https://news.ycombinator.com/item?id=8101579 (R)

**5. A shared-folder member deletes or drags files out to tidy their own computer.**
- Outcome: deleted for everyone. In one Dropbox case the owner got no alert and found out three months later, past the restore window.
- Synced SharePoint libraries behave the same.
- Frequency: recurring.
- Safeguards: a one-time warning to the person deleting; a "Deleted by" field in the bin; mass-delete emails.
- Sources: https://community.dropbox.com/en/discussion/607837/i-shared-a-folder-and-someone-deleted-the-files (S), https://learn.microsoft.com/en-us/troubleshoot/sharepoint/sync/synced-file-moved-to-recycle-bin (S)

**6. Moved pointer files out of the sync folder, thinking they were the documents.**
- The user moved `.gdoc` stubs out; Drive trashed the cloud documents; he emptied the trash. Years of documents were lost for good.
- Frequency: occasional, but total when it happens.
- Source: https://news.ycombinator.com/item?id=6612854 (R)

### (b) Moving, renaming or unmounting the sync folder or its disk

**7. External drive holding the sync folder unplugged, or not mounted when the client starts.**
- The client reads the missing folder as "user deleted everything" and deletes the cloud copy (one thread: over 100,000 files).
- Restoring on the web was undone once the drive was reconnected and syncing resumed.
- Frequency: recurring on Dropbox; I found no confirmed case for OneDrive or Google Drive.
- Safeguards: all three now have a "can't find your folder" stop state.
- Sources: https://community.dropbox.com/en/discussion/665220/deleted-files-due-to-external-drive-getting-disconnected (S), https://community.dropbox.com/en/discussion/722508/files-disappeared-from-my-dropbox-folder-it-seems-that-more-than-100k-files-were-deleted (S)

**8. Client synced from an empty local folder, cause unknown.**
- "Synced with an empty folder, i.e. deleted everything"; not noticed for over 30 days. Permanent.
- Frequency: occasional.
- Source: https://news.ycombinator.com/item?id=41605719 (R)

**9. Machine restored from an old disk image, snapshot or backup.**
- OneDrive treated the restored old folder as current and removed newer cloud files.
- Another user found the client noticed its folder was "not found" and re-set up from the cloud, which was safe.
- Frequency: recurring among technical users.
- Safeguard: whole-account rollback.
- Source: https://techcommunity.microsoft.com/discussions/onedriveforbusiness/is-onedrive-deleting-newer-files-after-backup-restore/228811 (R)

**10. Long-dormant computer switched back on.**
- Deleted files and folders are resurrected; in one case starting an old device coincided with a 150 GB OneDrive appearing wiped; in another a machine re-uploaded 0-byte versions.
- Frequency: recurring.
- Sources: https://techcommunity.microsoft.com/discussions/sharepoint_general/deleted-filesfolders-reappear-as-they-are-synced-back-online-from-client-onedriv/91330 (R), https://news.ycombinator.com/item?id=37408794 (R)

**11. Moved the sync folder to another disk, or re-linked an existing folder.**
- Dropbox's Move fails across partitions; re-linking either merges or re-downloads.
- Outcome: mostly stuck states or duplicates rather than loss.
- Frequency: recurring.
- Source: https://community.dropbox.com/en/discussion/336573/how-can-i-go-about-re-linking-an-existing-dropbox-folder-stored-on-a-separate-drive (S)

**12. Reorganised large folder trees on one machine while another was still syncing.**
- Outcome: folders with names but no contents; the restore stalled or reported "Couldn't finish restoring". Unresolved.
- Frequency: occasional.
- Source: https://learn.microsoft.com/en-za/answers/questions/5929835/how-to-retrieve-or-restore-onedrive-files-after-mo (R)

**13. Moved files between two accounts, then moved them back before the first move finished.**
- About 2,000 files went missing; recovered only by rolling the whole account back.
- Frequency: occasional.
- Source: https://learn.microsoft.com/en-us/answers/questions/5293242/how-to-recover-onedrive-data-lost-due-to-interrupt (R)

### (c) Account changes, re-linking, reinstalling

**14. Reset, unlinked or reinstalled the client, then re-linked the existing folder.**
- Every file is duplicated: "File-COMPUTERNAME.txt" on OneDrive, "(1)" on Google Drive. The copies had identical size and date.
- One user saw tens of thousands of duplicated music files; another wrote a script to clean up.
- Frequency: very common; this is the main duplicate generator.
- Sources: https://learn.microsoft.com/en-us/answers/questions/3872931/onedrive-various-issues (R), https://randallhelms.substack.com/p/google-drive-went-nuts-and-duplicated (R)

**15. New PC set up, backup enabled on old and new machines.**
- Documents vanished from the old laptop; the new one showed only folders with no files (7,931 files, "16 years").
- Frequency: recurring.
- Source: https://learn.microsoft.com/en-us/answers/questions/5683016/panicked-help-folders-appear-no-files-lost-16yrs (R)

**16. Signed out of or disconnected Google Drive for desktop.**
- Google's help says disconnecting wipes the local Lost and Found folder (where failed uploads are parked) and the streaming cache.
- In one thread a disconnect and reconnect reset mirror mode to stream and about 50 files were deleted.
- Frequency: documented behaviour; few first-hand reports found.
- Sources: https://support.google.com/drive/answer/2565956 (S), https://support.google.com/drive/thread/147487872/mirror-to-stream (S)

**17. Removed from a Dropbox Business team, or remote-wiped.**
- Local files were removed, including a Downloads folder tied in through computer backup.
- A personal account that had been joined to the team was deleted, with a 7-day window for the admin to undo it.
- Frequency: occasional.
- Sources: https://community.dropbox.com/en/discussion/750354/lost-my-desktop-files-after-getting-removed-from-dropbox-business-team (S), https://community.dropbox.com/en/discussion/844764/my-personal-files-were-deleted-after-my-dropbox-account-was-disconnected-from-the-team (S)

### (d) Conflicts and concurrent edits

**18. Mass conflicted copies with no real concurrent editing.**
- One developer found 27,848 conflicted files overnight after a macOS update, with some deletions alongside. Support's advice was to reconcile by hand.
- Frequency: recurring.
- Sources: https://medium.com/@terchris/macos-update-conflict-with-dropbox-a-developers-alert-c99a39495dd2 (S), https://www.karam.io/blog/removing-conflicted-copies-on-dropbox/ (S)

**19. The newest edit lives in the conflict copy.**
- The user keeps working in the "original" and believes work was lost.
- Frequency: common.
- Source: https://community-origin.dropboxforum.com/discussions/101001013/dropbox-has-lost-all-new-versions-of-one-of-my-documents/573468/replies/603981 (S)

**20. Office AutoSave on a synced file.**
- An old document opened as a template is overwritten in place.
- Version history sometimes does not help, because versions depend on the file being closed.
- A colleague's version replaced five hours of Excel work with no trace.
- Frequency: recurring.
- Sources: https://www.ncbar.org/2024/02/27/microsoft-word-template-tips/ (S), https://learn.microsoft.com/en-us/answers/questions/5387160/onedrive-not-showing-previous-versions-of-a-file (S)

**21. Deleted a file on the web, then saved a same-named file locally.**
- The new file "disappeared and was never uploaded".
- Frequency: one report.
- Source: https://news.ycombinator.com/item?id=38562726 (R)

**22. Deleted files keep coming back.**
- Causes named in the thread: another client re-uploads them, stale check-outs, or a filesystem error stops the local delete.
- Frequency: recurring on OneDrive/SharePoint.
- Source: https://techcommunity.microsoft.com/discussions/sharepoint_general/deleted-filesfolders-reappear-as-they-are-synced-back-online-from-client-onedriv/91330 (R)

**23. Two sync tools on the same or nested folders.**
- Reported effects: each uploads the other's placeholders and conflict files.
- Evidence is weak: blogs plus one Microsoft thread where a NAS job caused it.
- Source: https://learn.microsoft.com/en-us/answers/questions/e9850323-f6e2-46a6-b1c1-1ea49013c6f4/onedrive-conflict-with-google-drive-sync (S)

### (e) Special files and names

**24. Git repositories in the sync folder.**
- Conflicted copies inside `.git/refs` break the repository ("bad object", "Reference has invalid format").
- In one case a selective-sync change followed by killing the client deleted 7,800 repository files.
- Frequency: very common among developers.
- Sources: https://news.ycombinator.com/item?id=8440985 (R), https://www.qiancheng.me/post/coding/git-conflicted-copy-err-on-dropbox (S)

**25. Huge numbers of tiny files (`node_modules`, build folders).**
- The client sits on "Processing changes" indefinitely.
- Frequency: recurring, but the sources are fix-it guides, not first-hand threads.
- Source: https://learn.microsoft.com/en-us/answers/questions/5846317/question-about-one-drive-process (S)

**26. Names differing only by case, created on Linux.**
- On Mac or Windows one is renamed "(Case Conflict)"; one server install left hundreds.
- Frequency: recurring for Linux users.
- Source: https://www.linuxquestions.org/questions/linux-general-1/renaming-multiple-files-caused-by-dropbox-892839/ (S)

**27. Names legal on Linux or Mac but not on Windows or SharePoint.**
- Examples: colons (a file named `10:17:18.pdf`), trailing space or dot, reserved names, over-long paths.
- The file exists on the web but never reaches other machines; the client reported "incompatible characters" without saying which file.
- Frequency: common.
- Source: https://www.dropboxforum.com/t5/Dropbox-files-folders/Dropbox-syncing-issues-incompatible-characters/td-p/558375 (S)

**28. Symlinks pointing outside the sync folder.**
- Dropbox stopped following them in 2019, leaving a frozen "(Symlink Backup Copy)". My inference is that users then believed live files were still being backed up; I found no first-hand report of that.
- Frequency: one-off event affecting many Linux and Mac users.
- Sources: https://www.linuxuprising.com/2019/09/dropbox-to-stop-following-symlinks-to.html (S), https://help.dropbox.com/sync/symlinks (S)

**29. Files held open or written in place (Outlook PST, KeePass, SQLite, encrypted containers).**
- Files open in another program failed to upload with no error mark.
- A KeePass database became unreadable after an autosave.
- A VeraCrypt container that preserves its timestamp is never seen as changed.
- Frequency: recurring.
- Sources: https://github.com/Kunzisoft/KeePassDX/issues/1561 (S), https://learn.microsoft.com/en-us/answers/questions/3872931/onedrive-various-issues (R)

**30. Files replaced by 0-byte versions, with version history also gone.**
- 2012; many commenters confirmed, several on Ubuntu clients; one had 2,000 to 2,892 zeroed files.
- Frequency: a cluster in 2011–2012.
- Source: https://news.ycombinator.com/item?id=4703943 (R)

### (f) Placeholders, online-only, selective sync

**31. Copied online-only files to an external drive.**
- The copies were empty. A teacher discovered this six months later, after Dropbox could no longer restore the originals.
- Frequency: recurring.
- Source: https://community.dropbox.com/en/discussion/607040/online-only-files-are-shown-as-zero-bytes (S)

**32. Backed up a placeholder tree, then deleted the originals.**
- Large files had been "replaced with some text files" saying the download failed; data lost in both places.
- Time Machine and cloners skip stubs.
- Frequency: recurring.
- Sources: https://news.ycombinator.com/item?id=37408794 (R), https://talk.tidbits.com/t/major-onedrive-changes-psa/17943 (S)

**33. Selective-sync change interrupted by a crash or kill.**
- The client deleted locally before telling the server; on restart the deletion synced to the cloud.
- 8,343 photos were lost and noticed two months later.
- Dropbox confirmed the bug in October 2014 and blocked old clients.
- Frequency: a confirmed bug with several further reports.
- Sources: https://news.ycombinator.com/item?id=8101579 (R), https://news.ycombinator.com/item?id=8440985 (R)

**34. Recreated a folder with the same name as one excluded by selective sync.**
- Outcome: "(Selective Sync Conflict)" folders, hundreds in one thread, with manual merging.
- Frequency: recurring.
- Source: https://community.dropbox.com/en/discussion/843164/hundreds-of-selective-sync-conflict-folders-created-in-my-dropbox-folder (S)

**35. Vendor-forced move to on-demand files on macOS (OneDrive 2022, Dropbox 2023).**
- Local copies were evicted and external-drive setups broke.
- One Dropbox user suspects empty placeholders were synced over real content (single anecdote).
- Frequency: a one-off event that affected many users.
- Sources: https://www.macrumors.com/2022/02/01/onedrive-mac-unhappy-files-on-demand/ (S), https://community.dropbox.com/en/discussion/859257/this-is-my-experience-with-using-mac-os-file-provider-and-dropbox (S)

**36. Automatic eviction of local copies when disk is low.**
- Files become unreachable offline; not lost.
- Frequency: recurring among travelling users.
- Source: https://drewmadelung.com/onedrive-files-on-demand-and-windows-storage-sense-impact-of-combining-two-features/ (S)

**37. On-demand downloads fail quietly.**
- One user got "tons of spurious write errors" pulling data back out.
- Frequency: occasional.
- Source: https://news.ycombinator.com/item?id=46493506 (R)

### (g) Silent failure: sync stopped and nobody noticed

**38. Sync had been dead for a long time with no prominent warning.**
- A OneNote notebook showed "not synced" for about two years; it was saved only by an old laptop.
- Another user lost two hours of work when an upload was stuck while AutoSave showed as on.
- Frequency: common.
- Sources: https://learn.microsoft.com/en-us/answers/questions/5267227/helllllllppppp-unsynced-onenote-notebook-two-years (R), https://news.ycombinator.com/item?id=37408794 (R)

**39. Linux file-watch limit exceeded.**
- Dropbox on Linux relies on inotify; past the limit, changes go undetected with no visible error. The message appears only when the daemon is run in a terminal.
- Frequency: recurring on Linux.
- Sources: https://www.dropboxforum.com/discussions/101001014/dropbox-filestatus-unwatched-for-all-files-in-dropbox-directory/404835/replies/457943 (S), https://blog.riff.org/2010_09_12_when_dropbox_ignores_files_to_sync_on_linux (S)

**40. Client stopped uploading for months (Google Drive for desktop v84, November 2023).**
- Drives appeared to revert to their May state; trash and activity history did not help.
- Google supplied a recovery tool in v85; users disputed that it worked.
- Frequency: a single incident affecting many users.
- Sources: https://www.theregister.com/2023/11/27/google_drive_files_disappearing/ (R), https://news.ycombinator.com/item?id=38562726 (R)

### (h) Clocks and timestamps

**41. Wrong clock or stale timestamps picking the wrong winner.**
- No first-hand case found for the three official clients. A Microsoft answer names it as a risk for dormant laptops, and a user test with time settings was inconclusive.
- The best concrete evidence is from the third-party Linux OneDrive client: `cp -p` of older-dated content over a synced file made it decide the cloud was newer.
- Sources: https://github.com/abraunegg/onedrive/issues/3868 (S), https://learn.microsoft.com/en-us/answers/questions/5404161/files-suddenly-reverting-to-older-versions (S)

**42. Timestamps rewritten by sync.**
- Folder dates changed to the sync date after a bulk re-sync; browser uploads are stamped with the upload date.
- Outcome: metadata loss only.
- Frequency: recurring.
- Source: https://learn.microsoft.com/en-us/answers/questions/5657748/when-trying-to-sync-my-computer-to-onedrive-after (S)

### (i) Quota and trash

**43. Over quota, so uploads stop, and the warning is misread.**
- A user with a work folder shared into a small personal account assumed the warnings were about the company folder; over a year of work was never uploaded.
- Shared folders count against each member's quota.
- Frequency: recurring.
- Sources: https://www.dropboxforum.com/t5/Dropbox-files-folders/Files-not-synced-are-lost/td-p/314302 (S), https://news.ycombinator.com/item?id=41605719 (R)

**44. Account frozen for being over quota, then emptied.**
- A user bought storage to unfreeze the account and found about eight years of photos gone; the restore "only went back 5 days".
- A frozen account is read-only, so the user cannot delete to get under quota.
- Frequency: recurring on OneDrive's 5 GB tier.
- Source: https://learn.microsoft.com/en-gb/answers/questions/5805892/bought-storage-to-unfreeze-onedrive-now-all-my-pho (R)

**45. Trash purged after 30 days before the loss is noticed.**
- This is the common ending of scenarios 4, 5, 8, 31 and 33.
- Sources: as listed there.

### (j) Client bugs and vendor changes

**46. Operating-system update deleted redirected folders (Windows 10 1809, 2018).**
- Where an older OneDrive client had redirected Documents without moving the files, the update's cleanup removed the originals. Microsoft paused the rollout.
- Source: https://blogs.windows.com/windowsexperience/2018/10/09/updated-version-of-windows-10-october-2018-update-released-to-windows-insiders/ (S)

**47. Vendor dropped a filesystem (Dropbox ext4-only on Linux, November 2018; reversed July 2019).**
- Folders on btrfs, XFS, ZFS and eCryptfs stopped syncing.
- Source: https://www.linuxuprising.com/2018/08/dropbox-client-will-only-support-ext4.html (S)

**48. Miscellaneous client misbehaviour.**
- OneDrive for Mac "promptly deleted every file in my OneDrive folder" before re-downloading hundreds of GB.
- Google Drive URL-encoded every filename.
- OneDrive shared-folder shortcuts turned into web links in 2024–2025.
- Sources: https://news.ycombinator.com/item?id=37408794 (R), https://news.ycombinator.com/item?id=41605719 (R)

### (k) Recovery that did not work

**49. Bulk restore unavailable, stuck or too blunt.**
- OneDrive's whole-account restore needs a subscription and reaches back 30 days; one user saw it stuck at "Waiting... 0%".
- Dropbox's "Restore all" inside a subfolder restored all 12,000 affected files.
- One user with the paid Packrat add-on still had 816 files unrecoverable; support told another the client "can't delete files".
- Frequency: recurring.
- Sources: https://news.ycombinator.com/item?id=8440985 (R), https://learn.microsoft.com/en-us/answers/questions/5267227/helllllllppppp-unsynced-onenote-notebook-two-years (R)

**50. Ransomware-encrypted files synced up.**
- Per-file version restore is impractical for thousands of files, and a rollback can leave the ransomware's filenames.
- I found no first-hand thread; this is from guides and one press article.
- Safeguards: OneDrive ransomware detection plus whole-account restore; Dropbox Rewind.
- Source: https://office-watch.com/2021/beware-ransomware-protection-in-onedrive-isnt-what-microsoft-says/ (S)

### (l) Other

- **Antivirus or cleanup tools deleting files in a synced folder:** widely asserted in guides, but I found no first-hand thread.

---

### Most likely to hurt careless or non-technical users of any sync client

1. Deleting on one side to free space, not knowing it deletes the other (1, 2).
2. The sync folder vanishing (unplugged disk, unmounted share, empty mount point) and being read as "delete everything" (7, 8).
3. Re-linking an existing folder after a sign-out or reinstall and getting every file duplicated (14).
4. Sync silently stopped for weeks or months, by error, sign-out, quota or watch limit (38, 39, 43).
5. A stale machine, restored image or snapshot coming online and reverting or deleting newer cloud state (9, 10).
6. Loss discovered after the trash window, with no bulk undo that works (45, 49).
7. Placeholders mistaken for real files when copying, backing up or unlinking (31, 32).
8. An interrupted change to what is synced, where the client deletes locally before the server knows (33).
9. Names that cannot exist on the other side (case, characters, length), leaving files that never sync and are never clearly named (26, 27).
10. Panic actions during a first sync or after "backup" was enabled: deleting the folder, uninstalling, or moving things mid-sync (3, 12, 15).

Two runners-up for a Linux client: git repositories and other many-small-file trees (24, 25), and files written in place by another program (29).
