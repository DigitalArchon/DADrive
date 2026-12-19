# DA Drive manual

This manual describes DA Drive 1.3.0-beta.1. DA Drive is a public beta: what is described here
works in the tests and was tried on real Proton accounts, but there is no track record yet. Use
it with files you also keep elsewhere, and not yet with an account that holds data you cannot
afford to lose.

DA Drive is a third-party application, not made, endorsed or supported by Proton AG.
"Proton" and "Proton Drive" are trademarks of Proton AG.

The design documents in [docs](docs) say how the parts work inside, and
[docs/beta-testing.md](docs/beta-testing.md) what was tested and where.

Contents:

1. [What DA Drive is for](#what-da-drive-is-for)
2. [Getting started](#getting-started)
3. [Using DA Drive](#using-da-drive)
4. [Keeping your files safe](#keeping-your-files-safe)
5. [Silent corruption](#silent-corruption)
6. [Assuming a compromised server](#assuming-a-compromised-server)
7. [How far it goes](#how-far-it-goes)
8. [What is not done yet](#what-is-not-done-yet)
9. [What no client can fix](#what-no-client-can-fix)
10. [Privacy](#privacy)
11. [How it is built](#how-it-is-built)

## What DA Drive is for

**Proton Drive on Linux.** DA Drive syncs folders on your computer with your Drive in both
directions, and lets you browse the whole Drive without syncing all of it. Synced files are
real files on disk, unless you add a folder with files on demand, which is listed in full and
downloads a file when a program opens it.

**A client that assumes a compromised server.** Proton Drive is end-to-end encrypted: files,
names and keys are encrypted and signed on your computer, and Proton's servers store only what
they cannot read. That promise is only as good as the app that checks it. If Proton's servers
were broken into, or forced to act against their users, DA Drive aims to leave them as little
power over your files as a client can. It treats everything the server sends as something to
check, and refuses what fails rather than logging the failure and carrying on.

The two purposes support each other: a sync client hands the server your files every day
without being asked, so that is where trust in the server matters most.

## Getting started

### What you need

- **A desktop keyring:** GNOME Keyring (GNOME, Cinnamon and others) or KDE Wallet. DA Drive
  keeps its secrets encrypted, with the key in the keyring. Without a keyring it does not sign
  in at all: there is no weaker fallback. The first screen says why, and **Try the keyring
  again** tries once more. A remote desktop session (xrdp, for one) may have no keyring even
  where the computer's own desktop has one: start DA Drive in the computer's own session.

  If the keyring answers but has no key for what DA Drive kept (another keyring is in use, or
  the keyring was reset), DA Drive makes no new key by itself, as that would make your stored
  sign-in, your DA Drive code and your encrypted folders' keys unreadable for good. Unlock the
  keyring it was set up with and choose **Try the keyring again**. If that keyring is gone,
  **Start afresh on this computer…** sets what was kept aside (renamed, not deleted), and you
  sign in and paste your DA Drive code again. Your files and your list of sync folders are not
  touched.
- **Sync folders on ext4 or btrfs.** DA Drive refuses folders on other file systems: it relies
  on file IDs and change notifications that it has tested on these two.
- **For folders with files on demand:** your distribution's `fuse3` package (installed by
  default on Mint, Ubuntu, Fedora and CachyOS). **For Play video:** `libmpv.so.2`.

DA Drive is tested on Linux Mint, Ubuntu, Fedora, CachyOS and Omarchy, under Cinnamon, GNOME,
KDE Plasma and Hyprland.

DA Drive is two programs: a background service that does the syncing, and the window that
shows what it is doing. Closing the window leaves the service running. **Quit DA Drive** ends
both, within a few seconds even if the service does not answer. A service that keeps stopping
by itself is started again up to three times in five minutes; the window then says so, with
**Try again**.

**The AppImage copies its programs out once**, to `~/.local/share/dadrive/install/`, checks
the copy against the list of files made when the AppImage was built, and runs from there; each
start checks the copy again and makes it anew if anything in it changed. This saves the memory
an AppImage mount holds. If the copy cannot be made, DA Drive runs from the AppImage and says
why in `~/.local/state/dadrive/appimage.log`. `DADRIVE_NO_UNPACK=1` makes it always run from
the AppImage. Opening a new AppImage while an older DA Drive runs closes the old one and starts
the new one in its place. **About** shows the version of the window and of the service.

**The system tray.** Where the desktop has a tray (KDE Plasma, Cinnamon, Xfce, MATE and others;
GNOME with the AppIndicator extension), DA Drive puts an icon there. Its badge shows how things
stand:

| Badge | Means |
|---|---|
| Green tick | Everything is synced, and nothing is waiting |
| Blue arrows | Syncing, starting, or looking for changes |
| Grey pause sign | Syncing is paused, in every sync folder or in some of them |
| Red exclamation mark | Something needs you: open the window to see what |
| Grey dash | DA Drive cannot reach its sync service, or Proton |

Without a tray, DA Drive runs in the background all the same and says by desktop notification
whatever needs you while the window is closed. A notification the desktop does not take is
offered again until it is.

**Start at login** (Settings) puts an entry in `~/.config/autostart` that starts DA Drive in
the tray. With the AppImage, the entry points at the `.AppImage` file, so keep it where it is.
Each start updates the entry to the AppImage it was started from. GNOME, KDE Plasma, Cinnamon,
Xfce, MATE, LXQt and Budgie read that folder, and so do Hyprland and Sway when started through
uwsm; otherwise run `dadrive --tray` from their own configuration.

### Signing in

DA Drive opens Proton's own sign-in page in your browser. Your password, your second step and
any CAPTCHA are entered there, never in DA Drive. When you have signed in, the browser hands DA
Drive a session of its own, as Proton's desktop apps sign in. DA Drive then unlocks your keys
and finds your Drive; an account that has never used Drive gets one made, as Proton's apps
would.

**What that page means for your password.** Proton's servers send the sign-in page, so the page
has your password as you type it, and with Proton's usual single password that also unlocks
your encryption keys. A server set on having it could take it there, as at any sign-in to
Proton on the web. DA Drive cannot avoid that: Proton's servers refuse a sign-in typed into an
unofficial app's own window. What keeps your files from a server that has your password is an
[encrypted folder](#encrypted-folders), locked with a code never typed into any page; what
catches such a server changing them is [change records](#change-records).

**Signing out** ends the session at Proton and removes the account's secrets from this
computer: the session and keys, your DA Drive code, your encrypted folders' keys, the client ID
Proton sees on uploads, the Drive history and its key, and DA Drive's own record files it set aside as damaged. Private
albums stay. Your sync folders stay set up and go on when you sign in to the same account again;
meanwhile the window says nothing is being synced. Tick **Also take my sync folders off this
computer's list** to remove them too. Archives stay on the list, and this computer's change records
with them: before giving the computer away, also remove each archive on the Archive page (its copy
on the Drive stays). If Proton does not
answer within ten seconds, DA Drive signs out here all the same and says so: end the session
in Proton's web settings then. A session ended from Proton's web settings stops DA Drive too, and
removes the session and account keys here; your DA Drive code, folder keys and Drive history stay
until you sign in again and sign out in DA Drive.

**One account per computer.** If a sign-in turns out to be for another account than the one
this computer is set up for, DA Drive asks **Which account is this computer for?** and does
nothing until you answer. **Sign in as … instead** (naming the first account) keeps everything as
it is. **Use this computer for …**, then **Switch this computer**, takes the first account's sync
folders and archives off the list (their files stay) and removes its code, its folder and archive
keys, its change records and its Drive history. Which account a
sign-in is for is the server's word, so DA Drive asks rather than act on it.

## Using DA Drive

### Sync folders

**Adding a folder.** On the Folders page, **Add a folder**: choose a folder on this computer and
where it goes on your Drive. In the list of Drive folders, the folder you click is the one
chosen, and is named beside "Sync with"; double-click to go into a folder. With nothing clicked
at the top, the whole Drive ("My files") is chosen, and the window says so. **Cancel** ends the
wizard at any step, also while the folder is being set up: it is then not added, and nothing
is synced. Changes on either side are then synced to the other.

**Two sync folders never share files.** A folder that is a sync folder already, lies in one,
holds one, or is one of DA Drive's own folders is refused. This goes by what the folders are,
not how their paths are written, so a link or a bind mount (`mount --bind`) to the same place
is refused too. It is checked again at every start: two sync folders that have come to share
files both stop until they are apart again. The same holds on the Drive: a Drive folder that is
synced already, lies in one, or holds one is refused, and if one sync folder's Drive folder is
later moved into another's, both stop and say why until it is moved back or one is taken off
the list.

**Rules for what is left out.** When adding a folder you can give rules, written as a
`.gitignore` file is and read as git reads one: one pattern per line; `*.log` leaves out every
such file at any depth, `/drafts/` only the folder at the top, `build/` every folder named
build; `!keep.log` takes back what an earlier line left out; what is inside a left-out folder
is left out with it. Names are compared as written (capitals differ). At most 100 rules,
1,024 characters in one rule and 4,096 in all. The rules apply on both sides; your file manager marks what they leave out,
naming the rule, and the folder's card counts it. They do not apply to transfers from the Drive
page, archives or encrypted folders. To change them, finish syncing, take the folder off the
list and add it again. A folder with rules is kept where earlier versions of DA Drive do not
look, so an older AppImage started on this computer does not sync it without its rules.

- **Moving or renaming a folder that stays in sync** checks what is inside against the rules at
  its new path, on both sides. An item that now matches a rule keeps its copies here and on the
  Drive, which no longer sync; an item the rules now include starts syncing. DA Drive shows an
  example in the window and a notification.
- **Moving a synced item itself to a left-out name** can remove its copy on the other side, as
  removing it would. Keep separate backups.
- If you rename the same folder differently here and on the Drive while sync is paused, the
  Drive's name wins, and the rules are applied to that final path.

**What is never synced**, on either side:

- Temporary files, as Proton's own app leaves them out: file names starting with `~$` or `.~`,
  and file names ending in `.tmp`, `.temp`, `.~tmp`, `.part`, `.partial`, `.download` or
  `.crdownload` (in any capitals); folders called `.tmp.driveupload` or `.tmp.drivedownload`.
  Renaming a synced file to such a name counts as removing it.
- At the top of a sync folder only: `.Trash` and `.Trash-…` (where a disk's desktop Trash
  lives), and `$Temp` and `$Backup`, which Proton's app keeps for itself.
- Symbolic links, special files, and other disks or btrfs subvolumes mounted inside a sync
  folder (FUSE mounts, network shares and bind mounts included). A folder holding such a mount
  is never removed by sync, even when the Drive removes it.
- Folders you cannot read, and names that are not valid text (UTF-8), common in old archives.

The folder's card counts what is left out on purpose, so that nothing is taken for backed up
that is not. That does not count against "Up to date".

**How syncing goes.**

- A file being written is uploaded once it has not changed for a few seconds. A file is known
  for changed by its size and time, and also when another file has been put in its place (an
  older copy moved or copied over it with `mv`, `rsync -a` or `tar`), even with the same size
  and time.
- Editors that save by renaming the file to `name~`, writing it anew and then deleting `name~`
  (vim, by default) save a new version of the same file, which keeps its history. An editor that
  keeps its backup (emacs keeps the first one of each session) leaves the history with the backup,
  and the saved file starts afresh on the Drive.
- While a folder syncs, its card says how much is left ("about 2,340 items left"): the engine's
  own count of changes found and not yet carried over, files and folders together.
- **A folder says "Up to date" only when everything in it that should be synced is.** While an
  item keeps failing for a reason that does not pass by itself (no room on your Drive or this
  disk, a file you may not read, a name that cannot be used), or a folder in it cannot be read,
  the folder says "Not all synced" and names what is not, until it is synced. Each such item is
  tried again, first after a few seconds and then less often as tries fail: at most ten minutes
  apart for what is written here, and half an hour for what goes to the Drive.
- **Proton takes only so many items in one folder** and says nowhere how many (others report
  about 30,000 files). When Proton refuses an item, it stays on this computer, the folder says
  "Not all synced" with how many and why, and nothing is removed for it. Move some of what is in
  that folder into a new folder beside it, and the rest goes up.
- **A file a program has open for writing** is not replaced by a newer version from the Drive,
  nor removed with a folder removed on the Drive, until the program closes it: it would go on
  writing into a file that is no longer there. Meanwhile the folder says "Not all synced" and
  names it. In a folder with files on demand, such a file also goes up only once it is closed.
- **A file with more than one name** (a hard link) is synced under one of them; its other names
  are left alone, and a change through any of them is synced (through a name outside the sync
  folder, only when DA Drive next reads the whole folder: at its next start, or when watching
  starts again; until then the folder can say "Up to date"). If the name it is synced under
  goes, the file is moved on the Drive to another of its names. A tree of hard-linked copies
  (`cp -al`, rsnapshot) therefore syncs each file once, not each copy.
- A folder left paused, or an account left signed out with folders set up, is not forgotten:
  after three days, and then weekly, DA Drive says so on the desktop.
- **Pause**, **Stop syncing…** and signing out stop a folder at once, also during the comparison
  before its first sync.

**A folder added over files that are on both sides already** (added again after it was taken off
the list, or with files copied to this computer by hand first) is compared before its first
sync: each file in the same place on both sides with the same size is read here, and its SHA-1
compared with the one its uploader signed on the Drive. Files that are the same are left as
they are, and nothing of them is sent. Files that differ are both kept: the one here is renamed
with "Name clash" and uploaded, and the Drive's is downloaded. The card says how far the
comparison is; if Proton cannot be reached part-way, it goes on later from where it got to. A
Drive file with no signed digest is not taken for the same as anything. An encrypted folder is
never added with files on both sides (see [Encrypted folders](#encrypted-folders)).

**Files that turn up later are compared too:** one copied into the folder (while it is paused,
while DA Drive is not running, or while it runs) at the place of a Drive file of the same name
that this computer does not have yet is taken for the Drive's file if the two are the same, and
nothing is transferred; one that differs is kept twice. In an encrypted folder the Drive's file
is fetched to be compared.

**A missing folder is never taken as "everything was deleted".** If a sync folder is not where it
was (an unplugged disk, a folder moved away), its syncing stops and its card says "Missing". DA
Drive looks for it every ten seconds and goes on by itself once it is back. A sync folder is
known by its own ID and the file system it is on, so another disk mounted in its place, the
same disk reformatted, or an empty folder made at its path, is not taken for it.

**A snapshot brought back over a sync folder** (a snapper rollback, a Timeshift restore of a
btrfs subvolume) is recognised as an earlier copy of the folder. It says "Missing", nothing is
synced, and its card asks what to do:

- **Bring this folder up to date from the Drive:** compared with the Drive by content; what
  here is not as on the Drive goes to the Trash, and the Drive's files come down. Nothing
  changes on the Drive. Many removals are asked about first. In an encrypted folder every file
  goes to the Trash and comes down again.
- **Put the Drive back as this folder is:** what differs here goes up as new versions, what was
  made since on the Drive goes to Proton's trash (many at once held, as any removals are).
- **Keep both:** what is the same is taken for one file, and every file that differs is kept
  twice. Not for an encrypted folder.

For an [archive](#archive) only the second is offered, on its card (**Put the archive back as this
folder is**): DA Drive never changes an archive's folder on this computer. A snapshot restored *into* a folder (with `rsync` or a file manager's
copy) is taken as your edits: the older versions go up as new ones.

**Watching for changes.** DA Drive watches every folder in a sync folder, and Linux limits how
many folders one user can watch (`fs.fanotify.max_user_marks`). If watching fails, the folder
says so, and DA Drive tries again, at first after ten seconds and then less often. Once it
watches again, it reads the whole folder, so nothing changed meanwhile is missed. Until then a
folder removed on the Drive is not removed here.

### Folders with files on demand

A Drive folder can also be added **with files on demand** (the tick in the first step of adding
a folder): everything in it is listed on your computer, each file with its size and date, and a
file is downloaded only when a program opens it. It suits a Drive larger than your disk. An
ordinary sync folder stays the default. Encrypted folders and folders shared with you cannot be
added this way.

DA Drive shows the folder through a FUSE mount at the place you choose, over a copy it keeps
in `~/.local/share/dadrive/ondemand/` and syncs as any sync folder.

- **What you do there goes to your Drive**, as in any sync folder. A file replaced whole (as a
  shell's `>` does) is not downloaded first; one a program opens to change in place is. A file a
  program keeps open for writing goes up once the program closes it. After two minutes the
  folder's card names it, and **Upload now** sends it as it is (and again whenever it changes,
  until it is closed), after warning that what the program has not saved is not in it.
- **Keep on this computer** downloads a file or folder and keeps it, and what arrives in the
  folder later. **Free up space** removes the local copy; the file stays listed. Both are in your file
  manager's DA Drive menu and on the command line, and the folder's card offers them for the whole
  folder (**Keep everything on this computer**, **Free up space**). Before a file's
  space is freed it is read and compared with the version on your Drive, so an edit whose size
  and time a program put back (as `touch -r` or `cp -p` do) is kept. A file whose contents
  cannot be confirmed (Proton cannot be reached, say) stays.
- **Download cache per folder (GiB)** in Settings sets an optional target for the downloads of
  each such folder (zero turns it off). Every five minutes, while the folder is mounted and up to date, DA
  Drive frees the oldest of the downloads made while a target was set, down to the target, each
  read again and checked against its record first; open, kept, changed and
  hard-linked files stay. **Check space** on the card counts what is local, kept and online
  only, and **Trim cache** frees down to the target now.
- **Videos play without downloading them whole.** When a program opens an online-only video of
  more than 4 MiB (a name ending in .mp4, .m4v, .mov, .mkv, .webm or .ts), DA Drive verifies the
  signed list of its blocks and fetches the blocks the program reads, each checked before any of
  its bytes are handed over, so a player can start at once and seek. If the signed list of blocks or the
  first block does not check out, the open fails. The video downloads whole instead if the Drive
  answers a stream's requests otherwise than expected, if eight videos are playing already, on a
  kernel older than 6.6, and, with [change records](#change-records) on, for a version the records
  hold a checksum of, as that is checked against the whole file. A part that does not arrive within 55 seconds fails the read,
  and DA Drive says the Drive is answering too slowly. Any other file downloads whole when
  opened.
- **Background programs are not given files that are on the Drive only:** thumbnailers, search
  indexers and a file manager peeking at a file's type are refused, so browsing downloads
  nothing.
- **A program that opens many such files at once** (more than 20 within a minute: a backup or
  search tool, most likely) waits for your answer. **Allow this time** lets that run through;
  **Always allow** and **Always block** are kept for the program's file, so another program of
  the same name is not taken for it. A script is answered for that run only. After ten minutes
  without an answer its opens are refused. Settings, **Programs remembered**, lists the kept
  answers, each with **Forget**.
- **Renaming to a left-out name** (a rule's, a temporary file's such as `.tmp`, or one that is
  not valid UTF-8) takes an item out of sync: its Drive copy goes to your Drive's trash. A file
  that is on the Drive only could then never be downloaded, so such a rename or move is refused,
  and DA Drive says why on the desktop: download it first (open it, or **Keep on this
  computer**). A second name (a hard link) outside sync is always refused.
- **Move to Trash** is not offered there: your file manager offers to delete instead, and a
  deleted item goes to your Drive's trash.
- **Without a connection, or while paused**, the folder is shown all the same: what is here
  opens, and a file on the Drive only is refused at once. **While DA Drive is not running** the
  folder is empty and nothing can be saved in it. If you unmount it in your file manager, it
  stays unmounted until **Mount again** on its card.
- **Stopping such a folder** asks whether to keep what was downloaded. Kept, those files stay
  where the folder was shown, as ordinary files. Not kept, they are deleted, except files you
  changed or made that had not reached your Drive: those always stay, as do symbolic links and
  empty folders made there. Each file is read before
  it is deleted, and one that is not the Drive's version is kept, whatever its size and time
  say. If removing it is cut short, DA Drive finishes when it next starts.
- **Signing out** unmounts the folder; what was downloaded stays, and the folder is back when
  you sign in to the same account.

### The Drive page

The Drive page shows your whole Drive. You can open folders, upload, download, rename, move and
delete without syncing anything. An item DA Drive cannot read or verify is shown as
**Unreadable item**, without a name (see [Held items](#held-items)).

- **Several items at once:** Ctrl-click and Shift-click select as in a file manager. **Move…** and
  **Move to trash** then act on all of them after one question that says how many; they can be
  stopped part-way, and the page says how many could not be done, and why the first. **Download…**
  asks for a folder and downloads each item into it as a transfer of its own.
- **Move…** names the folder the items go to ("Move to …"), and says when that folder is one
  you share or is inside one. What is in a sync folder moves only within that sync folder:
  moved out of it on the Drive, it would be removed from this computer. A sync folder itself can
  be moved, but not into another (an encrypted one only to the top of your Drive). Nothing is
  moved into a folder in the trash.
- **Computers** lists the devices registered with Proton Drive. **Register computer** adds this
  one; registering uploads nothing. To sync a folder of a computer, add a sync folder and choose
  it under **Computers** in the Drive picker.

**Transfers.** Three run at a time; the rest wait their turn. A large upload shows
**Checking** (its first read, for the checksum) and then **Uploading**, with the average speed
and time left. **Pause** appears on a single-file transfer of more than 4 MiB once it has made
progress; **Resume** within an hour goes on with the same transfer. A paused transfer gives its
place to the next one waiting.

**Downloads.** **Download…** asks where to save and under what name. Nothing that is already
there is ever written over: a name that is taken fails the download, saying so. While a file
comes it is written beside its name as a hidden `.~<name>-<random>-download.tmp` file, and gets
its name only when whole. A download that makes no progress for five minutes is given up. If DA
Drive is killed mid-download, the hidden file stays; DA Drive never deletes a file by its name,
so delete it yourself.

**Downloading a folder** fetches it with everything in it, as one transfer, and syncs nothing.
It is called `Name.part` until all of it has arrived, so a folder under its real name is the
whole folder. If some files could not be fetched, or you cancel, what arrived stays in
`Name.part`, and **Resume** (or downloading the same folder into the same place again) fetches
only what is missing or changed since: DA Drive keeps a record of each file it brought, and
keeps a file only if the Drive still has that version and the file is still exactly what was
written. Files of your own put into `Name.part` are left alone. A `Name` or `Name.part` that this
download did not make is never written into. An [encrypted folder](#encrypted-folders) comes
down decrypted on a computer that has its code.

**No download fills a disk**, from the Drive page or by sync: each leaves 512 MB free (on a disk
smaller than 10 GB, a twentieth of it), checked again as it goes. A folder download larger than
the free room, or of more than 500,000 items, is refused before anything is fetched.

**Thumbnails and previews.** Photos and videos show a thumbnail once DA Drive has checked it
against the uploader's signature. For uploads, thumbnails are made with the desktop's
thumbnailers (`gdk-pixbuf-thumbnailer` or `glycin-thumbnailer` for pictures,
`ffmpegthumbnailer` for videos), always run inside bubblewrap (`bwrap`); without it, uploads
have no thumbnail. Files in an encrypted folder get no thumbnails at all, so nothing of a picture
leaves its encryption. **View photos** opens a viewer with a
filmstrip, zoom, full screen (F11) and a slideshow (Space), using a verified larger preview
where there is one; for full resolution, download the file.

**Play video** (or a double-click on a video) opens a separate player that fetches only the
blocks it needs, so you can seek without downloading the whole file. It needs `libmpv.so.2` and
plays MP4, M4V and MOV, Matroska, WebM and MPEG transport streams, as far as this computer's
codecs go. DA Drive checks the signed list of blocks of the version first, then each block
before the player gets it. After a seek, the whole-file checksum cannot be checked, as parts of
the file were never fetched; if a later block fails its check, the player may already have
shown earlier, verified blocks, and the stream stops. Play video is not offered in an encrypted
folder: download the video instead.

**Versions of a file.** **Versions…** lists the earlier versions Proton keeps (how many, and for
how long, depends on your plan), newest first. Where Proton's list could not all be read, it
says so.

- **Download…** saves a version under the file's name with the version's time in it, checked as
  any download is.
- **Restore** puts an earlier version on your Drive as a *new* version, after asking: the
  versions in between stay, so a restore can itself be undone, and the file changes in every
  sync folder that holds it. The version the file has now cannot be restored (that would only
  make another copy). Where your plan keeps no more earlier versions of the file, each restore
  deletes the oldest for good, so a file's versions are then restored at most three times an
  hour while DA Drive runs; download the version you want meanwhile.
- Better not to restore a version in Proton's web app for a file in a sync folder: an earlier
  version made current again looks exactly like a server rolling the file back, and DA Drive
  holds it. If you did, the file is listed among the held items on the Account page with **I put
  it back**, which takes that version as the current one here. Do it on each computer.

**A copy as it was…** makes a copy of a folder as it was at an earlier day and time, in a folder
on this computer, from the versions and trash Proton keeps; see
[A copy of a folder as it was, without the Drive history](#a-copy-of-a-folder-as-it-was-without-the-drive-history).

**The trash.** What is removed from your Drive goes to Proton's trash, from a sync folder, the
Drive page, your phone or Proton's web app, and counts against your space until it is deleted
for good. **Trash**, at the top of the Drive page, lists it, the most recent first, each item with its size and when
it went there; select one to see which folder it was in. What is inside a folder in the trash is
in the trash with the folder, and is not listed on its own.

- **Restore** puts an item back where it was. If that place is taken, or its folder is gone or in
  the trash too, it stays in the trash and DA Drive says why.
- **Delete for good…** and **Empty the trash…** delete after asking, and only what the trash was
  shown to hold: something that went to the trash after you were asked stays. Just before
  deleting, each item is read afresh, and one put back and trashed again since it was shown is
  not deleted.
- **Only what has been in the trash for three days is deleted for good.** Anything DA Drive's
  window could do at once, any program running as you could ask of the sync service too (see
  [Ransomware and other harmful programs](#ransomware-and-other-harmful-programs)), so nothing is
  destroyed through DA Drive until three days after it left your Drive. The time is Proton's
  word of when the item went to the trash, and the days are counted by the earlier of this
  computer's clock and Proton's. While this computer's clock is too far from Proton's, nothing
  is deleted for good. This is not a setting. To free space sooner, delete the item in Proton's
  web app.
- **When DA Drive refuses to delete something for good, it says so on the desktop,** with how
  many items it kept and why, whoever asked. A notification you did not expect means a program
  on this computer asked. The same notice stays at the top of the window until you press **I
  have seen this**.
- **What holds a sync folder is not thrown away.** The Drive folder of a sync folder or archive
  on this computer, and any folder above one, is not moved to the trash from the Drive page, nor
  deleted for good while in the trash: take the sync folder off the list first. Moved to the
  trash elsewhere (Proton's web app, another computer), the sync folder stops and says its
  folder on your Drive is no longer there, at the next start or within ten minutes while it
  syncs, and syncs again by itself once that folder is put back. Nothing is removed from this
  computer because of it.
- An encrypted folder's header is not deleted for good while the folder has no other header in
  place (see [Encrypted folders](#encrypted-folders)).
- An item from an encrypted folder shows its real name on a computer that has the folder's key,
  and a meaningless name elsewhere. With [change records](#change-records) on, an item you restore
  here is recorded as your doing; one restored in Proton's web app is held like any change no DA
  Drive made.

### Sharing

With one item of your own selected, **Share…** opens its share box. Items in an
[encrypted folder](#encrypted-folders) cannot be shared: whoever you share them with would get
names and content they cannot read.

- **A link** lets anyone who has it see and download the item without a Proton account. Choose
  how long it works (never, a day, a week or 30 days) and, if you like, a password, then **Make a
  link** and **Copy**. What opens the item is the part of the link after `#`, which Proton never
  sees in plain: it is kept on your Drive encrypted to your own key, so that the link can be shown
  again, and Proton is given only what lets it check that a visitor knows it. The expiry and password can be changed later without changing the link; **Remove the
  link** ends it. A link whose details on the Drive do not fit together is not shown, as its
  address could give your own password away.
- DA Drive uses an item's existing share only if it is the item's own and you signed it;
  otherwise the share box says so, and you share it on Proton's website instead.
- **People:** type someone's Proton address, choose **Can view** or **Can edit**, and **Share**.
  They are invited, and see the item under Shared with me once they accept. The item's key is
  encrypted to the key Proton gives for their address. DA Drive cannot check that key is theirs
  the first time (Proton's apps check it against Proton's key transparency, which DA Drive does
  not have yet); from then on it keeps the keys it first saw (see [Others' keys](#others-keys)).
  The invitation's email does not carry the item's name. **Make viewer**, **Make editor**, **Send
  again** and **Remove** change or withdraw access.
- **What an editor makes in what you share** is signed with their key, not yours. DA Drive takes
  it as theirs once it has checked that they are an editor of something you share: your key
  signed what invited them, to a key DA Drive keeps for their address, and that key signed their
  acceptance. From then on, what that key signs is taken as theirs anywhere in your Drive, not
  only in that share (a file they made still reads after you move it out of the share). Anything
  else signed in someone else's name in your Drive is held. Whether someone is an editor or a
  viewer is Proton's word, though: nothing signed says which. To narrow that, turn on **Ask me
  about editors DA Drive did not make** in Settings: someone's key then counts only once you have
  made them an editor of one of your shares in DA Drive, or said so when asked on the Drive page.
  Once it counts, it stays trusted, also after **Make viewer** or **Remove**, and also for what it
  signs later: Proton does not change a share's keys when someone is removed, so what they could
  read stays readable to them.
- **Stop sharing…** removes the link and everyone the item is shared with. **Shared by me**, at
  the top of the Drive page, lists what you share (at most 1,000 items; one whose name cannot be
  read is left out).
- **Shared with me** lists invitations, to **Accept** or **Decline**, and what others share with
  you, to open and download (checked against the owner's keys as DA Drive keeps them). DA Drive
  looks for new invitations at sign-in and every ten minutes and says so once by desktop
  notification (Settings can turn that off). An invitation whose signature is not that of the
  address it says it is from says so. **Accept** accepts the invitation as it was shown; if it
  changed since, it is not accepted, and DA Drive asks you to look at it again first. As an editor you can make folders, upload, rename and
  upload new versions in what is shared with you, but DA Drive writes only where it can trace
  each folder key above to you, the sharer, or someone you have exchanged an invitation with: a
  folder someone else made in the share opens, but is not written into.
- <a id="others-keys"></a>**Others' keys.** The keys of someone else's Proton address are taken
  from Proton when DA Drive first meets the address (an invitation from them, or one you send),
  and kept. Keys Proton lists for that address later are not trusted, and nothing more is shared
  with it, until you choose **Trust the new keys**, after checking with the person, another way
  than Proton, that they changed their keys. An item in your own Drive is taken as yours only
  when your own keys signed it.

**A link someone gave you.** **From a link…** downloads what a Proton Drive link
(`https://drive.proton.me/urls/…`) holds, asking for its password if it has one. It is opened as
Proton's web page opens it for a visitor, with a session of its own, never your account's; the
part after `#` is never sent. Proton must prove it knows the link, and every file is checked
against the list of blocks its version gives and, where there is one, the SHA-1 in its encrypted
details, whose signature a visitor cannot check. Who made what a
link gives cannot be known: treat it as any download from the internet.

### Proton Docs and Sheets

A Proton Doc or Sheet is not a file with content: on your Drive it is an empty item of a type of
its own, and the document is kept by Proton's Docs service and opens in the browser.

- **On the Drive page** it says "Proton Doc" or "Proton Sheet" where a size would be. **Open in
  browser** opens it; there is nothing to download.
- **In a sync folder** it is a small read-only placeholder file ending in `.protondoc` or
  `.protonsheet`, holding one line that says what it is. Nothing written into it is ever
  uploaded onto the document: if a program writes into it anyway, the upload is refused and the
  folder's card says so. Renaming or moving the placeholder within its sync folder renames or
  moves the document; removing it, or moving it out of its sync folder, moves the document to
  Proton's trash. Move documents between folders on the Drive page instead.
- **A copy of a placeholder** is an ordinary file of yours, and opens nothing. What a placeholder opens,
  and whether what is written into it is refused, is decided by what the Drive says the item is,
  never by a file's name or content. (An empty file of yours whose name ends in `.protondoc` or
  `.protonsheet` still arrives on your other computers as a read-only placeholder would.) A file of yours
  is never turned into a placeholder because the Drive now calls it a document; it keeps its
  content here, and the folder's card says so.
- **Opening it from your file manager:** Settings, **Open Proton Docs and Sheets in the
  browser**, registers the two file types for your user. Opening a placeholder then asks the
  running DA Drive which item it stands for, and opens the address made from the Drive's IDs
  for that item. The file must be in a sync folder that is syncing.
- **Export as Markdown…** writes a Proton Doc of your own Drive to a new Markdown file, as
  Proton's own "Download as Markdown" does. A picture on the web is written as a link, not as a
  picture, so a Markdown reader does not fetch it from a server anyone who can edit the
  document chose. Nothing is written over, and a place inside a sync folder or DA Drive's own
  folders is refused (the file would be synced up in plain). DA Drive checks that the document's
  key is signed by the item's key (or, as older Proton apps signed it, by one of your address keys) and that each change is signed by its author with a key DA
  Drive trusts; a change by someone it has no trusted key for is named when the export ends. The
  newest changes may still be only with Proton's live service: if one is missing, open the
  document in the browser for a moment and export again. Sheets and documents shared with you
  are not exported. The document is read in a separate, limited process, so one made to be
  enormous stops that process, not DA Drive.
- In an **encrypted folder** a Doc made in Proton's web app is an item DA Drive did not make
  there: shown on the Drive page and not synced.

### Proton Photos

The **Photos** page shows your Proton Photos: **All photos** (newest first, by when each was
taken), **Favourites** and **Albums**, listed, previewed and downloaded as files are on the
Drive page.

- **Timeline** scrolls by capture day; **Gallery** shows previews a page at a time. In every
  layout you can search by file name or date (such as `2025-07`) and filter by media type. **EXIF** in the viewer
  shows camera, lens, time, exposure and size where available.
- **RAW + JPEG** groups pictures of the same name and day; **Possible duplicates** groups files
  of the same size whose signed SHA-1 matches, whatever their names. Grouping downloads, merges
  and deletes nothing. **Verify originals** reads 2 to 20 selected files and compares their
  SHA-256, as a transfer that can be stopped.
- **Import photos…** and **Import a folder…** upload pictures and videos (into an album, if one
  is open). A photo already in your Photos with the same name and content is not uploaded again
  (Proton's own check), so an import can be run again over the same folder. The time taken is
  read from EXIF where there is one.
- **★ Favourite**, **Add to album…**, **Remove from album**, **New album**, **Rename album** and
  **Delete album…** (which keeps its photos) do as they say.
- **Private albums…** keeps encrypted copies of chosen photos on this computer only, under a
  passphrase of their own that cannot be recovered. **Remove local copy…** removes only the
  private copy; **Export unencrypted copy…** writes a new file where you choose. Private albums
  stay across sign-out. Keep independent backups.
- Each photo is checked as a file of your Drive is: its name and keys against their signatures,
  its content as it downloads, its preview before it is shown. One that fails is listed as an
  unreadable item.

### Archive

The **Archive** page copies a folder of this computer to your Drive, to keep there. It is
uploaded once and then left as it is until you **Update** it; the folder here can change, move
or be deleted meanwhile. An archive is never one of your sync folders.

**Archive a folder** asks for the folder, a name, and how it is kept:

- **Not encrypted:** a plain folder in **Archives** at the top of your Drive.
- **Encrypted with your DA Drive code:** an [encrypted folder](#encrypted-folders) at the top of
  your Drive, opened with your DA Drive code on any computer that has it.
- **Encrypted with a code of its own:** only that code opens it, not your DA Drive code and not
  your Proton password. DA Drive makes a code, or you choose a passphrase (at least 16
  characters, and strong enough). **If it is lost, nothing can open the archive again.** You
  choose whether this computer keeps its key, or forgets it once each upload is done (or
  stopped), after which what is in it on the Drive cannot be read here without the code. The
  names of its files stay in DA Drive's own records on this computer, as for any folder it syncs;
  full-disk encryption covers those.

An encrypted archive's own name is not encrypted. It also leaves a small `.dadrive-archive` file
in Archives, by which your other computers find it.

Before archiving, the preview counts what will be left out (links, special files, temporary
files, mounts, unreadable names); the card lists it afterwards. Check that before you dispose of
an original.

Each archive has a card:

- **Archived as of** a date: the last time all of it was up.
- **Update…** makes the archive match the folder as it is now: new and changed files go up, and
  **what was removed from the folder since is removed from the archive too** (to your Drive's
  trash), many at once held for your answer as in a sync folder. Files are compared by content
  where their size and time could hide an edit. The source folder is never changed: if the
  archive was changed on the Drive, the update does not end, and the card says why (also when
  change records hold the change).
- **Stop the update**, while one runs: what went up so far stays on the Drive, the archive keeps
  the date of its last update that ended, and nothing runs for it until you **Update** it again.
- **Download…**, **Unlock…**, **Lock**, **Keep its key here**, **Forget its key…**,
  **Recovery sheet…**, **Show on the Drive page**, and **Remove from list…** (the copy on the
  Drive stays).

**On your Drive** lists archives that are not on this computer's list (made elsewhere, or taken
off it). They can be downloaded; an encrypted one opens with **Open with its code…** until DA
Drive stops. An archive is updated only from the computer that made it.

### Checking your Drive

**Check my Drive** (Account page) reads every item on your Drive as syncing does, without syncing or changing anything, and lists the items DA Drive would hold (the first hundred,
and how many more), with where each is and what is wrong. Run it before you sync an account that has been in use for a while: old items,
or items signed with keys you no longer have, show up there. A file's list of blocks is checked
only when the file is downloaded.

Held items are listed without their names: a name that does not check out cannot be trusted,
and showing it would let a server put words in front of you. For the same reason DA Drive never
shows a message the server sends; it shows at most Proton's numeric error code.

### Comparing a sync folder with the Drive

Proton's sync engine learns of changes on the Drive from the Drive's change feed. A change that
never reached it that way is never synced, and the folder still says it is up to date. **Compare
with the Drive**, on each folder's card, has the engine list the whole folder on your Drive
again and sync what differs. It makes one request to Proton for each folder inside the sync
folder, about half a second each, and syncing waits meanwhile, so it runs only when you ask.

### Conflicts

When a file was changed on both sides before either change was synced, both versions are kept:
one under its own name and one renamed. Nothing is overwritten.

- **An edit wins over a removal:** a file removed on one side while edited on the other comes
  back, with the edit (Proton's engine's rule).
- **A folder removed on one side while something in it changed on the other** goes, and each
  changed item is kept at the top of the sync folder, with "(# Delete conflict …)" in its name.
- **An edit on one side and a rename on the other** are both applied.
- **After a kill or a power cut during an upload**, the file is not kept twice: DA Drive notes
  each upload's last step before it is sent, and at the next start takes the two for one if the
  file is still what went up.

The copies kept are listed on their folder's card, with why and when, from what the engine did
rather than from their names. Compare each with the file of its own name; DA Drive deletes
neither. The list starts afresh when DA Drive starts.

### Marks in your file manager

Settings can add marks and a **DA Drive** menu to **Nemo**, **Dolphin** and **Files**
(Nautilus 43 and later). The marks:

- **Synced** (a green tick): the same here and on your Drive; a folder only when all of it is.
- **Syncing** (blue arrows): a change is on its way.
- **Waiting for your answer** (an amber question mark): held, such as a removal DA Drive is
  asking about, or a damaged file.
- **Not synced** (a grey minus): left out of sync, or the folder is paused.
- **A problem** (a red exclamation mark): it failed to sync.

In a folder with files on demand an item also shows a **cloud** (on your Drive only) or an
**arrow down** (kept on this computer). An item with no mark is one DA Drive has said nothing
about yet, or DA Drive is not running.

With one item selected, the menu has **Show in DA Drive**, **Share…**, **Copy link** (a link made
as Proton's own "Copy link" makes it, if there is none), **Why is it marked so?** where the mark
has a reason (in Dolphin, **Is it synced?**), and in folders with files on demand **Keep on this
computer** and **Free up space**. The file
manager never waits for DA Drive: an answer not given within two seconds is given up.

- **Nemo** needs its Python support (`python-nemo` or `nemo-python`; Mint has it): the switch
  shows only once that is there. Close Nemo's windows after turning it on.
- **Files** needs its Python support (`nautilus-python` on Fedora, `python3-nautilus` on Ubuntu
  and Debian, `python-nautilus` on Arch); the switch names the package until it is there.
- **Dolphin** gets the menu everywhere, **Keep on this computer** and **Free up space** included
  (it cannot limit it to sync folders), and the marks need
  KDE Plasma 6 with Qt 6.8 or later and show from your next login.

Each switch writes its files into your own folders (`~/.local/share`, and for Dolphin also
`~/.local/lib/qt6/plugins` and a login script in `~/.config/plasma-workspace/env`), and turning
it off removes them.

### The command line

The AppImage (or `dadrive`, if you put it on your path under that name) takes:

- `dadrive status`: how syncing stands, one sync folder a line.
- `dadrive pause [<path>]` and `dadrive resume [<path>]`: every sync folder, or the one the
  path is in.
- `dadrive state [--notify] <path>`: what DA Drive knows of an item, and why.
- `dadrive keep [--notify] <path>…`, `dadrive free [--notify] <path>…`, `dadrive auto
  [--notify] <path>…`: keep items of a folder with files on demand here, free their space, or
  undo either.
- `dadrive show <path>`: the Drive page at an item of a sync folder. `dadrive share <path>` opens
  the item's share box, and `dadrive copy-link <path>` also makes a link if it has none, and
  copies it.
- `dadrive open <file>`: a Proton Doc or Sheet in the browser.
- `dadrive decrypt`: a downloaded encrypted folder (see [Encrypted folders](#encrypted-folders)).

All but `decrypt`, which needs no running DA Drive, ask the running DA Drive; `show`, `share` and
`copy-link` start it if it is not running. A command that cannot reach DA Drive says so within
five seconds. Once connected, `pause` and `resume` wait up to 15 seconds for each folder, `open`
up to 75 seconds for an answer, and `keep`, `free` and `auto` up to three minutes.

### Settings

- **Upload** and **Download** limits, in KiB/s per direction (zero is no limit). Very low
  limits can make transfers time out.
- **Cache verified file blocks and previews:** recent video blocks, thumbnails, previews and
  EXIF details, kept encrypted on this computer.
- **Download cache per folder (GiB)** and **Programs remembered**: see
  [Folders with files on demand](#folders-with-files-on-demand).
- **Local damage check**: see [Silent corruption](#silent-corruption).
- **Many removals or replacements at once**: how many files may be removed or replaced in one sync folder, and
  within how many minutes, before DA Drive asks (default: 100 within 10 minutes; ten times that
  within a day is asked about too). See [Keeping your files safe](#keeping-your-files-safe).
- **Marks and a DA Drive menu** in Nemo, Dolphin and Files; **Open Proton Docs and Sheets in the
  browser**; **Start at login**.
- **Ask me about editors DA Drive did not make** (off by default): see [Sharing](#sharing).
- **Say on the desktop when something is shared with me** (on by default).
- **Drive history** (off by default): see [The Drive history](#the-drive-history).
- **Detailed log** (off by default): see [Logs](#logs).
- **Delete checksum records…**: see [Silent corruption](#silent-corruption).

## Keeping your files safe

DA Drive's first rule is not to lose your files.

- **Nothing sync removes or replaces is destroyed.** A file removed here because it was removed
  on the Drive goes to the desktop Trash, and so does the old version of a file replaced by a
  newer one from the Drive. A file removed on the Drive because you removed it here goes to
  Proton's trash, and Proton keeps the old versions of a file replaced there. If the desktop
  Trash cannot be used, the file stays as it is and the folder's card says so: a failed move to
  the Trash never falls back to deleting for good. In a btrfs subvolume made inside another,
  where file managers show no Trash, what is removed is copied into your home Trash first.
- **Sync never deletes anything for good,** here or on the Drive. Only **Delete for good…** and
  **Empty the trash…** on the Drive page do (see [The Drive page](#the-drive-page)).
- **A folder removed on the Drive takes nothing along that was never on it.** If it holds
  anything sync does not carry (another disk, a link, a name that is not valid text, a temporary
  file such as a lock file), it stays, and the window says why. If it holds a change of yours not
  yet synced, it stays too, the folder's card says so, and that file goes up first.
- **A removal or newer version from the Drive waits while the file here may hold edits:** the
  file is read and compared with what was synced before it goes to the Trash. If DA Drive cannot
  confirm it, the file stays and the folder says "Not all synced".
- **Many removals or replacements are held.** When more files would be removed or replaced than
  the limit in Settings (by default 100 within 10 minutes, or 1,000 within a day), in either
  direction, the rest wait for your answer. Files inside a removed folder count. Each direction
  has a count of its own: what goes to the Drive and what comes from it. This is what
  stops a server replaying old versions of everything, or a program here scrambling your files,
  from going through unasked. Each sync folder is counted and answered on its own.
  - **Go ahead** lets through what the window showed you, no more: if what is held changed while
    the question was open, nothing goes and you are asked again.
  - **Keep them** leaves the files where they are and stops asking; the folder's card says how
    many you kept, and **Ask me again** asks again. If you put the files back yourself, the
    question goes away by itself.
- **A missing folder is not a delete.** A folder found missing inside a sync folder, rather than
  seen being deleted, is never removed from your Drive without asking.
- **Conflicts keep both versions** (see [Conflicts](#conflicts)).
- **Items DA Drive cannot trust are held, not deleted** (see [Held items](#held-items)).
- **What is held stays held.** Removals waiting for your answer, damaged files and held Drive
  items are kept on disk, so a restart, a crash or a change of settings lets none of them
  through; only your answer does. A held removal is dropped only once sync has run for a day
  without asking for it again (you put the files back). If that record cannot be read, or DA
  Drive stopped with a change to it not yet saved (a full disk, then a crash), every removal is
  held until you answer, as what was held cannot be known, even one you let through just
  before. So is every removal while that record cannot be written when DA Drive starts. (One
  case is not caught: a disk that turns read-only while DA Drive runs keeps the mark that the
  record is whole, so a change held then can be lost at a restart after the disk is writable
  again.)
  **Keep them** then stands for what you were shown.
- **A file that arrives from the Drive is never made executable** here (a new version of a file
  you made executable keeps that permission). A new version keeps the file's permissions and its
  access control list (ACL), and opens it to no one more: while it is being written, only you
  can read it.

### Ransomware and other harmful programs

Ransomware scrambles your files, or replaces them with scrambled copies, and asks for money to
undo it. A sync folder carries that to your Drive like any other change, and from there to your
other computers. This is what stands in its way, what does not, and what to do.

**What DA Drive does.**

- **Many files at once are held** (above), on the computer that is hit as its changes go up, and
  again on each of your other computers as they come down.
- **What does go through is not destroyed.** A file replaced on the Drive keeps its earlier
  versions there, for as long as Proton keeps them; a file removed goes to your Drive's trash. On
  your other computers, what sync replaces or removes goes to the desktop Trash.
- **Nothing is deleted for good through DA Drive until it has been in the Drive's trash for
  three days**, whichever program asks, and a refusal is said on the desktop: if you did not
  ask, a program on this computer did.
- **Restoring versions again and again is limited:** where your plan keeps no more versions of a
  file, its versions are restored at most three times an hour while DA Drive runs (the count starts
  afresh when it starts), so that its history cannot be emptied quickly that way through DA Drive.
- **An encrypted folder's header stays on the Drive.** Without it your code opens nothing. DA
  Drive refuses to remove it, puts it back whenever it is gone, and does not delete its last copy
  for good.
- **A folder can be copied as it was at a moment you choose**, onto a disk of yours, from any
  computer signed in to your account (see
  [A copy of a folder as it was, without the Drive history](#a-copy-of-a-folder-as-it-was-without-the-drive-history)),
  and with the [Drive history](#the-drive-history) on, put back in place.

**What it cannot do.**

- **A program running as you can do what you can.** It can read what the keyring keeps for you
  and use your Proton session directly, without DA Drive: empty the Drive's trash at once, or
  delete anything. It can change DA Drive's settings and files, or replace DA Drive. The limits
  above hold for what is asked of DA Drive as you installed it, not against a program that goes
  round it; no sync client can make them. Only a backup that the computer cannot change protects
  against that.
- **A slow attack stays under the limit:** up to 100 files every ten minutes, and 1,000 a day,
  in each sync folder and each direction, go through unasked. Their earlier versions and the trash are then what you
  have.
- **Proton keeps only so many versions, for so long**, by your plan. Damage found later than
  that cannot be undone from the Drive, and a file changed again and again here loses its oldest
  versions the same way.
- **A second computer is not a backup.** It receives the damage, with what was replaced in its
  Trash.

**Before anything happens.**

- Keep a backup that DA Drive and your computers cannot change: a disk you unplug, or a backup
  service that keeps versions and delays deletion by itself. Try restoring from it.
- Turn the Drive history on (Settings), on a computer other than the one you use most if you
  have one.
- Keep your DA Drive code and the recovery sheet away from your computers.
- Leave **Many removals or replacements at once** at its default, or lower. When DA Drive asks about removals
  you did not make, do not answer **Go ahead**.

**If it happens.**

1. Take the computer that was hit off the network. On your other computers, pause the sync
   folders, and answer **Keep them** (or **Keep it on the Drive**) to anything DA Drive asks about. Answer **Go ahead**
   nowhere.
2. Empty nothing: not the Drive's trash, and not the desktop Trash on any computer.
3. From a computer or phone that was not hit, change your Proton password and end every other
   session in Proton's account settings.
4. Get the files back from a computer that was not hit: a
   [copy of each folder as it was](#a-copy-of-a-folder-as-it-was-without-the-drive-history), made
   from Proton's versions and trash; with the Drive history, a
   [copy from the history](#a-copy-of-a-folder-as-it-was-in-another-folder), which also knows
   what was moved or renamed, or [put the folder back](#putting-a-folder-back-as-it-was). Single
   files: **Versions…** and the trash on the Drive page, and the desktop Trash of your other
   computers. Do it soon: versions are kept only as long as your plan says.
5. Check what you got back before anything syncs again. Set the computer that was hit up afresh
   before DA Drive runs on it again.

### Time zones and clocks

Syncing does not depend on time zones: every time DA Drive keeps or compares is in UTC, as are
the file times of ext4 and btrfs, and signatures are dated by Proton's servers' clock, as
Proton's own apps date them. Moving between zones or a change for daylight saving changes
nothing.

What matters is this computer's clock. If it is more than ten minutes from Proton's, nothing is
synced, and nothing is uploaded, made, renamed, moved or deleted for good from the Drive page,
until it is right again (moving items to and from the trash still works), and syncing then
starts by itself (see [What no client can fix](#what-no-client-can-fix)). Keep the clock set
automatically.

### The Drive history

Proton keeps old versions of each file, but not of the Drive as a whole: after a mistake or an
attack that touched many files, there is no "put everything back as it was on Monday". The Drive
history gives you that for your sync folders. When it is on (Settings, off by default), it
records which version of each item was where, from moment to moment, for 90 days (adjustable).
It holds your files' names and when they changed, so it is encrypted and stays on this computer.
When turned on, it reads each sync folder on the Drive through once, so that it knows each
folder whole from then on.

#### Putting a folder back as it was

**Put back as it was…** on a sync folder's card (Folders page). Choose the day and time (the
calendar says how long, and how many versions of a file, Proton keeps for your account), and
**Look**: DA Drive says what it would do, with examples, before anything is changed. **Put back**
does it, after reading the Drive and the history again: if it would now do anything the look did
not show, it stops and shows what it would do now. **Stop** stops it part-way.

- **A file with another version since** gets the version it had then, as a new version made now.
  The versions since stay, so this can be undone too; for a file that already has as many old
  versions as Proton keeps, its oldest goes for good.
- **An item moved or renamed since** is moved and renamed back; one that has its place now is
  renamed first, with "(put aside)" in its name.
- **An item trashed since** is brought back from Proton's trash.
- **A folder deleted for good** is made again, and what is still on the Drive of what was in it
  is moved back. A file deleted for good cannot be put back, and is listed.
- **Anything made since** goes to Proton's trash.

Everything is done on the Drive, and your folder here follows as it follows any change (many
removals held for your answer, as always). What it acts on is only what the history knows:

- What was made since can be told only where the history knew the whole folder at that moment;
  elsewhere such items are left alone, and the look says so.
- The last two minutes or so before the moment may not be known yet: the history learns of a
  change from the Drive's change feed, which is read about every minute and a half. Choose a
  moment two minutes or more after the change you want to keep.
- **A version Proton no longer keeps** cannot be put back. The look says which files' version
  from then is likely gone, and you choose whether those get **the oldest version Proton still
  keeps** instead, or are left as they are. Putting the folder back again does not move a file on
  to a later version.
- A moment that would send most of the folder to the trash is said plainly first.
- Held items, an encrypted folder's header, and (with change records on) changes waiting for
  your answer are never touched. It works on one sync folder at a time.

#### The full list

When putting back or a copy has ended, the panel lists the files it did not do as asked, or did
otherwise (given the oldest version kept, left as they are, not in the copy, not fetched), at
most a hundred lines. **Save the full list…** saves all of them as a CSV file, with the path,
what happened and why. A cell that begins as a formula would is prefixed with an apostrophe, so
a spreadsheet shows it rather than runs it. The list of an encrypted folder names its files in
plain, so it is not saved into a sync folder that is not encrypted.

#### A copy of a folder as it was, in another folder

The same panel offers **Make a copy of it as it was, in another folder on this computer**
instead: nothing on the Drive or in the sync folder is changed. **Choose folder…** (outside your
sync folders and DA Drive's own), **Look** (how many files and how much space), then **Make the
copy**, into a new folder such as "Documents as it was on 1 Dec 2026 at 09.30".

- Each file comes at the version it had then, from its current version, its old versions, or
  Proton's trash, checked as any download is; an encrypted folder's files come out in plain.
  A version's content must also have the size the history recorded for it; beyond that, which
  of a file's versions the Drive sends is the Drive's word (nothing signed names a version).
- A version Proton no longer keeps is handled as when putting back: you choose whether to get the
  oldest kept version or leave the file out. A file deleted for good is listed as not in the
  copy.
- While it is made, the folder's name ends in ".part". **Stop** gives control back within
  seconds, even on a share that stopped answering, and **Resume** goes on from there. Nothing on
  this computer is written over.
- **Open the copy** opens it when it is made, and **Save the full list…** saves what it left out
  or gave another version.

#### A copy of a folder as it was, without the Drive history

The Drive history is kept on the computer that recorded it, which after an attack is often the
one you can no longer use. So the Drive page can make a copy of a folder as it was from what
Proton itself keeps, **on any computer signed in to your account**, one set up afterwards
included. Select a folder (or nothing, for the folder you are in), choose **A copy as it
was…**, a day and time, and **Choose folder…**; **Look** says what the copy would hold and what
it cannot, before anything is fetched. **Nothing on your Drive is changed.**

- **A file not changed since** is copied as it is. **A file changed since** gets its newest
  version from before the moment; if Proton no longer keeps one, the file is left out and listed
  (a tick gives it the oldest version kept instead). **A file made since** is left out, going by
  when Proton says the file itself was made. **A file moved to the trash since** is copied from
  the trash.
- **What cannot be told is left out and listed, with what to do,** never guessed: a folder in the
  trash (restore it, then look again), a file changed and then trashed, a file whose version list
  is not whole, an item that does not check out.
- An [encrypted folder](#encrypted-folders) is copied in plain on a computer that has its key.

What it cannot know, which a copy from the Drive history does: **what was moved or renamed
since** (such a file is copied where and as it is now; ransomware that renames every file leaves
you the right content under the new names), **what was deleted for good**, and exactly what was
in each folder, as the times are Proton's word. Choose a moment well before the damage began, and
look through a copy before you rely on it.

## Silent corruption

Most Linux systems use ext4, which keeps no checksums of file contents. A file can rot on disk
(a bad sector, a failing drive, faulty memory) without its size or time changing, and the sync
engine, which goes by size and time, never notices. The next edit then uploads the damage over
the good version on your Drive. DA Drive checks for this:

- **It records what each synced file holds.** Whenever a file's whole content passes through DA
  Drive, up or down, its size, time, SHA-256 and SHA-1 are recorded, by file ID, encrypted in DA
  Drive's vault. Files synced before get a record the first time they are checked.
- **It checks them again, slowly.** In the background every file in every sync folder is read
  again every 30 days by default and compared with its record. **Settings → Local damage
  check** sets the interval (1 to 365 days), and whether it may read at 40 MiB/s instead of 10 on mains
  power; the check waits while a folder is
  busy or the computer is on battery, and goes on after a restart. When syncing starts or
  resumes, files whose change time moved while their size and time stayed the same are checked
  at once.
- **Check for damage now**, on a folder's card, reads the whole folder at full speed.
- **A file whose size and time are as recorded, but whose content is not, is reported,** and so
  is one the disk cannot read. Until you choose, the file is held: an edit to it is not uploaded
  over the Drive's good copy. The banner offers:
  - **Restore from Drive:** downloads the Drive's copy, checks it against the record, puts a copy
    of the damaged file in the desktop Trash, and writes the good content back into the file. A
    file with other names on the disk (hard links) is not written into: download the Drive's
    copy and put it in place yourself. Nor is a file a program has open: close it there, then
    choose again. Nor is one DA Drive cannot keep other programs out of while it writes
    (another user's file, or one on a disk without leases): put the Drive's copy in place
    yourself. A program that opens the file to read it while it is being written (a file
    indexer, a file manager) waits until the Drive's copy is in, for up to the system's lease
    time (45 seconds, unless changed); after that it reads what is there so far. One that opens it to write
    also waits, DA Drive stops writing at once, and the file then stays held, as it may hold
    what that program wrote.
  - **Keep this version:** for when the change was yours (some tools put back a file's old time
    after changing it). The file is then synced as an edit. A file moved or renamed since it was
    found stays held: put it back where it was, then choose again.
- **It never takes a folder it cannot see properly as one whose files are gone.** A missing sync
  folder is waited for, a file it cannot read is passed over, and records are dropped only after
  a pass that looked at everything.
- **Delete checksum records…** in Settings starts a fresh baseline. Resolve any reported damage
  first. Each sync folder then starts again, and a file with no record is compared with its Drive
  copy (downloaded where the Drive's copy has no signed checksum), then and at each start until it
  has been; one that cannot be read or compared just then is named on its folder's card as not
  synced, and tried again.
- **On upload**, each encrypted block is decrypted and compared with what was read from the file
  before it is sent, so a block damaged in memory is not uploaded. In an encrypted folder this
  checks Proton's layer of encryption only, not DA Drive's own: a block damaged as DA Drive
  encrypts it is found when it is downloaded.

**Limits.** Damage from before a file was first recorded cannot be told from an edit. A tool that
edits a file and puts its old time back looks like damage: choose **Keep this version**
(VeraCrypt containers do this by default; turn off "preserve modification timestamp of file
containers" there). A file changed through a long-lived memory map (some databases and virtual
machine images) can look damaged too: keep such files out of sync folders while in use. The
Drive's copies are checked each time they are downloaded, not on a schedule.

## Assuming a compromised server

### What Proton's design already does

Proton Drive's design is sound. Every file has its own key; every block is encrypted with
authenticated encryption; keys, names, the list of a file's blocks and its details (size, time,
checksum) are signed by whoever made them. The connection to Proton is TLS with Proton's
certificate keys pinned. If Proton's servers behave as they should, none of what follows
matters.

### Where Proton's own clients fall short

DA Drive is built on Proton's own code: the sync engine of Proton's Windows app and Proton's
Drive SDK. Read with a hostile server in mind, the checks are mostly there, but their results are
not acted on: signature failures on keys, names and content keys are logged and the item used
anyway; the keys used to check signatures come from the server; and the Windows client caught
and ignored a failed check of a file's list of blocks. So a compromised server could swap the
key of a folder or file for one it holds, and everything later put in it would be encrypted to
the server; and it could plant files and folders that the client syncs as yours. Proton's web
app marks failed items and asks before downloading one, but still offers it.

This is a gap in enforcement, not in the design, and partly a trade-off: refusing locks people
out of old items signed with keys they have since replaced, and Proton's early Drive did not sign
everything. DA Drive takes the strict side, and lets you accept such items one by one. It also
sends Proton no counts of failed checks, which would tell a tampering server it had been noticed.
The [hostile-server plan](docs/hostile-server-plan.md) has the details.

### What DA Drive checks

**Only your own keys are your keys, and only ones that prove themselves.** An address key counts
only if it unlocks: through a token your user key decrypts and signed, or, for an old account's
key made without one, with your key password. A
key the server lists for your address that does not unlock is ignored. What claims to be signed
by you is checked against these keys only. Other people's keys are used for what they share with
you, and in your own Drive for people proven editors of something you share (see
[Sharing](#sharing)); each is kept as first seen (see [Others' keys](#others-keys)).

**A signature that fails is a refusal.** When DA Drive reads an item, the share it belongs to,
the item's key, its name, a folder's hash key, a file's content key and its signed details must
all verify, on both of the paths Proton's code reads items by (the sync engine's and the SDK's),
so a server cannot show the checks one thing and the upload another. An item that is anonymous
in some parts and signed in others is refused too.

<a id="held-items"></a>**Items that fail are held.** A plain refusal would cost data: the sync
engine takes an item missing from a listing as deleted, and one item it cannot read stops its
folder and the whole change feed. DA Drive changes Proton's engine so that such an item is
**held**: it stays exactly as it was, is not synced either way, is never taken as deleted, and
holds up nothing else. The window says so, the Drive page shows it as an unreadable item, and a
local copy stays untouched. Held items are read again every hour (and with **Read them again
now** on the Account page): one held for a cause that has passed (a key made on another device
since, a clock that was wrong) then syncs as usual.

**Using a held item anyway.** An item held only because signatures on it do not check out (an old
upload, signed with a key you no longer have or made before Proton signed everything) has **Use
it anyway…** on the Account page. It is taken exactly as it is then: DA Drive keeps a fingerprint
of each part that failed, and if the server later changes any of them, the item is held again.
What you put into such an item afterwards is encrypted with its keys, so if the server made them,
the server can read it. An item that cannot be decrypted at all cannot be used.

**Downloads are checked whole.** A file whose list of blocks is unsigned, signed by a key that is
not trusted, or does not match the blocks that arrived is refused, and nothing of it is kept. So
is one that is not as its signed details say: each block as long as its uploader made it, and the
whole file as long and with the same SHA-1. A version with no signed list of its blocks' lengths (a very
old upload, or a server that leaves its signed details out) must be laid out as Proton's apps write it (each block
but the last 4 MiB, at most a thumbnail and a preview, and none on a file with no content), or it
is refused: otherwise a server could pass a thumbnail off as part of the file. The whole file is
compared with the SHA-1 its uploader signed wherever there is one, whatever the server says of
having checked it. This holds for sync, the Drive page, earlier versions, photos and files
shared with you. A video played from the Drive has its signed list of blocks, and each block,
checked before it is shown, and the whole-file SHA-1 only when it is played through from the
start.

**The network is fixed.** Every request goes over HTTPS to `proton.me` or a subdomain of it,
whatever address the server hands out for file blocks; anything else is refused before it is
sent. Certificates must pass the ordinary checks *and* carry one of Proton's pinned keys.

**Every protection has an attack test.** DA Drive's tests include a stand-in Drive server that
misbehaves: it swaps keys, plants items, rearranges file blocks, adds keys to your address,
strips signatures. Each attack DA Drive fixes in [How far it goes](#how-far-it-goes) is a test that fails without
DA Drive's change and passes with it.

### Change records

Every check above rests on one thing the server must not have: your password, which unlocks your
keys. A server that captures it (at a sign-in on the web, or in any Proton app whose code it
serves) can sign anything as you, and every signature check passes. Change records add a second
key the server never sees.

**What they are.** Each of your computers running DA Drive records the changes it makes on your
Drive: an item made, a new version of a file (with the SHA-256 of what it uploaded), a rename or
move, a removal. The records are locked with your DA Drive code, which only your computers know,
and kept on your Drive, where your other computers read them. A change in a sync folder that none
of your DA Drives recorded (made on the web, on your phone, or by the server itself) is **held**:
the copy here stays as it was, and the change is listed on the Account page. A file a DA Drive
recorded must also download with the content recorded for that version. Proton's apps ignore the
records. The [design](docs/change-records.md) has the format and the threat model.

**Your DA Drive code comes first.** On the Account page, **DA Drive code**, **Create a code** on
one computer: 32 letters and digits (160 random bits), shown with a **Copy** button. Keep it
somewhere safe, such as a password manager, and enter it on each of your other computers. Its
card shows a **check** of four letters and digits, the same on every computer with the same code: if two
computers show different checks, one has a mistyped code. Instead of a generated code you can
**Choose a passphrase…**: at least 16 characters on one line, and at least 70 bits by the strength
estimate (160 recommended). The code is kept in the vault and never sent anywhere. **Forget it on
this computer…** removes it there (not while change records are on there, or an encrypted folder is
synced there).

**Turning them on.** On the Account page, **Change records**, **Turn on** on the first computer,
and **Join another computer's records** on each of the others. Joining never starts afresh: if
the records on the Drive do not open with this computer's code, or there are none, it says so and
changes nothing, so a server that hid the records cannot get a computer to start over. When
records are turned on, joined, or a sync folder is added, DA Drive reads that sync folder on the
Drive and takes it as found; until it has read a folder through, that folder is not synced, unless you choose **Sync now,
unchecked until then…** on the Account page.

**What is held, and accepting.** The Account page lists each held change: the item's name, the
sync folder, and what changed. A change is shown only after two minutes, as another of your
computers may not have written its records yet. **Accept** syncs it here and records it, so your
other computers take it without asking; an answer counts only for the change as listed.
**Accept all** accepts the ones listed. Look at a change before you accept it: the name shown is
the Drive's, which a server with your password can choose.

**Where they are kept.** In `DADrive-Records` at the top of your Drive (called `DA Drive records` before
1.3.0-beta.1, and renamed in place by the first computer of this version that starts with records on),
two files per computer,
compressed and locked with AES-256-GCM under a key derived from the code. A record file altered,
put under another computer's name, or replaced by an older one is not used, and the Account page
says so. The server sees how many of your computers keep records (each has its own pair of files), when
each pair changes, and their length, which is padded. Do not
delete the folder; if it goes, each computer makes it again and writes its records to it, and the
Account page says the folder was removed until this computer's records are back in it.

**Signing out** forgets the code, and the sync folders that stay are not synced again until you
enter it again, or choose **Sync without change records…**.
**Turning them off** on a computer passes on what it holds.

**What they cannot do.** Changes from your phone or the web need accepting, every one, on one
computer. A server can withhold records, so a computer may not learn of newer changes, though
nothing false gets through. A computer that is itself compromised holds the code and can vouch
for anything. What is on the Drive when you turn records on, join, or add a sync folder is
trusted as found. A removal is remembered for 90 days. They add no privacy, and cover sync
folders only, not the Drive page.

### Encrypted folders

**What they are.** Proton encrypts your files with keys it gives your account, and whoever has
your password (or serves the page you type it into) has those keys. An encrypted folder adds a
second layer with a key Proton never has: every name and every file's content in it is encrypted
on your computer with the folder's own key before Proton's encryption. On your computers running
DA Drive it is an ordinary sync folder with plain files. On Proton's side, and in Proton's own
apps, there are only names like `kA3x0…` and files nobody can open.

| Proton, or whoever controls its servers | A plain sync folder | An encrypted folder |
|---|---|---|
| Reads content and names | Only with your password | **Never** |
| Learns file types | Yes | No |
| Sees how many items there are, how they nest, when they change | Yes | **Yes, still** |
| Sees each file's size and each name's length | Yes | **Yes, to the byte** |
| Sees which items in the folder share a name | Only with your password | Yes |
| Sees the folder's own name | Yes | Yes |
| Adds a file or a name of its own making | Held, unless it has your password | **Cannot, unless you let it in** |
| Swaps two files, puts an old version back, copies or moves one within the folder, removes one | Caught by [change records](#change-records) | Caught by change records only |

Sizes, name lengths and the shape of the tree can together give away a well-known set of files
without a name or a byte being read. A passphrase you chose in place of a code made by DA Drive
can be guessed at: whoever holds the header on the Drive can try guesses against it, each costing
one Argon2id stretch. That is why a chosen passphrase must be long and strong. Files on your own computer stay plain: that is what
full-disk encryption is for.

**The key.** Each encrypted folder has a random key of its own, kept on your Drive in a small file
in the folder, `.dadrive-encrypted` (the **header**), locked with your
[DA Drive code](#change-records). Opening a folder takes the code and the header.

- Each computer keeps the header and key in its vault. If the header is removed from the Drive or
  replaced, DA Drive puts its copy back and says so on the folder's card, every time it goes
  (waiting longer between tries if it keeps going). If it keeps being *changed* after being put
  back, DA Drive stops writing over it and says so: check that your computers show the same check
  letters for the code.
- On a computer that has the folder's key, nothing asked of DA Drive takes the header away: it is
  not listed on the Drive page, and moving, renaming or trashing it is refused, whichever program
  asks. A header in the trash is deleted for good only once the folder has a header in place.
- **Each encrypted folder has four check letters**, shown on its card.
  Before a second computer adds an encrypted folder, DA Drive shows the letters it finds there:
  they should match that folder's card on the computer that made it. (Your code opens all your
  headers, so a server could put one folder's header into another.)
- **Recovery sheet…** (Account page, DA Drive code) shows the code and the header of each
  encrypted folder synced on this computer, as text. Keep it with the code. **Save it again after each new encrypted folder**: a sheet saved
  before does not hold the new folder's header.
- **If you lose the code and every computer that had it, the files in your encrypted folders are
  gone.** Proton cannot help. That is why DA Drive asks you to confirm that you have kept the code
  before your first encrypted folder, and when you sign out.

**Making one.** **Add a folder**, choose the folder on this computer, then **A new encrypted Drive
folder** and a name. It is made at the top of your Drive; its own name is not encrypted, so
choose one that says nothing. Nothing is uploaded until the header has been written and read
back.

**On your other computers.** Enter the code there, then **Add a folder**, **An encrypted Drive
folder from another computer**, and click it in the list, where it is marked **Encrypted**. If it
has no header, or your code does not open it, it is not added at all, and never as a plain folder:
a server that hid the header would otherwise get every new file unencrypted. If the header is
missing from the Drive, paste it from the recovery sheet. The local folder must be empty, unless
the encrypted folder holds nothing yet: every upload is encrypted with a fresh key, so a file here
cannot be told to be the Drive's without downloading it.

**The rules.**

- **Only at the top of your Drive, as a sync folder of its own.** A computer that syncs the whole
  Drive as one sync folder cannot also have an encrypted folder.
- **Found inside a plain sync folder** (as on a computer that syncs the whole Drive), an encrypted
  folder is not synced through it at all, and the card says so. **Forget it…** syncs it as
  ordinary files instead, for an encrypted folder that is not yours. A plain sync folder knows an
  encrypted folder by its header, or, on a computer that has its key, its items by their encrypted
  names; a
  server that hides the header from a computer without the key could have it synced as a plain
  folder there.
- **Moved away from the top**, it is not synced until it is moved back; nothing here is removed.
- **No converting in place, and no changing the code:** either would leave the plain or old
  material in Proton's version history. Make a new encrypted folder and move the files in.
- **Modification times are not hidden.**

**What is not yours in it.** Anything in the folder that was not made by a DA Drive with the
folder's key (uploaded or renamed on the web or a phone, or put there by the server) is never
synced. The folder's card names it, and **Show it on the Drive page** opens it there, marked
**Not encrypted, not synced**:

- **Encrypt into this folder…** takes it in, after asking: it is read, put in the same place
  encrypted, and only then is the plain one moved to your Drive's trash. Do this only for
  something you put there yourself. A folder of more than 2,000 items or 32 levels is not taken in.
  If it was renamed since you were asked, or a folder no longer holds the number of files, folders
  and bytes you were shown, nothing is taken in.
- **Download…**, **Move…** (out of the encrypted folder) and **Move to trash** work on it as it is.
- An item under the name of one of your files but holding something DA Drive did not put there is
  never synced: one whose size no file of DA Drive's has is marked **Changed on the Drive, not
  synced**, and one whose content does not open fails to download. Either can be downloaded as it
  is or trashed, never taken in.

**The Drive page** works inside an encrypted folder as anywhere, encrypting what you upload, make,
rename or move there. Items cannot be moved into or out of it (download and upload instead). When
you open a folder at the top of your Drive that this computer does not know and in which no header
shows, the Drive page asks once whether it is a plain folder or one of your encrypted folders, and
puts nothing into it until you answer: a server with your account's keys could hide a header.

**If your code gets out.** The code by itself opens nothing; with access to your Drive (Proton,
or anyone in your Proton account) it opens every encrypted folder made under it. There is no
button to change the code, as the old header stays in Proton's version history. Instead, put the
files up again under a new code:

1. Let one computer finish syncing each encrypted folder.
2. On every computer, take each encrypted folder off the list of sync folders, turn change records
   off, and **Forget it on this computer…**.
3. On the first computer, **Create a code**, keep it, and add the same local folder as **A new
   encrypted Drive folder** under a new name.
4. On each other computer, enter the new code and add the new folder into an empty local folder.
5. Move the old folder to the trash on the Drive page (delete it for good in Proton's web app to
   have it gone at once). Turn change records on again if you use them.

Whatever was on Proton's servers under the old code may have been copied before; the steps protect
everything from then on.

**Getting your files back without DA Drive's sync.** Download the folder in Proton's web app (a
zip), then run `dadrive decrypt Private.zip ~/recovered`. It asks for your code (never taken on
the command line), needs no sign-in and no network, and writes the plain files to a new folder.
If the download has no `.dadrive-encrypted` file, add `--header` with the header from your
recovery sheet. What was not made by DA Drive for the folder is left out and listed, and the tool
says what it cannot tell (whether each content was the one under its name, whether a file is its
newest version, whether anything is missing). A download made to fill your disk is stopped
(`--no-limits` for a genuine one that large). [`tools/dadrive-decrypt.py`](tools/dadrive-decrypt.py)
does the same in Python, and [the format](docs/encrypted-folders-format.md) is written down in
full.

**How it is encrypted.** Standard constructions only, so that other software can read it: content
with Tink's streaming AES-256-GCM (1 MiB segments, a fresh key for every version of every file),
names with AES-SIV, keys derived with HKDF-SHA-256, and Argon2id for a chosen passphrase.

**Before you rely on it,** try it on your own account with files you have elsewhere: look at the
folder in Proton's web app (only unreadable names and a `.dadrive-encrypted` file), add it on a
second computer and check that the files arrive whole, and open a zip download of it with
`dadrive decrypt`. What was tried on real accounts is in [docs/beta-testing.md](docs/beta-testing.md).

## How far it goes

The yardstick is the study *End-to-End Encrypted Cloud Storage in the Wild: A Broken Ecosystem*
(Jonas Hofmann and Kien Tuong Truong, ETH Zurich, ACM CCS 2024,
<https://brokencloudstorage.info/paper.pdf>). Its Table 2 scores five providers against 13 kinds
of attack by a malicious server; the best of them fails four. Columns 12 and 13 are about what the
server stores, which no client can change; DA Drive aims to pass the other 11.

| # | Attack | Proton's Windows client | DA Drive |
|---|---|---|---|
| 1 | Key material the server can swap | Fails | **Fixed**: a swapped share, folder or file key, or content key, is refused, and the item is held |
| 2 | Public keys the server can swap | Fails | **Fixed** for your own keys. Partly for the people you share with: the key Proton gives for an address is the server's word the first time (no key transparency yet); later changes are not taken without your say (see [Others' keys](#others-keys)) |
| 3 | Downgrade to weaker encryption | Passes | Passes |
| 4 | Leaks through shared links | Not applicable | Not scored: a link is made as Proton's apps make it; the part after `#` reaches Proton only encrypted to your own key |
| 5 | Encryption without integrity | Passes | Passes |
| 6 | Blocks of a file reordered, dropped or swapped | Fails | **Fixed** |
| 7 | Files and names swapped, or rolled back to older versions | Partly | Partly: items cannot be moved between folders, and a name, or a version with signed details, older than one DA Drive has seen for the item is held (an hour's allowance for clocks). Swapping two names for newer ones, or a rollback before DA Drive first saw an item, cannot be told from a real change; a local version replaced still goes to the Trash, and many at once are held |
| 8 | Metadata the server can change | Partly fails | **Fixed**: a changed author is refused; sizes, times and checksums are taken only from what was signed; the file type the server sets never renames a file with content, and its "checksum verified" flag is not relied on |
| 9 | Files planted by the server | Fails | **Fixed**: held, not synced |
| 10 | Folders planted by the server | Fails | **Fixed**: held, and nothing is uploaded into a planted folder |
| 11 | Plaintext leaks | Passes | Passes |
| 12 | Metadata visible to the server | Fails | Cannot be fixed by a client |
| 13 | Folder structure visible to the server | Fails | Cannot be fixed by a client |

"Proton's Windows client" means the sync client DA Drive is built on, at Proton's version 3.1.0,
scored by DA Drive's own reading of its code; the study did not look at Proton. The table assumes
the server does not have your password. A server that has it can sign as you, and every row
that rests on your signatures (1, 2 and 6 to 10) then falls back to what DA Drive enforces on its
own side; with
[change records](#change-records) on, a change in a sync folder that none of your DA Drives made
is held all the same.

## What is not done yet

- **Older accounts:** items signed by keys that can no longer be checked, and items from Proton
  Drive's early days that were never signed, are held. Run [Check my Drive](#checking-your-drive)
  first to see what would be; you can then use each one anyway, or leave it held.
- **Not planned:** files on demand for encrypted folders or folders shared with you; marks and
  menus in file managers other than Nemo, Dolphin and Files; and a periodic check of every copy on
  the Drive (each file is checked when it is synced or downloaded).
- **A snapshot restored into a sync folder** in place (`rsync`, snapper undochange) cannot be told
  from your own edits. Only one brought back *over* the folder offers the choices described under
  [Sync folders](#sync-folders).

## What no client can fix

- **What Proton's servers see.** Proton knows how many files you have, their sizes, when they
  change, their file types, and how they are arranged in folders, as well as your IP address and
  when DA Drive is active. An [encrypted folder](#encrypted-folders) hides names, content and file
  types, but not the rest.
- **The sign-in page, wherever you sign in.** Proton's servers send the page your password is typed
  into, for DA Drive and for every Proton web app. A compromised server could take it there and
  work out your keys, and then sign as you. Only an [encrypted folder](#encrypted-folders) stays
  closed to it; [change records](#change-records) catch the changes it makes; and what DA Drive
  enforces on its own side still holds: nothing new from the Drive is made executable, removals and
  replacements over the limit are held, and what sync removes goes to the Trash.
- **Availability.** A server can refuse service, withhold files or delete what it stores. DA
  Drive makes sure that does not destroy your local copies without asking. Keep backups of what
  matters.
- **Name swaps within a folder** can be detected only in part (always with change records on),
  and not prevented, without a change to Proton's format.
- **The time signatures carry.** Proton's apps date signatures by Proton's servers' clock, and DA
  Drive does too, to stay readable by them, but never lets that time move more than ten minutes
  from this computer's clock. When they differ by more, nothing is synced or changed from the
  Drive page, the window says so, and syncing starts again by itself once the clocks agree. A
  server can therefore shift signature times by ten minutes at most, and stop syncing by lying
  about the time, which it could do anyway.
- **Your own computer.** DA Drive cannot protect files from someone who controls your computer or
  your user account; see [Ransomware and other harmful programs](#ransomware-and-other-harmful-programs).
- **DA Drive itself.** You are trusting this app. It is open source, its build is reproducible,
  and its changes to Proton's code are separate, explained patches, so what it does can be
  checked.

**Proton's new encryption model.** Proton has said that clients built on its older Drive library
"will not interoperate" once its new model is in use. DA Drive watches every answer from Proton
for signs of it (keys in the new form, a newer crypto version, Proton's answer that this app must
be updated). When it sees one, syncing stops on this computer, nothing here is changed, and the
window and a desktop notice say to update DA Drive; the Drive page keeps working, except when Proton refuses this version: then nothing goes through
until DA Drive is started again. If you are sure
it is a false alarm, **Sync anyway** on the banner goes on with this build. Proton's answer that
the app must be updated cannot be overridden. An item in the new form may first show up as a held
item: many at once are a reason to stop and update.

## Privacy

### What DA Drive sends

Only the requests the work needs, to Proton, over HTTPS.

- No telemetry, crash reports, analytics, reports of failed checks or feature flags: Proton's code
  has these, and they are left out, from the build and the tests too.
- Requests carry `x-pm-appversion: external-drive-dadrive@1.3.0-beta+1`, as Proton asks of
  third-party apps, and those made through Proton's SDK also the SDK's version. A User-Agent
  names DA Drive and Linux; no distribution, time zone or user name is sent, and the computer's
  name goes only into the change-record files, locked with the code.
- The sign-in page is opened through the desktop portal where there is one, so that its address,
  which carries a key, is not on a command line other users can read.
- Besides the work itself, some requests are made regularly: the Drive's change feed, about every
  90 seconds, for all sync folders together; every ten minutes, how much of the Drive is used,
  whether a folder above a sync folder's Drive folder went to the trash, and (unless turned off in
  Settings) new invitations; and every six hours, each encrypted folder's header. While something is waiting: held items every hour, held change
  records every five minutes, Proton's time every minute while the clocks differ, Proton itself
  every 30 seconds while it cannot be reached, and a sync folder's missing Drive folder every two
  minutes.
- With [change records](#change-records) on: this computer's record files, locked with the code.

### What DA Drive keeps on your computer

Only your user account can open these folders.

- **The vault** (`~/.local/share/dadrive/vault`): the session, the key password, the account, the
  record of your sync folders' content, your DA Drive code, change records, and each encrypted
  folder's key and header, each in a file encrypted with AES-256-GCM, with the key in your desktop
  keyring. There is no readable fallback: without the keyring, DA Drive does not sign in.
- **What is held for your answer** (`~/.local/share/dadrive/safety.json`): removals waiting for
  you, damaged files and held Drive items, with the folder and file names concerned. Not
  encrypted, as it must work without the keyring.
- **The sync engine's database** for each sync folder (`~/.local/share/dadrive/engine`): the
  folder's tree, with file names, not encrypted, as the synced files themselves are not.
- **The files-on-demand store** (`~/.local/share/dadrive/ondemand`), **archives' and newer folders'
  engine databases** (`archives`, `later-engine`) and **the resume records of folder downloads**
  (`folder-downloads`), all in the same folder: like the engine's database, they hold names in
  plain.
- **The Drive history**, if you turn it on: encrypted, on this computer only.
- **Settings** and the list of sync folders in `~/.config/dadrive`. A damaged one is set aside
  under a new name, never written over, and the window says so.
- **The programs copied out of the AppImage** (`~/.local/share/dadrive/install`).
- The window, the sync service and the recovery tools keep their memory out of core files and
  crash collectors, and stop before reading your private data if Linux refuses that. They run
  without the .NET runtime's diagnostics socket, so another program running as you cannot trace
  them through it (`DOTNET_EnableDiagnostics=1` turns it on for your own tracing).
- **Keys in memory are not wiped:** your code and folder keys are dropped at sign-out, not
  overwritten, as the runtime can leave copies no program can find. They are gone once the service
  stops.
- **Before you remove DA Drive**, turn off in Settings starting at login, opening Proton Docs and
  Sheets, and the file manager marks: each removes what it wrote into your desktop's folders.
  Then quit DA Drive and delete `~/.local/share/dadrive/install`.

### Logs

DA Drive always keeps a log, `~/.local/state/dadrive/daemon.log`. It names no files and not your
account: file names, and any value a message passes as a path or a file's name, are written as
`<private>`, an error's text that holds a path or a quoted name is left out, and Proton's IDs for
your Drive, folders and keys are shown as `[id]`. Settings has a
**detailed log** for tracking down a problem: it has everything, names included, goes to a file of
its own (`daemon-detailed.log`), and is deleted when you turn it off. Look at it before passing it
on.

The same folder holds `appimage.log`, where the AppImage notes copying its programs out: it names
the folders it copies to, which include your user name.

**About** opens the log folder, and **Copy details for a report** copies what a report needs (the
versions, your system and desktop, and how syncing stands, in numbers), naming no files, folders or
account.

## How it is built

- **Proton's code, at pinned versions:** the sync engine and app logic of Proton Drive for Windows
  3.1.0 (GPLv3), Proton's Drive SDK (MIT) and its cryptography library (MIT), fetched at fixed
  commits and built from source; Proton's Rust crates are pinned by checksum.
- **Patches to Proton's code** are in [build/patches](build/patches), each with a note on what it
  changes and why: 48 to the sync engine, 16 to the SDK and one to the cryptography library. They
  refuse or hold what fails a check, fix faults found in Proton's code, and give DA Drive what it
  needs from the engine (which items are synced, how much is left, the exclusion rules, pausing a
  transfer). [docs/upstream-maintenance-plan.md](docs/upstream-maintenance-plan.md) says how they
  are carried to each new Proton release.
- <a id="faults-in-protons-code"></a>**Faults in Proton's own code, fixed here.** Several engine
  patches fix faults that Proton's own app has too. Among them, an item that cannot be decrypted,
  or has a part missing, stopped the reading of its whole folder or of the change feed (patches 7
  and 34); when moving an item to the Trash failed, the engine deleted it for good instead (patch
  3); and an operation finished just as syncing was paused was not recorded, so what was then put
  into that folder was never synced (patch 25). Three more were found by DA Drive's own tests, and
  each has a test of its own: whenever DA Drive moves to newer Proton code, each is checked first
  with its test, and dropped where Proton's own fix covers the case.
  - **Engine patch 40:** the Drive's report of a file's new version, arriving just before the
    engine had recorded its own upload, was taken for an edit made elsewhere, and later edits of
    the file stayed on this computer only. Test: `UploadEchoTests`.
  - **Engine patch 42:** a file saved into a folder removed on the Drive within a few seconds of
    the save lost the engine's record of it; the engine then stopped with "Database is faulty" and
    synced nothing more in that sync folder. Test: `SavedWhileRemovedTests`.
  - **Engine patch 48:** a batch of the Drive's reports made just before one of the engine's own
    changes (an upload, a rename), and taken in just after it, undid that change in the engine's
    records: the file went back to its earlier version or name, and the change's own report was
    then taken for a change made elsewhere. An archive stopped for good, saying its copy on the
    Drive had been changed; a sync folder brought the older state back for a while. Test:
    `StaleReportTests`.
- **DA Drive's own code:** the Linux file layer (file IDs, change watching, the desktop Trash), the
  removal gate, the vault, the corruption check, the background service, the window, the trusted
  keys and the network rule; the files-on-demand mount and the Docs reader (Rust); and the file
  manager parts: Nemo's and Files' extension (Python) and Dolphin's plugin (C++, built in a pinned
  Debian container).
- **Tests:** the file layer, the engine on top of it, the vault, the service against the stand-in
  Drive with its attack tests, and the window, on ext4 and btrfs. See
  [docs/beta-testing.md](docs/beta-testing.md).
- **A reproducible AppImage:** built in a pinned container with every tool and package pinned by
  version and checksum, file times from the commit, compiled without the network and without build
  paths in the output. Building the same commit twice gives the same file, byte for byte, on any
  x86-64 Linux with podman; the README says how to check a release.
- **Third-party notices:** `usr/share/doc/dadrive/THIRD-PARTY-NOTICES.txt` in the AppImage lists
  every other component that went in, with its licence.
