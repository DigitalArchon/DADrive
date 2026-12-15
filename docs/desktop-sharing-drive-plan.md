# Plan: desktop integration, Docs and Sheets, sharing, and a drive with files on demand

Written 2026-12-04. Status: **agreed** (the owner answered its decisions the same day; they
are under "Decisions" below, and worked into the parts). Parts 1 and 2 are built (part 2 for
Nemo, Dolphin and, from 2026-12-06, Files: the marks, the menu and "Show in DA Drive"; and
the command line and the About page's details); parts 3 and 4 are not. It
follows the owner's decision that these four are the main things DA Drive still needs, and
that the other Linux client's code may be read and its good parts replicated.

Sources read for it:

- **The other client**, kosidhar/proton-drive-linux at `5789b53` (MIT, © 2026 Gautam Chauhan):
  its code and its own design notes. Read only; nothing of it was run.
- **Proton's code that DA Drive is built on**, at the pinned versions in `upstream/`: the sync
  engine of the Windows app, the C# SDK and, for comparison, the JavaScript SDK. Also the C#
  SDK's newest public commit (`f62d643`, 2026-12-02), to see whether sharing has arrived.
- **The lab machines**, for what a stock install has (see "What the distributions have").

What the code says about Proton's servers is not proof of how they behave. Each part below
starts with a small test against the test account before anything is built on it.

## Summary

| Part | What Proton's C# code already gives | What the other client shows | Size | Advice |
|---|---|---|---|---|
| Docs and Sheets | The file types, the stub files in sync folders, the lookup from a local path to the Drive IDs | The address that opens one; a hidden file-type handler | Small | Do first |
| Desktop integration | Nothing (the Windows app relies on Windows) | A complete design for Files, Nemo and Dolphin, with its mistakes written down | Medium | Second; Nemo, then Dolphin with its status icons; Files later |
| Sharing | Lists and "leave" only. No links, no invitations, in the newest version too | All of it works through Proton's JavaScript SDK | Large | Port from the JavaScript SDK in stages; links before people |
| Drive with files on demand | The whole engine side (it is how the Windows app does "files on demand"); the Windows file layer is the missing part | A working FUSE design, six weeks old, with the fixes it has needed since | Largest | Start with a two-part trial; then decide |

Proposed order: Docs and Sheets; desktop integration for the folders DA Drive has today; the
trial for the drive, alongside the first two stages of sharing; then the drive; then sharing
with people.

## What holds for all four

- **DA Drive's rules stay in force inside each of them.** What the server sends is checked
  before it is used; what fails is held; nothing is destroyed without the Trash; many removals
  at once are held; nothing waits without a limit; no network port is opened.
- **AppImage only.** There is no package to put files into `/usr`. Everything the desktop
  needs (menu entry, file types, file-manager extensions) is written into the user's own
  folders by DA Drive, from Settings, and taken out again there. DA Drive installs no system
  packages; where one is needed it says which.
- **One local interface.** The file-manager extensions, the command line and the drive's helper
  all use the service's existing socket (a folder only the user can enter, the caller's user
  checked by the kernel, one JSON object per line). The other client also listens on
  `127.0.0.1:49152` without a password, where any local user can read status and pause or quit
  it. DA Drive has no such port and gets none.
- **Code taken from the other client** keeps its MIT notice, in the file and in the notices
  the AppImage carries. Most of what is worth taking is design and hard-won detail, not code.

## Part 1: Proton Docs and Sheets

**Status: built on 2026-12-04, and tried the same day with a real Doc and Sheet on the test
account** (the manual says what that covered). Real documents differ from the stand-in's in
one way that mattered: they have no signed details, so their size is "not known", not zero.
What the trial of step 1 showed, on the stand-in server with DA Drive as it was:

- Text written into a placeholder **was uploaded onto the document** as a new version.
- **Renaming a placeholder sent the Drive "unknown type"** with the new name (the type is
  worked out from the name, and no name gives a document's type), after which the item was
  no longer a document. Proton's Windows app may be spared this by Windows knowing the
  ending; on Linux nothing does.

- On Mint, Fedora and Ubuntu (looked at on the lab machines) **an empty file is never handed
  to the program registered for its ending**: GNOME's and Cinnamon's file handling calls every
  empty file "an empty file". KDE goes by the name. So DA Drive's placeholder holds one line
  of text, as the other client's does; unlike theirs, nothing reads it. The engine takes the
  placeholder as synced all the same, also after a restart and when a folder is added again
  over it (that last needed a rule of its own: without it the placeholder was kept beside the
  document as a "Name clash" file).

The first two are closed by patch 20 to Proton's code. Built besides: the read-only placeholder, the
Drive page's "Open in browser", `dadrive open <file>`, and the switch in Settings that
registers the two file types. Still to be seen by a person: that the browser shows the right
document for the address, and the switch in Settings followed by a double-click in Nemo and
in Dolphin.

### What happens today

Read from the code, not yet tried: on the Drive a Doc or Sheet is a file with no content and
the type `application/vnd.proton.doc` or `application/vnd.proton.sheet`. Proton's engine gives
it a local name ending in `.protondoc` or `.protonsheet`, so in a sync folder it arrives as an
**empty file with that ending**. (DA Drive's patch 9 already limits this to files that really
are empty, as the type is the server's word.) Nothing opens it. On the Drive page it looks
like any empty file, and Download gives an empty file.

Not known: what happens when the stub is written to, copied or deleted on the computer. The
engine may then upload content onto the document. That is the first thing to try.

### What the other client does

Only in its virtual drive: a read-only file `Name.protondoc` whose content is one line of JSON
with the address to open. A hidden desktop entry runs `protondrive open-doc %f`, which checks
the address strictly (https, host `docs.proton.me`, path `/doc`, IDs of safe characters) and
opens it. Writing, renaming and deleting the file are refused. In plain-folder mode there is
nothing, and its AppImage shows the files without registering the handler (their notes: a
double-click then opens the JSON in an editor), which is the position DA Drive's AppImage
would be in without step 5 below.

### What to build

1. **Try it** on the test account: make a Doc and a Sheet in the web app; see what arrives in
   a plain sync folder and in an encrypted one (there it should be held as a foreign item);
   rename, move, copy, delete and write to the stub, and see what reaches the Drive.
2. **Never upload onto a document.** A change to the content of an item the Drive says is a
   Doc or Sheet is refused and listed under "Not synced", with the reason. The stub is made
   read-only. Renaming, moving and deleting go through as for any file (a delete goes to
   Proton's trash and can be put back).
3. **The Drive page** shows Docs and Sheets as what they are and offers **Open in browser**.
   Download is not offered. (As built: the row says "Proton Doc" or "Proton Sheet" where the
   size would be, with the ordinary file icon; and a folder download writes each document's
   placeholder, not nothing, so that the folder is whole and each file in it says what it is.)
4. **Opening the file.** `DADrive --open <path>` asks the service which Drive item the path is
   (the engine has this lookup: `RemoteIdsFromLocalPathProvider`), checks with the Drive that
   it is a Doc or Sheet, and builds the address itself:
   `https://docs.proton.me/doc?type=doc|sheet&mode=open&volumeId=…&linkId=…`
   (the form Proton's JavaScript SDK builds; the Windows app uses an older form that also
   carries the email address, which DA Drive leaves out). **Nothing is read from the file.** A
   `.protondoc` that arrives by email or download opens nothing, which the other client can
   only achieve by checking the address inside it.
5. **The file type**, registered for the user from Settings (with Part 2): the two types and
   a hidden entry that runs the line above.

Checks: a scenario test with the stand-in server (a document item; a write to its stub is
never uploaded); a screen test; the live test of step 1 repeated at the end, with the browser
opening the right document.

## Part 2: desktop integration

### What DA Drive has

A tray icon (only where the desktop has a tray), start at login, notifications, and a menu
entry inside the AppImage that nothing installs. No file-manager integration. Since Part 1
there is one command (`dadrive open <file>`) and one switch in Settings that registers two
file types; the command line and "Settings, Desktop" below are to grow from those.

### What the other client does, and what is worth taking

- **Files (GNOME) and Nemo (Cinnamon):** a Python extension each (nautilus-python,
  nemo-python): status emblems and a menu.
- **Dolphin (KDE):** menus through a "service menu" file that runs the command line; status
  icons through a compiled C++ plugin, built twice (Plasma 5 and 6).
- **How status is asked for:** one request per folder (`children: {name: state}`), and one
  stream of changes, merged over 250 ms; over 2,000 changed paths it says "ask again" instead.
- **Worth taking as they are:**
  - The extension answers the file manager at once from what it remembers, or with no emblem,
    and asks on a worker thread. It never makes the file manager wait.
  - Short limits (0.5 s to connect, 2 s for an answer), a remembered set of 256 folders, and
    waits that double when the service is away.
  - It refuses to talk to a socket whose folder is not the user's own.
  - Three faults of nautilus-python they found and worked around (their issues 131 and 232):
    its "answer later" handle does not work, its worker threads stall, and its references to
    files die at once.
- **Not to take:** the open port; a tray that asks for status every two seconds; a lock file
  with a fixed name in `/tmp`.

### What to build

1. **Asking the service about a path.** Three requests on the existing socket: where the sync
   folders are; the states of everything in one folder; a stream of what changed. The states
   for today's folders: *synced*, *syncing*, *waiting for your answer* (held), *not synced*
   (with the reason: a link, a temporary name), *problem*. **An emblem says only what the
   service knows.** What it cannot say gets no emblem, never a tick. Where the per-file answer
   comes from (the engine's own record of each item, without getting in the engine's way) is
   the one thing here to work out first.
   *Worked out and built (2026-12-04):* the engine shows a file's state only to Windows'
   on-demand placeholders, so a patch (0021) asks it, read-only, between two of its steps:
   the local adapter's tree says whether each item of a folder is as last synced, the synced
   tree whether it was synced at all, and the two trees of detected updates whether a change
   to it or below it is still to go on either side (as the agent's own lookup of a Drive ID
   does, one scheduler after the other). DA Drive adds what it knows itself: what is left out
   on purpose (by the same rule as the watcher), what keeps failing, damaged files, files
   held back moments after a write. A sync folder as a whole is synced only when the
   engine's count of changes left is nought: between two tries at a refused file the engine
   is idle and the folder's status says up to date. Requests: `syncRoots`, `itemStates`
   (answered within 1.5 s with what is known by then), and `watchItems`, after which the
   connection is sent `items` events (folders to ask again, merged over 250 ms; past 2,000,
   their sync folders as a whole) and not the app's state.
2. **A command line**, the AppImage with arguments: `status`, `pause`, `resume`,
   `state <path>`, `open <path>`, later `share <path>`. Each gives up after a few seconds if
   the service does not answer.
   *Built (2026-12-06):* `status`, `pause [<path>]`, `resume [<path>]` beside `state`, `open`,
   `show` and `decrypt`.
3. **Settings → Desktop:** a switch each for the menu entry, the file types and the extension
   of each file manager found. It shows what is written where, rewrites the entries when the
   AppImage has moved, and removes them again.
4. **Nemo** first (Mint is the first target, and its extension support is on a stock
   install): emblems, and a "DA Drive" menu: show in DA Drive, versions, why it is not
   synced, later Share and Copy link.
5. **Dolphin, second, menus and status icons both** (the owner, 2026-12-04).
   - The menu is a service-menu file. Its entries show on every file, not only in sync
     folders: Dolphin offers no way to limit them. They sit in one "DA Drive" submenu.
     *Built (2026-12-04):* "Show in DA Drive", and "Is it synced?", which runs the new
     `dadrive state --notify <path>` and says the item's state and reason in a notification
     (outside the sync folders, that DA Drive has nothing to say). Seen working in Dolphin 26.08
     on Plasma 6.8 (Wayland), the window brought forward at the item.
   - The status icons are a compiled plugin against KDE's libraries (Plasma 6; CachyOS has
     KIO 6.31). It is the first C++ in the build: KDE's headers join the pinned tools, and the
     plugin has to come out byte for byte the same like the rest of the AppImage. For a
     user-level install, Qt has to be told where to look for it, which the other client does
     with a script run at login; the plugin must tolerate a newer KDE than it was built
     against, or say plainly that it does not load. Both are to be tried on the CachyOS
     machine before the plugin is written in full.
     *Tried (2026-12-04), with a plugin that ticks every file of one folder:* Dolphin 26.08
     loads overlay plugins from `kf6/overlayicon` on Qt's plugin path, and one in the user's own
     `~/.local/lib/qt6/plugins` when `QT_PLUGIN_PATH` names it. Built in a Debian 13 container
     (Qt 6.8.2, KDE Frameworks 6.13), with `moc` and `g++` and no CMake, it loads in CachyOS's
     Dolphin (Qt 6.12, Frameworks 6.31): Qt refuses only a plugin built against a newer Qt than
     the one running. So the plugin is built against an old, pinned Debian, and covers every
     Plasma 6 with Qt 6.8 or later. Still to see: Plasma setting `QT_PLUGIN_PATH` for the whole
     session from a script in `~/.config/plasma-workspace/env/`, which needs a fresh login.
     The interface is small (`getOverlays(url)` answered at once from what is remembered, then
     `overlaysChanged` when the service has said), the same shape as Nemo's extension.
     *Built (2026-12-04):* `src/DADrive.Dolphin`, built by `build/build-dolphin-plugin.sh` in a
     podman container (Debian 13 by digest, packages by version from snapshot.debian.org, HTTPS
     only, compiled without network), the same file every time, and tested there before it goes
     into the AppImage. Settings writes it into `~/.local/lib/qt6/plugins`, with
     `~/.config/plasma-workspace/env/dadrive-qt-plugins.sh` for `QT_PLUGIN_PATH`. Seen on the
     CachyOS machine after a reboot: Plasma ran the script at login, and a Dolphin started from the
     session showed the marks, following changes without being touched.
6. **Files (GNOME), later**, sharing the Python core with Nemo. It needs the distribution's
   `nautilus-python` package, which neither Fedora nor Ubuntu installs by default. DA Drive
   says so and names the package.
   *Built (2026-12-06):* the same extension file, told when it is written which file manager it
   is for (it never loads the other's library). Files 43 and later (its interface 4.0; Files 50
   has 4.1); "Why is it marked so?" is said in a notification, as Dolphin's is. Seen on Fedora 44
   (Files 50) with `nautilus-python` installed: the marks, the menu, and "Show in DA Drive"
   bringing up the Drive page at the item. The switch shows wherever Files is installed and
   names the package until its Python support is there.
7. Other file managers can follow the same way.
8. Small things from the comparison: an About page with the app's and the service's versions,
   the log folder and "copy diagnostics"; a change log for users.
   *Built (2026-12-06):* the service's version (and whether it is the window's build), the log
   folder, and "Copy details for a report" (versions, system, desktop, how syncing stands in
   numbers; no names, no paths, no account). The change log is not written.

Checks: the extension's core is tested against a stand-in socket (answers late, never, wrong;
the folder not the user's); the service's three requests have tests; each file manager is
looked at on its lab machine, with screenshots.

### What the distributions have

Looked at on 2026-12-04:

| | Mint 22.3 (host and this machine) | CachyOS | Fedora 44 | Ubuntu 26.04 |
|---|---|---|---|---|
| File manager | Nemo | Dolphin (KDE 6) | Files | Files |
| Extension support installed | Yes (`python-nemo`) | Service menus: yes. Status icons: need a plugin | No (`nautilus-python` missing) | No (`python3-nautilus` missing) |
| `fusermount3` (for Part 4) | Yes | Yes | Yes | Yes |

## Part 3: sharing

### What Proton's C# code has

- On each item: whether it is shared, whether by link, and the user's membership.
- Three calls: list what I share, list what is shared with me, leave a share.
- **Nothing else.** No making or removing a link, no password or expiry, no inviting, no
  accepting or declining, no reading who has access. The same is true of the newest public
  version (2 December 2026) and of the Windows app, which has no sharing of its own.

All of it exists in Proton's JavaScript SDK, and the other client uses it from there. Its own
part is thin: a Share window, "Shared by me" and "Shared with me" pages, and a "sender not
verified" warning on invitations.

### The ways open

| Way | For | Against |
|---|---|---|
| **A. Hand over to Proton's web app** ("Share…" opens the browser) | Almost no work | Not sharing from DA Drive at all; the user signs in on the web again; no known address that opens the share panel of one item |
| **B. Write it in C# in DA Drive, following the JavaScript SDK** | One program, one session, DA Drive's checks apply; can be staged | The largest piece of new cryptographic code since encrypted folders; the stand-in server has to learn sharing |
| **C. Run Proton's JavaScript SDK beside the service** | Proton's own code does the cryptography | A second runtime in the AppImage, a second session, and none of DA Drive's checks around it |
| **D. Wait for Proton's C# SDK** | No work | No date; its newest version still only lists shares |

**Advice: B, in stages, each usable on its own.** C would undo what DA Drive is for.

### What sharing does to DA Drive's promises

- **Other people's keys.** Inviting someone means encrypting the folder's key to their public
  key, which the server supplies. A server that hands over a key of its own reads the folder
  (row 2 of the study's table, "fixed for your own keys, no one else's are used" today). The
  rule already written down in the manual applies: a person's key is remembered the first
  time it is seen and shown so it can be compared; a different key later is refused until the
  user accepts it.
- **A public link** opens the item to whoever has the address. The password is in the part
  after `#`, which browsers do not send. DA Drive never logs a link, never shows it in a
  notification, and never puts it on a command line.
- **Encrypted folders.** Sharing an item inside one would give the other person names and
  content they cannot read. Refused, with the reason.
- **Change records.** In a folder shared with an editor, their changes are changes none of
  the user's DA Drives recorded, so each is held. The manual has to say so; whether a change
  signed with a remembered key of an invited editor should pass is a later question.
- **Items shared with me** are signed by other people. Today they would all be held. Listing
  them needs the rule for other people's keys first.

### Stages

0. **Try it:** from DA Drive's app version, read the sharing details of an item shared in the
   web app, then make a link. (Proton's server refused the typed-password sign-in to DA Drive;
   the other client's success through the JavaScript SDK suggests sharing is not refused, but
   that is theirs, not ours.) Between the test account and the owner's own account, as agreed.
1. **See it:** a "shared" mark on the Drive page (the flags are there), a "Shared by me"
   list, and "Stop sharing" with a question first.
2. **Links:** make a link (read only), copy it, set or remove a password, set an expiry,
   remove it. A Share panel on the Drive page; "Share…" and "Copy link" in the file-manager
   menus open it or use the command line.
3. **People:** the rule for other people's keys; invite by email as viewer or editor, change
   the role, remove, send again.
4. **Shared with me:** invitations with accept and decline (and whether the sender's signature
   checked), the list, download of a file or folder, leave.

Status (2026-12-08): all four stages are built. Links work against Proton
(made, read back, changed and listed on the test account; opened as a visitor would, with the
SRP handshake and the share's key). Inviting, the people of an item, invitations (with their
signature checked), "Shared with me" with download and leave are built and tested on the
stand-in, and their lists read the test account; an invitation between two real accounts was
tried on 6 December, and on 8 December both ways: the test account invited the owner's own
account as an editor, which read the file, and the owner's account shared a picture back,
which DA Drive accepted (signature checked) and downloaded whole. Built on 6 December: the "shared" mark and a "Shared by me" list on
the Drive page, "Share…" and "Copy link" in Nemo, Files and Dolphin, changing a person's role
and sending an invitation again, and the rule for other people's keys (trusted as first seen,
a later change only on the user's word). Still to come: editing what others share with you,
"Later, with the drive" (see [roadmap.md](roadmap.md)).

Not planned: syncing items shared with me, inviting addresses that are not Proton accounts,
bookmarks of public links, shared albums.

Checks: the stand-in server gets the sharing endpoints, and with them attack tests in the
manner of the hostile-server suite (a swapped key for the person invited; a link whose stored
details were changed; an invitation with a false signature). Each stage ends with a live run.

## Part 4: a drive with files on demand

The owner ruled this out at the start (real files on disk, no virtual drive) and asked for it
on 2026-12-04. This plan takes it as **another way to use a folder**, chosen when the folder
is added; folders with real files stay the default and work as now.

### What the other client does

- A small Rust program (`fuser`, no libfuse) mounts the drive at `~/ProtonDrive`, without
  root, through the distribution's `fusermount3`. The daemon starts and restarts it.
- A listing is the daemon's own table of the whole Drive, merged with a hidden folder that
  holds the files already downloaded.
- Opening a file that is not there downloads **all of it** before the open returns (up to 30
  minutes). There are no partial reads.
- Thumbnailers and indexers are told from other readers by program name (a list of 18), and
  by one flag GNOME's content sniffing sets; they are refused without a download. A program
  that downloads more than 20 files in a minute brings up a "Block this app" notice.
- "Always keep" and "Free up space" by hand; nothing is freed automatically; a download that
  would leave under 5 GB free is refused.
- Things they learned the hard way, all of which apply to any FUSE drive:
  - the library cannot be told that a reader gave up, so they look in `/proc` for a pending
    signal twice a second;
  - changes made behind the mount do not reach programs watching it, so a child process
    removes names through the mount;
  - a mount left by a crash has to be cleared before the next;
  - an unmounted mount point must be read-only, or files get saved beside the drive;
  - their plan warns that an older version started on the new layout would see an empty
    folder and **trash every copy on the Drive**.

### The other client read again (12 December 2026, at `cc3511b`, release 0.2.0)

Read again when the drive was built, 108 commits on: their Rust helper (`native-vfs`, 11,000 lines with 2,600 of
mount tests) and the daemon side, plans and changelog. Their design differs at the root: the helper shows a merged
view (their daemon's table of the Drive plus a store of downloaded files), a file not downloaded has no file on disk,
and downloads go to a staging file that is renamed into place. DA Drive's runs Proton's engine over a store in which
every Drive file has an inode (a placeholder until fetched), which the engine needs: it knows files by their file IDs.

**Taken over, and built (looked at again against the code on 12 December 2026):**

- *Who is reading* (`readers.rs`): known thumbnailers and indexers by program name (18 prefixes), KDE's `kioworker`
  only when its command line says thumbnail, and any open with `O_NOATIME`, which is how GIO sniffs a file's type:
  refused before anything is downloaded. Built (`dadrive-mount`'s `readers.rs`): the mount refuses them itself, before
  the service is asked.
- *The brake* (`downloadWatch.ts`): more than 20 downloads by one program in a minute brings a notice with "Block this
  app"; a list of blocked programs in Settings. Built (`ProgramBrake`), with one difference: the program's opens wait
  for the answer (ten minutes at most) instead of going on meanwhile, and Settings keeps the allowed and the blocked.
- *GNOME's failed-thumbnail record* (`thumbnailCache.ts`): a thumbnailer that was refused leaves a record that keeps the
  file without a thumbnail for good; it is removed once the file is fetched. Built (`FailedThumbnails`).
- *Changes made behind the mount* (`unlinker.rs`): the kernel tells programs watching the mount only of what goes through
  it (our own trial found the same). They have a child process of the helper make or remove the name through the mount,
  the helper recognising the child and answering it without touching the store, so the kernel raises the event. This
  replaces our first idea (the engine making its changes through the mount, which would make the engine wait on the
  mount). Built (`announce.rs`).
- *Move to Trash on the mount* (`trash.rs`): GIO trashes into `<mount>/.Trash-<uid>`; they show a made-up one, and an item
  moved into it goes to the Drive's trash. Decided against for DA Drive, and built so: the mount shows no Trash and
  lets none be made at its top (a placeholder in a real desktop Trash would come back as a file that holds nothing);
  what each desktop then does is under "Found while building it".
- *Small things, done now in dadrive-mount:* the helper's own umask set to nought (the kernel gives a program's mode and
  umask apart; masked twice, a new file lost its group's write permission); logging that never fails (a full disk under
  the log ended their mount); no mount stacked on one already there; the kernel's cached size dropped once a file is
  fetched; `FUSE_PARALLEL_DIROPS`; an unmount from outside (eject) ends the helper with its own code, and the service
  does not mount again by itself.
- *Supervision* (`vfsSupervisor.ts`), as the design had it, with their detail: their own left-over mounts cleared with
  `fusermount3 -u -z`, another file system's never touched; the mount point read-only while nothing is mounted; restart
  after 1, 5 and 30 seconds, then ask; a mount that does not come up in time killed; a mount point inside DA Drive's own
  folders refused. All built (`MountKeeper`, `MountTable`, `MountPoint`). Two were to be tried in the lab: GLib's mount
  monitor missing mounts made by fusermount3 (they mount and unmount a throwaway one to wake it), and
  `.xdg-volume-info` naming the drive in the file manager's side bar. Tried on 12 December: neither is needed (see
  "Found while building it"), and neither is built.
- *Writes* (`notices.rs`, issue #64 there): a file still open for writing was uploaded half written; they upload on the
  last close. The engine waits four seconds after the last write, which a slow writer can outlast: the mount knows which
  files are open for writing and can hold their upload. Built: the mount tells the service of a file's first writer
  and of its last one closing, and the file layer refuses to read it for an upload meanwhile (two minutes at most, for
  a program that keeps a file open).
- *`O_TRUNC`*: opening a file not here only to replace it downloads it for nothing; they make it empty instead. Built,
  as a change of the user's (the engine sees it as an edit): the kernel is asked to send the flag with the open
  (`FUSE_ATOMIC_O_TRUNC`).

**Different on purpose** (each is in the code as said here; looked at again on 12 December 2026):

- *A reader that gives up* ends the fetch unless another waits for the file (theirs goes on downloading); *a fetch with no
  progress for a minute* fails (theirs waits up to 30 minutes whatever happens), as every wait in DA Drive has a limit
  that follows progress.
- *Checks:* a fetch is a download of the engine's, checked as every download (the signed digest, the blocks, the size
  limits); theirs compares a SHA-1 when there is a verified one.
- *Inodes:* one `O_PATH` descriptor per item the kernel knows, inode numbers the store's (a rename behind the mount is
  followed); theirs numbers paths, never frees them, and resolves paths on each request.
- *Free up space* is refused while a program has the file open (the space is in the file's own inode, which the engine
  knows it by); theirs unlinks the copy and the program keeps reading the old inode.
- *Older versions:* DA Drive keeps such folders in a list and a store no earlier version reads; they rely on a warning.
- *A floor on writes* (theirs refuses writes that would leave under 5 GB): not taken. A download leaves 512 MB free
  (`DiskReserve`); a program's own writes fill the disk as anywhere else.
- *While paused* their opens still download; DA Drive's engine is stopped then, and an open is refused with a notice.

### What Proton's engine already has

The engine DA Drive runs has a second mode, "on demand", which is how the Windows app does
files on demand. It is chosen per folder (`SyncMethod.OnDemand`); DA Drive sets `Classic`.
In that mode the engine creates every file as a placeholder with no content, fetches the
content when the file layer reports that something opened the file
(`IFileHydrationDemandHandler`), fetches at once what is marked "keep", and gives the space
back for what is marked "free". All of that is in the parts of the engine DA Drive already
uses. **What is missing is the file layer**, which on Windows is the Cloud Files API: making a
placeholder, noticing an open, the "keep" and "free" marks, emptying a file again. DA Drive's
Linux file layer throws "not supported" at that point today.

### Two ways to build it

| | **A. Proton's engine in its on-demand mode** | **B. A drive of DA Drive's own, as the other client has** |
|---|---|---|
| What lists the drive | Placeholders on disk, in a hidden folder, kept by the engine | A table of the Drive kept by new code |
| What fetches a file | The engine's download, with every check DA Drive has added | A second download path, to be checked again |
| Holds, Trash, mass removals, change records, encrypted folders | The same code as today | To be done again for the drive |
| The helper that mounts | Mirrors one folder; asks the service only before the first open of a placeholder | Carries listings, renames, deletes and writes to the service |
| Without a connection | The whole tree is still listed | Only what was downloaded |
| Risk | This mode has never run on Linux; what it expects of the file layer is known only from the Windows code | Much more new code, and DA Drive's protections twice |
| Cost on disk | One empty file per item on the Drive | One table |

**Advice: A**, if the trial below bears it out. It keeps one engine and one set of checks,
and the helper stays small enough to read in one sitting.

### How A would work

- **The store:** a folder in DA Drive's data folder, open only to the user. The engine syncs
  it as it syncs a folder today, in on-demand mode. A placeholder is a file of the right size
  and time that holds no data, marked as such in an extended attribute; "keep" is another
  mark. ext4 and btrfs both carry these.
- **The helper:** a separate program that mounts the store at the place the user chose and
  passes everything through, with one exception: the first open of a placeholder waits for the
  service to fetch the file. A separate program because a mount must keep answering when the
  service is busy or gone, and because it can be killed.
- **Opening a file.** The helper asks the service. Normally the engine downloads and
  checks the complete file before the program can read it. A file that fails stays
  a placeholder and the reader gets an error.
- **Video playback** (updated 15 December 2026). Both **Play video** and read-only
  opens of supported videos on the mount use the SDK's verified reader. The general
  idea of mapping offsets to blocks and reading ahead also appears in
  [narrrl's read path](https://github.com/narrrl/proton-drive-linux/blob/main/docs/ARCHITECTURE.md#3-read-path).
  DA Drive uses its own implementation.
  - The mount checks the calling program first. For an unpinned placeholder larger
    than 4 MiB, the service checks the store identity, inode and sync state. The sync
    engine supplies the mapped file and revision. The current Drive revision must
    match. A known SHA-256 or a requirement to record one still needs a full download.
  - The SDK checks signed details and the ordered manifest, including the thumbnail
    boundary, before fetching the first block. The header must identify a supported
    container. A seek fetches the block at the requested offset. A mismatched block
    ends the session. A complete sequential pass also checks the signed SHA-1.
  - The helper reads ranges over its private pipes. Each reply carries at most 1 MiB
    after a length header. Direct I/O keeps the bytes out of the shared inode page
    cache. The store receives no partial content. The service limits streaming to
    eight opens across mounts. Each keeps two recently used blocks and may fetch one
    more after sequential reads. Closing a handle cancels the outstanding work.
  - A player that needs a memory-mapped local file may need **Keep on this computer**.
    Pausing the folder, changing the placeholder or a failed check can end playback.
    External players choose how to interpret media and handle their own settings.
- **Optional space target.** At zero all downloads stay until the user frees them.
  With a limit, the service can return an unchanged download to a placeholder. It
  checks the checksum recorded on fetch, the file identity and the mount's open-file
  lock. A pin always wins. The limit applies independently to each up-to-date folder.
- **Never waiting without a limit:** an open waits while data arrives. When nothing has
  arrived for a set time it fails with an error. A reader that gives up ends its download,
  unless another reader waits for the same file. Quitting DA Drive unmounts, and ends even if
  the mount is busy.
- **Thumbnailers and indexers:** the other client's two tests, with its list as a start and
  the list in Settings. On top of that, DA Drive's own brake: a program that opens more than
  a set number of placeholders in a minute is stopped and the user is asked.
- **Writes** go into the store's file. The engine sees them as it sees a change in a sync
  folder today, and everything after that is today's code.
- **Removing** a placeholder is a removal like any other: Proton's trash on the Drive, and
  many at once are held. Putting them back costs nothing, as a placeholder holds no data.
- **Not mounted:** the mount point is an empty folder nothing can be written into.
- **An older DA Drive must not start such a folder** as an ordinary one: it would upload
  empty files over real ones. The list of folders gets a format number that older builds
  refuse, before this ships.

### The trial (before any of it is built for real)

In `spikes/`, thrown away afterwards. Two halves that do not depend on each other:

1. **The engine in on-demand mode over an ordinary folder, no mount.** A test stands in for
   "something opened this file". Does the engine make placeholders, fetch on demand, keep,
   free, survive a restart, an edit, a rename, a removal? What does it expect the file layer
   to report about a placeholder? Does the engine take its own fetch for a change by the
   user? Does an encrypted folder work through it? Against the stand-in Drive and the
   stand-in server, then once against the test account.
2. **A pass-through mount with a gate on open**, on Mint, CachyOS, Fedora and Ubuntu, on ext4
   and btrfs. Can the helper learn that a reader gave up? Do file managers see changes made
   in the store? What does "Move to Trash" do on the mount on each desktop (some copy to the
   home Trash, which would download everything being deleted)? Which programs open files
   unasked on each desktop? How long does a folder of 100,000 placeholders take to list?

The trial ends with an answer to "A or B" and to the questions above, written into this
document.

### Found while building it (12 December 2026)

The trial was folded into the building, each question answered by a test or on this machine:

- **Proton's engine in its on-demand mode works on Linux**, over a store where a file not here is
  an empty file whose one extended attribute (`user.dadrive.state`) carries the Drive's size and
  time, the marks and when it was last in sync. The engine is told every item's state and marks in
  every listing and report, and asks the file layer to fetch (on open, or for "keep") or empty
  ("free up space"). Its own changes are not taken for edits: while DA Drive fetches or empties a
  file, the watcher's reports of it are held back, and each report is looked at again as it is
  passed on.
- **The engine's file IDs on ext4 hold the inode's generation**: the mount, which knows inode
  numbers only, asks by number, and the store finds the file and its ID.
- **DA Drive's late adoption** (a file that turns up here, taken for the Drive's) kept back new
  placeholders, and lost the "keep" mark set on them meanwhile: it is not used for such folders,
  where nothing is ever copied in by hand.
- **Changes made in the store behind the mount reach no program watching the mount** (neither a
  new file nor a removal the mount reports afterwards): a child of the mount makes each again
  through the mount, as the other client does.
- **Move to Trash:** GIO looks for `.Trash-<uid>` at the mount's top. The mount has none, and
  GIO then says it cannot trash, copying nothing into the home Trash (so nothing is fetched); the
  file manager offers to delete, and the item goes to the Drive's trash. A real Trash there
  would hold files outside what is synced, and one not fetched would come back empty. KIO
  (Dolphin's, on CachyOS with Plasma 6) does the same: "A trash folder could not be found or
  created for this location", and nothing goes to the home Trash.
- **Live on the test account** (GNOME Files on Fedora 44, through the service): the folder listed
  in full with nothing downloaded; files read through the mount had the originals' SHA-256 (a
  30 MB one in 3.4 seconds); Files showing the folder fetched nothing (its thumbnailer was refused,
  and GNOME's record of that was taken away once the picture was opened); `dadrive free`, a file
  written through the mount and one added on the Drive all went as they should; removing the
  folder kept what had been downloaded; DA Drive beta.3, started again after, saw only its own
  folder.
- **A reader that gives up:** the kernel waits for the mount's answer even to `SIGKILL` once an
  open is with it (FUSE's interrupts are not passed on by fuser): the mount looks at the waiting
  program's pending signals four times a second, and answers when it is killed.
- **GLib's mount monitor sees the mount by itself** (tried 12 December with a scratch mount of
  `dadrive-mount` and `gio mount -o` on the desktop session's bus: Mint 22.3 with GLib 2.80,
  Fedora 44 with 2.88.4 and Ubuntu 26.04 with 2.88.0, the same on each): "Mount added" the
  moment fusermount3 has mounted, "Mount removed" when it ends. No throwaway mount is needed to
  wake it, and none is made. KDE's Places (Solid, on CachyOS) was not looked at.
- **GIO names the mount by its folder** (the same trial: `gio mount -l` lists it under the name
  of the folder it is mounted on, which is the name the user chose; the side bars of Files and
  Nemo show that list, and were not themselves looked at). An `.xdg-volume-info` file would
  have to be made up by the mount (in the store it would be synced to the Drive) for a name the
  user already gave: not built.
- **Move to Trash on Mint** (GIO 2.80, which Nemo uses; the same scratch mount): "Unable to find
  or create trash directory …/.Trash-1000", the file stays, and nothing goes to the home Trash,
  as on GNOME and with KIO. The same again on Fedora 44 and Ubuntu 26.04 with this build's mount.
- **What the service and the mount hold for each other is bounded** (12 December, after a review
  of the code found none of it was): the service writes to the mount through one writer, answers
  to opens before changes, at most 4,096 changes and 1 MiB waiting, and past that one word that
  everything may have changed, at which the mount has the kernel ask anew about every item it
  knows (names are asked anew within a second anyway; programs watching a folder are not told of
  what changed in that case, and see it when they read the folder again). A mount that takes
  nothing said to it for ten seconds is ended and mounted again. The mount holds at most 1,024
  requests and 1 MiB for a service that does not read (an open past that is told to try again),
  and at most 4,096 changes and 1 MiB still to announce. A file's close makes the engine try
  again only when an upload of it was refused while it was written, and files closed within 0.3
  seconds of each other ask once. Where each item's content is (for a file manager's marks) is
  read with the folder's listing, once, within that listing's limit.
- **A file can be opened before the engine knows it** (found by the first run of the suites on
  the lab's machines, 12 December: under load, on three of four): the engine makes a placeholder
  and then writes down that it has, and refuses to fetch a file in between ("File with Adapter
  Tree node Id=… is not mapped", an exception of its own). The store now asks the engine again
  until it knows the file (ten seconds at most, and no longer than the program waits), and the
  service says "done" to the mount only of a fetch that returned; before, that refusal was
  answered as done, and the program was told to try again by the mount, which looks at the file
  itself before it lets anyone in.
- **Nemo on Mint, through the AppImage** (12 December, Linux Mint 22.3, the 1.1.0-beta.1 candidate over rc.9
  on the test account): the AppImage's copy of `dadrive-mount` could not be run (the build had made it
  read-only data), so no folder with files on demand could be mounted from it; fixed in the build. Then,
  showing a folder of a picture, a PDF, a text and a binary file in Nemo fetched the picture and the PDF:
  the PDF by `xreader-thumbnailer`, which was on no list of thumbnailers, and the picture by Nemo itself,
  whose thumbnail factory (Cinnamon's) makes a thumbnail in Nemo's own process when its thumbnailer
  fails, as the refused `gdk-pixbuf-thumbnailer` had. The mount now takes any program with "thumb" in
  its name for a thumbnailer, and refuses an open of a file by a process that started a thumbnailer
  refused that file within the last five seconds; Nemo showing the folder then fetched nothing (with
  the same fresh Nemo, the mount before fetched both), and `sha256sum` through the mount read all four
  files as the originals. Nemo's marks were not looked at: the screen was locked.
- **Dolphin on CachyOS, through the AppImage** (12 December, KDE Plasma 6 on Wayland, btrfs, the
  candidate over rc.9 on the test account): the same folder of four files, shown in Dolphin,
  fetched nothing: two of KIO's thumbnail workers ran and were refused. With DA Drive's plugin
  loaded (a Dolphin started with the plugin path its login script sets; the one already running
  had been started before), each file had both marks, on the Drive only and in sync. The
  Overview said "Downloaded, new here" of each of the four files, none of which had been: the
  engine makes a placeholder and reports it as a download. It now says such a file is shown
  here, not downloaded.
- **GNOME Files on Ubuntu 26.04, through the AppImage** (12 December, the candidate on the stand-in
  Drive): the same four files, shown in Files, fetched nothing; glycin's image loaders and
  `localsearch-3` opened them and were refused. Files' marks were not looked at (the screen was
  locked, and GNOME on Wayland gives no screenshot from outside the session).
- **Measured on a large store** (12 December, on CachyOS with btrfs, 4 CPUs: `dadrive-mount` on
  its own over 500,000 placeholders, a stand-in for the service on its line that answers each
  open at once):
  - *A folder of 100,000:* listed in 0.06 seconds, `ls -l` (a lookup of each) in 5.3 seconds; the
    mount took 13 MB for that, and 4 MB more for each program that has the folder open (its
    listing is held until it is closed).
  - *Opens:* 0.16 ms at the 95th percentile with one program opening 200 files, 2.5 ms with 16 at
    once, 9 to 22 ms with 64 at once. 256 programs waiting at once took 2.5 MB (a thread each);
    the 257th to the 300th were told to try again at once, and the 256 got their files.
  - *100,000 changes behind the mount* were taken in 1.7 seconds, at most 15 MB, the
    announcements held to their limit; opens made meanwhile waited 1 to 20 ms.
  - *A walk of all 500,000* (each file looked at, as `find -ls` or a backup does): 20 seconds.
    The kernel forgets what it knows only when it needs the memory, and the mount holds a
    descriptor for each item it knows: under the limit systemd gives a session (524,288) the walk
    ended with 500,412 held, and under a limit of 300,000 it failed 16,405 times ("too many open
    files"). The mount now asks the kernel to forget the items used longest ago past half its
    limit, down to three eighths (each item keeps where it was looked up, for that): the same walk
    under limits of 300,000, 4,096 and 1,024 found every file, at the same speed, holding at most
    262,144 under the usual limit, for 14 MB more. Unmounting keeps eight descriptors of its own:
    with every one in use, `fusermount3` could not be started and the mount was left dead.
  Of the review's three questions, the thread for each waiting open and the listing held for an
  open folder were left as they are; the descriptor for each item is now kept to that budget.
  What the review asked to be kept track of under load is reported by the service on request
  (`mountsInfo`, for each such folder): the mount program's memory with its child's (private and
  proportional), its descriptors and threads, the opens waiting and how long the oldest has, how
  long the last 1,024 answered took (middle, 95th percentile, longest), and what is still to be
  said to the mount and how long it has waited.
- **The download attacks through the mount** (12 December, `OnDemandAttackTests`): each attack
  the suite makes on a download, made by opening the file where the folder is shown, with `cat`
  as the reader: blocks reordered (with the signed details, and without them), the last one cut
  off, a block altered or taken from another file, the manifest's signature taken away or made
  anew with a key the server listed, a thumbnail passed off as the first block, an earlier
  version's content answered for the current one, a tampered new version of a file on the Drive
  only and of one fetched, an earlier version put back, the server's own size and time, and a
  file the server planted. Each time the program was given an error and none of the file, the
  file stayed on the Drive only (an empty placeholder, nothing of it left in the store), and the
  user was told it did not open; with the server honest again, the same program was given the
  genuine file. With the last block held back, the first two (in the server's order) were in the
  store's file while its state still said "on the Drive only", and two programs waiting for it
  were given nothing. A tampered new version of a fetched file leaves the one here as it was. A
  planted file is never shown. The size and time shown are the signed ones. Two things the user
  is told are not what happened (below, under what remains open).
- **The engine's scenario tests with files on demand** (12 December): each class runs in both
  modes, a class derived from it saying the folder is one with files on demand. A store starts
  empty (a store holding anything at the first start is refused): what a test puts in the folder
  before the start is put in once the engine runs, as a program writing through the mount puts
  it. What the Drive brings is a placeholder, which counts as in sync when its state has the
  Drive's size, and a test that reads it has it fetched first. What differs is said in the test:
  a file on the Drive only that the Drive removes is not put in the Trash (it held nothing), and
  a newer version from the Drive is downloaded (not left on the Drive) only for a file whose
  content is here. All of them passed, the mass-removal brake's included: nothing in the product
  had to change for them.

- **Found by the review of 12 December, and what each became:**
  - *One order for a file's content and its state.* A file's own lock first (the mount holds it
    shared for as long as a program has the file open; what empties a file takes it alone, and
    never waits for it), then one lock in the service for the file's state, under which the state
    is read as it is now and only one's own part of it changed. Freeing a file's space looked at
    the file before taking its lock, so an edit begun and ended in between was emptied; a fetch
    wrote back the marks it began with; and the mount cut a file to nothing with the open itself,
    before the lock. A test finishes an edit between the look and the lock, another marks a file
    while it is fetched, and a third fails an open to replace a file and finds it as it was.
  - *A removal is written down before it begins.* A store taken apart halfway looks like files
    the user deleted. The folder is marked as being removed before the first file is moved, is
    never given to the engine again, and its removal is done again until it has ended (at the
    start, or on the user's word): moving never writes over a file, and a file already moved is
    told by its content. Discarding downloads keeps what is not as last synced. What is mounted
    inside a store is refused before anything is touched.
  - *The folders' list names its own account.* It is a file of its own (earlier versions must
    not read it), written before the main list: with the main list missing, its folders went to
    whoever signed in next. A list of another account than the main one's, or of none, is set
    aside. Signing out unmounts; another account taking the computer over removes the folders.
  - *A store outlives its engines:* it tells the record of the engine running now of what is
    fetched, not the first one's.
  - *Proton Docs are put together in a process of their own:* yrs follows nested values with no
    limit, and 200,000 lists in each other (400 KB) ended the process that read them. The reader
    is `dadrive-docs-reader`, with 1.5 GB of memory and two minutes of processor time at most.
- **Found by the second review of 12 December (at `eb4b5c6`), and what each became:**
  - *A file kept on another disk has a name of its own while it is copied,* made anew for each
    copy, and is removed only by the copy that made it and only while it is still that file: the
    one fixed name was deleted wherever it was found, and a file of the user's with that name,
    kept in an earlier go, went at the next. The file, its name and the folders above are written
    to the disk before the store's copy goes. A disk with no way to write a folder's names, and
    a folder above that cannot be read, end that step and not the removal; a disk whose rename
    cannot refuse to write over a file (NFS, NTFS through ntfs-3g, sshfs) gets the file its name
    as a second link, which is never made over a name that is taken.
  - *A mount belongs to a session.* A keeper is made only under the lock sign-out holds, for the
    session that asked, the account the folders are for and a folder not being removed: a
    "Mount again" that arrived after signing out mounted the store again. And it is made when the
    session is taken into use, not when the folder's engine starts: that needs Proton's answer, so
    a computer started without a connection (or a folder paused before the start) showed an empty
    folder, where the table above promises the whole tree. A store without an engine refuses a
    file that is on the Drive only at once.
  - *A folder forgotten at sign-out while its engine is still stopping* is taken apart when the
    engine has stopped, not under it. If another account is signed in by then, or a folder is
    set up where it was shown, its store stays in DA Drive's own folder and the user is told.
  - *The brake's memory is bounded* (1,024 programs, names not seen for a minute dropped). A
    question whose opens were all given up goes with them; one that went unanswered stays until
    the user answers, so that a program that runs while nobody is there can still be allowed or
    blocked, and gets nothing more meanwhile.
  - *A removal's look through the store is cancelled when its wait ends,* and not started twice.

### Phases after the trial (for A)

As planned, with where each stands on 12 December 2026 (branch `files-on-demand`, not yet in a
release):

1. **The Linux on-demand file layer**, with the engine's existing scenario tests run against
   it as well as against the classic one. *Built. Its own tests are six scenarios of the engine
   over a store (placeholders, fetch, keep and free, a restart, edits and renames both ways),
   three of the engine's through the real mount and three of the whole service's. Since 12
   December the engine's other scenario tests run in both modes (20 classes, 49 tests, above);
   those that do not, and why, are listed below.*
2. **The helper:** mounting, restarting (three times in five minutes at most, as for the
   service), clearing a mount left by a crash, limits, the list of background readers. *Built
   (`dadrive-mount`, `OnDemandMount`, `MountKeeper`).*
3. **Service and app:** adding a folder "with files on demand", the states, Keep on this
   computer and Free up space, progress and notices for opens, the brake, the format number.
   *Built. In place of a format number, such folders are kept in a list of their own
   (`ondemand-folders.json`) and a store no earlier version reads.*
4. **Attack tests through the mount:** each download attack the suite has, by opening the
   file on the mount. Encrypted folders. A Drive of 500,000 items. Live on the test account on
   every lab machine. *The attack tests are built (12 December, above); the other three are
   open: see below.*
5. **File managers:** the on-demand states (on the Drive only, on this computer, always kept)
   and the Keep and Free menu entries, added to Part 2's extensions. *Built for Nemo, Files and
   Dolphin, and on the command line (`dadrive keep|free|auto`).*

**What remains open** (nothing here is started):

- *A block that does not decrypt kept the program a minute* (found by the attack tests through
  the mount): Proton's download took such a block for a dropped line and tried again a minute
  later, five times, and the program was told the fetch timed out. Mended on 12 December at the
  owner's word (engine patch 36): it fails at once, said as a failed check, in a folder synced
  in full too.
- *A file held* (an earlier version put back, say) and opened on the mount is refused, as it
  should be; the user was told only that it "could not be downloaded". Mended on 12 December: the
  notice says it is held, and why, and where it can be used anyway.
- *Scenario tests not run with files on demand*, and why: a bind mount inside the folder
  (`MountInsideTests`: only DA Drive writes in a store, and a mount made where the folder is
  shown is on the FUSE mount, which the engine never sees); a btrfs snapshot put in the
  folder's place (`RootReplacedTests`: a store is never a subvolume of its own, so a rollback
  replaces the folder it is in, which is another case; and this machine has no btrfs to try it
  on); encrypted folders (`EncryptedFolderTests`: not offered with files on demand); and
  the tests that run no engine (the removal gate's rules, the journal's own, the engine's rules,
  a traversal's scheduler).
- *Video playback* has been tried against the stand-in Drive and Photos. Tests cover
  a reordered manifest and substituted blocks. The built-in player has been tried
  with generated clips using libmpv without a desktop. External mpv and FFmpeg
  have also sought into a generated MP4 through the real mount with its index at the
  end. Testing streaming with a live account remains to be done.
- *Size:* the mount was measured over 500,000 placeholders (above, "Measured on a large
  store"), on its own; a Drive of 500,000 items synced by the engine in on-demand mode, through
  the service, has not been.
- *Live on the test account* it was tried on Fedora (GNOME Files) only. The suites, with their
  tests through the real mount, were run on 12 December on the five lab machines against the
  stand-in Drive (Mint 22.3 on ext4, Ubuntu 26.04 on ext4, Fedora 44, CachyOS and Omarchy on
  btrfs): all passed, none of the mount's tests skipped anywhere (the first run found the
  refusal of a file the engine does not know yet, above; the second, with that mended, was
  clean). Through the AppImage, Nemo on Mint and Dolphin on CachyOS (on the test account) and
  GNOME Files on Ubuntu (on the stand-in Drive) were tried on 12 December (above): showing a
  folder fetches nothing on any of them. Nemo's and Files' marks were not seen.

## Decisions

Answered by the owner on 2026-12-04, unless marked as assumed.

1. **Files on demand is an added way to use a folder; real files stay the default.** Agreed.
2. **Build it on Proton's engine (A), not as a second engine (B),** if the trial bears it
   out. Assumed; not objected to.
3. **A file opens only once it is whole and checked, except video in formats that can be
   played while incomplete.** The owner's answer. How the exception is kept as safe as it can
   be is under "How A would work".
4. **The helper is a small Rust program**, needing the distribution's `fuse3`. Assumed.
5. **Free up space by hand by default.** The optional cache limit starts at zero.
6. **Sharing is written in C# in DA Drive, links before people.** Assumed.
7. **No sharing from inside an encrypted folder.** Agreed.
8. **File managers: Nemo, then Dolphin with menus and status icons in the first round;**
   the others can follow. The owner's answer.
9. **A `.protondoc` file is opened from the Drive's own IDs, never from its content, and is
   read-only on disk.** Assumed.
10. **The Test Drive needs no keyring:** it has no secrets worth the name. The owner's
    answer. (It is in the AppImage, chosen with `DADRIVE_BACKEND=test`, and keeps its files in
    folders of its own, `dadrive-test`.)
11. **Taking code from the other client** where it saves work, with its MIT notice kept.
    Allowed by the owner on 2026-12-04.
12. **"Have you kept your DA Drive code?"** before the first encrypted folder and at
    sign-out: yes. Built on 2026-12-04.

## Out of scope

Packages other than the AppImage, signed releases and CI (the owner, 2026-12-04). Syncing
items shared with me. Photos. A drive on file systems other than ext4 and btrfs. Encrypted
folders and folders shared with you with files on demand (the owner, 2026-12-12).
