# Changelog

What changed in DA Drive, for the people who use it. The [manual](MANUAL.md) says how each part works.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/). 1.0.0-rc.1 was the first release candidate for 1.0.0: everything DA Drive did
then is listed under it.

## [Unreleased]

## [1.3.0-beta.4] - 2026-12-27

A small one, about uploading and downloading from the Drive page: a folder says how far it is, its small files go up
first, its upload can be resumed after DA Drive was closed or updated, and Recent activity on the Overview page shows
what was done there. Nothing about how DA Drive keeps your files
has changed: computers on any 1.3.0 beta sync the same account side by side. Proton is told
`external-drive-dadrive@1.3.0-beta+4`.

### Added

- **A folder's upload can be resumed after DA Drive was closed.** One that is not done when DA Drive is closed, updated
  or cut off is on the Drive page's list again the next time, with **Resume**, which sends only what is not on your Drive
  yet. It was forgotten: what had gone up stayed, but the folder had to be chosen again, and the line only then said that
  there was one of its name to resume into. Nothing goes on by itself, and a file that was partly sent starts from its
  beginning. This holds for uploads started with this version, not for one under way in an earlier version as you update.

### Changed

- A folder uploaded from the Drive page goes up smallest files first. Proton's client sends the files behind a large one
  only when that one is nearly done, so with a file of 20 GB at the front all the others waited for hours, and were not
  on your Drive if the upload was stopped.

### Fixed

- Recent activity on the Overview page shows what you upload and download from the Drive page, a whole folder included:
  one line for each, with how far it is, what came of it ("Uploaded 3,400 files"), and from where to where. It showed only
  what sync folders did, so a folder uploaded from the Drive page left no trace there. The lines stay when the Drive page's
  own list is cleared. Saving a copy of a private photo is still not shown, nor is anything from an archive with a code of
  its own while its key is not on this computer.
- A folder being uploaded or downloaded says how much of it is done, how fast it goes and how long it still takes, and
  how far the large file in it is, on a line of its own. It only counted files, so with one of 20 GB among them it stood
  at "19 of 20 files" for as long as that one took. The same is shown on the Archive page and in Recent activity, and
  for a folder downloaded from a public link.
- A folder upload stopped while its folder was still being looked through, or that gave up on a disk that did not answer,
  kept that folder open for some time after. A USB stick it was on could not be ejected meanwhile ("target is busy").
- The list of uploads and downloads of one Proton account was still shown on the Drive page after another account signed
  in, where the first one's session had ended by itself (signed out elsewhere, say) and nothing was set up on the
  computer. It is cleared when another account signs in.

## [1.3.0-beta.3] - 2026-12-26

A folder can be uploaded from the Drive page, and three older faults around uploads, held changes and folders that are
gone from your Drive are fixed. It ships Microsoft's security release of .NET. Nothing about how DA Drive keeps your
files has changed: computers on any 1.3.0 beta sync the same account side by side. Proton is told
`external-drive-dadrive@1.3.0-beta+3`.

### Added

- **Upload a folder from the Drive page.** **Upload a folder…**, beside **Upload…**, copies a folder of this computer
  with everything in it into the folder you are looking at, as one transfer; only files could be chosen before. Nothing
  on your Drive is written over: where a folder of that name is there already, nothing goes into it until you press
  **Resume**, which adds what it does not have; whether a file is there already is told by its content. An upload that
  was stopped, or did not all go up, says so and goes on from there with **Resume** too, in the same folder on your
  Drive or not at all. Links and special files are left out, and the line says how many.

### Fixed

- An import into Photos counts on its transfer line as it goes: the line stayed at the text it began with, so how many
  photos went up, and how many were there already, was not shown.
- Folders made at the top of your Drive at the same moment, soon after DA Drive had started, could be forgotten again as
  made here: the Drive page then asked whether such a folder is one of your encrypted folders, and an upload into it
  failed until that was answered.
- An upload into a folder shared with you shows **Checking** while the file is first read, as other uploads do.
- **A sync folder or archive whose folder on your Drive is gone no longer blocks the rest.** While the Drive folder of
  one on this computer's list was in the trash, or had been deleted for good (in Proton's web app, say), nothing at all
  could be moved to the trash from the Drive page and no other folder could be added to sync ("Try again in a moment",
  for as long as it was on the list); where it had been deleted for good, no folder in the trash could be deleted for
  good either. One that is gone for good, by Proton's own answer, now stops nothing. One in the trash counts as in the
  folder it was in, since it is back there once restored. Where Proton gives no clear answer, DA Drive still refuses.
  Moving to the trash was blocked like this since 1.3.0-beta.1, the other two since 1.0.0-beta.1.
- **An upload stopped at its very end is no longer held as a change nobody made.** Pressing **Stop**, pausing, signing
  out or quitting just as Proton was taking an upload could leave the file on your Drive with DA Drive not knowing it.
  With change records on, every computer then held that file as "recorded by no DA Drive", and **Resume** did not help.
  DA Drive now asks your Drive about exactly the version it had sent, and records it if it is there; before it signs out
  or quits, it waits a moment (a few seconds at most) for uploads that are just ending. The same goes for a folder made
  as an upload was stopped, or as the connection was lost, once **Resume** finds it.
- **A held change no longer counts once its folder is gone.** A change waiting for your answer stayed on the Account
  page, and DA Drive's icon at "needs your attention", also after its folder had gone to the trash or been moved out of
  your sync folders. It is now left out while that is so, by what your own computers recorded and not by the server's
  word, and counts again if the folder comes back. A new item that was held and then deleted elsewhere goes from the
  list too.
- **An archive says when its copy is no longer on your Drive.** It went on saying "Archived as of" its date after the
  copy had been moved to the trash or deleted, in Proton's web app, say. DA Drive now looks every hour, and before an
  update, and says which of the two it is, on the card, the overview and its icon.
- **Three fixes of Proton's own**, from Proton Drive for Windows 3.2.0. Signing out while the sign-in had just expired
  (after the computer slept, say) left the session valid at Proton; it is now ended. A change in a folder could stay
  unseen until the next full reading of the sync folder, where something else in it had just failed. And two parts of DA
  Drive that first used the Drive at the same moment after signing in could close each other's connection.

### Security

- **.NET 10.0.16.** DA Drive is built with, and ships, Microsoft's security release of 8 December (1.3.0-beta.2 had
  10.0.15). Of what it fixes, two faults are in parts DA Drive uses on data that comes from outside: JSON made to use
  up the processor or the memory, and a ZIP file made to say a wrong size, which counts when you open an encrypted
  folder from a downloaded ZIP. The one about certificates on Linux is in a check DA Drive does not use (OCSP).

## [1.3.0-beta.2] - 2026-12-22

Less reporting code, and fewer ways in from outside. DA Drive never sent telemetry or crash reports, but Proton's sync
engine is built with a crash-reporting library (Sentry) that was still shipped, unused, in the AppImage; it is gone,
and the AppImage now takes out the settings known to load code into DA Drive, trace it or turn reporting on. Nothing
about how DA Drive keeps your files has changed: computers on 1.3.0-beta.1 and 1.3.0-beta.2 sync the same account side
by side. Proton is told `external-drive-dadrive@1.3.0-beta+2`.

### Security

- **Sentry is out of the build, and settings from outside are taken out.** Sentry, the crash-reporting library
  Proton's sync engine is built with, is no longer in the AppImage (DA Drive never started it), and the settings built
  in no longer hold the key for Proton's crash reports. The AppImage now starts DA Drive with the .NET runtime's
  diagnostics off whatever was set before, and without `DOTNET_STARTUP_HOOKS`, profilers, diagnostic ports, `OTEL_*`
  or `SENTRY_*` settings, for DA Drive and for the programs it starts; the window and the sync service also refuse
  startup hooks themselves. A request to Proton's addresses for reports, statistics or metrics is refused before it is
  sent. TECHNICAL.md's new **No telemetry** section says what is off and how to check, and lists exactly what each
  request carries.
- **No certificate is fetched from elsewhere.** A server certificate whose chain lacks a certificate is refused as
  it is: DA Drive no longer lets .NET download the missing one from the address the certificate names, which is
  usually plain HTTP to a host of the certificate's choosing. Proton's servers send their whole chain, so nothing
  changes for them.

### Changed

- Requests name DA Drive as `DADrive/<version>`, no longer with `(Linux)` after it: nothing of the computer goes in
  a request.
- `DOTNET_EnableDiagnostics=1` no longer turns the .NET runtime's tracing on through the AppImage. To trace DA
  Drive's programs yourself, start one from its copy in `~/.local/share/dadrive/install`.

## [1.3.0-beta.1] - 2026-12-17

Hardening against ransomware and other harmful programs running as you: what cannot be undone is made to
wait, and an encrypted folder's header is kept on the Drive. The manual has a section of its own on it,
**Ransomware and other harmful programs**, which says what to do if it happens, and TECHNICAL.md what no sync
client can do. And videos played straight from the Drive, a Photos timeline and gallery, private albums, Proton
Computers, what a sync folder leaves out, and transfers that can be paused. Proton is told
`external-drive-dadrive@1.3.0-beta+1`.

**Every computer signed in to the same account moves to 1.3.0-beta.1 at the same time, and none goes back.**
DA Drive does not check this. Going back to 1.2.0-beta.1 on a computer that has run 1.3 has it check every file
again (in an encrypted folder, by comparing each with the Drive, which takes a long time), stops folders with rules
about what they leave out and folders of a Proton Computer from syncing, and leaves its login entry pointing at
the 1.3 AppImage. A computer left on 1.2.0-beta.1 misses every fix below.

### Added

- **Upload now, for a file a program keeps open.** In a folder with files on demand, a file a program has open for
  writing waits until the program closes it, and after two minutes its folder's card names it. The card now offers
  **Upload now**: the file goes up as it is, and again whenever it changes, until the program closes it. It asks
  first, as what the program has not saved yet is not in it.
- **The copies the sync engine keeps are listed.** When two versions of an item meet (two of one name, a removal on
  one side and a change on the other, an edit here while the Drive had a newer one), the engine keeps both, one
  under a new name. Each folder's card on the Folders page now lists those copies, with why and when, known from what
  the engine did rather than from names (engine patch 44). DA Drive deletes neither copy.
- **A copy of a folder as it was, without the Drive history**: on the Drive page, **A copy as it was…** makes a
  copy of a folder of your Drive as it was at a day and time you choose, in a folder on this computer, from the
  versions and the trash Proton itself keeps. It needs no Drive history and no sync folder, so it works on any
  computer signed in to your account, one set up after the others were lost included. Nothing on your Drive is
  changed. A file unchanged since then is copied as it is; one changed since gets its newest version from
  before; one moved to the trash since is copied from there; one made since is left out. What cannot be told
  (a folder in the trash, a file whose versions from before Proton no longer keeps) is left out and listed, with
  what to do, and never guessed. It cannot know what was moved or renamed since (such a file is copied where it
  is now) or what was deleted for good. Encrypted folders are copied in plain on a computer that has the code.
  Where nothing can be copied by itself (every file changed and then trashed, say), it says what is there and
  gives the whole list, each item with what to do. Where two versions of a file were made in the same second,
  it takes neither for the file as it was, and lists the file.
- After a new encrypted folder is made, DA Drive says to **save the recovery sheet again**: the sheet holds a
  folder's header only from when the folder is made, so a sheet saved before does not open it.
- Play a video in a folder with files on demand straight from the Drive, in your usual
  player: open it in your file manager and seek without waiting for the whole download.
  Only the blocks the player needs are fetched, each checked first. Other files are
  downloaded when opened, as before. Should the Drive answer a stream's requests in a way
  DA Drive does not expect, the video is downloaded whole when opened, as any other file,
  instead of failing to open. Choose **Keep on this computer** for offline playback.
  An optional encrypted cache reuses verified blocks, photo previews and metadata.
- Choose what a sync folder leaves out when adding it, written as a `.gitignore` file is.
  What is left out is marked as not synced in your file manager, with the rule. Limit upload and
  download speeds independently in Settings.
- Register, browse and sync folders under Proton Computers.
- Scroll the Photos timeline, select RAW and JPEG groups, compare original files
  by SHA-256 and inspect EXIF details.
- Keep encrypted offline photo copies in private albums with a passphrase of their own.
- **Pause** and **Resume** let you interrupt supported large single-file uploads
  and downloads for up to an hour in the same session. A paused transfer lets the others
  waiting go on, and goes on first when you resume it.
- **Gallery** in Photos shows a page of previews at a time. Find photos in it by name or date,
  filter by media type and review possible duplicates or RAW and JPEG pairs.
  You can zoom and pan in the preview viewer.
- **Check space** shows what is local, kept offline or online only in a folder
  with files on demand. **Trim cache** runs the usual checks when over the target.
- **Play video** in Drive and Photos starts playback without saving the whole file.
  You can seek ahead, including in an MP4 with its index at the end. Playback needs
  `libmpv.so.2` on this computer.
- **View photos** opens a filmstrip with larger verified previews, a full-screen view
  and a slideshow. Arrow keys move between pictures.
- **Download cache per folder** lets you set a space target for files on demand.
  It is off by default. **Keep on this computer** keeps a file available offline.

### Changed

- **The folder of change records on your Drive is now called `DADrive-Records`** (it was `DA Drive records`). The
  first computer of this version that starts with change records on renames it in place; a computer joining finds
  it under either name. A computer still on an earlier version does not find it under the new name: at its next
  write it makes a second folder of the old name, and the computers' records split without a word (each then holds
  the other's changes). Move all your computers to this version together.
- **The warning that the change records folder was removed goes once this computer's records are back in it.** It
  stayed on the Account page until DA Drive was restarted, long after the folder had been made again and filled.
- **Restoring a version on the Drive page is limited.** The version a file has now is not restored (that would only
  make another copy of it). Where your plan keeps no more earlier versions of a file, so that each restore deletes
  the oldest for good, a file's versions are restored at most three times an hour: a program running as you could
  otherwise empty a file's history by restoring again and again, where deleting for good waits three days.
  Putting a folder back to a moment is not limited this way; its look already says where that pushes versions out.
- **Moving something on the Drive page into a folder you share says so.** The move picker says, under its list,
  when the folder chosen is one you share or is inside one: those it is shared with can then see what you move
  there. It asks nothing, and says nothing where the items are in that shared folder already.
- Large single-file transfers show how much has been checked or transferred, the average
  speed and estimated time left. Photos downloads give slow disks time to finish writing.

- **DA Drive deletes for good only what has been in your Drive's trash for three days.** Deleting from the
  trash is the one thing DA Drive does that cannot be undone, and the sync service takes that request from any
  program running as you, not only from the app. Now nothing is destroyed through DA Drive until three days
  after it left your Drive: days in which it is missing from the Drive and from your sync folders, to be
  noticed and restored. The time is Proton's word of when the item went to the trash; an item put back and
  trashed again has been there since the second time. The trash page says the rule, asks only about what a
  yes deletes, says how many items stay, and where nothing can be deleted yet says from when instead of
  asking. This is not a setting, and there is no way round it in DA Drive. **To free space sooner, delete
  the item in Proton's web app.** The days are counted by the earlier of this computer's clock and Proton's, so
  a clock that runs a few minutes fast does not bring the day forward, and they are counted once more just
  before anything is deleted. While this computer's clock is too far from Proton's, or Proton has not given its
  time yet, nothing is deleted for good. Nor is anything moved into a folder that is in the trash, or below one.
- **A request to delete for good that DA Drive refuses is said on the desktop**, with how many items it kept
  and why: they have not been in the trash for three days (and from when they can be deleted), one holds a
  sync folder of this computer, one is an encrypted folder's only header, the clock is wrong, the items were
  not among what the trash was shown with. It is said whoever asked: asked in the app, the Drive page says the
  same, and a notification you did not expect means a program on this computer asked the sync service behind
  your back. Until the desktop has taken the notification it is offered again, and it also stays across the top
  of DA Drive's window until you have seen it there. It is also written to the log.
- **An encrypted folder's header that is gone from the Drive is put back every time.** DA Drive used to stop
  after putting a header back three times since it started, whether the header had been changed or was gone.
  One that is gone is now always put back (five minutes later if it goes again at once, then ten, up to six
  hours), and the folder's card says how many times. The limit of three stays for a header that keeps being
  *changed*, which is what two computers with different codes do to each other.
- **The last header of an encrypted folder is not deleted for good, whichever way this computer has the
  folder's key**: a folder it syncs, one opened on the Drive page with your DA Drive code, or one opened with a
  code of its own for the session (an archive). An item in the trash that cannot be read on this computer, and
  was in such a folder, is kept the same way, since it may be that header; it can be deleted once the folder
  has a header in place.
- **DA Drive's window opens in about half the time.** Its code is compiled when DA Drive is built, no longer
  each time the window opens: from a click on the tray icon to the window took 0.69 seconds on a fast computer,
  and takes 0.36 now. A slower computer takes longer for both, and saves more. The AppImage is about 6 MB larger
  for it.
- **A folder opened on the Drive page shows its items as soon as the sync service has them.** The page asked
  the service for more every third of a second, so a folder appeared up to that much after the service had
  read it, and was marked complete up to that much later again. Each request is now answered as the items come.
- **Less memory and fewer threads in the background.** The tray's process gives back the memory its status
  updates used, half a minute after they stop: after a folder of a thousand files has synced, it keeps about
  8 MiB of its own where it kept about 23. The sync service gives back the lists of folders, the parts of
  videos and the buffers it no longer needs. Together, the service and the tray keep about 29 MiB of their own
  after such a sync, where 1.2.0-beta.1 kept about 49. And DA Drive's programs run without the .NET runtime's
  diagnostics service, which nothing in DA Drive uses: three threads fewer in each, and no socket in `/tmp`
  through which another program running as you could trace the sync service (the manual's **Privacy** says
  more).

### Fixed

- **A hostile Drive server could hand over a file other than the one signed, on a computer that had not seen it
  before.** When the server left out a version's signed details, nothing said where its thumbnails ended and its
  content began: a thumbnail could be served as the file's first block, or a small file's only block as a
  thumbnail, and the file came through every check with other content (security reviews of 18 December). This
  was so for downloads, earlier versions, **Restore** and **A copy as it was…**, on any computer that had not seen
  the file's details before. Such a version must now be laid out as Proton's apps write it (each block but the
  last 4 MiB, at most a thumbnail and a preview, each fetched and found to be one, none on a file with no
  content, and none on a file whose blocks come to nothing once fetched), or it is refused (Proton SDK patch 16). And photos, files shared with you and videos played from the
  Drive were compared with the whole file's signed SHA-1 only where the server said it had checked it: they now
  are whenever the uploader signed one.
- **A folder above a sync folder could be moved to the Drive's trash unnoticed.** The Drive page refused only the
  sync folder's own Drive folder, and a folder above it trashed elsewhere was not noticed: sync went on saying
  **Up to date** while what it sent up went into the trash, to be deleted for good with that folder. The Drive page
  now refuses a folder that holds a sync folder or an archive of this computer, and a sync folder whose Drive
  folder is in the trash, by itself or below another, stops and says so (at every start, and within ten minutes
  while it syncs), and syncs again by itself once that folder is put back.
- **What was held could be lost after a save that failed and a crash.** If the record of held removals could not
  be written (a full disk) and DA Drive was then killed or lost power, the next start held none of them. A change
  not yet saved is now marked, and a start that finds the mark holds every removal until you answer, as for a
  damaged record.
- **A hostile Drive server could have the user's uploads made with keys of its own** (attack A1 of the
  hostile-server plan). Proton's SDK kept a share's key by the share's ID alone, and checked the share's signature
  only when it first read it: a share read for **Shared with me**, where other people's keys are taken as first met,
  could then be given, unchecked, as the top of the user's own folders, and what was uploaded into them was encrypted
  to keys the server held. What others share is now read through an SDK client and cache of its own, so the user's
  own Drive reads such a share afresh, with only the user's own trust, and refuses it.
- **An archive's update that could not end ran on for good.** A change to the archive's copy on the Drive is refused,
  so the update never ends; the card said "Stop the update", but nothing offered that, and the update started again
  at every start of DA Drive, mirroring the folder. The archive's card now has **Stop the update**: what went up
  stays, and the archive keeps the date of its last update that ended.
- **With change records on, an archive's update could end as done with its copy on the Drive changed.** A file
  removed from the archive's copy in the web app was held by the change records, so the sync engine never refused it,
  and once the hold was past its first moments the update ended and was dated. It now does not end while such a change
  is held, and the archive's card says why and what to do.
- **A folder could say "Up to date" after a look at the Drive's changes that failed.** The failure was taken for
  "nothing changed", and an archive's update could end with a change made on the Drive since unseen. A folder is now
  up to date only once the Drive's changes have been read since it started.
- **A folder said "Up to date" while a file in it was being written**, for as long as the writing went on (up to ten
  minutes): the change is kept back from the sync engine until the file is left alone, and the engine's own counts did
  not know of it. An archive's update could end, and be dated, without that change. A change kept back now counts as
  one not yet synced.
- **A Drive-page upload into an encrypted folder could leave a version on the Drive that never existed.** The file's
  SHA-1 was compared with what was read only after Proton's client had made the version, so a file rewritten with as
  many bytes during the upload went up as a mix, and opened with the folder's key on every computer. It is now
  compared before the last part of the file goes, so the upload fails without a version.
- **A change made here could be undone by the Drive's report from just before it** (engine patch 48, a fault Proton's
  own app has too). The engine reads the Drive's reports in batches, and one made just before an upload or a rename of
  its own could be taken in just after it: the file went back to its earlier version or name in the engine's records,
  and the change's own report was then taken for a change made elsewhere. An archive stopped for good, saying its copy
  on the Drive had been changed when it had not; a sync folder brought the older version or name back for a while.
  Such a report is now taken as the change left the file, and anything else it says (a rename made on another
  computer, say) is kept.
- **A copy as it was could take another version's content for the one from then.** A version is asked for by its
  ID, and what comes with it is signed for whatever version the server sends; a hostile server could send the newest
  (a damaged one, say). The size the Drive history recorded for the version from then now binds what comes, and
  another is refused and said; the manual says what remains the Drive's word.
- **A restore stopped part-way could close Restore for that file.** The damage check took what the file held then
  for an edit and recorded it, and Restore was refused, the Drive's copy not matching the new record. A file held as
  damaged keeps the record of what it held when last synced.
- **Restore from Drive could write over a program's save.** A file a program had open, or opened while the Drive's
  copy was being written into it, was written into all the same, and what the program saved could be lost or
  mixed with the Drive's copy. A file a program has open is now refused (close it, then choose again), and so is
  one DA Drive cannot keep other programs out of while it writes (another user's file, or one on a disk without
  leases: download the Drive's copy from the Drive page instead). A program that opens the file to write meanwhile
  waits, and DA Drive stops writing at once; the file then stays held, as it may hold what that program wrote. One
  that only reads it (GNOME's file indexer opens a file that changes) waits until the Drive's copy is in, for up
  to the system's lease time (45 seconds, unless changed), and then reads what is there so far: tried on a GNOME
  desktop, it had stopped every restore of a large file.
- **A new version from the Drive dropped the file's access control list (ACL).** The new version kept the file's
  permissions but not its ACL, so the users named in the ACL lost their access, and the file's group was given the
  most the ACL had allowed anyone in it. The ACL is now kept. And the new version is written for you alone until it
  is whole: it was written with the file's permissions, so the group could read it meanwhile, and in a folder with a
  default ACL it took that ACL and kept it, open to whom it names, where the file had none.
- **Stopping a folder with files on demand deleted the symbolic links and empty folders made there**, which are on
  no Drive, whether or not you chose to keep what was downloaded. They are now kept where the folder was shown, and
  are on that disk before the folder's store is deleted. A folder holding only a name that is not text is not taken
  for an empty one: the removal is refused first, with the advice to rename it, as for any such name.
- **Held removals could be lost when the disk was full.** The mark of a change not saved was kept beside the record
  of what was held, so a disk that could not take the record could not take the mark either, and a restart held
  nothing. A second mark is kept in the runtime folder, the record's mark of being whole is taken away at each change
  (which needs no room on the disk), and a start without that mark, or at which the record cannot be written, holds
  every removal.
- **After a start that held every removal, one let through in the hour before went through again** without asking,
  and still did after you chose **Keep them**. Every removal is now held until you answer, and **Keep them** stands.
- **Keep this version on a damaged file moved or renamed since** lifted the hold without the file getting its new
  time, so it was neither held nor sent up, and nothing said so. It now stays held and DA Drive says why.
- **Export as Markdown could write into a sync folder**, from where the document went up to your Drive as a new
  file, in plain where the Doc was in an encrypted folder. A sync folder and DA Drive's own folders are refused.
- **The choices for an earlier copy of a folder were taken for an archive.** For an archive's folder put back
  from a snapshot, **Bring this folder up to date from the Drive** moved its files to the Trash and **Keep both**
  threw away its records, where DA Drive never changes an archive's folder. Only putting the archive back as the
  folder is is taken.
- **A file on the Drive only could leave sync by a swap of two names** (`renameat2` with `RENAME_EXCHANGE`) in a
  folder with files on demand, when the name asked for was an ordinary one: it took the other item's name, a
  temporary file's say, and its Drive copy went to the trash with nothing left here to download. A swap is now
  checked both ways, as a rename is.
- **An archive whose folder was put back from a snapshot waited for good.** Its card said nothing would happen until
  you chose what to do, and offered nothing to choose. It now offers **Put the archive back as this folder is**, the
  one choice taken for an archive, which goes on with its update.
- **A folder kept because of a change made in it was said to be unreadable.** When a folder removed on the Drive stays
  here because a file in it was changed, its card said "this computer does not allow it to be read or changed". It
  now says why it stays, and that the change goes up first.
- **The normal log could name a file**: a file that could not be compared with the Drive yet, an item in the way of
  a folder with files on demand being removed, and the mount's place in an error of the mount program. None does now,
  and a value a message passes as a path, or an error that quotes a name, is kept out of the normal log whatever
  writes it. The detailed log has them, as before.
- **Bring this folder up to date from the Drive** (for a folder brought back from a snapshot) sent temporary files
  here to the Trash, such as `draft.tmp` or an office program's `~$report.docx`, though sync never touches them. They
  now stay, as what your own rules leave out always did.
- **An edit whose size and time a program put back could be deleted as if it were synced.** In a folder with files on
  demand, **Free up space**, and stopping the folder without keeping its downloads, took a file for the version on your
  Drive by its size and time alone; a program that puts the time back after an edit (`touch -r`, `cp -p`, `rsync -t`,
  an archive unpacked) made its edit look synced, and the only copy was emptied or deleted. The content is now read and
  compared with a verified Drive copy first. A newer Drive version arriving during **Free up space** must pass
  the same check. A local damage check, an unfinished upload or a checksum saved by an older build cannot
  authorize discarding the file: **Free up space** compares such a file with the checksum your Drive holds for
  it first.
- **Conflicting folder renames could separate a file from its Drive history.** If the local name alone
  matched an exclusion for a file inside, DA Drive could send the original to the trash and upload a new
  copy. It now waits for the folder's final path and keeps the original file and its versions together.
- **New pairings could lose their exclusions after a restart.** If the list of folders with exclusions or
  Proton Computers cannot be read, DA Drive keeps the warning and blocks new pairings until it can read the list.
- **Archive updates could miss edits that preserved file size and write time.** DA Drive now compares the
  contents even after a rename and **Delete checksums**. The date advances only after the archive stops.
- **Renaming a file over another could leave old contents on the Drive.** After a checksum reset or an
  archive upgrade, sync could match the new name to the file it displaced. DA Drive now checks which
  Drive file belongs to the local file ID and sends the edited contents with the move.
- **Renaming or swapping folders could leave older files in a completed archive or a synced folder.**
  DA Drive now follows each file's original Drive link through a folder move. This also covers a local
  edit made while another computer renamed the file or its folder, or renamed it as you did here, including a
  file whose Drive version has no checksum, which is fetched to be compared.
- **After Delete checksums, an edit to an old file without a Drive checksum could stay off the Drive.** When the
  file or a folder above it was renamed alike here and on the Drive, or it was not moved at all, or one look at
  the Drive failed, the edit stayed here with the folder up to date. Such a file is now downloaded once to be
  compared. And a file that cannot be compared just then is named on the folder's card and compared again every
  minute, instead of stopping the rest of the folder or being taken as it was.
- **A file the damage check could not read was not said.** It is now named on the folder's card until it can be
  read and checked.
- **A file that could not be read could hide an edit or stop its folder after Delete checksums.** A synced file
  this computer did not let DA Drive read (its permissions, a bad block) while it was moved, here or on another
  computer, was either called up to date with an edit still only here, or stopped the folder's other files from
  syncing. It is now named as not synced until it can be read, and its contents then go up; the Drive keeps the
  version they replace. A record the damage check makes from a file here alone no longer counts as synced.
- **Files moved while DA Drive was not running could be sent up again after Delete checksums.** A file moved on
  another computer looked like one renamed here, and a file renamed here was sent up whatever it held; the other
  computers then fetched it again. DA Drive now checks where the file was when it last synced, and compares a file
  renamed here with the Drive file that moves with it, fetching it when it has no checksum: only other contents
  go up.
- **An edit with its old size and time put back could stay off the Drive after Delete checksums.** Made while DA
  Drive was not running, it was found to differ from the Drive at the next start, but the folder said it was up to
  date until the file next changed. It now goes up, as long as the Drive still has the version last synced; the
  Drive keeps the version it replaces.
- **A Computer folder could keep asking for Compare with the Drive.** A change it waited for, whose item had moved
  elsewhere, was still waited for once the comparison had read the whole folder. It is now let go of then.
- **A comparison could clear a warning for another folder or a newer accepted change.** A comparison
  now covers only changes already waiting when it began. If an older record lacks the folder ID, DA Drive
  keeps the warning until it finds the item or every sync folder has been compared (archives do not count).
- **An archive could keep accepted changes from ever being given up, or stay open itself.** A finished archive,
  which is paused, counted as a folder not running, so a change no sync folder took up was tried for good with its
  folder saying Syncing and nothing else; and a change from an older version kept an unrelated archive's update
  from ending. Archives no longer count for either.
- **A removal or replacement on the Drive could take a local edit to the desktop Trash.** DA Drive keeps
  the file in place if its contents cannot be confirmed or a damage warning is pending. This includes
  edits made while a newer version downloads, even when the file's size and write time stay the same.
- **An edit made while the Drive confirmed an upload could go to the desktop Trash unsynced.** DA Drive now
  checks for edits since it read the file and keeps folders containing unresolved damage in place.
- **An accepted change could be missing while a Computer folder said it was up to date.** The folder now
  stays syncing while the change waits for delivery and shows a warning if repeated deliveries fail.
- **A file copied into a sync folder could be kept twice on a busy computer.** A file copied in that is the same as
  the Drive's file of its name is recognised as that file once the copy has left it alone. That moment was judged by
  the last word of the folder's watcher, which comes through a queue; on a busy computer the word of the copy's last
  writes was still in it, so the file was compared before the copy was done (and with the size it was made with), and
  the time the copy gave it a moment later made it a changed file, kept beside the Drive's under a "Name clash" name.
  The file's own change time now decides, and it is compared as it is.
- **An edit with its time put back, made while a folder was paused or DA Drive was not running, stayed unsynced
  unsaid**, until the damage check's next monthly pass: sync goes by size and time, and the check heard only of writes
  it saw. When a folder starts syncing, the check now looks at each file whose change time moved since it was last
  read. It checks every candidate even when more than 2,000 files changed, and the folder stays busy until
  the check finishes. Choose **Keep this version** to upload an intentional edit.
- **Renaming a file on your Drive only to a temporary file's name sent it to the Drive's trash.** In a folder with files
  on demand without rules, renaming such a file to a name sync leaves out by itself (`report.tmp`, `film.part`) went
  ahead: its Drive copy went to the Drive's trash, and what stayed could not be opened. It is now refused, as a rename
  to a name your rules leave out is, with why; a file that is here leaves sync with its content, which is never freed
  or deleted as synced afterwards.
- **An older DA Drive started on the same computer synced a folder without its rules**, uploading what they left out:
  the folder was kept in the list every version reads, and an older AppImage (started at login, say) read it there
  without the rules. Such folders, and Proton Computers' folders, are now listed where earlier versions do not look;
  and the login entry is made, at each start, to start the AppImage DA Drive was started from, not an older one used
  before.
- **A folder whose name ends in a space was added as its neighbour without the space**: the path chosen was sent with
  spaces trimmed. It is sent as chosen.
- **A program opening many files that are on your Drive only was always answered for good, and by its name.** In a
  folder with files on demand, a program that has many such files downloaded within a minute waits for your answer.
  Allowing or blocking it was for good, and kept by the program's name, which the system cuts to 15 characters and
  which unrelated programs share: allowing one allowed every program of that name. **Allow this time** is now the first
  answer, for that run of the program (and what it starts) until it ends; **Always allow** and **Always block** are kept
  for the program's file (such as `/usr/bin/restic`). A script, whose program file is its interpreter's (Python's, a
  shell's), is answered for that run only. The question names every folder the program opened files of. Answers kept
  before still hold, by name.
- **An answer for a program that could not be kept was taken all the same.** With a hundred programs already allowed
  (or blocked), a new one was let through and then quietly left out of the list; when the settings could not be saved,
  the program had been let through before that failed. The answer is now kept first: one that cannot be kept is
  refused, DA Drive says why, and the program goes on waiting.
- **Settings said "You have changes that are not saved" for good once a program had been allowed or blocked**, and
  then no longer showed settings changed elsewhere. Settings now lists the programs DA Drive keeps an answer for
  (Files on demand, **Programs remembered**), each with **Forget**, and they count for nothing else.
- **A file kept open for writing in a folder with files on demand went up after two minutes**, as it was then,
  perhaps half written, and its folder could then say it was synced; until then the folder called it a file "this
  computer does not allow to be read or changed". It now waits until the program has closed it, however long, and
  after two minutes the folder's card names it as waiting for the program. A file held as damaged was called "not
  allowed" the same way: Proton's engine passed on only the kind of failure when a file could not be read for its
  upload, and now says why (engine patch 43).
- **`dadrive pause` and `dadrive resume` said nothing of the folders done when one failed.** A folder that could not
  be paused stopped the command with its error alone, so what became of the folders before it was not said; and a
  pause that took the sync engine more than five seconds to carry out was "not answered in time" though it was made.
  Each folder is now said as it turned out (done, not done and why, or not known), the command ends with an error if
  any was not done, a pause is given the time the engine has to stop, and one not answered in time is looked at again.
- **A notice the desktop did not take was never offered again.** Why DA Drive is not syncing, that Proton requires an
  update, that a program waits for your answer, that a file did not open or a rename was refused: each was taken for
  said as soon as it was sent, so one sent while the desktop's notification service was not there (just after login,
  or while it restarted) was lost. Each now counts as said once the desktop has taken it, and is offered again about
  half a minute later otherwise, as refused deletions and invitations already were.
- **A file marked "Keep on this computer" looked kept before it had arrived.** In a folder with files on demand, a file
  was marked as kept (the arrow down in your file manager) from the moment you chose to keep it, also while its download
  had not come yet or had failed: without a connection it then did not open. It now shows the cloud (on your Drive only)
  until it has arrived. **Why is it marked so?** and `dadrive state` say where a file's content is, and whether one to
  be kept is still to arrive; they called a file on your Drive only "the same here and on your Drive".
- **A paused folder was counted as up to date.** With one sync folder paused and the others up to date, the overview
  said "Everything is up to date" and counted every folder as synced, the tray showed the green tick and
  `dadrive status` said "Up to date." They now say how many folders are up to date and how many paused ("2 folders up
  to date, 1 paused"), and the tray shows the pause sign. With every folder paused, the overview no longer calls them
  synced. And the reminder of a folder with files on demand left paused for days named it "store" (the folder where
  DA Drive keeps its files) instead of the folder you see.
- **gThumb could not open a picture that was on the Drive only.** In a folder with files on demand, any program with
  "thumb" in its name was taken for a thumbnailer and refused files not downloaded yet, with nothing said; gThumb, an
  image viewer, is named so. A thumbnailer is now known by "thumbnail" in its name (as `…-thumbnailer`), and a picture
  opened in gThumb is downloaded and opens. Browsing a folder of such pictures in gThumb opens many of them, and DA
  Drive asks whether to allow it, as for any program that does.
- **Without a tray, nothing was said on the desktop while the window was closed.** On a desktop with no system tray
  (stock GNOME, or any panel that was restarted), DA Drive started at login said once that it syncs in the background
  and left, and closing its window ended it: from then on nothing said anything on the desktop, not a program waiting
  for your answer to open files on demand (it waited ten minutes, then got "permission denied"), not a deletion DA
  Drive refused, not something shared with you. Now DA Drive stays in the background without an icon and says such
  things by notification, as it does with a tray; a click on the one about a waiting program opens the window at the
  question. The first time, it says that it goes on without a tray. A tray that comes later, or a panel back after a
  restart, gets the icon. **Quit DA Drive** in the window ends it.
- **A file saved into a folder removed on the Drive could stop the whole sync folder.** When a folder was removed on
  the Drive (on another computer, say) and a file in it had just been saved here, Proton's sync engine keeps the save:
  it moves the file out of the folder, to the top of the sync folder, makes it anew on the Drive, and then removes the
  folder. When the engine met the save within a few seconds of it being made, too new to upload for the moment, it
  removed the folder all the same, and lost its own record of the file with it: at its next look it stopped with
  "Database is faulty", the save never reached the Drive, and nothing more in that sync folder was synced. The fault is
  in Proton's engine, and their own app has it too; DA Drive's engine now waits to remove the folder until the file is
  on the Drive (engine patch 42). The manual lists the faults of Proton's code fixed so, to be checked again whenever
  DA Drive moves to a newer version of it.
- **A program writing into a file lost what it saved when the Drive changed the file.** When a newer version of a
  file came from the Drive, or the file or its folder was removed on the Drive, while a program had the file open for
  writing (a database, a log, a disk image, an editor that saves into the file it opened), DA Drive put the newer
  version in its place, or moved the file to the Trash, as it does any file. Windows does not allow that with a file in
  use; Linux does, and the program went on writing into the version taken away. What it saved from then on was only in
  the Trash: it never reached the Drive or the sync folder, and the folder said it was up to date. Now such a file is
  left as it is until the program closes it, and the folder names it meanwhile. A few seconds after the program
  closes it, the Drive's change comes; what the program saved is kept too, both versions, as with any two edits made
  at once. This holds in folders with files on demand as well. Found by comparing other Linux clients for Proton Drive,
  which lose such writes outright.
- Files on demand check the contents of .ts files before streaming them.
  TypeScript and translation files download in full when opened.
- Moving or renaming a folder that stays in sync reapplies path rules to its
  contents. Newly included files start syncing. DA Drive keeps both copies of
  newly excluded items and shows an example in the window and on the desktop.
  A move from Drive waits if an online-only file would become unreachable.
- Recovery from an earlier copy respects folder exclusions. A folder containing
  excluded local items stays in place. The folder card counts local exclusions.
- Files on demand protect excluded files during moves, cache cleanup and removal
  of the sync pair. Turning off the encrypted cache also retires pending writes.
- **Renaming out of sync in a folder with files on demand works as in a folder synced in full.** A rename or
  move to a name your rules leave out, or to a name that is not valid text, takes the item out of sync: it stays
  on this computer, and its Drive copy goes to your Drive's trash. DA Drive refused every such rename; now it
  refuses only one that would take out something that is on your Drive only, which out of sync could no longer
  be downloaded, and says why on the desktop (the program that asked is told only "permission denied").
  Download it first, or change the rule. A file being renamed out of sync is not emptied to free space
  meanwhile. Without rules, a file on your Drive only could be given a name that is not valid text and was then
  out of reach: that is refused too. A second name (a hard link) outside sync is still refused, now with why.
- **Show in DA Drive** opens the correct path under **Computers** after a restart.
- Seeking in a mounted video cancels an unneeded read ahead. Large private photo
  saves show progress and can keep going past the limit for a single request.
- **Show all** makes older transfers and their controls accessible.

- **A folder with something in it that cannot be synced went quiet after a few minutes.** When an item keeps
  failing for a reason that needs you (a file this computer does not let DA Drive read, no room left, a name that
  cannot be used, a folder Proton takes no more items in), the folder says "Not all synced" and names it. The
  sync engine tries such an item again about every minute at first, then leaves longer and longer, up to half an
  hour; DA Drive forgot the item once nothing had been said of it for three minutes. So after some minutes the
  card said nothing, the overview stopped asking for your attention, and the folder said "Syncing" for as long
  as the item kept failing, with the file only on this computer. It never said "Up to date", but it no longer
  said what was wrong. The item now stays named until it is synced. One you delete or move away stops being
  named a few minutes later. The card says such items are tried again "from time to time", which is what
  happens, where it said "every minute or so".
- **A file saved over at the moment its download landed was not uploaded.** When a file came down from the Drive
  and a program replaced it within the instant after (an editor that had the old one open saving just then, a
  script writing what it had waited for), DA Drive did not notice that its download was gone, and took the saved
  file for a second one of the same name, which Proton refused. The folder said "Up to date" for about half a
  minute with the Drive still holding the old content, then "Syncing" without end, and the saved file stayed on
  this computer only. It is now uploaded as a new version, within seconds. The instant is a few thousandths of a
  second on a computer at rest, and longer on a busy one.
- **A file copied into a sync folder could be kept twice though it was the Drive's.** A file that turns up in a
  sync folder and is the same as the Drive's file of its name is taken for that file, with nothing sent either
  way. To tell, DA Drive reads it and compares. When that could not be done to the end just then (the copying
  program gave the file its time at the very moment it was read, or the Drive could not be asked), the file was
  taken for a different one: renamed with "Name clash" in its name and uploaded beside the Drive's. Nothing was
  lost, but the file was there twice. Such a comparison is now made again, for up to half a minute.
- **What is not synced in one folder is said whatever another folder has.** DA Drive kept track of at most a
  thousand failing items for all sync folders together: one folder with that many left another's unrecorded,
  and that other said nothing. Each folder is now kept track of by itself, and one with more failing items than
  are kept says "or more". An item that fails for a lasting reason also stays named when a later try of it fails
  for a passing one (Proton not reached just then).
- **A folder Proton will take no more items in.** Proton lets one folder hold only so many items and says
  nowhere how many (others report about 30,000 files). DA Drive already did not call such a folder up to date;
  what it says is now plain: the folder's card says how many items are not synced, that Proton takes no more
  items in the folder they are in, that they are only on this computer until then, and to move some into another
  folder. Where more than 1,000 items are refused it says "1,000 items or more" (it said 1,000). The Drive page
  says the same when a new folder, an upload or a move into such a folder is refused. A request the Drive did not
  answer in time is said as that, not as "It did not work (TaskCanceledException)".
- A folder in the Drive's trash that cannot be read on this computer, and that holds the Drive folder of one of
  this computer's sync folders, could be deleted for good with the sync folder in it. It is kept, as a folder
  that can be read is.
- An encrypted folder's header that was in the Drive's trash (removed in Proton's web app) could be deleted
  for good from DA Drive's trash page, leaving the folder with no header on the Drive. It is now deleted only
  once the folder has a header in place again; until then it can only be restored.
- Rarely, a file edited here stopped syncing: its folder showed **Syncing** for good, with no reason given, and
  later edits to that file stayed on this computer only. It happened when the Drive reported the uploaded edit
  back in the fraction of a second before Proton's sync engine had recorded the upload as done: the engine took
  its own upload for an edit made elsewhere, and failed every minute to bring it here. The engine now holds such
  a report until the upload is recorded. The fault is in Proton's engine, and their own app has it too. If a folder
  of yours already shows Syncing for good because of it, updating is not expected to clear it: remove the folder and add it
  again (the same folder here and on the Drive). The file then has the Drive's version, and the newer one made
  here is kept beside it as a name-clash copy, which goes up too: copy it back over the file, then delete the copy.
- **Signing out while Proton could not be reached said nothing.** The session was forgotten here, but when the
  request to end it at Proton never got there (no network, Proton not answering at all), Proton's code dropped
  the failure, and DA Drive took the session as ended at Proton when it may still be valid there. It now says
  that Proton did not confirm, as it did when Proton was only slow: end the session in Proton's web settings
  then.


## [1.2.0-beta.1] - 2026-12-14

The first beta of 1.2: archives, a folder of this computer copied to your Drive and updated when you say, plain or
encrypted with your DA Drive code or a code of its own, and found on your other computers; and Photos on a page of its
own. A review of the archive work found thirteen things, all fixed, and a check of those fixes four more, fixed too.
Proton is told `external-drive-dadrive@1.2.0-beta+1`.

### Added

- **Archive**, a page of its own: a folder of this computer copied to your Drive, uploaded once and then left as it
  is until you update it. **Update…** makes the archive a mirror of the folder as it is now, and says so first: what
  was removed from the folder is removed from the archive too (to the Drive's trash). The folder here is never
  changed: whatever Proton's sync engine would change in it is refused, so a change made to the archive on the Drive
  is not brought here, and the card says so. An archive is never one of your sync folders, and is never paused or
  resumed. A plain archive goes into **Archives** at the top of your Drive; an encrypted one is an encrypted folder at
  the top, locked with your DA Drive code or with **a code of its own** (made for it, or a passphrase you choose). For
  one with its own code you choose whether this computer keeps its key, or forgets it once each upload is done; it
  does not start until you say the code is written down elsewhere, since nothing can open it without the code. Its
  recovery sheet holds its header; `dadrive decrypt` opens a download of it with its code. Every archive can be
  **downloaded**, and under **On your Drive** the page lists those made on your other computers (an encrypted one
  leaves a small pointer file in Archives for them to find it by), to download, or to open with their code.
- **Compare with the Drive**, on each folder's card: Proton's sync engine lists the whole folder on your Drive again
  and syncs whatever differs from what it has, as it does by itself when the Drive's change feed has a gap. A change
  that never reached it through the feed (see the change-records fix under Fixed) is found and synced; with change
  records on, what no DA Drive recorded is held, as always. It costs one request for each folder in the sync folder,
  about half a second each, and syncing waits for it, so it runs only when you ask.
- **Open with its code…** on the Drive page, for an encrypted folder that does not open with your DA Drive code (an
  archive with a code of its own, made on another computer or taken off the list): it is browsed and downloaded with
  that code until DA Drive stops. Such a folder now shows as "Encrypted, locked".

### Changed

- **Photos has a page of its own**, in the list on the left below the Drive, instead of a button on the Drive page. It
  works as before, and keeps its place while you use the Drive page.

### Fixed

- Archive preview and upload leave source files and their timestamps alone. The preview and the finished card
  report exclusions. **Ask again** lets you review a removal you declined. Updating an encrypted archive checks
  the file other computers use to find it and replaces it if missing.
- Archives stay separate from sync folders when signing out or returning to the previous release. Signing out
  clears copies of archive codes. Change records for archives with their own codes use encrypted names and
  checksums of encrypted files. Entering your DA Drive code after signing in again restores the archives it
  opens to your recovery sheet. An archive locked with your DA Drive code whose own key is missing from the keyring
  still opens, downloads and updates with the code. A list of archives that does not fit the sync folders' sets the
  archives aside, and only them: the sync folders go on.
- With change records on, a held change you accepted, or one let through once another computer's record of it
  arrived, could fail to reach its sync folder, which then said it was up to date without it. A new file appearing in the folder while accepted changes waited to be passed on (Proton's
  own download file is enough) had DA Drive compare it with the Drive's files, and that comparison was taken for the
  accepted changes having been passed on. Only what the sync engine is shown now counts. If you had change records
  on, use **Compare with the Drive** once on each sync folder after updating: it finds and syncs a change missed so.
- A change made on the Drive page could be missed by a sync folder until its next look at the Drive's change feed:
  sync folders share one reading of the feed for a few seconds, and one taken just before the change was still
  handed out after it.
- With change records on, an answer about an item that could not be read (not the JSON the Drive sends, a body that
  ends too soon) counted as a try at passing an accepted change on, and after enough of them, the change was given
  up. It now counts as no answer, as a dropped connection does.
- Nemo could show a folder's marks without knowing it was a sync folder, or one with files on demand, when Nemo
  connected to DA Drive and the first answer arrived before Nemo's own "connected": what it had just learned was
  forgotten again.

## [1.1.0-beta.1] - 2026-12-13

The first beta of 1.1: folders with files on demand, Proton Photos, Proton Docs written as Markdown, and downloads
from a public link someone gave you, besides a copy of a folder as it was. Everything four reviews of the work since
beta.3 found is fixed (the third and fourth, of 12 December, looked for lost files, account boundaries, untrusted
content and interrupted work; what they changed in the new features is said with each below). Proton is told
`external-drive-dadrive@1.1.0-beta+1`.

### Added

- **A copy of a sync folder as it was, in another folder.** "Put back as it was…" on a folder's card now also offers
  to make a copy of the folder as it was at the moment chosen, in a folder on this computer you choose (outside your
  sync folders), instead of putting the folder itself back. Nothing on the Drive or in the sync folder is changed. The
  copy holds what the Drive history knew was there then, each file at its version from then and with its date from
  then; files in Proton's trash are copied too, and an encrypted folder comes out in plain. You see what it would
  hold first. Stop gives control back within seconds, and Resume goes on from what had arrived.
- **The full list of what a put-back or a copy did not do as asked.** The panel lists at most a hundred lines, now
  in a box of their own, and says how many more there are; **Save the full list…** saves every file left out, given
  another version, not fetched or left as it is, as a CSV file to sort in a spreadsheet. A folder download that does
  not all arrive now knows every file that did not, not only the first. The list saved is the one that was on show
  when you pressed the button: if another put-back or copy has ended by the time you chose a place, nothing is saved
  and DA Drive says so. It goes into the folder you chose and DA Drive checked, also if that folder's name leads
  elsewhere by the time the list is whole.
- **Folders with files on demand**: a Drive folder added this way is listed in full at a place you choose, and a file is
  downloaded, and checked whole, only when a program opens it; **Keep on this computer** and **Free up space** for a
  file or a folder, on its card, in Nemo, Files and Dolphin (with marks for what is on the Drive only and what is
  kept) and on the command line (`dadrive keep|free|auto`). Proton's sync engine runs in its own on-demand mode over a
  copy of DA Drive's, shown through FUSE by a small Rust program of DA Drive's (`dadrive-mount`, with fuser and the
  distribution's `fusermount3`). Thumbnailers, search indexers and file-type sniffing are refused files that are not
  here, and so is a file manager making a thumbnail itself when its thumbnailer is refused (Nemo does); a program
  that opens many at once waits for you to allow or block it, and the question stays until you answer it (the
  program is given no more such files meanwhile). Earlier versions never see such a
  folder. Some ways of doing it follow kosidhar/proton-drive-linux (MIT): which programs are background readers, how
  file managers are told of what arrives behind the mount, and GNOME's record of a failed thumbnail. The place such
  a folder is shown at counts as a sync folder where it matters: a copy of a folder as it was is not made there, the
  full list of an encrypted folder is not saved there, and no folder is shown where a copy is being made. A walk
  through a large Drive on the mount (a search, a backup) stays within the files a program may hold open, which it
  ran into past about half a million items.
  - *Stopping such a folder* asks whether to keep what was downloaded, as ordinary files where the folder was shown.
    Either way, files you changed or made there that had not reached your Drive are kept: they are the only copies.
    Nothing is moved onto a file that is there. A removal that is cut short (the disk fails, the computer goes off)
    leaves a folder that is never synced again, so that a store taken apart halfway is not read as files you
    deleted; DA Drive finishes it at its next start, or when you choose **Stop syncing** again. Nothing mounted
    inside DA Drive's own copy is touched. Kept on another disk, a file is copied there under a name of its own, and
    DA Drive lets go of its own copy only once the file, its name and its folders are written to that disk; a file
    of yours that happens to have such a name is never taken for a leftover of an earlier go. Files are kept on any
    disk: one that has no way to write a folder's names, or whose rename cannot refuse to write over a file (NFS,
    NTFS, sshfs), or a folder above that you may not list, does not stop it.
  - *Freeing a file's space never empties an edit.* The file is looked at again once no program can have it open, a
    file opened to be replaced is emptied only once its lock is held (an open that fails leaves it as it was), and
    **Keep** or **Free up space** chosen while a file is arriving stays chosen.
  - *Whose the folders are.* Their list names its account itself, and they are synced with that account only; a list
    that names another account than the sync folders', or none, is set aside and nothing in it is synced. Signing out
    unmounts them (what was downloaded stays for the same account to sign in again), and another account taking the
    computer over removes them, keeping what was downloaded. A request to mount one that arrives after you signed
    out mounts nothing.
  - *Shown whenever you are signed in.* Such a folder is shown from when its account is signed in until it is signed
    out, whether or not it syncs just then: with DA Drive started without a connection, or the folder paused, it
    still lists everything in it and opens what was downloaded, and a file that is on the Drive only is refused at
    once until it syncs again. The notice says which it is: the folder is paused, Proton cannot be reached, syncing
    waits for your answer to a question, or the folder is still starting.
- **Proton Photos on the Drive page**: the timeline, favourites and albums, previewed and downloaded as files and
  folders are (an album as a folder); favourites marked and unmarked; albums made, renamed, deleted, and photos put
  into and taken out of them; and **imports that skip what is there already** (Proton's own check by name and
  content), into the timeline or an album, with when each photo was taken read from its EXIF. What an import opens
  is the file it found: a photo whose name leads to another file by the time it is its turn (a link put in its
  place) is not imported. Proton's SDK, in
  its Photos operations, disposed the address key that every other check of your address uses; DA Drive gives it
  a copy of its own (engine patch 35), found when Photos were tried on a real account.
- **A Proton Doc can be written as Markdown**: **Export as Markdown…** on the Drive page, for a Doc of your own Drive.
  The document is read here, from Proton's Docs service, and written the way Proton's own "Download as Markdown"
  writes it. Where Proton's leaves images out, a picture held in the document is kept, and a picture at an address on
  the web is written as a link to it, so that opening the exported file fetches nothing from a server the document
  names. Its key is taken only if
  it is signed by the item's key or yours, and every change in it is checked against its author's signature before
  anything is written; changes by people DA Drive has no trusted key for are written and named. A small Rust library
  of DA Drive's own does the reading, with yrs, the Rust implementation of Yjs, built in the pinned builder with
  its crates locked by checksum. The changes are put together in a program of its own (`dadrive-docs-reader`), with
  limits on its memory and time: a document made to be enormous, or nested without end, stops that program and is
  said to be too large, and DA Drive carries on.
- **Downloading from a public link someone gave you**: **From a link…** on the Drive page. A file, or a folder with
  everything in it, is downloaded as a visitor would, through a session of the link's own (Proton is not told that
  it is you), with the link's password asked for where it has one. Proton must prove it knows the link before
  anything is read, and every part of a file is checked against its version's list before the file gets its name;
  who made it cannot be checked, as on Proton's own page. A folder its owner is changing meanwhile is still
  downloaded: what was put in the trash or deleted since it was listed is left out, and details that come fewer at
  once than were asked for are asked for again, so that no file is missed.

### Changed

- **A file whose content does not decrypt fails at once, as a failed check.** Proton's download took a block that
  does not decrypt with the file's key (altered on the server, or another file's) for a dropped line, and tried again
  a minute later, five times; a program opening such a file with files on demand waited that minute and was told it
  timed out. It is now refused at once, and you are told it did not pass DA Drive's checks (engine patch 36).
- **Stop syncing a folder while it is being put back or copied.** A copy goes on (it changes nothing in the folder
  or on the Drive) and the Folders page keeps showing it, under the folder's name, with Stop, its result and its
  list. Putting the folder back in place is stopped first. Before, the panel went with the folder's card and a
  put-back went on with nothing to stop it by.
- **Looking at the Drive history is quicker for a long history, and stops when you press Stop.** It used to take
  longer the more folder listings the history held, and a look that was stopped carried on to its end unseen. It
  also takes less memory: the history is gone through as it is read, not read whole first.

### Fixed

- **A folder download writes into its own ".part" folder, wherever that is.** If the folder was moved or replaced
  while files were arriving, the files still to come were written into whatever stood at its old place. They now go
  into the download's own folder, nothing is written into the other one, and the download stops and says the folder
  has moved.
- **A download that already has its name is no longer reported as failed.** When the disk did not confirm that the
  folder was written through (a folder that can be written to but not read, or a share that stopped answering just
  then), a finished folder download said it had failed and offered Resume, which then failed on the folder's own
  name. It now says that all of it is there, and that the disk did not confirm it.
- **A resumed folder download does not read a damaged record into memory.** The record of what a folder download had
  brought is read a line at a time; a record damaged on the disk into one line without end was read whole before it
  was looked at. Such a line is now read past, and the folder is left as it is.
- **A file's version is not taken for gone on an incomplete list.** If Proton's list of a file's versions was cut
  short (more than 500) or held an entry DA Drive could not read, a version missing from it was treated as no longer
  kept, and with "give the oldest version" chosen another version was put back in its place. The file is now left as
  it is, with that reason, and the Drive page's **Versions…** says when the list it shows is not all of it.

## [1.0.0-beta.3] - 2026-12-10

The third public beta. Proton is told `external-drive-dadrive@1.0.0-beta+3`. Its notes correct what beta.2's said
about editors: see the first item under Security.

### Added

- **A setting to be asked about editors DA Drive did not make.** Whether someone you invited may edit or only view is
  Proton's word: nothing signed says which. With **Ask me about editors DA Drive did not make** on (Settings, off by
  default), someone counts as an editor only where you made them one in DA Drive, or you say so when asked on the
  Drive page; until then what they make is held. It narrows what a server working with someone you invited can do;
  the manual says what it does not close (people invited outside DA Drive, above all).
- **A setting to turn off the desktop notice that something was shared with you**: "Say on the desktop when something
  is shared with me" (on by default). Turned off, DA Drive no longer looks for invitations by itself; the Drive page
  still lists them.
- **Clicking the notice that something was shared with you opens the Drive page at Shared with me.**

### Changed

- **Every download in the build has a time limit and is tried a fixed number of times**, so a stalled connection can no
  longer hang it. A download that stalls is cut off within a minute; one that is slow but working is left to finish
  (the two large ones, Rust and .NET, have up to eight hours).
- **Ctrl-C ends a build within seconds**, the container it runs in included. Before, an interrupt did not stop a
  download's further attempts, nor a container, and the build went on to its next step.
- **Rebuilding a release no longer fails when a security advisory is published later** for one of its packages.
  `build/audit-packages.sh` checks for advisories as a step of its own.
- **Only a clean build of a committed tree is named as a release** and gets a `.sha256`; any other is named
  `…-trial-…`. The files are compared with the commit one by one, as they are on disk, without the clone's own git
  index or settings, which could report a changed tree as clean. A build that writes lock files again
  (`DADRIVE_UPDATE_LOCKS=1`) is never named as a release, and nothing may lie beside Proton's checkouts in `upstream/`
  but what the build puts there.
- **The build's result is moved into the output folder at the end**; the build itself no longer has that folder.
- **The build keeps its downloaded packages in `build/cache/nuget-packages` and `build/cache/cargo-registry`.** A clone
  that was built before downloads them once more; its `build/cache/builder-home` is no longer used and can be removed.
- **A release can be checked on any x86-64 Linux with podman.** The README says how, and what it needs.

### Security

- **A server could have a key of its own count as an editor's in your Drive.** Since 1.0.0-beta.2, DA Drive takes what
  an editor signs in a folder you share once the editor is proven one. It proved the editor's key, but then trusted
  every key Proton listed for the editor's address when DA Drive first met it. A server could show a real member's
  signatures under an address you never met, list that member's key and one of its own for it, and have what its own
  key signed read as that address's, anywhere in your Drive. Only the key that the invitation went to and that signed
  the acceptance counts now. A key an editor makes later counts once you say it is theirs, as before. Editors proven
  by beta.2 are proven again the first time something of theirs is read; one you took off a share since is not, and
  what they made is held until you invite them again.
- **A sender's address that is no address is not shown.** An invitation's sender comes from the server. Megabytes of
  text in its place made what the service sends the app too long to read, which cut the app off from the service until
  sign-out; a sentence in its place read as a message of its own in the desktop notification. An address is now taken
  only if it has the shape of one: short, one "@", no space of any kind, and nothing in it that is not seen (blank
  characters that count as letters, invisible tags, variation selectors) or that piles accents on a letter. Addresses in
  other scripts are shown as before.
- **The name of what an invitation shares is not taken at any length.** It is read with keys the server gives, so the
  server chooses it. A few invitations with names of megabytes made the list of invitations longer than the app can
  take, which cut the window off from the service each time Shared with me was opened, where clicking the new
  notification leads. A name longer than 1,024 characters (Proton's are 255 at most) now makes the invitation one that
  cannot be read, to be declined. No more than 1,000 invitations are read, however many Proton puts on one page.
- **The sync service no longer sends the window an answer the window cannot take.** An answer longer than 8 MiB had the
  window drop its connection to the service. The window is now told "There is more of it than the sync service can hand
  to the app at once", shows that, and stays connected. This holds for every list whose length Proton sets: invitations,
  what is shared with you, what you share, and the people of an item.
- **A server can no longer have DA Drive pin keys for addresses it lists as members.** An address is pinned only once
  one of its keys proves it a member, and one invitation proves under one address only.
- **A spelling of your own address is your address.** Someone you invited, shown by the server under your own address
  with a space after it (or a letter that only becomes one of its letters in lower case), was kept as an editor under
  your address. Your addresses and other people's are now told apart the one way everywhere.
- **Every package the build uses is now pinned by hash**, Proton's engine, SDK and crypto library included, with the
  code analyzers and test packages they are built with. Before, Proton's own projects named their packages by version
  alone, with no hash to check them against. A package that differs from the pinned one when it is downloaded now
  stops the build.
- **The packages of the two build containers are pinned as a set.** They were pinned by the date of the archive's
  snapshot alone, and a package list that failed to download was passed over with a warning, so the compiler could
  have come from an older part of the archive. Every list must now arrive, and the container is made only if the
  packages installed, each with its version, are exactly the pinned ones.
- **The build compiles without the network, and is kept from most of the machine it runs on.** It first downloads
  only what the lock files pin, then builds offline. The project is read-only to it but for its outputs and Proton's
  checkouts; its home folder is new for every step, so nothing the compile step leaves there is used when a later
  step has the network; and the contents of private or ignored files are hidden from it. It is not a full wall: the
  compile step can still change its own outputs and the downloaded packages, and it can read the clone's git folder.
  The README, under "The AppImage", lists what a build can and cannot reach.

### Fixed

- **One item of a kind DA Drive does not know no longer stops syncing around it.** An item of a new kind (were Proton
  to add one), or a file without its file properties, stopped DA Drive reading the Drive's changes for everything else
  in the folder, as an item of Proton's coming encryption did before beta.2. It is held now, as any unreadable item is.
- **Each invitation is announced once, also across restarts of DA Drive.** One answer that comes back empty no longer
  has every invitation announced again. An invitation counts as announced once the desktop has taken its notification:
  if none can be shown at that moment, DA Drive tries again at its next check.
- **An invitation the Drive page lists is not announced as well**, also when it came just before Shared with me was
  opened.
- **An invitation that cannot be read is announced as one you can only decline**, and a long list says "or more" when
  there may be more. An invitation Proton does not give just then, for a reason of its own (it wants a check that a
  person is there, it is being worked on, it no longer accepts this version of DA Drive), is not taken for one that
  cannot be read: it is left out, and read at the next check.
- **The check for new invitations every ten minutes no longer reads every pending invitation again**, one that cannot be
  read included, and stops at its time limit instead of going on in the background.
- **A folder download stopped before anything arrived no longer says its empty folder was left behind** once that folder
  has been removed, nor offers Resume for it; a Resume pressed just then is no longer undone.
- **A picture waiting behind two slow ones still gets its thumbnail**, and a thumbnail program that cannot be ended no
  longer fails the upload.
- **A page of the trash from Proton is not taken past the size asked for.** If a page ever holds more, DA Drive lists
  what it took and says that not all of the trash could be read, instead of showing it as the whole trash; putting a
  folder back, which must know the whole trash, stops with the same message.
- **Putting a folder back again with "give the oldest version" no longer moves a file to a later version each time**,
  also when the file was saved in between. Which version is the oldest goes by what it holds, not by its date: a copy
  put back before counts as old as the version it was made from. A file that already has that, or an older one, is
  left as it is, and the look says so where the Drive history can tell.
- **A copy of the version from then, put back by an earlier run and still kept by Proton, is used** instead of being
  passed over for the oldest version. A second copy of the same version counts as one too, and so does a version
  restored from a file's versions on the Drive page.
- **A file saved from elsewhere while a folder is being put back is left as it is** and listed, instead of being put
  back over.
- **After Stop, or when putting back fails part-way, the files given the oldest version are listed and counted as
  such.**
- **The choice to give the oldest version is offered at every look that gives a file a version back**: also when
  Proton did not say its version limits, and when no version is foreseen gone (one can turn out to be gone only while
  putting back, and such a file could then never be given the oldest). It is no longer silently unticked when the
  folder's status changes, nor by another folder's card, nor carried over to a new look.
- **Each file given the oldest version is listed with that version's date**, first, so that many failures cannot crowd
  those lines out.
- **The look no longer counts files whose version is likely gone as "given back the version they had then"**, and says
  that where Proton keeps only so many versions of a file, the version put back pushes its oldest out for good.
- **When Proton answers about version limits but says nothing, "Proton did not say" is shown**; limits from an earlier
  read are no longer shown after a failed one.
- **"Put back" is no longer offered when there is nothing to put back.**
- **Putting a version up to the Drive gives up after five minutes without progress**, instead of waiting until Stop;
  but not while it waits its turn behind other uploads that are moving, such as a large file syncing up.
- **Stop while a version is being made on the Drive no longer leaves a copy that nothing knows of.** The request under
  way is let finish and the copy noted in the Drive history, without keeping Stop waiting. Before, the next run put
  another copy up or, with "give the oldest version", moved the file one version on.
- **A file whose current version Proton's list of versions does not show is said to be that**, and left as it is. It
  was said to have been saved from elsewhere.
- **If Proton gives no date for some versions of a file, the oldest is not guessed**: the file is left as it is.
- **The day to put back is shown as "1 Dec 2026"**, as dates are everywhere else.
- **Reading the Drive history of a file saved many times is faster.**
- **An editor whose first check failed is checked again.** If Proton's key directory did not answer while
  DA Drive first checked an editor, or their keys were waiting for your word, DA Drive did not check them again until
  it was started again, and their work stayed held.
- **An item signed in a name DA Drive cannot prove no longer has your shares looked through every minute.** Each
  look costs two requests to Proton for every item you share. An address a look did not prove now waits longer each
  time, up to an hour, until you change something about sharing.
- **A folder an editor filled no longer asks Proton's key directory for every signature.** Listing 20 files an editor
  made asked it 161 times. The answer is now kept for ten minutes.

## [1.0.0-beta.2] - 2026-12-10

The second public beta. Proton is told `external-drive-dadrive@1.0.0-beta+2`.

### Added

- A desktop notification when someone shares something with you. DA Drive looks for
  invitations when you sign in and every ten minutes, and says each one once, also while it is
  in the tray. Accept or decline it on the Drive page, under Shared with me.
- Putting a folder back as it was says ahead which files' version from then Proton no longer
  keeps, from your account's limits (days, and versions of one file, which DA Drive now asks
  Proton for) and the versions the Drive history saw since, and can give those files the
  oldest version Proton still keeps instead. The calendar starts at the day the history begins
  and says what Proton keeps; a moment that would move most of the folder to the trash is said
  plainly first.

### Changed

- The AppImage is built in a pinned container (Ubuntu 24.04 by digest, its packages from a
  dated snapshot, Rust and .NET by checksum), as Digital Archon's other apps are. The same
  commit gives the same AppImage, byte for byte, on any distribution with podman: checked on
  Linux Mint, CachyOS and Fedora. Proton's SDK is pinned to where its `cs/v0.32.1` tag points now:
  Proton rewrote that repository's history, and the commit pinned before is on no branch.

### Fixed

- An item on the Drive with a part missing (a key's signature) or not in OpenPGP's form, as
  Proton's coming encryption will give them, stopped the reading of Drive changes for everything
  around it, and was asked for again every second. It is now held, as any item that cannot be
  read is, and the rest syncs on. Syncing still stops at the first sign of Proton's new
  encryption, until DA Drive is updated or you choose to go on.
- Pictures uploaded on Fedora 44, Ubuntu 26.04, Arch, CachyOS and other systems with a recent
  GNOME went up without a thumbnail, so neither DA Drive nor Proton's apps showed a preview of
  them: DA Drive used only GDK-Pixbuf's thumbnailer, which those systems no longer install. It
  now uses glycin's, the one they have, where GDK-Pixbuf's is not there, in the same sandbox.
  Found in a live check on 10 December 2026.
- The trash on the Drive page is listed, and thumbnails fetched, with the requests Proton's API
  keeps: those used before are deprecated, and would have stopped working when Proton removes
  them.
- What someone you shared a folder with as an editor makes in it (a rename, a new version, a
  new file) was held as an unreadable item, on the Drive page and in sync folders, because it is
  signed with their key and DA Drive trusted only yours in your own Drive. It now reads, once
  they are proven an editor of one of your shares: your key signed what invited them, to the
  key DA Drive pinned for their address, and that key signed their acceptance. A server cannot
  make that up, so an address it merely lists keys for still signs nothing in your Drive. A
  viewer is not taken, and someone taken off the share stays trusted for what they made (Proton
  does not change a folder's keys when someone is removed). Found with a real share on
  9 December 2026.
- A folder download stopped before anything arrived could leave its empty `Name.part` folder
  behind for good, and say so, if the files it had started ended an instant after the first
  try to remove it. The folder is now tried again whenever something was still running at the
  first try.

## [1.0.0-beta.1] - 2026-12-09

The first public beta. Proton is told `external-drive-dadrive@1.0.0-beta+1`.

### Security

- A download from the Drive page works under a hidden file of its own, and DA Drive never
  deletes a file by its name. A file of yours, or another computer's download on a shared disk,
  with the name a download used to work under, could be deleted when a download started.
- The AppImage checks its copied-out programs against its own list of files at every start, and
  makes the copy again if anything in it changed. Only DA Drive's own copies are ever removed
  from beside it.
- Passphrases show as dots while they are typed, unless you choose to see them.
- The recovery tools refuse a zip whose list of entries is too large before reading it, and never
  wait on a named pipe in an unpacked download.
- A passphrase longer than 1,024 bytes, entered as one chosen before, opens what it locks but
  makes no new encrypted folder or change records.
- The window, sync service and both recovery readers now disable Linux crash dumps before
  opening private data, including on systems that pipe crashes to a collector.
- Browser sign-in keeps the private link out of command-line arguments if the desktop portal
  is unavailable. Use **Show the link** to open it yourself in that case.
- Updated Proton’s cryptography source, including its SRP dependency, and upgraded
  `serde_json` to 1.0.157. SRP now uses `crypto-bigint` 0.7.12. OpenPGP still requires
  versions of `ml-dsa`, `rsa`, `crypto-bigint` and `curve25519-dalek` with open advisory matches.
  The affected `curve25519-dalek` backend is excluded by this build’s stable compiler.
  [Upstream dependency migration](https://github.com/rpgp/rpgp/pull/573)

### Fixed

- A computer whose sync folders are all encrypted now notices at once when another of your
  computers writes its change records. It read them once, shortly after holding a change, and then
  only every five minutes: a change whose record arrived a moment late stayed held, and could be
  shown as held, until then.
- With change records on and more than one sync folder, a change another of your computers made
  could stay held and never be passed on, until its folder was next read in full (at a restart,
  for one). A held change, once recorded, is put back into the Drive's change feed for the sync
  engines; it was dropped from there as soon as any folder's look at the feed told of a change of
  the same item, which for a folder a step behind was the very change that had been held. It is
  dropped now only for a newer change. The same went for a held item you chose to use anyway.
- With change records on, what another of your computers did while this one was off now arrives
  about twenty seconds after DA Drive starts, and its folder says it is syncing meanwhile. It
  arrived a minute and a half or more after the start, and the folder said it was up to date
  until then: the change is held for the instant it takes to read the other computer's records,
  and the look at the Drive asked for when it was passed on came too soon after the first one to
  be allowed. A folder also says it is syncing, not up to date, while a change waits for another
  computer's record.
- `dadrive status` answers in words before you have signed in and before the first sync folder.
  It said `NotSyncing`.
- The window takes the desktop's dark or light look again. Since it keeps its memory out of crash
  collectors, the desktop portal refuses it, the toolkit's own question for the look included; it
  is now asked once at the start, before anything private is in the window. A change of look while
  the window is open shows when it is opened next.
- A failed or cancelled transfer now releases the SDK’s upload verification stream, queued download
  blocks and failed storage HTTP responses. The crypto wrapper also accounts for native allocations
  when the .NET runtime decides when to collect garbage.
- Drive timestamps stored as Unix seconds now round-trip correctly outside UTC. SDK errors during
  node lookup and upload draft cleanup retain the original stack trace.

## [1.0.0-rc.12] - 2026-12-08

What the review of rc.11 found. rc.11 is not for testers.

### Fixed

- rc.11 ran the service without the Unicode library, where normalizing a passphrase does
  nothing. A passphrase typed or pasted with combining marks gave other keys than the same
  one typed composed, and the recovery tools could not open what it made. The service
  normalizes again (with an invariant culture of its own), passphrase handling refuses to
  work where it cannot normalize, and a header rc.11 wrote that way still opens with the
  passphrase typed the same way.
- A file shared with you on its own, from inside an encrypted folder, could be given a plain new
  version: only folders' names were looked at. Every name on the way is.
- A passphrase entered as one chosen before, and below the minimum, no longer makes new encrypted
  folders or starts change records. It still opens what is locked with it.
- A chosen passphrase is at most 1,024 bytes. Both recovery tools read up to 16,384 bytes of
  standard input, counted the same way.
- A key change of someone else who made a folder in a share holds the first write into it too.

## [1.0.0-rc.11] - 2026-12-08

What the review of rc.10 found.

### Security

- Editing in a folder shared with you writes only where every key above it comes from you, the
  person who shared it, or someone you exchanged an invitation with (none of whose keys
  changed). A folder someone else made in the share is not written into: a server could make one
  with keys of its own and read what went in.
- Nothing is written into a DA Drive encrypted folder shared from Proton's other apps, found by
  its header or by its encrypted name. rc.10 left out only the preview there, and uploaded,
  renamed and replaced in plain.
- "Forget it…" releases the forgotten folder and what was in it then, not what comes into it
  later: an encrypted folder made or moved there is held again. It refuses a folder of your own
  (one that opens with your code).
- A passphrase's account key (change records, the check letters) is salted with your Proton
  account, not with one text for everyone. Passphrase codes set up with rc.10 lose the change
  records written under the old salt.
- A thumbnail is refused once more than 1 MiB is decrypted.

### Changed

- Choosing a passphrase and entering one are separate. A new one is typed twice and held to the
  minimum; one chosen before is taken as it is. A passphrase is one line, with no space at
  either end. The recovery tools read the first line of standard input only.
- A verified preview is kept for its revision, so scrolling does not read the file's blocks
  again.
- A shared folder whose sharer's keys cannot be checked opens read-only, rather than not at all.

### Fixed

- "Delete checksum records" asks again about damage once each folder has stopped, so damage
  found meanwhile keeps its record.
- After updating, a folder's card shows the last damage check of the earlier version, not "No
  full damage check has finished yet".
- A passphrase header with Argon2 settings this version does not know is a newer version, never
  written over with an older copy.
- The question "Forget that … is encrypted?" stays while its card is made anew.
- The service runs with invariant globalization again, as before rc.10.

### Known

- Going back to rc.9 or earlier discards the checksum records (rc.10 changed their format).
  They are made again as files are read.

## [1.0.0-rc.10] - 2026-12-08

### Added

- Choose a passphrase in any script or keep the generated DA Drive code. The local strength
  meter shows the estimate in bits. Both recovery tools read passphrase folders.
- Change the damage check’s read speed and interval, see its progress on each folder card, and
  erase this computer’s checksum records to start a fresh baseline.
- Restore a missing encrypted-folder header from the recovery sheet when adding the folder.
  A plain sync folder can resume syncing a detected encrypted subtree after confirmation.
- The Drive page shows verified image and video previews. Plain uploads can use the desktop
  thumbnailer. Encrypted uploads send a checksum of the ciphertext and omit previews.
- Editors can create folders, upload files and revisions, and rename items inside shared folders
  from the Drive page. The changes are signed with the editor’s address key.

### Fixed

- **Show in DA Drive** waits for the saved sync-folder list when started from a file manager.
- A rename keeps the account’s signing key available for subsequent transfers.
- The Drive page checks a previously plain folder again when its cached result expires, even
  when the earlier lookup completed immediately.
- The release build writes a matching SHA-256 file beside the AppImage.

## [1.0.0-rc.9] - 2026-12-07

### Fixed

- A file saved in the moment a new version from the Drive had taken its name is no longer lost when the old version
  cannot go to the Trash (a full disk): what was saved is kept beside the file as "name (kept by DA Drive)".
- Restore from Drive (a damaged file) no longer writes over something saved into the file while it was being put right,
  no longer changes a file's other names (hard links, as backup tools make), and stops, leaving the file as it is, when
  the copy of the damaged file kept in the Trash cannot be written in full. Before, a full disk left that copy blank
  where its data had been readable.
- Delete for good and Empty trash take an item only as the trash was shown with it: one put back and trashed again
  since (from another computer, perhaps holding more by then) is not deleted. A folder in the trash that holds a sync
  folder of this computer is not deleted either.
- Putting a folder back as it was goes on only while each item is as the look showed it: a file renamed since, or a
  folder going to the trash that has had something put into it since, is shown again first. A version put back is now
  noted in the Drive history as the one the upload made, not whichever is newest afterwards. With change records on, a
  change waiting for your answer, and the folders it is in, are left alone.
- An item in a btrfs subvolume copied into the home Trash keeps its extended attributes ("user." ones), and stays where
  it is if it was written to after it was copied, even with its size and time put back. A home Trash made by the move
  is on the disk before the item is removed.
- `dadrive-decrypt.py` never puts an opened file in place of one another program made in the output folder meanwhile.
- The Test Drive changes nothing of the desktop: not the login entry, the file managers' extensions or the file types.

### Changed

- The README says what protects your files, and to keep an independent copy during the beta, rather than that nothing
  can be lost.

## [1.0.0-rc.8] - 2026-12-07

### Changed

- Opening a newer DA Drive while an older one runs now closes the older one and starts the newer in its place, sync
  service and all. Before, the older window simply came up again. DA Drive 1.0.0-rc.7 and earlier do not know to close:
  to move on from one of them, use Quit DA Drive first, then start the new AppImage.
- Putting a folder back as it was now does only what the look showed. If the Drive changed since (a file synced up after
  you looked, or one that comes back from the trash inside a folder brought back), nothing more is done, and what it
  would do now is shown for you to put back again.

### Fixed

- Putting a folder back no longer sends a folder made since to the trash when a held item is inside it: the held item
  and the folders above it stay where they are.
- An item in a btrfs subvolume made inside another, copied into the home Trash, is written to the disk before the
  original is removed. A power cut just after could lose the copy, or its record of where it came from.
- `dadrive-decrypt.py` no longer puts two folders whose names differ only in case into one on a disk that does not tell
  them apart (a vfat or exFAT stick): the second is reported and left out, as `dadrive decrypt` does.
- The third-party notices now list the Inter and Roboto fonts built into Avalonia's libraries, with their own licences
  (SIL Open Font License 1.1 and Apache License 2.0).
- The README's rules say where you can make an exception (using an item not signed by your keys) and that the keys of
  people you share with are trusted as first seen; the version header Proton is sent is given correctly.

## [1.0.0-rc.7] - 2026-12-07

### Added

- The tray icon shows how things are, with a badge in its corner: a green tick when everything is synced, blue arrows
  while syncing, a pause sign when paused, a red exclamation mark when something needs you, and a dash when DA Drive
  cannot reach its service or Proton.

### Changed

- DA Drive uses much less memory. The sync service gives back the memory its work left behind once nothing has synced
  for a minute: measured after sending 8,000 files up, it settled at 167 MB instead of 407 MB. With the window closed,
  DA Drive in the tray now runs as a small process of its own, without the window's toolkit: about 10 MB instead of
  about 70-200 MB.
- DA Drive uses less CPU while idle: sync folders with nothing to do no longer wake the service every second.

### Fixed

- Files copied into a sync folder the way Dolphin copies (written beside, then moved into place) over files already
  synced, with the same content, no longer go up again as new versions. A hundred such files could go up before the
  guard against mass changes stopped the rest.
- Recent Activity no longer ends up all but empty after a big first sync: the downloads waiting their turn pushed every
  finished line out of the list.

## [1.0.0-rc.6] - 2026-12-07

### Changed

- Recent Activity shows the files DA Drive found already on the Drive and the same ("Already on the Drive and the same:
  nothing sent"), and synced files written over with what they held ("Written over with the same content: nothing
  sent"). Before, such files left no trace, so a copy of hundreds of files that were matched looked like nothing happened.

## [1.0.0-rc.5] - 2026-12-07

### Added

- "Check for damage now" on each folder's card: every file read and compared with what was synced, at once and at
  full speed. The card says when the folder was last checked, and counts the files read while a check runs.

## [1.0.0-rc.4] - 2026-12-06

### Changed

- Recent Activity says whether a file was new or a new version of one already there, with its size, and where it came
  from and went: for instance `~/Documents/Work/2019 → Drive: Work/2019`.

## [1.0.0-rc.3] - 2026-12-06

### Fixed

- Recent Activity no longer shows downloads as "waiting" for good once their folder is up to date. Those were files
  found to be the same as the Drive's, which had nothing left to download.

## [1.0.0-rc.2] - 2026-12-06

### Fixed

- The same files copied into a sync folder while its first download runs are no longer uploaded again. A file written
  over with exactly what it already held is compared with what was synced, as Seafile does, and is not an edit.
- While such a copy runs, files are no longer listed as failing for "having the same name": the Drive's copy and yours
  are taken for one file.

## [1.0.0-rc.1] - 2026-12-06

### Added

#### Syncing

- Several sync folders, anywhere on your disks, each synced both ways with a Drive folder of your choice.
- Adding a folder that already has files on both sides: files that are the same are kept once, and files that differ
  are kept twice rather than one written over the other.
- Pausing and resuming each folder, and "Sync now".
- A folder that is moved, unmounted or replaced says "Missing" and syncs again once it is back. Nothing is removed from
  the Drive meanwhile.
- A btrfs snapshot rolled back over a sync folder is recognised as an earlier copy. You choose: bring it up to date from
  the Drive, put the Drive back as the folder is, or keep both.
- A folder bind-mounted inside another, or two sync folders that share files, are recognised and kept from syncing
  twice.
- Large removals and replacements, in either direction, wait for your answer.
- Conflicts keep both versions.

#### Encrypted folders and change records

- Encrypted folders: a second layer of encryption with your own DA Drive code, which Proton's servers never see.
- Change records: each computer records what it changed, so a change that no computer of yours made is held for your
  answer.
- On the Drive page, a folder at the top of your Drive that this computer cannot tell is plain or encrypted is asked
  about once before anything is put into it.

#### Keeping files safe

- A hostile-server stance: what the server sends is checked, and what fails is held rather than used. Downloads are
  checked against what the uploader signed.
- A monthly check for silent corruption, with damaged files restored from the Drive.
- Drive history, and putting a sync folder back to an earlier moment.
- "Check my Drive" for items that would be held.
- Held items whose signatures do not check out (old uploads, signed with keys you no longer have) can be used anyway,
  once you confirm: exactly as they are then, and held again if the server changes them.
- What sync removes or replaces goes to your desktop's Trash.
- Proton's coming change of encryption stops syncing at its first sign, with a notice, until DA Drive is updated.

#### The Drive page

- Browse the whole Drive without syncing it: upload, download, make folders, rename, move, and move to the trash.
- Folder downloads that can be resumed after a stop or a failure.
- Earlier versions of a file, to download or restore.
- The Drive's trash: restore, delete for good, or empty.
- Proton Docs and Sheets are shown and opened in the browser.

#### Sharing

- Public links, with an expiry and a password of your own if you like.
- Sharing with people by their Proton address, as viewers or editors. You can change a role or send an invitation
  again.
- Shared with me: invitations to accept or decline, and what others share, to open and download. Other people's keys
  are kept as first seen, and a change of keys waits for your word.
- A "Shared" mark on what you share, and a Shared by me list.

#### On the desktop

- Marks and a DA Drive menu in Nemo, Files (Nautilus) and Dolphin: Show in DA Drive, Share…, and why an item is marked
  as it is.
- A tray icon, and starting with the desktop.
- A command line: `status`, `pause`, `resume`, `state`, `open`, `show` and `share`.
- An About page with the app's and the service's versions, and details to copy for a report (no file names in them).
- The AppImage copies its programs out once, to `~/.local/share/dadrive/install`, and runs the window and the sync
  service from there: without the AppImage's two mounts, DA Drive uses about 180 MB less memory. If the copy cannot
  be made, it runs from the AppImage as before.

### Security

- The service listens only on a socket private to you, and checks who connects.
- Nothing is sent anywhere but Proton, over HTTPS. No telemetry and no crash reports.
- The AppImage is built reproducibly: the same source gives the same file, byte for byte.
