# Plan: what comes after the first beta

Written 9 December 2026, the day `1.0.0-beta.1` was published. The [roadmap](roadmap.md) says
*what* is still to come; this page says *how*, in what order, and what has to be true before
each part counts as done. Decisions waiting for the owner are at the end.

The rules every part keeps are the roadmap's: nothing is lost or replaced without going to a
Trash; nothing waits without a limit; the server's word is checked, not trusted; nothing is
sent to Proton that its own apps would not send, and no more often; each change comes with a
test that fails without it; and every release has a full run on all six lab machines and an
AppImage that builds byte for byte the same twice.

## The order, in short

| | Part | Size | Can start |
|---|---|---|---|
| 1 | Small fixes and testers' reports (beta.2) | small | now |
| 2 | Keeping up with Proton | by hand; large when Proton moves | first whenever Proton moves |
| 3 | A drive with files on demand | large | after part 1 |
| 4 | A build that does not depend on the distribution | medium | any time; it does not touch the app |
| 5 | Parked: not started without the owner's word | | |

Part 2 can interrupt anything. Proton expects to change its encryption around the end of 2026
or early 2027 (see [upstream-maintenance-plan.md](upstream-maintenance-plan.md)); once it does,
older clients stop working with the Drive. DA Drive already notices the signs and pauses, but
a client that only pauses is no use for long.

## Part 1: small fixes and testers' reports

Released as `1.0.0-beta.2` once there is something worth sending.

1. **Testers' reports come first.** Anything that loses, damages or wrongly holds a file goes
   out as a beta.N on its own, without waiting for other work.
2. **Two stale lines in the manual.** Under the local damage check, the manual still says its
   settings and progress display are not built, and that a periodic check of the Drive's copies
   is planned. Both were settled before the beta: the settings are built, and the periodic check
   was decided against.
3. **An empty `.part` folder can be left behind** by a folder download, if downloads end between
   two checks in `FolderDownload.RemoveEmptyAsync`. Found by reading, not seen happen. The fix
   is to wait on the end of all downloads once, then remove what is empty, rather than look
   twice.
4. **A live check of editing in someone else's share,** between two real accounts. This needs
   the owner for about a quarter of an hour: the test account shares a folder with the owner's
   address as an editor; the owner, in DA Drive, uploads, renames and adds a file in it; then
   both sides look in Proton's own web app. **Done 9 December 2026:** Proton's web app showed
   everything as it should on both sides, but DA Drive on the owner's side held all of the
   editor's work as unreadable, as it trusted only the owner's keys in the owner's Drive. Fixed:
   an editor proven one by what Proton's sharing signs is trusted anywhere in the owner's Drive,
   and stays trusted after being removed (the owner's choices, the same day). Tried again live
   with the fix: both files read and downloaded whole.
5. **A desktop notification when someone shares something with you** (asked by the owner, 9
   December 2026). The service looks for new invitations now and then, and the app says so
   once per invitation, through the desktop's notifications, as it does for "not syncing".
   **Built 9 December 2026.** Clicking the notification does nothing yet: that needs a
   listener on the session bus that outlives the window; it says where to go instead.
6. **A live try of putting a folder back as it was** (Drive history), on the test account. The
   feature is built and tested on the stand-in; it has not yet been run against the real
   Proton. Change and delete files in a sync folder, put it back, and compare every file's
   SHA-256 with what it was. **Done 9 December 2026,** on the test account's encrypted sync
   folder: a new version, a deletion, two renames (one a move out of a subfolder) and a new
   file were put back as they were; every file matched its SHA-256 at the moment, and nothing
   was held. A first try, with the moment six seconds after the files were uploaded, found
   nothing to put back: the history dates a change when the Drive's change feed tells of it
   (here 18 seconds later), as designed. The manual now says so.
7. **Putting back, with Proton's version limits** (asked by the owner, 9 December 2026). The
   calendar starts at the day the history begins and says what Proton keeps for the account
   (`drive/entitlements` and `drive/me/settings`, as Proton's web app reads them); the look
   says which files' version from then is gone, from those limits and the versions the
   history saw since, and offers the oldest version Proton still keeps instead; a moment that
   would send most of the folder to the trash is said plainly first. **Built 9 December
   2026,** and checked live: the test account (a free one) is allowed 7 days and 10 versions;
   a file edited eleven times after a moment kept its newest 11 versions, so the limit is of
   old versions besides the current one, and the look said rightly that the version from the
   moment was gone. Proton's engine spaced the eleven versions out, up to eight minutes apart.

## Part 2: keeping up with Proton

What to do is already worked out in [upstream-maintenance-plan.md](upstream-maintenance-plan.md).
What this plan adds is the order:

1. **Watching Proton's sources is done by hand** (the owner, 9 December 2026): no comparison
   tool is built for it.
2. **Now: a list of everything outside the SDK that depends on Proton's formats:** share
   creation and editing, the OpenPGP packets DA Drive reads itself, pinned keys, the engine's
   signed details and version checks. For each, which test would fail if the format changed.
3. **When Proton names the SDK version for the new encryption:** that port goes before anything
   else, including part 3. A drive half built waits; a client that cannot read the Drive is no
   client at all.
4. **When a fix for an open advisory reaches a release:** take it in a beta.N, with the crypto
   tests and a full lab run.

## Part 3: a drive with files on demand

**Built on 12 December 2026** (the owner: "develop the final missing feature which is the mounted
folder with sparse files"), with the recommended answers to the questions below (a Rust helper;
nothing freed automatically; removing a folder asks, with "keep what was fetched" chosen). What
remains is in [roadmap.md](roadmap.md#a-drive-with-files-on-demand-in-110-beta1-being-finished). What
follows is the plan as it was written; the design document says what was found on the way.

The design is in [desktop-sharing-drive-plan.md, part 4](desktop-sharing-drive-plan.md#part-4-a-drive-with-files-on-demand).
In short: a folder can be added "with files on demand". DA Drive keeps it in a private store,
runs Proton's engine over that store in its on-demand mode, and a small helper program mounts
the store where the user chose, so a file opened there is fetched first. Real files on disk
stay the default.

### What reading the engine added to the design

The engine's on-demand mode was read in full on 9 December. It was written for Windows' Cloud
Files and has never run anywhere else, and no test in the suite or upstream covers it. What it
expects of the file layer:

- **Each item carries a state:** a placeholder with no content, in sync, or partly on disk, and
  two marks: "keep on this computer" and "free up space". It reads these from every listing
  and from every change the watcher reports. Today the Linux layer reports none of them; the
  engine would take every item as out of sync and try to fix it over and over.
- **A new file from the Drive is made as a placeholder** of the right size and time, with no
  content. The content is fetched when something opens it, or at once if it is marked "keep".
- **When something opens a placeholder,** the engine checks the item is still the one it knows
  (by size and modification time), downloads it into a stream the file layer gives it, and
  reports success or throws. It sets no time limit of its own.
- **The engine tells its own download from a change of yours only by the file's size and
  modification time.** Writing content on Linux changes the modification time. The file layer
  must put the time back before the engine looks, or a download would be sent back up as an
  edit.
- **File IDs come from the kernel's file handle,** so content must be written into the
  placeholder's own inode. A downloaded file renamed over the placeholder would look to the
  engine like a removal and a new file.

And what in DA Drive assumes ordinary folders today:

- **The guard that holds removals and refuses uploads** wraps only the ordinary file layer; it
  hands the on-demand one through unguarded
  ([GuardedLocalFileSystemClientFactory.cs:41](../src/DADrive.Sync.Safety/GuardedLocalFileSystemClientFactory.cs#L41)).
  Harmless today, as that layer throws, but it is fixed before anything else in this part.
- **The first comparison when a folder is added** reads every file's content, which on a drive
  would fetch everything. An on-demand folder is therefore always added empty: its store is
  new, so there is nothing to compare and nothing to seed.
- **A snapshot brought back over a folder** does not apply to the store, which is DA Drive's
  own and not the user's.
- **The folder is set to Proton's ordinary mode** where DA Drive builds the engine's mapping
  ([FolderSync.cs:520](../src/DADrive.Core/Sync/FolderSync.cs#L520)), and DA Drive does
  Proton's own set-up and tear-down itself, so it must also do theirs for on-demand: making the
  store, the marks, and what happens when the folder is removed.

### One rule fixed from the start: beta.1 must never see such a folder

beta.1 is out, and the unpacked install keeps each version beside the others, so an older
DA Drive may well be started again. beta.1 reads the list of sync folders and passes over
fields it does not know. An on-demand folder in that list would look to it like an ordinary
folder full of empty files, and it would upload them over the real ones.

So on-demand folders are kept in **a list of their own, in a file no earlier version reads**,
and their store is not under any folder an earlier version syncs. To an earlier DA Drive they
do not exist. A test starts the beta.1 AppImage on a profile with an on-demand folder and checks
that nothing is sent.

### The steps

Each ends with its tests passing on every lab machine. Nothing from steps 2 onwards is
released until step 5 is done; the trial in step 1 is thrown away afterwards.

1. **The trial,** in `spikes/`, in two halves that do not depend on each other.
   - *The engine in on-demand mode over an ordinary folder, no mount.* A test stands in for
     "something opened this file". Does it make placeholders, fetch on demand, keep, free, and
     survive a restart, an edit, a rename and a removal? Can the time be put back before the
     watcher's report reaches the engine, or must the file layer hold its own downloads' reports
     back, as Proton's size correction does? Does an encrypted folder work through it? Are
     holds, change records and the Trash unchanged? Against the stand-in Drive and server, then
     once against the test account.
   - *A pass-through mount with a gate on open,* on Mint, CachyOS, Fedora and Ubuntu, ext4 and
     btrfs. Can the helper learn that a reader gave up? Do file managers see changes made in the
     store? What does Move to Trash do on the mount on each desktop (some copy to the home
     Trash, which would download everything being deleted)? Which programs open files unasked?
     How long does a folder of 100,000 placeholders take to list?
   - *Whether the video exception can be kept safe:* the Drive's listing gives each block's
     hash before the download, so can the signed list be checked first and each block against
     it as it arrives? If not, the exception goes back to the owner before it is built.

   The trial ends with its answers written into the design document, and a yes or no on
   building on Proton's engine.

2. **The Linux on-demand file layer.**
   - A placeholder is an empty file in the store; its Drive size, time and state are kept in
     extended attributes, and the layer reports the Drive size from them. Nothing ever reads a
     placeholder as a file full of zeros.
   - A download is written into the placeholder's own inode, checked whole (the signed digest,
     the blocks, the size limits, as for any download today), and only then is its state set
     to in sync and its time put back. A download that fails empties the inode again and the
     file is held as today.
   - "Free up space" empties the inode and puts the time back; "keep" is a mark.
   - The watcher and listings report each item's state and marks.
   - The guard and adoption wrappers wrap the on-demand layer as they wrap the ordinary one.
   - The engine's scenario tests, which today run against the ordinary layer, run against this
     one as well. About 2,500 to 4,000 lines before tests, going by the Windows layer.

3. **The helper.**
   - A separate program that mounts the store and passes everything through. The first open of
     a placeholder waits for the service to fetch it, with a limit: when nothing has arrived
     for a set time, the open fails with an error.
   - A reader that gives up ends its download, unless another reader is waiting for the same
     file.
   - It is restarted at most three times in five minutes, as the service is. A mount left by a
     crash is cleared before the next one. The mount point, when nothing is mounted, is an
     empty folder nothing can be written into.
   - Quitting DA Drive unmounts, and ends even if the mount is busy.

4. **Service and app.**
   - Adding a folder "with files on demand", always into a new, empty store.
   - Each item's state, and Keep on this computer and Free up space, on the Drive page and in
     the folder's card.
   - Progress and notices for opens.
   - A brake: a program that opens more than a set number of placeholders in a minute is
     stopped and the user asked. Thumbnailers and indexers known by name are refused without a
     download, with the list in Settings.
   - A download that would leave less than a set amount of free space is refused.
   - Removing an on-demand folder: what has been fetched can be kept as ordinary files in a
     place the user chooses, or let go. Nothing on the Drive changes either way.

5. **Attack tests through the mount, and scale.**
   - Every download attack the suite has, done again by opening the file on the mount.
   - Encrypted folders, holds and change records through the mount.
   - The beta.1 test from the rule above.
   - A Drive of 500,000 items.
   - Live on the test account on every lab machine.

6. **File managers.** The three states (on the Drive only, on this computer, always kept) as
   marks in Nemo, Dolphin and Files, and Keep and Free up space in their menus, added to the
   extensions DA Drive already has.

The manual, README, roadmap and changelog are brought up to date with each step that ships.

## Part 4: a build that does not depend on the distribution

**Built 9 December 2026** (the owner: "do as the DA apps do"), in the way DA Toolkit and DA
Privacy Kit are built: a pinned Ubuntu 24.04 container, its packages from a dated snapshot,
Rust and .NET by checksum, the builder image trusted only by the ID recorded when it was made
([in-builder.sh](../build/in-builder.sh)). The same commit gave the same AppImage, byte for
byte, built here twice (the second from a fresh clone with its own builder), on CachyOS and on
Fedora (each in its own builder, made from the pins). What follows was the plan.

The AppImage builds byte for byte the same twice on Linux Mint 22.3. Two parts still come from
the machine that builds it: the C compiler and library that link Proton's crypto library, and
the zstd library `mksquashfs` compresses with. The Dolphin plugin is already built in a pinned
podman container ([build-dolphin-plugin.sh](../build/build-dolphin-plugin.sh)); the same is
done for the whole build.

1. A container image pinned by digest, with the C toolchain, Rust (the version in
   [toolchain.lock](../build/toolchain.lock)), the .NET SDK and `mksquashfs` 4.6.1 with its
   zstd.
2. `build/check-appimage.sh` runs both of its builds inside it.
3. Done when the AppImage built on Mint and the one built on CachyOS have the same SHA-256.
   From then on, the release notes can say anyone can rebuild it on any distribution with
   podman.

## Part 5: parked

Not started without the owner's word. Most were raised and deferred, or decided against,
earlier:

- Several Proton accounts on one computer, side by side ("if people want the option when I
  release publicly we can reconsider").
- Encrypting modification times in encrypted folders ("a maybe for the future").
- Syncing items shared with you as sync folders, and shared folders on the on-demand drive.
- Photos: built on 12 December 2026 (the timeline, favourites, albums and imports that skip what is there already, on
  the Drive page), with Proton Docs written as Markdown and downloads from someone else's public link.
- Already decided against: a periodic check of every copy on the Drive; marks in more file
  managers; packages other than the AppImage, signed releases and CI.

## Decisions for the owner

**Answered on 9 December 2026:** part 1 is started at once and becomes `1.0.0-beta.2`; the
drive (part 3) is parked a while longer, while the current app is cleaned up further. Releases
go out as ordinary GitHub releases, not marked as pre-releases. The questions below wait
until the drive starts.

Each has a recommendation; nothing in part 3 is started until 1 and 2 are answered.

1. **Which version brings the drive?** Recommended: `1.0.0` is beta.1 with part 1's fixes, once
   testers have had it for a while without a report of lost or damaged files; the drive comes in
   `1.1.0`, through betas of its own. The alternative holds 1.0.0 back for the drive, which is
   months of work.
2. **The helper in Rust or in C#?** Recommended: Rust, with the `fuser` crate. The build
   already has a pinned Rust toolchain for Proton's crypto library, so it adds no tool. The
   helper starts fast, uses little memory, and is small enough to read in one sitting. It needs
   the distribution's `fusermount3`, which every lab machine has (Mint, CachyOS, Omarchy,
   Fedora 44 and Ubuntu 26.04, as installed). C# would keep one
   language, but its FUSE libraries are thinner, and the helper would carry the .NET runtime.
3. **When an on-demand folder is removed,** recommended: ask, with "keep what was fetched" as
   the choice already made, and the place to put it.
4. **Shared folders on the drive** (the roadmap lists them "with the drive"): recommended, after
   the drive itself, as part of syncing items shared with you, which is parked.
