# DA Drive manual

This manual describes DA Drive 1.3.0-beta.1, as of 2026-12-17. DA Drive is a public beta: the
features below work in the tests and were tried on two different Proton accounts, but there
is no track record yet. Use it with files you also keep elsewhere, and not yet with an account
that holds data you cannot afford to lose.

DA Drive is a third-party application, not made, endorsed or supported by Proton AG.
"Proton" and "Proton Drive" are trademarks of Proton AG.

Contents:

1. [What DA Drive is for](#what-da-drive-is-for)
2. [Using DA Drive](#using-da-drive)
3. [Keeping your files safe](#keeping-your-files-safe)
4. [Silent corruption](#silent-corruption)
5. [Assuming a compromised server](#assuming-a-compromised-server)
6. [How far it goes](#how-far-it-goes)
7. [What is not done yet](#what-is-not-done-yet)
8. [What no client can fix](#what-no-client-can-fix)
9. [Privacy](#privacy)
10. [How it is built](#how-it-is-built)

## What DA Drive is for

DA Drive has two purposes.

**Proton Drive on Linux.** DA Drive is a desktop client for Linux: it syncs folders on your
computer with your Drive in both directions, and lets you browse the whole Drive without
syncing all of it. Files are real files on disk, unless you add a folder with files on
demand: it is then listed in full, and a file is downloaded when a program opens it (see
[Folders with files on demand](#folders-with-files-on-demand)).

**A client that assumes a compromised server.** Proton Drive is end-to-end encrypted: files,
names and keys are encrypted and signed on your computer, and Proton's servers only ever
store what they cannot read. That promise is only as good as the app that checks it. If
Proton's servers were broken into, or forced to act against their users, the question is
what they could then do to you through the app you run. DA Drive's answer is meant to be
"as little as a client can make it". It treats everything the server sends as something to
check, and refuses what fails, rather than logging the failure and carrying on.

The two purposes support each other. A sync client hands the server your files every day
without being asked; it is where trust in the server matters most.

## Using DA Drive

### What you need

- A Linux desktop with a keyring: GNOME Keyring (GNOME, Cinnamon and others) or KDE Wallet.
  DA Drive keeps its secrets encrypted, with the key in the keyring. **Without a keyring it
  does not sign in at all**: there is no second, weaker way of running in which your sign-in
  is held somewhere else. The first screen says so, and why as far as DA Drive can tell: no
  keyring answered in the session (given ten seconds), there is no keyring to keep secrets in
  yet (the desktop's question about making or unlocking one was closed, or could not be shown
  because the screen was locked), or its question went unanswered for two minutes. **Try the
  keyring again** on that screen tries once more, and resumes a sign-in kept from before;
  DA Drive does not try by itself, as each try can put a question on your screen. Until it
  works, the screen has no sign-in button. A remote desktop session (xrdp, for one) may
  have no keyring of its own even where the computer's own desktop has one: start DA Drive in
  the computer's own session.
  If the keyring answers but has no key for what DA Drive kept on this computer (another
  keyring is in use in this session, the keyring's question was closed, or the keyring was
  reset), DA Drive makes no new key by itself: that would make your stored sign-in, your DA
  Drive code and your encrypted folders' keys unreadable for good. The first screen says so
  and offers two ways on. **Try the keyring again**, once the keyring it was set up with is
  unlocked, brings everything back. **Start afresh on this computer…** is for a keyring that
  is gone: after a second question, what was kept is set aside (the folder `vault` in DA
  Drive's data folder is renamed, not deleted), and you sign in again and paste your DA
  Drive code again. The new key goes into the keyring under a name of its own, so the old
  key, should it turn up after all, still opens what was set aside. DA Drive's record of
  your sync folders' content is set aside too: Restore has nothing to go on for a file
  damaged before. Your files and your list of sync folders are not touched.
- Sync folders on **ext4 or btrfs**. DA Drive refuses folders on other file systems: it
  relies on file IDs and change notifications that it has tested on these two.
- It is built and tested for Linux Mint and CachyOS first.

DA Drive is two programs: a background service that does the syncing, and the app window
that shows what it is doing. Closing the window leaves the service running. Quitting from
the app ends both: a service that does not answer is made to stop within a few seconds, even
one still starting. One that keeps stopping by itself is started again three times at most
in five minutes; the app then says so, with **Try again**.

**The AppImage copies its programs out once.** An AppImage's files are there only while a
helper keeps it mounted, and that helper holds what it has read in its own memory: about
180 MB for the window and the service together. So the first time you start an AppImage of
DA Drive, it copies its programs (about 240 MB) to
`~/.local/share/dadrive/install/<version>-<id>`, checks the copy against the list of files
made when the AppImage was built, and from then on runs the window and the service from
there, without a mount. Each start checks the copy against that list again (in half a second
or so), and makes it anew if anything in it was changed, removed or added. A new AppImage
makes a copy of its own; a copy of another version is removed at a later start, once nothing
runs from it. Nothing else in that folder is ever removed. If the copy cannot be made (a full or
read-only disk, a home mounted so that programs cannot run from it), DA Drive runs from the
AppImage as before, and says why in `~/.local/state/dadrive/appimage.log`. To always run
from the AppImage, start it with `DADRIVE_NO_UNPACK=1`. The desktop still starts the
`.AppImage` file itself (at login, from the menus), never the copy.

**The system tray.** Where the desktop has a tray (KDE Plasma, Cinnamon, Xfce, MATE and
others; on GNOME, with the AppIndicator extension), DA Drive puts an icon there while it
runs: its tooltip and the top of its menu say how syncing is going, a click opens the
window, and its menu has Quit. Closing the window then leaves DA Drive in the tray.

**Without a tray** (stock GNOME has none, and a panel can be restarted), DA Drive stays in
the background all the same, without an icon: closing the window, or starting at login,
leaves a small process that says on the desktop, by notification, whatever needs you while
the window is closed, as it does with a tray. A program waiting for your answer to open
files on demand is said so, and a click on the notification opens the window at the
question. The first time, a notification says that DA Drive goes on without a tray. A tray
that comes later (the AppIndicator extension turned on, a panel started or restarted) gets
the icon then. **Quit DA Drive** in the window ends it. With a tray or without, a notice the
desktop does not take (its notification service not there just then) is offered again, about
half a minute later, until it does. Syncing carries on either way. Started
a second time, DA Drive shows the window of the one already running. A DA Drive of another
version (a new AppImage, opened while the old one runs) does not: the one running closes to
make way, and the new one starts in its place, with its own sync service. Versions up to
1.0.0-rc.7 do not know to make way: to move on from one of them, use **Quit DA Drive** first
(closing the window leaves it in the tray), then start the new AppImage. **About** shows the
version of the app and of the sync service.

The icon's corner shows how things are at a glance:

| Badge | Means |
|---|---|
| Green tick | Everything is synced, and nothing is waiting |
| Blue arrows | Syncing, starting, or looking for changes |
| Grey pause sign | Syncing is paused, in every sync folder or in some of them (the others up to date) |
| Red exclamation mark | Something needs you: open the window to see what (the panel may also highlight the icon) |
| Grey dash | DA Drive cannot reach its sync service, or Proton |

With the window closed, the tray icon is kept by a small process of its own, which loads
none of the window's toolkit; opening the window starts it again.

**Starting at login** (Settings) puts an entry in `~/.config/autostart`, which starts DA
Drive in the tray at login, and with it syncing. A panel that comes up after it is waited
for, up to a minute. Where there is none, it starts the sync service and stays in the
background without an icon (see **Without a tray**, above). With the AppImage, the entry points at the
`.AppImage` file: keep it where it is (where an AppImage manager such as Gear Lever keeps
it). Each time DA Drive starts, an entry that is on is made to start the AppImage it was
started from, so that the next login does not start an older one you used before. Versions
before 1.3 do not do this: if you go back to one, turn **Starting at login** off and on again in
its Settings, or logins go on starting the newer AppImage (and nothing at all once you delete
it, so nothing syncs). A session reads
`~/.config/autostart` on GNOME, KDE Plasma, Cinnamon, Xfce, MATE, LXQt and Budgie, and on
Hyprland or Sway started through uwsm; started without it, start `dadrive --tray` from
their own configuration.

### Signing in

DA Drive opens Proton's own sign-in page in your browser. Your password, your second step and
any CAPTCHA are entered there, never in DA Drive. When you have signed in, the browser hands
DA Drive a session of its own, the way Proton's desktop apps sign in. The key password needed
to unlock your Drive comes along encrypted, with the key to it in the part of the page
address that browsers never send to a server.

DA Drive then unlocks your keys and finds your Drive ("My files"). A new account that has
never used Drive gets one made, as Proton's own apps would.

**What that page means for your password.** Proton's servers send the sign-in page, so the
page has your password as you type it; with Proton's usual single password, that is also what
unlocks your encryption keys. A server set on having it could take it there, as it could at
any sign-in to Proton on the web. DA Drive does not try to stop that: an earlier version took
the password in its own window instead, and Proton's servers refused that sign-in outright
(their answer: 8004, on 2 December 2026), as other unofficial apps report too. What keeps your
files from a server that has your password is an [encrypted folder](#encrypted-folders),
locked with a code that is never typed into any page; what catches such a server changing
them is [change records](#change-records).

**Signing out** ends the session at Proton and removes what DA Drive stored of the account's
secrets and history: the session and keys, your DA Drive code and the keys of your encrypted
folders, the client ID Proton sees on uploads (so that another account signed in later is not
linked to this one), the Drive history and its key (the sign-out question says so when it is
on), any download for a restore, the detailed
log, and files set aside as damaged. Private albums remain on this computer.
Your sync folders stay set up, with DA Drive's record of
what is synced in them, what was held for your answer and what the
[change records](#change-records) hold of them, and go on when you sign in to the same account
again (with change records on, once you have pasted your DA Drive code again); the app says
meanwhile that nothing is being synced. Tick "Also take my
sync folders off this computer's list" in the sign-out question to remove those too, as when
the computer is to be given away. The normal log stays; it names no files and no account. If Proton
does not answer within ten seconds, DA Drive signs out here all the same and says so: the
session may then still be valid at Proton until you end it in Proton's web settings. Ending the session from Proton's web
settings stops DA Drive too: it says so, and asks you to sign in again. That removes nothing
here, though: what DA Drive stored for the account stays until you sign out in DA Drive (sign
in again first, then sign out).

### Sync folders

**Exclude files and folders** is available when adding an ordinary or on-demand
folder. The rules are written as a `.gitignore` file is, and read as git reads one:

- One pattern per line. A blank line, or one starting with `#`, says nothing.
- A pattern without a slash, or with one only at its end, matches a name at any
  depth: `*.log` leaves out every file ending in .log, `build/` every folder named
  build.
- A pattern with a slash at its beginning or in its middle is a path from the top
  of the sync folder: `/drafts/` is only the folder at the top, `docs/*.pdf` only
  the PDFs directly in the top folder docs.
- A pattern ending in `/` is for folders only. `*` is any run of characters within
  one name, `?` one character, `[a-z]` one of a set; `**/` at the start or
  `/**/` in the middle stands for any number of folders, and `/**` at the end for
  all that is inside.
- A line starting with `!` takes back what an earlier one left out
  (`*.log` then `!keep.log`). The last pattern that matches decides. What is
  inside a folder that is left out is left out with it, whatever a later line
  says, as in git.
- Names are compared as written: capitals and small letters differ. A backslash
  takes the next character as it is (`\#notes`).

There is a limit of 100 rules and 4,096 characters. Your file manager marks what
the rules leave out as not synced, naming the rule. The folder card counts local
items left out by your rules. Each excluded folder counts once, including its contents.

The same rules apply to both sides of this sync pair. A match is outside sync,
including everything inside an excluded directory.

If DA Drive cannot read the list of folders with exclusions or Proton Computers, it
keeps those folders offline. It also blocks new pairings and archives until it can
check for overlaps and save the rules. Restore access to the settings file named in
the warning and restart DA Drive.

When you move or rename a folder that **stays in sync**, DA Drive checks its
contents against their new paths on both sides. Items that now match an
exclusion keep their existing copies here and on Drive. Further changes to
those copies stay separate. DA Drive shows an example in the window and in a
desktop notification. Items that the rules now include start syncing.
For example, with `/old/drafts/` and `/new/cache/` excluded, renaming `old` to
`new` starts syncing `drafts` and leaves both copies of `cache` in place.

If you rename the same folder differently here and on Drive while sync is paused,
the Drive name wins. DA Drive checks the files inside against that final path.
A rule that matched only the temporary local name no longer sends the original
Drive file to the trash or separates it from its earlier versions.

Moving a synced item **itself** to an excluded name can remove its old copy
from the other side. Keep separate backups.

In a folder with files on demand, renaming or moving an item to an excluded name,
to a temporary file's name (one ending in `.tmp`, `.part`, `.crdownload` and the like,
or starting with `~$` or `.~`), which sync always leaves out, or to a name that is not
valid text (UTF-8), which sync leaves out too, takes it out of sync as in any sync folder: it stays on this computer, and its Drive copy
goes to your Drive's trash (at the next look for changes, within about a minute).
That works only for what is on this computer. A file that is on your Drive only
could no longer be downloaded once out of sync, so such a rename is refused, and
so is a folder move that would take one out; DA Drive says why on the desktop.
Download it first (open it, or choose **Keep on this computer**), or change the
rule. If a folder moved on Drive and an online-only file inside would leave
sync, the folder waits at its old location here. Choose **Keep on this computer**
for the file there. DA Drive retries the move automatically.

Some programs copy the item when a move is refused, which downloads it.
DA Drive also refuses a move if it cannot check a large folder in time. A second name (a
hard link) outside sync is always refused: copy the file instead. An item that
already has an excluded name, or one that is not valid text, can be renamed
freely. Excluded files stored locally stay on disk when you trim the cache or
remove the sync pair and discard downloads.

Review the rules on the folder card. To change them, first finish syncing,
keep any files you need locally, remove the sync pair and add it again.
A folder with rules is listed where earlier versions of DA Drive do not look
(`later-folders.json`, with its records apart): one started on the same computer
afterwards (an older AppImage) does not see the folder at all, rather than sync it
without its rules.
The rules do not apply to manual transfers, archives or DA Drive encrypted folders.

Add a folder on your computer and choose where it goes on your Drive. Changes on either side
are synced to the other. In the list of Drive folders, the folder you click is the one
chosen, and is named beside "Sync with"; double-click a folder to go into it and choose from
what is inside. With no folder clicked at the top, what is chosen is "My files", your whole
Drive, and the app says so. **Cancel** closes the wizard at any step, also after **Start
syncing** while the folder is still being set up: the folder is then not added (or is taken
off the list again), and nothing is synced. Some details:

- **Two sync folders never share files.** A folder that is a sync folder already, lies in
  one, or holds one is refused, and so is one of DA Drive's own folders (its settings,
  records and log). That is checked by what the folders are, not only by how their paths are
  written, so a path that leads to the same place through a link is refused as well. So is a
  folder shown at a second place by a bind mount (`mount --bind`): DA Drive looks where each
  folder lies on its disk, so a mount of a folder from inside a sync folder, or of a folder
  that holds one, is refused when you add it, and a mount of any other folder is as free as
  any folder. This is looked at again at every start: should two sync folders come to share
  files later (a mounted folder moved into another sync folder while DA Drive was not
  running), both say so and are not synced until they are apart again (unmounted, or one
  taken off the list), when they sync again by themselves. (A bind mount *inside* a sync
  folder is left out; see below.)
  The same holds on the Drive: a Drive folder that is synced already, lies in one, or holds
  one, is refused. Should one sync folder's Drive folder be moved into another's later, on
  the web or by another computer, both stop as soon as DA Drive sees it (at once while it
  runs, or at its next start), nothing of the one is downloaded into the other, and both
  say why. Move it back out on the Drive, or remove one of the two from the list: the other
  then syncs what is in its Drive folder now, the moved one included. Either way, syncing goes
  on by itself.
- **Pause**, **Remove** and signing out stop a folder at once, also while it is still at the
  comparison before its first sync: the comparison ends, nothing more is asked of the Drive
  for it, and no syncing starts. Resumed, it is compared from where it had got to.

- A file being written is left alone until it has not changed for a few seconds, then
  uploaded. The app shows it as waiting.
- A file is known for changed by its size and time, as Proton's engine knows it, and also when
  another file has been put in its place: moved or copied over it (an older copy put back with
  `mv`, `rsync -a` or `tar`), even with the same size and time, it goes up as a new version.
- Editors that save by renaming the file to a backup name and writing it anew (vim, by
  default: `notes.md` becomes `notes.md~`, a new `notes.md` is written, and `notes.md~`
  removed) save a new version of the same file on the Drive, which keeps its history, as any
  other save does. A backup an editor keeps (emacs keeps `notes.md~`) is synced as the file
  renamed, and the new file as a new one; and so is a file you rename to such a name yourself.
- A folder left paused, or an account left signed out with folders set up, is not forgotten:
  after three days, and then once a week, DA Drive says so with a desktop notification and
  asks for your attention until it is resumed or signed in. A paused folder's card says for
  how many days.
- While a folder syncs, its card and the overview say how much is left ("about 2,340 items
  left"), with a bar. The number is the engine's own list of changes it has found and not yet
  carried over, files and folders together, counted every few seconds; at the start of a
  large sync it grows while the folder is still being read. Above 20,000 it says "more than
  20,000". The line under it on the overview ("12 items are being synced right now") is only
  what is in hand at this moment: Proton's engine works on about a dozen at a time, however
  many wait behind them.
- A folder says "Up to date" only when everything in it that should be synced is. While a
  file keeps failing for a reason that does not pass by itself (no room left on your Drive or
  on this computer's disk, a file you may not read, a name that cannot be used), or a folder
  in it cannot be read, the folder says "Not all synced" and names what is not, and the
  overview asks for your attention. It goes on saying so until the item is synced, however
  long the sync engine leaves between two tries (about a minute at first, then longer, up to
  half an hour). An item you delete or move away stops being named a few minutes later.
- **Proton takes only so many items in one folder**, and says nowhere how many. Others
  report that about 30,000 files in one folder is where it stops; that is not confirmed here
  (on a test account, one folder took more than 32,000 empty folders without a refusal).
  Whatever the number, DA Drive does not find it out ahead. When Proton refuses an item, the
  item stays on this computer, the folder says "Not all synced" with how many and why, the
  overview asks for your attention, and the list of activity shows each one. Nothing is
  removed for it, and nothing is said to be synced that is not. Move some of what is in that
  folder into another folder (one made beside it, not in it: a folder that is full has no
  room for one more item, a folder included), and the rest goes up. The same is said on the
  Drive page when a new folder, an upload or a move into such a folder is refused, and on an
  archive's card. Proton's own code says that what of a folder is in the trash still counts.
- What is left out on purpose is counted on the folder's card ("Left out on purpose, so not
  on your Drive: 2 links or special files and 1 temporary file…"), so that nothing is taken
  for backed up that is not. This does not count against "Up to date".
- Some things are never synced, on either side:
  - temporary files, as Proton's own app leaves them out: files whose names start with `.~`
    (also the sync engine's own temporary files), `~$` or `~` and end in `.tmp`, and files
    ending in `.tmp`, `.temp`, `.~tmp`, `.part`, `.partial`, `.download` or `.crdownload`;
    folders called `.tmp.driveupload` or `.tmp.drivedownload`. Renaming a synced file to such a
    name counts as removing it.
  - at the top of a sync folder only: `.Trash` and `.Trash-` followed by anything, where the
    desktop Trash of a disk lives; and `$Temp` and `$Backup` in any case, which Proton's own
    app keeps for itself there. Anywhere below, these are ordinary names.
  - symbolic links, special files, and other disks or btrfs subvolumes mounted inside a sync
    folder (FUSE mounts such as Cryptomator or sshfs, network shares, and bind mounts of
    folders elsewhere on the same disk, included). The folder's card names a folder that is
    left out for being another disk or a subvolume: what is in it is yours all the same, and
    it is not backed up through this sync folder. A folder that holds such a mount is never
    removed by sync, even when the Drive removes it: taken to the Trash with the mount still in
    it, emptying the Trash would delete the mounted folder's own files.
  - folders you cannot read, such as `lost+found` at the top of a disk, or another user's
    folder; and names that are not valid text (UTF-8), common in old archives (Latin-1 or
    Shift-JIS names). The folder's card says what of these it holds, also when such a name
    is made while DA Drive is running. Should a folder you can read fail to be listed for more
    than two minutes, the card says that too: until it can be listed, Proton's engine passes
    on no removal in that sync folder, in either direction.
- A file that cannot be synced for a reason that will not pass by itself is named on the
  folder's card, not only in the activity list: a file this computer does not let DA Drive
  read (copied from elsewhere with its permissions, say), or a full Drive. With several, the
  card gives the count and names one. Each is tried again about every minute, and the note
  goes when it is synced, or a few minutes after the file is gone.
- A file with more than one name in a sync folder (a hard link) is synced under one of them,
  the first DA Drive came across; its other names are left alone, and a change made through
  one of them is synced as a change to the file. If the name it is synced under goes (removed,
  saved over by another file, or its folder removed or moved out), the file is moved on the
  Drive to another of its names. Saves that give a file its final name as a second name and
  then remove the first, as git does, sync as usual. Which name a file is synced under is
  kept, so a restart does not change it. So a tree of hard-linked
  copies (`cp -al`, rsnapshot, a pnpm store) syncs each file once, not each copy: keep such
  trees out of a sync folder if the copies themselves should be on your Drive.
- **A folder added over files that are already on both sides** (added again after it was taken
  off the list, or "seeded" by copying the files to this computer by hand before linking it)
  is compared before its first sync: for each file that is in the same place on both sides
  with the same size, DA Drive reads the file here and compares its SHA-1 with the one in the
  Drive file's signed attributes. Files that are the same are left as they are, and nothing
  of them is sent either way. Files that differ are both kept, as Proton's engine does it:
  the one here is renamed (with "Name clash" in its name) and uploaded, and the Drive's is
  downloaded. The comparison reads every such file once, so it takes as long as reading
  them takes; the folder's card says how far it is, and syncing starts when it is done. It
  is made once for a sync folder. If Proton cannot be reached part-way, or a folder cannot be
  read, the folder is not synced yet: its card says so, and the comparison goes on by itself
  from where it had got to (what was compared is kept, also across a restart). Syncing
  without it would keep every file twice. Some limits:
  - **Not for encrypted folders.** An encrypted folder is added only with one side empty: an
    empty local folder, into which it is downloaded, or an encrypted folder that holds
    nothing yet, into which the files here go up. Adding one with files on both sides is
    refused, and the window says so before you add it. Why: see the rules of
    [encrypted folders](#encrypted-folders).
  - A Drive file that carries no digest (rare: every Proton app writes one) is not taken for
    the same as anything.
  - **Files that turn up later are compared too**, as Seafile does it: one copied into the
    folder while it is paused, while DA Drive is not running, or while it runs (during its
    first download, say), at the place of a Drive file of the same name that this computer
    does not have yet. If the two are the same (sizes, and the SHA-1 against the Drive's
    signed one), it is taken for the Drive's file: nothing is downloaded or uploaded, and no
    "Name clash" copy is made. One that differs is kept twice, as above. A file still being
    copied in is compared once it has been left alone for two seconds (a copy gives a file
    its time after its content). In an **encrypted folder** this works too, but the Drive's
    SHA-1 is of the encrypted content, so the Drive's file is fetched to be compared (no more
    than syncing would fetch: when the two are the same, nothing more comes down and nothing
    goes up). This works for folders added with this version or later, and for Drive files
    this computer first hears of from then on.
- If a sync folder is not where it was (an unplugged disk, a folder renamed or moved away,
  whether DA Drive was running or not), that folder's syncing stops and its card says
  "Missing": put it back, or remove it from the list. It is never taken as "everything in it
  was deleted", and an empty folder found in its place is not synced instead of it. DA Drive
  looks for the folder every ten seconds and goes on syncing it by itself once it is back.
- DA Drive notices changes by watching each folder inside a sync folder, and Linux limits how
  many folders one user can watch (`fs.fanotify.max_user_marks`, shared by all sync folders).
  If watching a sync folder fails, on that limit or otherwise, the folder says so, and DA
  Drive tries again after 10 seconds, then less and less often, up to every 15 minutes. When
  it is watching again, it reads the whole folder, so nothing changed meanwhile is missed.
  Meanwhile a folder removed on the Drive is not removed here: what you made in it would go
  to the Trash with it, unseen. The folder's card names it, and it is dealt with once changes
  are noticed again and what is in it has been looked at.

### Folders with files on demand

A Drive folder can also be added **with files on demand** (the tick in the first step of
adding a folder): everything in it is listed in a folder on your computer, each file with its
size and date, and nothing is downloaded until a program opens a file. It suits a Drive larger
than this computer's disk, or one you only dip into. An ordinary sync folder, with every file
on this computer, stays the default.

- **Where it is shown:** choose an empty folder, or a name for a new one. DA Drive shows your
  Drive folder there through FUSE, which needs your distribution's `fuse3` package (installed
  by default on Mint, Ubuntu, Fedora and CachyOS). DA Drive keeps its own copy of the folder in
  its data folder (`~/.local/share/dadrive/ondemand/`), which it syncs as any sync folder: what
  you see is that copy.
- **Playing a video without downloading it.** When a program opens an
  online-only video of more than 4 MiB to read it (a name ending in .mp4, .m4v,
  .mov, .mkv, .webm or .ts), DA Drive verifies the signed manifest and fetches
  just the blocks the program needs, so a player can start at once and seek.
  For .ts, DA Drive also checks the first verified block for MPEG transport
  stream packets. A TypeScript or translation file downloads in full as usual.
  If the signed manifest does not verify, or the first block fails its check, the open
  fails. A stream asks the Drive for what Proton's own apps do not (the signed block list
  with the file's listing, the blocks in order, many to a page). If the Drive answers
  otherwise, the video downloads in full when it is opened, as any other file does, and is
  checked as every download is.
  DA Drive reads ahead during sequential reads and checks each block before
  handing any bytes of that block to the program. A failed later read gives
  the program an error. It may already have read earlier, verified blocks.
  The file stays online-only. Closing the file releases the blocks in memory.
  **Keep on this computer** makes the complete file available offline.
  With [change records](#change-records) on, a video downloads in full when it is opened:
  what the records hold of a file is checked against the whole file, which a stream never
  fetches. DA Drive's log says why each video it does not stream is downloaded instead.

  Any other file is downloaded whole when it is opened, whatever its size. So
  is a video when eight are being played already, and every file on a kernel
  older than 6.6, which cannot let a program map a video that is being read
  this way.

  A part that does not arrive within 55 seconds ends the open or the read with
  an error for the program, and DA Drive says on the desktop that the Drive is
  answering too slowly to play the video from there (and names your download
  limit, if you have set one). Raise the limit, or keep the file on this
  computer.

  Opening for editing, checking a whole-file checksum in change records, or
  reading a file without enough signed size information requires a full download.
  A file manager or player may choose to read the whole file. The built-in
  **Play video** command has its own format and codec requirements.
- **Keeping a file offline.** Ordinary downloads stay here by default.
  **Keep on this computer** downloads a file or a whole folder and keeps what arrives
  in the folder later. **Free up space** removes the local copy. The file stays
  listed and can be opened again when you are online. Both options are on the
  folder's card (for the whole folder), in your file manager's DA Drive menu and
  on the command line. Open files and local changes stay here: before a file's space
  is freed, it is read and compared with the version on your Drive, so an edit whose
  size and time a program put back (as `touch -r` or `cp -p` do) is kept too.
  This check also applies if a newer Drive version arrives while space is being freed,
  or you stop syncing and choose to discard downloads. Older checksum records and
  checksums rebuilt locally cannot prove that Drive has the file. DA Drive keeps the
  local copy until a transfer or a comparison with Drive confirms the contents.
  **Free up space** makes that comparison itself: for a file downloaded by a version
  before 1.3, it compares the recorded checksum with the one your Drive holds for the
  file, signed by whoever uploaded it, and frees the space if they match. If they
  differ, or your Drive cannot be reached, the file stays here.
- **Download cache per folder (GiB)** in Settings sets an optional target for each folder
  with files on demand. Zero turns it off. To keep a file available offline regardless of
  the target, choose **Keep on this computer**. A file larger than the target may need
  downloading again the next time you open it.
  Every five minutes DA Drive checks mounted folders that are up to date. It considers
  downloads made while the limit was on, starting with older ones. A small mark on the
  downloaded file records when its checksum was saved. The checksum stays in the vault.
  Before freeing space DA Drive reads the file again, compares its SHA-256 with that
  record and checks that the file stayed unchanged. Open, pinned, changed and hard-linked
  files and those without a matching record stay put. Disk use can exceed the target.
- **Check space** on a mounted, up-to-date folder counts file sizes without fetching
  any contents. The local total includes files kept offline. The other figures show
  online-only files and downloads covered by the cache target. These are file sizes,
  so disk allocation and free space may differ. A partial count means some entries
  could not be counted. If downloads exceed the target, choose **Trim cache** to run
  the same checks now. Use **Check space** again for a fresh count.
- **What you do there goes to your Drive** as in any sync folder: new files and edits go up,
  renames and deletions are made on the Drive too (deletions to your Drive's trash, and many at
  once are held for your answer, as always). A file replaced whole (as a shell's `>` does) is
  not downloaded first; one a program opens to change in place is. A file a program still has
  open for writing goes up once the program has closed it, however long that takes, so that it
  never goes up half written. After two minutes its folder's card names it as not synced yet,
  waiting for the program: one that keeps a file open for good (a log, a database) holds its
  upload until the program ends. **Upload now** on the card sends it as it is, and again
  whenever it changes, until the program closes it. It asks first: what the program has not
  saved yet is not in it, and a file it is part way through writing (a database) may not open
  from your Drive. A newer version from the Drive, or a removal on the Drive,
  waits until it is closed (see [Keeping your files safe](#keeping-your-files-safe)).
- **Move to Trash** is not offered there: your file manager (Files, Nemo, Dolphin) says the item
  cannot be moved to the Trash, and offers to delete it. Deleted, it goes to your Drive's trash, from where the
  Drive page's Trash (or Proton's web app) puts it back.
- **Background programs are not given files that are on the Drive only:** thumbnailers and
  search indexers (GNOME's, KDE's, Xfce's), and a file manager reading the start of a file to
  find its type, are refused, so that browsing a folder downloads nothing. A file gets its
  thumbnail once it has been downloaded. A thumbnailer is known by its name, which says
  "thumbnail" (most are called `…-thumbnailer`). gThumb, an image viewer whose name only says
  "thumb", is a program of yours: a picture you open in it is downloaded and opens. Browsing a
  folder of such pictures in it opens many of them, to make its own thumbnails, and DA Drive
  asks you about it as about any program that does (below).
- **A program that opens many such files at once** (more than 20 within a minute: a backup or
  search program DA Drive does not know, most likely) waits for your answer, which names every
  folder it opened files of. **Allow this time** lets that run of it through, with the programs
  it starts, until it ends: its next run is asked about again. **Always allow** and **Always
  block** are kept for the program's file (such as `/usr/bin/restic`), so that another program of
  the same name is not taken for it; a blocked program's opens of files not here are refused
  from then on. A script's program file is its interpreter's (Python's, a shell's: the same for
  every script it runs), so a script is answered for that run only (**Allow this time** or
  **Block this time**), as is a program whose file the system does not say. Until you answer,
  the program waits; after ten minutes its opens are refused, and the question stays for you to
  answer when you are back: until then the program is given no more files that are on the Drive
  only. An answer that cannot be kept (a hundred programs are kept already, or the settings
  cannot be saved) is not taken: DA Drive says why, and the program goes on waiting. Settings
  lists the programs kept (Files on demand, **Programs remembered**), each with **Forget**, after
  which it is asked about again. Answers kept by an earlier version, by the program's name,
  still hold for any program of that name, and are listed as such.
- **Without a connection, or while the folder is paused**, it is shown all the same, also when
  DA Drive was started that way: everything in it is listed, and what was downloaded (or kept
  on this computer) opens. A file that is on the Drive only does not open then: the program is
  refused at once, and DA Drive says why. What you save there goes up when syncing goes on.
- **While DA Drive is not running**, the folder is empty and nothing can be saved in it, so
  nothing is ever saved beside your Drive by mistake. Quitting DA Drive unmounts it. If you eject
  it in your file manager, it stays unmounted until you choose **Mount again** on its card; if
  its mount keeps failing, the card says why and offers the same.
- **Stopping such a folder** asks whether to keep what was downloaded: kept, those files stay
  where the folder was shown, as ordinary files; the rest is on your Drive as before. Nothing on
  your Drive changes either way. Not kept, what was downloaded is deleted from this computer,
  except files you changed or made there that had not reached your Drive yet: those are the only
  copies, and always stay where the folder was shown. Each file is read before it is deleted,
  and one that is not the version on your Drive is kept, also when its size and time say it is. If removing the folder is cut short (the
  disk fails, the computer goes off), the folder stays on the list, is not synced any more, and
  its card says so: DA Drive finishes removing it when it next starts, or when you choose
  **Stop syncing** again. Nothing is written over where the folder was shown: if something of
  the same name was saved there meanwhile, DA Drive says which and waits for you to move it.
- **Signing out** unmounts the folder: nothing of your Drive is shown while you are signed out.
  What was downloaded stays in DA Drive's data folder, and the folder is there again when you
  sign in to the same account. If another account takes this computer over, the first account's
  folders are removed as above, keeping what was downloaded.
- **Earlier versions of DA Drive never see such a folder:** it is kept in a list of its own, so
  a version from before files on demand, started again, does not take it for an ordinary folder
  of empty files.

Encrypted folders and folders shared with you are not offered with files on demand, and will
not be. You can also watch videos with **Play video** on the Drive or Photos page
without setting up a folder with files on demand.

### The Drive page

**Computers** lists the devices registered with Proton Drive. To add this Linux
computer, enter a name and choose **Register computer**. Open the computer to
create a folder there. In **Folders**, add a sync folder, choose **Computers**
in the Drive picker, open the computer and choose a folder inside it. Registration
alone uploads no local files. Existing sync pairs stay where they are.

The Drive page shows your whole Drive. You can open folders, upload, download, rename, move
and delete without syncing anything. An item DA Drive cannot read or cannot verify is shown
as **Unreadable item**, without a name (see [Held items](#held-items)).

**Several items at once.** Hold Ctrl and click to add items to the selection, or Shift and
click for a run of them, as in a file manager; the page says how many are selected. **Move…**
and **Move to trash** then act on all of them after one question that says how many and
names the first three, one after another, saying how far they have got; they can be stopped
part-way, and if some could not be done the page says how many, and why the first. A
selection lasts as long as the list it was made in: reading the folder again, opening
another page or going to the trash clears it. **Download…** with several selected
asks for a folder and saves each item into it under its own name, files and folders alike. A
new name and a file's versions are for one item. In the trash, **Restore** and **Delete for
good…** work on several the same way.

**Move…** shows your Drive's folders. Click a folder to choose it, or double-click to go
into it; the button names the folder the items will go to ("Move to …"), so that a folder
you clicked is never mistaken for the one above it. Where that folder is one you share, or is
inside one, it says so under the list: those it is shared with can then see what you move
there (not said where the items are in that shared folder already). **What is in a sync folder moves only
within that sync folder:** the list starts at the sync folder's top and goes no higher.
Moved out of it on the Drive, an item would no longer be synced, and would be removed from
this computer (to the Trash) while it stays on the Drive. A sync folder itself can be moved,
but not into another sync folder (an encrypted one only to the top of your Drive).
Something that is not in a sync folder can be moved anywhere, into one too: it then comes
down to this computer. Nothing is moved into a folder that is in the trash, or below one:
a folder in the trash is deleted for good with all that is in it.

The transfer list shows up to eight entries at first. Choose **Show all** and
scroll to reach the controls for older transfers. **Show fewer** collapses the list.

**Large transfers.** When uploading a large file from the Drive page, **Checking** shows
the first read for its checksum. **Uploading** starts a separate count. Single files with
a known size show the amount transferred and, as more arrives, the average speed and
estimated time left for that step. **Saving to disk** can take a while on a slow disk.

**Pause** appears once a supported single-file upload or download over 4 MiB has made
progress. This includes downloads from Photos. Wait for **Paused**, then choose
**Resume** within an hour to continue the same transfer. Paused time is left out of
the speed estimate. Three transfers run at a time and the rest wait their turn: a
paused transfer gives its place up, so those waiting go on, and when you resume it, it
is the next to run (its line says so while it waits for one of the three to end). It
keeps the file open meanwhile. Cancelling, signing out or stopping the service ends it. To transfer that single file
afterwards, start again. Folder downloads have their own Resume option below.

**Download…** asks where to save the selected file and under what name, offering the file's
own. DA Drive never writes over a file that is already there: choose a name that is taken and
the download fails, saying so, and the file that was there is left as it was. A download
that makes no progress for five minutes is given up: nothing came from the Drive, or the
folder it was being written to stopped answering (a network share that has gone). Once all
of a file has come, the disk has an hour to take the last of it, as a large file can need on
a slow disk. Either way the transfer's line says which, nothing is kept, and Cancel ends a
download at once even where its last write never returns. While it comes, the file is written
beside its name as a hidden working file (`.~<name>-<random>-download.tmp`) of its own, and
gets its name only when whole. If DA Drive is killed in the middle of a download, that hidden
file stays: DA Drive never deletes a file by its name, as one with such a name may not be its
own. Delete it yourself if you see one.

**Downloading a folder.** With a folder selected, **Download…** asks where to put it and
fetches it with everything in it, folders inside folders included, as one line in the list of
transfers. Nothing is synced by this: it is a copy as the folder is now.

- The folder is read on the Drive to the end first, then fetched three files at a time. Each
  file is checked as any download is.
- While it is on its way the folder is called `Name.part`. It gets its real name only when
  all of it has arrived, so a folder under its real name is the whole folder.
- If some files could not be fetched (each is tried twice), or you press **Cancel**, what did
  arrive stays in `Name.part`, and the transfer's line says so and names the first file that
  is missing. After ten failures in a row the download gives up instead of asking for every
  remaining file. One stopped before anything arrived removes the empty folders it made, once
  the files on their way have ended; if they end only later, the folders go then, and the
  transfer's line stops saying `Name.part` was left behind.
- **Resume** on that line (or downloading the same folder into the same place again, after a
  restart too) goes on from there: only what is missing, or changed since, is fetched, so a
  disk with room for one copy of the folder is enough. DA Drive keeps a record of each file
  it brought (which file on the Drive, which version of it, and a checksum of what was
  written), and keeps a file only if the Drive still has that version and the file here is
  still exactly what was written. A file changed here since, or one the Drive has a newer
  version of, goes to the Trash and is fetched again; a file the Drive no longer has goes to
  the Trash if it is as it came. Only what the Drive lists in full counts as gone: a file or
  folder it lists but cannot give now (held back) stays, and so does what is in it. Files of
  your own put into `Name.part` stay, and one of yours at the place of a file still to come
  is left as it is: the transfer's line names it, and Resume goes on once you have moved it
  out of the way. Only `Name.part` itself is looked in: a link put in place of a folder in it
  is not followed. The same holds while the download runs: each file is written into
  `Name.part` itself, wherever that folder is. If you move or rename it while files are still
  coming, they arrive in it all the same, nothing is written into another folder put at its
  old place, and the download ends saying that the folder has moved. Move it back, then
  Resume. The record is kept with DA Drive's own data, not in the folder, and goes
  when the folder gets its name, when `Name.part` is gone, and when you sign out; not while
  the disk it is on is unplugged or not mounted, so it can be resumed when the disk is back.
- Nothing is written over. If something called `Name` is already in the folder you chose, the
  download is refused before anything is fetched. So is a `Name.part` that this download did
  not leave: one made by hand, by another account, by a download of another Drive folder, or
  by a version of DA Drive from before it kept records, and one put in the place of the
  folder it made (DA Drive knows its own by the folder's file ID).
- An [encrypted folder](#encrypted-folders) comes down decrypted, with your own file names,
  on a computer that has its code. Without the code nothing is fetched. Items in an encrypted
  folder that DA Drive did not make are left out and counted in the transfer's line; so are
  held items and items whose names a Linux disk cannot hold. A folder inside it whose path
  would be longer than Linux allows (4,096 bytes) is left out with what is in it. A folder
  with anything left out keeps the name `Name.part`.
- If the disk you chose has less room free than the folder's size on the Drive and what a
  download always leaves free (below), the download is refused before anything is fetched. A
  folder of more than 500,000 items is refused too: sync it instead.
- No download fills a disk, from the Drive page or by sync: each leaves 512 MB free on the
  disk it is written to (on a disk smaller than 10 GB, a twentieth of it), looked at again as
  it goes, since other downloads and programs use the disk too. One that would leave less
  stops, and says there is not enough room (by sync, it is tried again later, as a full disk
  is). A file whose size is not known to DA Drive (one with no signed details) can otherwise
  be as large as the server likes.

Photos and videos can show a thumbnail beside their name. DA Drive checks the uploader's
signature before showing one. Plain uploads use the desktop image or video thumbnailer
through bubblewrap when those tools are available: for pictures GDK-Pixbuf's
(`gdk-pixbuf-thumbnailer`) or, on systems that have moved on from it, glycin's
(`glycin-thumbnailer`); for videos `ffmpegthumbnailer`. Two thumbnails are made at a time, and
each has eight seconds from when its turn comes. An encrypted folder always keeps its
pictures and videos inside its second layer of encryption. A missing preview leaves the file icon.

**View photos** opens a strip of pictures in the current list. Select a picture or
double-click it to open the viewer. Use the left and right arrows to move, Space for a
five-second slideshow, F11 for full screen and Escape to close. DA Drive asks for a
verified larger preview and falls back to the thumbnail if one is available. The viewer
can show previews of RAW photos too. Use **+**, **−** or the mouse wheel to zoom
into the preview and drag to pan. Double-click to switch between 2× and fit, or
press **0** to fit the picture. For full resolution use **Download…**.

**Play video** opens a separate player. You can also double-click a video. Jump to a
different point in the video to fetch just the blocks needed there. Close the player
or choose **Stop playback** in DA Drive to stop. Playback uses the computer's
`libmpv.so.2`, when available. It supports MP4, M4V and MOV with a file type header,
Matroska, WebM and MPEG transport streams with 188-byte packets, subject to the codecs
on this computer. Download the file if the player or the signed details are unavailable.

DA Drive checks the signed list of blocks for one revision before playback, then checks
each requested block against it before giving the bytes to the player. A video with its
index at the end can start without fetching the middle. Seeking can skip parts of the
video, so the extra whole-file checksum can only be checked on a complete sequential
pass. Playback keeps a small number of blocks in memory and leaves the files-on-demand
store alone. Both media actions are for your own Drive and Photos, outside DA Drive's
additional layer of encryption.

**Sharing.** With one item of your own selected, **Share…** opens its share box. Items in an
[encrypted folder](#encrypted-folders) are not shared: whoever you share them with would get
names and content they cannot read, as Proton has them (share a copy from outside it).

- **A link** lets anyone who has it see and download the item, read only, without a Proton
  account. Choose how long it works (never, a day, a week or 30 days) and, if you like, a
  password of your own that is asked for besides the link; then **Make a link**, and **Copy**.
  What opens the item is the part of the link after `#`, which Proton never sees: the
  item's key is locked with it, and Proton is given only what lets it check a visitor knows
  it. Change the expiry or the password later (the link stays the same): each is kept as it
  is unless you choose otherwise beside it (**Expiry as it is**, **Password as it is**), so
  changing one never drops the other. Or **Remove the link**. The link's password is also
  kept on your Drive, locked to your own key, so that the link can be shown again here or in
  Proton's apps. A link whose details on the Drive do not fit together is not shown: its
  address could give away your own password with it.
- DA Drive uses an item's existing share (made by DA Drive, another device or Proton's apps)
  only if it is the item's own: it says it is of that item, it opens with the item's own key,
  and you signed it. Otherwise the share box says so, and the item is shared on Proton's
  website instead.
- **People:** type someone's Proton address, choose **Can view** or **Can edit**, and
  **Share**. They are invited, and see the item under **Shared with me** in Proton's apps or
  in DA Drive once they accept. The item's key goes to the key Proton gives for their
  address, signed by you. DA Drive cannot check that key is theirs the first time: Proton's
  own apps check it against Proton's key transparency, which DA Drive does not have yet, so a
  server that wanted to could give its own then. From then on DA Drive keeps the keys it first
  saw for each address (see [Others' keys](#others-keys) below). The item's name is not sent along for Proton's invitation
  email (Proton would see it in plain): the email says only that you share something.
  **Make viewer** or **Make editor** changes what someone may do, **Send again** has Proton
  send an invitation's email once more, and **Remove** takes someone off, or withdraws an
  invitation not accepted yet.
- **What an editor makes in what you share.** Their renames, new versions and new files are
  signed with their key, not yours. DA Drive takes them as theirs, on the Drive page and in
  sync folders, once it has checked that they are an editor of something you share: your key
  signed what invited them, to a key DA Drive keeps for their address, and that same key signed
  their acceptance. Only that key then counts, not another listed for their address. It checks
  the first time something of theirs is read. A server cannot make those signatures up, so
  anything else signed in someone else's name in your Drive is held, as before. Whether someone
  you invited is an editor or a viewer is Proton's word, though: nothing signed says which. So a
  server, working with someone you made a viewer, could have their changes taken for an
  editor's. To narrow that, turn on **Ask me about editors DA Drive did not make** in Settings:
  someone then counts as an editor only where you made them one in DA Drive (inviting them as
  an editor, or **Make editor**), or where you say so when asked. DA Drive asks on the Drive
  page, once for each address: **… is an editor** reads what they made from then on, **Not an
  editor** keeps it held and is not asked again (to change your mind, make them a viewer and
  then an editor in DA Drive). DA Drive notes whom it made an editor from 1.0.0-beta.3 on,
  with the setting on or off; someone made an editor before, or on Proton's website, is asked
  about. Leave it off if you manage sharing on Proton's website or in other apps and do not
  want to be asked.
  What the setting does not close: which address an invitation was for is Proton's word too
  (your signature covers the invitation's key, not the address), and so are the keys listed
  for an address the first time DA Drive meets it. For someone you invited from DA Drive, it
  met their address then and keeps to the keys it saw. For someone invited on Proton's website
  or in another app, a server working with another person you invited could show that
  person's invitation under their name, and you would be asked about the name you know. Say
  **… is an editor** only for people you made editors yourself, and prefer inviting from DA
  Drive. If someone accepted with another key than the one your invitation went to (they
  changed keys in between), DA Drive cannot prove them an editor: take them off and invite
  them again. Someone you take off a share, or make a viewer, stays
  trusted for what they made: Proton does not change a folder's keys when someone is removed,
  so they could still read it anyway.
- **Stop sharing…** (asked once more) removes the link and everyone the item is shared with.
- What you share is marked **Shared** where it is listed, and **Shared by me**, at the top of
  the Drive page, lists all of it: **Share…** shows and changes its link and people there,
  **Download…** fetches it, and a folder opens where it is in My files.
- **Shared with me**, at the top of the Drive page, shows invitations from others, to
  **Accept** or **Decline**. DA Drive looks for new ones when you sign in and every ten
  minutes, and says once on the desktop, with a notification, when someone has shared something
  with you (also with the window closed, while DA Drive is in the tray). Clicking the
  notification opens the Drive page at Shared with me. Each invitation is said once, also
  across restarts of DA Drive (it keeps a short hash of each invitation's ID in
  `~/.local/state/dadrive/invitations-said`, nothing else). It counts as said once the desktop
  has taken the notification: if the desktop shows none at that moment, DA Drive tries again at
  its next look. An invitation the Drive page has listed in the window is not said, and one
  that cannot be read here is said to be one you can only decline. Turn the notifications off
  in Settings: DA Drive then does not look for invitations by itself, and the Drive page still
  lists them. Turned on again, it says what came meanwhile, unless the Drive page listed it.
  The look every ten minutes reads only the invitations it has not read before; the Drive page
  reads them all each time. If Proton does not give an invitation just then (it is busy, being
  worked on, or refuses for a reason of its own), the invitation is left out for now and read
  at the next look, or when the page is next opened: it is not listed as one that cannot be
  read. The notification names the sender only as their address; if their signature could not
  be checked, it says so. A sender's address is shown only if it has the shape of one, with
  nothing in it that is not seen. On the Drive page too, an invitation whose signature is not
  that of the address it says it is from (by the keys DA Drive keeps for it) says so. An
  invitation to another address of yours is read with that address's keys. One that cannot be
  read here is listed, to be declined: what it holds cannot be made out, Proton says the
  request for it is wrong, or the name of what it shares is longer than a name can be (over
  1,024 characters; Proton's are 255 at most). DA Drive reads at most 1,000 invitations. If a
  list is longer than the sync service can hand to the window at once, the page says so and
  shows none of it.
  **Accept** accepts the invitation as it was shown: if it changed since (what it
  gives, or whom it is from), you are asked to look at it again. Below them is what others
  share with you: open folders and download files and folders as anywhere on the Drive page
  (each file is checked as any download is, against its owner's keys as DA Drive keeps them).
  One item that cannot be read or checked is shown as such, and the rest as they are; a
  shared folder is listed whole or not at all. Editors can create folders, upload files, rename
  items inside a shared folder and upload a new version of a shared file. DA Drive signs edits
  with the editor’s address key and rechecks the share before writing. Viewers can browse and
  download. **Remove from Shared with me…** names the item it will take away from your list.
  What you write is encrypted to the keys of the folders above it, so DA Drive writes only where
  it can trace each of those keys to you, to the person who shared the folder, or to someone you
  have exchanged an invitation with (whose keys have not changed since). A folder someone else
  made in the share opens and downloads as usual, but is not written into: a server could make
  such a folder with keys of its own and read what went in. Nothing is written into a DA Drive
  encrypted folder shared from Proton's other apps either, found by its header or, for a folder
  shared from inside one, by its encrypted name; nor is a Proton document or spreadsheet replaced
  by a file. If the sharer's keys cannot be checked, the folder opens read-only.
- <a id="others-keys"></a>**Others' keys.** The keys of someone else's Proton address are
  taken from Proton when DA Drive first meets the address (an invitation from them, or one
  you send them), and kept. Keys Proton lists for that address later that were not there are
  not trusted: the Drive page says so, invitations and items signed with them are not taken
  for that person's, and nothing more is shared with the address, until you choose **Trust
  the new keys** (after checking with the person, another way than Proton, that they changed
  their keys). Other people's keys are used only for what they share with you: an item in
  your own Drive is taken as yours only when your own keys signed it.

**A link someone gave you.** **From a link…**, at the top of the Drive page, downloads what
a Proton Drive link holds: paste the link (it begins with `https://drive.proton.me/urls/`)
and choose **Open**. If its owner gave it a password besides the address, a box for it
appears. DA Drive then says what the link gives, a file or a folder, and **Download it…**
asks where to put it: a file arrives under its own name, a folder with everything in it, as
a folder from your own Drive does (under its name with `.part` until all of it has come).
Nothing there is written over, and it shows among the transfers, where it can be stopped.

- *As a visitor.* The link is opened as Proton's web page opens it for someone without an
  account: with a session of the link's own, from its own handshake, never your account's,
  so Proton is not told that it is you. The part of the link after `#` is never sent; the
  link's key is opened with it here. An address that does not begin with `https://` is
  refused, and nothing is sent.
- *What is checked.* Proton must prove it knows the link (the password handshake's own
  proof), or the link is not opened. Every part of a file is checked against the list its
  version gives, and the whole against the SHA-1 its uploader put in its details, before the
  file gets its name.
- *What cannot be.* Who made what a link gives cannot be known: their signatures are by keys a
  visitor has no way to know, and Proton's own page does not check them either. A server can
  hand out an item of its own making that opens with the link's key. What a link gives is
  as trustworthy as Proton and the person who gave you the link; treat it as any download.
  Nothing can be changed through a link here, even one that lets visitors edit.

**Versions of a file.** Proton keeps earlier versions of a file for a time (how long, and
how many, is Proton's to decide and depends on your plan). Select a file and choose
**Versions…** to see them, the newest first, with the time and size Proton gives for each.
Where Proton's list could not all be read (an entry DA Drive cannot make sense of, more than
the 500 it shows, or the version the file has now missing from it), the list says so: there
may be versions Proton keeps that are not shown.
- **Download…** asks where to save that version and under what name. The name offered is the
  file's with the version's time in it (`Budget (2026-11-28 09.30.15).ods`), so that it can
  stand beside the file; as with any download, nothing that is there is written over. It is
  checked as any download is: every block, and the whole of it, against what was signed when
  the version was made.
- **Restore** makes an earlier version the file's newest again, after asking. DA Drive
  downloads the old version and puts it on your Drive as a *new* version: the ones in between
  stay, so a restore can itself be undone, and the file changes in every sync folder that
  holds it as after any edit. The version the file has now is not restored: that would only
  make another copy of it. Where your plan keeps no more earlier versions of the file, each
  restore deletes the oldest for good, so a file's versions are then restored at most three
  times an hour (download the version you want meanwhile): a program running as you could
  otherwise empty the file's history by restoring again and again. A folder put back to a
  moment is not limited this way: its look says first where that pushes versions out.
- In an [encrypted folder](#encrypted-folders) every version is encrypted as the file is.
  Here they are listed, downloaded decrypted and restored like any others; a computer that
  does not have the folder's key gets none of them.

Better not to restore a version in Proton's web app if the file is in a sync folder: that
brings back something signed earlier than what your computers have seen, which is exactly what
a server rolling a file back looks like, and DA Drive holds it. If you did, the file is listed
among the held items on the Account page, saying an earlier version has been put back, with
**I put it back**: press it, and that version is taken as the file's current one and synced
here (the version it replaces goes to the desktop Trash). Do that on each computer that holds
the file. Only for a version: an earlier *name* put back is never yours (a rename back signs
the name anew), and has no such button. (And for a file in an encrypted folder, the web app
can only hand you the encrypted bytes.)

**A copy of a folder as it was.** Select a folder (or nothing, for the folder you are in) and
choose **A copy as it was…** to have a copy of it as it was at an earlier day and time made
in a folder on this computer, from the versions and the trash Proton keeps. Nothing on your
Drive is changed. See
[A copy of a folder as it was, without the Drive history](#a-copy-of-a-folder-as-it-was-without-the-drive-history).

**The trash.** What is removed from your Drive goes to Proton's trash: files you removed in
a sync folder, items moved to the trash on the Drive page, and what you removed on your phone
or in Proton's web app. It stays there, and counts against your Drive's space, until it is
deleted for good. **Open the trash** shows it, what went there last first: each item with its
name, its size and the day it went. Select an item and DA Drive says which folder it was in.
What is inside a folder in the trash is not listed on its own: it is in the trash with the
folder. A trash of thousands of items takes a minute or two to read; the items show as they
come, and the reading can be stopped. If Proton ever lists more of the trash at once than
DA Drive asked for, DA Drive shows what it read and says that not all of it could be read,
rather than show a trash that looks whole.
- **Restore** puts the selected item back where it was. Nothing is lost by that, so nothing
  is asked. In a sync folder it then comes back to your computers like any new item. If
  something of the same name is in that folder by now, or the folder itself is gone (or in the
  trash too: restore that first), the item stays in the trash and DA Drive says which it is.
- **Delete for good…** deletes the selected item from your Drive, a folder with everything
  in it, after asking. **Empty the trash…** does the same for the whole trash, a hundred
  items at a time; it says how far it has got and can be stopped, and what was not yet
  deleted then stays in the trash. If the trash had not all been listed when you asked (it
  was still being read, or you stopped the reading), DA Drive says so in the question, reads
  all of it first and then deletes all of it; if that reading does not get to the end,
  nothing is deleted. With the whole trash listed, the yes is for what was listed: something
  that goes to the trash after you were asked stays, and shows when the list is read again.
- **Only what has been in the trash for three days is deleted for good.** DA Drive goes by
  the time Proton gives for when an item went to the trash. One that went there more
  recently stays: selected by itself, DA Drive says from when it can be deleted instead of
  asking; among others, or when the trash is emptied, the question is about the rest and
  says how many stay. This is not a setting, and there is no way round it in DA Drive:
  whatever the app could do at once, any program running as you could ask of the sync
  service too (see
  [Ransomware and other harmful programs](#ransomware-and-other-harmful-programs)). So
  nothing is destroyed through DA Drive until three days after it left your
  Drive: days in which it is missing from the Drive and from your sync folders, to be
  noticed and restored. To free the space sooner, delete the item in Proton's web app. An
  item put back and moved to the trash again has been there since the second time, and
  nothing can be moved into a folder that is already in the trash. An item that cannot be
  read here waits like any other; should Proton give no time for one, DA Drive does not
  delete it at all. The days are counted by the earlier of this computer's clock and
  Proton's, so a clock that runs a few minutes fast does not shorten them. While this
  computer's clock is too far from Proton's
  (see [Time zones and clocks](#time-zones-and-clocks)), nothing is deleted for good.
- **When DA Drive does not delete something it was asked to delete for good, it says so on
  the desktop**: how many items it kept, and why (they have not been in the trash for three
  days, with the day from which they can be deleted; one holds a sync folder of this
  computer; one is an encrypted folder's only header; and so on). It says so whoever asked.
  Asked in the app, the Drive page says the same. A notification you did not expect means a
  program on this computer asked: see
  [Ransomware and other harmful programs](#ransomware-and-other-harmful-programs). The same
  is shown across the top of DA Drive's window until you press **I have seen this**, so it
  is not missed where the desktop shows no notifications.
- **A folder that holds a sync folder or an archive of this computer is not moved to the
  trash from the Drive page**, nor is the sync folder's own Drive folder: take the folder off
  the list first. Moved to the trash elsewhere (Proton's web app, another computer), by itself
  or with a folder above it, the sync folder stops and says that its folder on your Drive is
  no longer there, at the next start or within ten minutes while it syncs, and syncs again by
  itself once that is put back. Nothing is removed from this computer because of it. (Until
  1.3.0-beta.1, a folder above was not noticed: sync went on saying "Up to date" while what
  it sent up went into the trash, to be deleted for good with that folder.)
- **Deleting for good is the one thing DA Drive does that cannot be undone.** Sync never does
  it: only these two buttons do, and only for items the trash was just shown to hold. Proton
  cannot bring a deleted item back, and its earlier versions go with it. The Drive folder of
  a sync folder that is on this computer's list is not deleted while it is on the list, nor
  is a folder in the trash that holds one: restore it, or take the sync folder off the list
  first. Nor is the header file of an [encrypted folder](#encrypted-folders) of this
  computer's, while that folder has no header in place: restore it. Just before deleting, DA Drive reads each item afresh: one put back and moved to
  the trash again since it was shown (from another computer, say, with more in it by then)
  is not deleted, and DA Drive says to open the trash again and look. Proton keeps the time
  an item went to the trash to the second, so this cannot tell apart an item put back and
  trashed again within the same second.
- An item from an [encrypted folder](#encrypted-folders) is listed by its real name on a
  computer that has the folder's key at hand: one that syncs the folder, or has opened it on
  the Drive page since DA Drive started. On any other it is listed as Proton has it, under a
  name of letters and digits that says nothing, and can be put back or deleted as it is. An
  item that cannot be read or verified is listed as **Unreadable item**.
- With [change records](#change-records) on, an item you restore here is recorded as your
  own doing, so your other computers take it back without asking. One restored in Proton's
  web app is a change no DA Drive made, and is held for you to accept like any other.
- What is in the trash, and when it went there, is Proton's word. Names are read and checked
  as everywhere else.

### Proton Docs and Sheets

A Proton Doc or Sheet is not a file with content: on your Drive it is an empty item of a type
of its own, and the document itself is kept by Proton's Docs service and opens in the browser.

- **On the Drive page** it says "Proton Doc" or "Proton Sheet" where a file's size would be,
  in the trash too. Select it and choose **Open in browser**. There is nothing of it to
  download; a folder downloaded from the Drive page holds, for each document in it, the same
  placeholder a sync folder would (see the next point), which opens nothing from there. The
  list goes by how an item looks (one of the two endings, and no size), so a file of yours
  can look like one; when you select it, the Drive is asked what it is, and a file it does
  not call a document is offered for download and versions like any other.
- **In a sync folder** it is a small file whose name ends in `.protondoc` or `.protonsheet`
  (Proton's own apps name it so). It is a placeholder: it holds one line that says what it
  is, it is made read-only, and **nothing written into it is ever uploaded onto the
  document**. (The line is there because GNOME and Cinnamon take every empty file for "an
  empty file", whatever its name, and would open it in a text editor.) Renaming the
  placeholder, or moving it within its sync folder, renames or moves the document. Removing
  it moves the document to Proton's trash, as for any file, and **so does moving it out of
  its sync folder, into another sync folder included**: each sync folder is synced by
  itself, so the document is removed from the one, and what arrives in the other is the
  placeholder's line as an ordinary file, not the document. Move a document between Drive
  folders on the Drive page. If a program writes into a placeholder all the same, the upload
  is refused, Activity says why, and the folder's card says that the file is not synced. To
  have the placeholder back: copy the file somewhere else first if it holds something you
  want, move it to the Trash on your computer, then put the document back from the trash on
  the Drive page. A placeholder whose time alone changes (`touch`, a backup tool that puts
  files back) is not taken for an edit: while it holds exactly its line, DA Drive gives it
  back the time it had.
- **Placeholders made by builds before 4 December 2026** are empty and writable. Such a file
  gets the line and is made read-only when its document next changes, and a sync folder
  added again over it takes it for the document, as it does a placeholder with the line.
- **A copy of a placeholder** holds its line, and goes up as an ordinary file of yours: it is
  not a document, opens nothing (what opens a document is decided by what the Drive says the
  item is), and what you write into it is uploaded as into any file. An empty file of your own
  whose name ends in `.protondoc` arrives on your other computers as a placeholder would: with
  the line, read-only, since the sync engine is not told which files are documents, only what
  they are called. If something is written into it there, that goes up as its content; and
  once it has content on the Drive, it comes down to your computers as an ordinary file that
  can be written to.
- **What the Drive calls a document is the server's word.** A file of yours on this computer
  is never renamed into a placeholder's name because the Drive now calls it a Doc or Sheet,
  even an empty one (`__init__.py`, `.gitkeep`): it keeps its name and its content here, and
  the folder's card says so. Its later edits are then not uploaded, which a server can bring about in other
  ways too; nothing of yours is replaced.
- **Writing a Doc as Markdown.** Select a Proton Doc of your own Drive on the Drive page and
  choose **Export as Markdown…**, then where to save it. DA Drive fetches the document from
  Proton's Docs service, opens it here with the document's key, and writes it into a new file
  the way Proton's own "Download as Markdown" does: headings, lists and check lists, quotes,
  code, tables (a divider after a header row, `<br/>` for a line break in a cell), links,
  bold, italic, strikethrough, highlight and code marks, and `***` for a horizontal rule.
  Where Proton's export leaves images out, a picture held in the document itself is kept as
  `![…](…)`, and a picture at an address on the web is written as a link to it
  (`[Image: …](https://…)`), not as a picture: a Markdown reader would fetch it as soon as the
  file is opened, from a server anyone who can edit the document chose, which would learn when
  and from where you read it. Nothing is sent back to Proton, and nothing is written over: a file of
  that name already there is refused, and so is a place inside a sync folder (it would be
  synced to your Drive as a new file, in plain where the Doc is in an encrypted folder) or one
  of DA Drive's own folders. A Sheet is not written as Markdown (download it from the
  browser), nor is a document shared with you (open it in the browser).
  - *What is checked.* A document is kept as the list of changes made to it, each encrypted
    with a key made from the document's own key and the change's author and time, and signed
    by its author. The document's key is taken only if it is signed by the item's key (or, as
    older Proton apps signed it, by one of your address keys), so a key the server made for
    it is refused; a change that does not open with its author and time, or is not signed by
    them with a key DA Drive knows to be theirs, stops the export. A change by someone DA Drive
    has no key for that it trusts (you, and people proven editors of what you share) is
    written, and named when the export ends; a change made through a public link by someone
    without a Proton account is unsigned, and counted.
  - *What it cannot see.* Proton's Docs service gathers the newest changes into the document
    from time to time; until then they are only with its live service, which DA Drive does not
    connect to. A change made in the last minutes may be missing: open the document in the
    browser, give it a moment, and export again.
  - *How it reads.* The changes are Yjs updates, as Proton's editor writes them. A small
    library of DA Drive's own (`src/dadrive-docs`, in Rust) opens them and merges them with
    yrs, the Rust implementation of Yjs, so changes two people made at once come out in the
    order Proton's editor shows them; DA Drive writes the Markdown from that. The merging runs
    in a small program of its own (`dadrive-docs-reader`), started for the one document, with
    limits on its memory and time, and given nothing but the changes: a document made to be
    enormous or nested without end stops that program, and DA Drive says the document is too
    large to export, and carries on.
- **Opening it from your file manager.** Settings, **Open Proton Docs and Sheets in the
  browser**, registers the two file types for your user (two small files in
  `~/.local/share`, removed again when you turn it off). Opening a placeholder then runs
  `dadrive open <file>`, which asks the running DA Drive which document the file stands for
  and opens it. DA Drive must be running, and the file must be in a sync folder that is
  syncing. Your desktop takes the two types up once its tools have read the folders again
  (`update-mime-database` and `update-desktop-database`, which most desktops have); DA Drive
  runs them as you turn it on, and if they could not be run then, it says so and runs them
  again each time it starts, until they have.
- **What decides which page opens** is never the file, its name or what it holds. The sync engine says which item of
  your Drive the file is, your Drive says whether that item is a Doc or Sheet, and the
  address is put together from the Drive's IDs for it:
  `https://docs.proton.me/doc?type=…&mode=open&volumeId=…&linkId=…`. A file with one of the
  two endings that came from anywhere else (an email, a download), or a copy you made of a
  placeholder, opens nothing, whatever is in it. The address goes to the browser through the
  desktop portal where there is one, as the sign-in page does.
- In an **encrypted folder** a Doc made in Proton's web app is an item DA Drive did not make
  for the folder: it is shown on the Drive page and not synced, like anything else put there
  on the web.

**Tried with real documents** on 4 December 2026, on one account, from one computer: a Doc
and a Sheet made in Proton's web app arrived as placeholders; each gave the address above
with its own ID, asked by the Drive item and by the file; a rename here reached the Drive and
left the Doc a document; text forced into the Sheet's placeholder was refused, with the Sheet
still at its one version; and the way back (the file to the Trash, the Sheet put back from
the Drive's trash) brought the placeholder back. Not seen from here: the page the browser
shows for the address. The servers were never sent content or a new type for a document, so
what they would have done with either is not known.

### Proton Photos

The **Photos** page, in the list on the left below the Drive, shows your Proton Photos: **All
photos** (newest first, by when each was taken), **Favourites**, and **Albums**. They are
listed, previewed and downloaded as files and folders are on the Drive page: a photo downloads
under its name, and an album as a folder with its photos in it. Nothing of a folder's own (New
folder, Rename, Move…) is offered there. The page keeps its own place: going to the Drive page
and back finds it where you left it.

- **Timeline** scrolls continuously by capture day. Only the rows near the
  viewport need previews. Click a tile to select it and click again to deselect.
  Open **View photos** and choose **EXIF** to inspect camera, lens, capture time,
  exposure and dimensions where available. This reads the start of the verified
  original and inspects up to 1 MiB of JPEG, TIFF, TIFF-based RAW or PNG data.
- **Gallery** shows up to 24 previews a page. Use the arrows to change pages, or
  **List** to return to the list. Search the current collection by filename or local
  date, for example `2025-07`, and choose a media type to narrow the results. The
  viewer and slideshow follow the filter. Changing the page, layout or filter clears
  the selection.
- **RAW + JPEG** groups pictures with the same filename before the extension and the
  same day in the Taken column. **Possible duplicates** groups files of the same
  size with matching verified SHA-1 metadata, even if they have different names.
  A search that finds one member shows the whole group. The desktop receives a
  session-specific match code. Grouping does not download the originals, merge
  entries or delete anything. Some files lack the metadata. Treat a match as a
  reason to compare the originals before removing a copy. Choose **Select group**
  with one member selected, then **Verify originals** to read 2 to 20 selected
  files and compare SHA-256 checksums. This uses download bandwidth. It runs as
  a line of its own among the transfers: the line shows how far it is, **Stop**
  ends it, and when it is done it says whether the files are the same, byte for
  byte, or differ.
- **Private albums…** opens a separate library on this computer. On first use
  select **Create private albums on this computer** and set a separate passphrase.
  Select pictures in Photos before opening the window, enter an album name and
  choose **Save private copies**. The window shows progress for each photo.
  **Stop** or closing the window cancels the current save. Copies already saved
  stay in the album. Names, previews, EXIF details and complete
  originals are encrypted in the local vault with an additional passphrase key.
  Close the window to lock it. The library stays hidden until you authenticate.
  It is available without downloading again while signed in to the same account.

  Originals remain visible in Proton Photos. **Remove local copy** only removes
  the private copy. **Export unencrypted copy…** writes a new file to a location
  you choose. Private albums stay on this computer across sign-out. They require
  the vault, its keyring key and the passphrase. Keep independent backups. There
  is no password recovery. Each picture may be up to 512 MiB. The library holds
  up to 2,000 pictures, subject to the 4 MiB catalog limit.
- **Import photos…** and **Import a folder…** upload photos and videos from this computer (a
  folder's, the folders in it included). In an album, they go into that album too. A photo
  already in your Photos, of the same name and the same content (Proton's own check: its name
  and its content, hashed with your Photos folder's key, compared by Proton), is not uploaded
  again; in an album it is put there all the same. So an import can be run again over the same
  folder: only what is new goes up. When a photo was taken is read from its EXIF (JPEG, the raw
  formats built on TIFF, PNG), with its time zone where the camera wrote one; otherwise its file's
  time is taken, as Proton's apps do. The import is one transfer, which can be stopped; its line
  says how many went up and how many were there already. Other files in a folder are left out.
  An import takes 100,000 photos and videos at most and looks 64 folders deep; links are not
  followed. If it could not read a folder, or there was more than that, it takes what it found
  and ends as not done, saying what it did not look at.
- **★ Favourite** and **Not a favourite** mark the selected photos.
- **Add to album…** puts the selected photos into an album you choose; in an album, **Remove
  from album** takes them out (they stay in your Photos). Under Albums: **New album**, **Rename
  album**, and **Delete album…**, which keeps its photos in your Photos.
- Your first import or album makes your Photos on Proton, as Proton's apps do; only looking at
  an empty Photos makes nothing.
- What is checked is what is checked for a file of your Drive: each photo's name and keys
  against their signatures, its content as it is downloaded, its preview before it is shown. A
  photo that does not check out is listed as an unreadable item, and nothing of it is downloaded.
  (Accepting it, as held items of your Drive can be, is not offered for photos yet.)

### Archive

The **Archive** page copies a folder of this computer to your Drive, to keep there. It is
uploaded once, then left as it is: the folder here can change, move or be deleted, and the
archive stays as it was until you update it. It does for you what syncing a folder and then
removing it from syncing would, and an archive is never one of your sync folders: it is on
the Archive page only, and is updated or taken off the list, never paused or resumed.

**Archive a folder** asks for the folder, how it is to be kept, and a name:

- **Not encrypted:** a plain folder in **Archives** at the top of your Drive, made when the
  first archive is. If an Archives folder is there already, made elsewhere, you are asked first
  whether it is plain or one of your encrypted folders (as the Drive page asks before putting
  anything into a folder at the top it does not know).
- **Encrypted with your DA Drive code:** an encrypted folder at the top of your Drive, as any
  other, opened with your DA Drive code on any computer that has it, and on your recovery
  sheet. The first encrypted folder or archive on a computer asks whether the code is kept
  somewhere other than this computer. An archive with its own code does not count towards
  this check. After signing back in, enter your DA Drive code on **Account** to recover access
  and put the archive back on your recovery sheet. This does not start an update.
- **Encrypted with a code of its own:** an encrypted folder at the top of your Drive that only
  this code opens: not your DA Drive code, not your Proton password. DA Drive makes a code for
  it (eight groups of four, as the DA Drive code is), or you choose a passphrase (at least 16
  characters and 70 estimated bits, as for the DA Drive code). It does not start until you tick
  that you have written the code down somewhere other than this computer. If you change the
  code or passphrase, you need to confirm again. **If it is lost,
  nothing can open the archive again, DA Drive and Proton included.** You also choose what this
  computer does with its key:
  - **Keep its key here:** it opens on this computer without the code, as an encrypted folder
    does (the key is in the keyring, with the others).
  - **Forget its key once each upload is done:** while it is going up the key is kept (so that
    the upload goes on after a restart), and once all of it is on the Drive the key is
    forgotten. From then on not even the names in it can be read here until you type its code.

An encrypted archive's name is not encrypted, as an encrypted folder's is not. What is in it
is encrypted as in any encrypted folder, so a download of it from Proton's web app opens with
`dadrive decrypt` and the archive's code (its recovery sheet, on its card, holds its header).
An encrypted archive also leaves a small file in Archives, named after it and ending in
`.dadrive-archive`: it names the encrypted folder at the top of your Drive that is the
archive, which is how your other computers tell it from your other encrypted folders. It says
nothing that the archive's own name at the top does not. **Update…** checks this file and
replaces a missing one. If other computers may still have trouble finding the archive, the
card says so even when the upload succeeded.

Before you start, check the preview for exclusions. It counts up to 10,000 items. The
finished card reports what DA Drive left out, including links, special files, temporary files,
mounts, subvolumes and unreadable folders or names. A completion date applies to the items
DA Drive could archive. Check the exclusions before you dispose of an original.

Each archive made on this computer has a card:

- **Archiving…** or **Updating…** with how much is left, then **Archived as of** a date: the
  last time all of it was up.
- **Update…** makes the archive match the folder as it is now. It says first what that means:
  what is new or changed in the folder goes up, and **whatever was removed from the folder
  since the last update is removed from the archive too** (to your Drive's trash, where it can
  be put back for a while), so the archive becomes a mirror of the folder, a file you deleted
  here on purpose included. Removing many items at once is held for your answer, as in a sync
  folder. DA Drive reads files whose size and write time still match the previous
  archive to check for edits that preserved both. It also checks moved files after you
  delete the checksums in Settings. When you rename a file or move a whole folder, DA Drive
  compares each file with its own copy on the Drive, even if a different file used to have
  the same path. This can take time on a large archive. The source
  stays read-only and the date advances only once the archive has finished and stopped.
  If you decline a removal, the update stays open and other files can still go up.
  Choose **Ask again** on the card to review the removal. For an archive whose own key is
  not kept, **Update…** asks for its code as well.
- **Download…** puts a copy of the archive as it is on the Drive into a folder you choose
  (for one with its own code whose key is not here, unlock it first). The download is listed
  at the bottom of the page as it goes, with Cancel, and Resume if it did not all come.
- **Unlock…** opens an archive with its own code until DA Drive stops, or from then on if you
  tick so; **Lock** puts away a key unlocked for this session; **Keep its key here** and
  **Forget its key…** change your choice.
- **Recovery sheet…** shows the header for an archive with its own code. During the session
  in which you made it, you can also copy the code or passphrase from the sheet, even if the
  key was forgotten automatically after upload. Choosing **Lock** or **Forget its key…**,
  removing the archive, signing out or quitting clears this copy of the code.
- **Show on the Drive page** opens it there; **Remove from list…** takes it off the list (an
  upload under way ends there; what is up stays). Its copy on the Drive stays, and so does the
  folder here, but it can no longer be updated from here: archiving the folder again makes a
  new archive. For one with its own code the key is forgotten here.

**On your Drive**, below them, lists the archives on your Drive that are not on this
computer's list: made on another computer, or taken off the list here. Each can be
downloaded and shown on the Drive page. An encrypted one this computer cannot open shows as
**locked**: **Open with its code…** takes its own code (or your DA Drive code, for one made
with that) and opens it until DA Drive stops, so that what is in it can be seen on the Drive
page and downloaded. Such an archive is updated from the computer that made it. **Refresh**
looks at the Drive again. (The Drive page offers **Open with its code…** too, for an
encrypted folder it shows as "Encrypted, locked".)

How it works, and what it never does:

- **Archiving leaves the source folder alone.** It goes up through Proton's sync
  engine, with one difference from a sync folder: everything the engine would change in the
  folder here (a file brought down, written over, moved or removed) is refused. A change made
  to the archive's copy on the Drive (in Proton's web app, or on another device) is therefore
  not brought here: the update does not end, and the card says why. Undo the change on the
  Drive (the Drive page shows it), or take the archive off the list and archive the folder
  anew.
- Between updates DA Drive keeps the engine's record of what it uploaded, so an update knows
  which file is which without comparing anything, and nothing is uploaded twice. An encrypted
  archive is never compared with files already there, as an encrypted folder is not.
- A folder that is a sync folder, or inside one or holding one, is not archived: it is on your
  Drive already. A folder archived already is updated, not archived twice.
- An archive's folder is not a sync folder for your file manager: nothing in it is marked.
- For an archive with its own code, change records use the encrypted names and checksums of
  the encrypted files. The archive's top-level name stays visible.
- Signing out clears the keys. Your archive cards and their links to the source folders stay
  for the same account, even if you take your sync folders off the list. Switching to another
  account removes both lists from this computer.
- DA Drive keeps archives separate so an older release will not start syncing them. If you
  made archives with an earlier development build, open this version first and check your
  archive cards before going back to 1.1.0-beta.1.
- The list of archives is a file of its own. If it does not fit the list of sync folders when
  DA Drive starts (it names another account, or was cut off while it was written), the
  archives are set aside, and the page above says so: your sync folders go on as usual, the
  file is left as it is, and no archive is made until DA Drive reads it again at a start.
- An archive locked with your DA Drive code opens wherever the code is: if its own key is
  missing from the keyring, it is had again from the archive's header with the code.

### Checking your Drive

The Account page has **Check my Drive**. It reads every file and folder on your Drive the way
syncing does, one folder at a time, without syncing, downloading or changing anything, and
lists every item DA Drive would hold, with the folder it is in and what is wrong with it.
Run it before you sync an account that has been in use for a while: items from Proton Drive's
early days, or signed with keys you no longer have, show up there first. You can stop it at
any time. It checks each item's keys, name, content key and signed details; a file's list of
blocks is checked only when the file is downloaded.

Held items are listed without their names: a name that does not check out cannot be trusted,
and showing it would let a server put words in front of you. For the same reason no message
the server sends is ever shown, not with an error, nor at sign-in: DA Drive words every message
itself, and shows at most Proton's numeric code. Of what the server sends, only names that
passed every check are shown, and your account's address, if it looks like one.

### Comparing a sync folder with the Drive

Once a folder is synced, Proton's sync engine learns of changes on the Drive from the Drive's
change feed, not by looking through the folder again. A change that never reached it that way
is never synced, and the folder still says it is up to date. Until 1.2.0-beta.1, with change
records on, a change you accepted (or one let through once another computer's record of it
arrived) could be lost that way, if a new file appeared in the same folder at the same moment.

**Compare with the Drive**, on each folder's card, has the engine list the whole folder on
your Drive again and compare it with what it has synced, as it does by itself when the change
feed has a gap. What differs is synced as any change is: a file it did not know of comes
down, a newer version replaces the old one, a rename or move is made here too, and what is
gone from the Drive goes to your desktop Trash. With change records on, what no DA Drive
recorded is held for your answer, as always. The card says "Comparing with the Drive…" until
it is done. Nothing is downloaded but what differs.

It takes a while, and syncing waits for it: one request to Proton for each folder in the sync
folder, about half a second each (on the test account, four and a half minutes for a folder
of 499 folders and 1,318 files). So it is done only when you ask, never by itself at each
start. If you had change records on with an earlier version, compare each sync folder once
after updating: a change missed then is found and synced. Archives are not compared:
**Update** makes them a copy of the folder here.

### Conflicts

When a file was changed on both sides before either change was synced, both versions are
kept: one under its own name and one renamed. Nothing is overwritten.

- **An edit wins over a removal.** A file removed on one side while it was edited on the other
  comes back, with the edit, on both: the removal is undone without a word (that is Proton's
  engine's rule, and loses nothing).
- **A folder removed on one side while something in it was changed on the other** goes, and
  each item that was changed in it is kept, at the top of the sync folder, with "(# Delete
  conflict …)" in its name: the folders it was in are not kept. Nothing is lost, but if many
  were changed, you put them back where they were yourself.
- **Two names of one file** (an edit on one side, a rename on the other) are both applied.

**The copies kept are listed** on their folder's card (Folders page), under "copies kept under
new names": where each is, why it was kept (two items of one name met; removed on one side
while changed on the other; changed here while the Drive had a newer version) and when.
DA Drive knows them from what the sync engine did, not from their names: a file of yours
whose name only looks like one is not listed. Compare each with the file of its own name,
keep what you want and delete the rest: DA Drive deletes neither. The list starts afresh
when DA Drive starts.

**After a kill or a power cut during an upload, the file is still there once.** An upload's
last step makes the file the one on your Drive; DA Drive then records that it went up. If
the sync service is killed, or the computer loses power, between those two, the engine does
not know the upload was done, and at the next start it would find a file on each side and
keep both (one renamed with "Name clash", or "Edit conflict" for a new version). DA Drive
notes each upload's last step, on the disk, before it is sent; at the next start, the file
of an upload left noted is compared with what went up, and when it is that, the two are
taken for one: nothing is sent either way, and no copy is made. A file edited here since is
an edit, synced as usual. Quitting, pausing, removing a sync folder and signing out wait for
an upload that is at that step, for a second or two, in any case.

### Marks in your file manager

In **Nemo** (Cinnamon's file manager, on Linux Mint for instance), Settings, **Marks and a DA
Drive menu in Nemo**, marks each item of your sync folders, and of the folder that holds one:

- **Synced** (a green tick): DA Drive knows the item is the same here and on your Drive. A
  folder is marked synced only when everything in it is.
- **Syncing** (blue arrows): a change is on its way, or waits a moment to be sure the file is
  no longer being written.
- **Waiting for your answer** (an amber question mark): held, for instance a removal DA Drive
  is asking you about, or a damaged file.
- **Not synced** (a grey minus): left out of sync (a link, another disk, the Trash), or the
  folder is paused.
- **A problem** (a red exclamation mark): it failed to sync, and DA Drive says why.

In a folder with files on demand, an item also carries where its content is: a **cloud** (on
your Drive only) or an **arrow down** (kept on this computer); a file merely downloaded has
neither. A file you chose to keep shows the cloud until it has arrived: until then it opens
only with a connection. On a folder, the arrow down says that **Keep on this computer** is
chosen for it, and each file in it shows where it is. **Why is it marked so?** (and
`dadrive state`) also says where the content is, and whether a file to be kept is still to
arrive. The DA Drive menu there has **Keep on this computer** and **Free up space**.

An item with no mark is one DA Drive has said nothing about yet, or DA Drive is not running.
Right after DA Drive starts, it looks through each sync folder for what changed while it was
not running: until it has, nothing in the folder is marked, and then the items are marked
syncing until it has read each folder again. In a folder of more than 10,000 items, the first
10,000 your disk lists are marked.
Right-click an item and choose **DA Drive**: **Show in DA Drive** opens the Drive page at it,
**Share…** opens it there with its share box (a link, or people; nothing is shared until you
choose to there), **Copy link** copies its public link (made if it has none, with no expiry and
no password of yours, as Proton's own "Copy link" makes it; the share box opens with it, to
change or remove), and **Why is it marked so?** says why it is not synced, or what the problem is.

Nemo never waits for DA Drive. It shows each item as DA Drive last said, asks again what
changed, and an answer that has not come within two seconds is given up. The switch shows
only where Nemo's Python support is installed (`python-nemo` or `nemo-python`; Mint has it).
It writes an extension and five small icons into your own data folder (`~/.local/share`),
which turning it off removes, and DA Drive's icon for its menu (see
[what DA Drive keeps](#what-da-drive-keeps-on-your-computer)). Nemo windows opened after it
is turned on have it: Nemo reads its extensions when it starts, so close Nemo's windows first.
With the AppImage, keep the file where it is: the menu runs it from there.

In **Dolphin** (KDE's file manager), Settings, **Marks and a DA Drive menu in Dolphin**, puts
the same marks on the items of your sync folders, and adds **DA Drive** to the right-click
menu: **Show in DA Drive**, **Share…** and **Copy link** as in Nemo, and **Is it synced?**, which says in a notification
what DA Drive knows of the item and why. Dolphin has no way to show the menu only in sync
folders, so it is on every file and folder on this computer; on one outside your sync
folders, DA Drive says it has nothing to say about it.

Dolphin's marks come from a small compiled plugin, which never makes Dolphin wait either. It
needs KDE Plasma 6 with Qt 6.8 or later; elsewhere the switch adds the menu only, and says
why. The plugin goes in your own Qt plugin folder, and Plasma has to be told of that folder
when you log in, so **the marks show from your next login**. The switch writes:

- the menu: `~/.local/share/kio/servicemenus/dadrive.desktop`;
- the plugin: `~/.local/lib/qt6/plugins/kf6/overlayicon/dadrive_overlay.so`;
- a script Plasma runs at login, which adds that folder to `QT_PLUGIN_PATH` for your session:
  `~/.config/plasma-workspace/env/dadrive-qt-plugins.sh`;
- the marks' five icons, beside DA Drive's own data (`~/.local/share/dadrive/emblems`).

Turning it off removes them all; the session keeps the plugin folder on its path until you
log out.

In **Files** (GNOME's file manager, on Fedora and Ubuntu for instance), Settings, **Marks and a
DA Drive menu in Files**, does what the switch for Nemo does, with the same extension: the same
marks, and **DA Drive** in the right-click menu, with **Show in DA Drive**, **Share…**, **Copy link** and **Why is it marked
so?** (said in a notification). Files needs its Python support for it, which Fedora and Ubuntu
do not install by default: `nautilus-python` on Fedora, `python3-nautilus` on Ubuntu and Debian,
`python-nautilus` on Arch. The switch shows wherever Files is installed, and names the package
until it is there. It writes `~/.local/share/nautilus-python/extensions/dadrive-files.py` and
the five icons; close Files' windows after turning it on. Files 43 and later.

The same answer is there on the command line: `dadrive state <path>` prints what DA Drive
knows of a file or folder, and why (with `--notify`, in a notification too). It asks the
running DA Drive and gives up after a few seconds.

### The command line

The AppImage (or `dadrive`, if you have put it on your path under that name) takes these:

- `dadrive status`: how syncing stands, and each sync folder, one per line.
- `dadrive pause [<path>]` and `dadrive resume [<path>]`: every sync folder, or the one the
  path is in. Each folder is said as it turned out: paused (or resumed), not, and why, or not
  known (DA Drive did not answer in time: `dadrive status` says). If any was not, it ends with
  an error. Resuming lets everything that waited sync, both ways, removals included.
- `dadrive state [--notify] <path>`: what DA Drive knows of an item (above).
- `dadrive keep <path>…`, `dadrive free <path>…` and `dadrive auto <path>…`: keep items of a
  folder with files on demand on this computer, free up their space, or take either off (see
  [Folders with files on demand](#folders-with-files-on-demand)).
- `dadrive show <path>`: the window, on the Drive page at an item of a sync folder.
- `dadrive open <file>`: a Proton Doc or Sheet (see [Proton Docs and Sheets](#proton-docs-and-sheets)).
- `dadrive decrypt`: a downloaded encrypted folder (see [encrypted folders](#encrypted-folders)).

Each asks the running DA Drive and gives up after a few seconds if it does not answer.

### Settings

- **Upload** and **Download** limit aggregate file data per direction in KiB/s.
  Zero means unlimited. Low limits may cause timeouts. The limits exclude
  sign-in, folder listings, change notifications and other control requests.
- **Cache verified file blocks and previews** keeps recent range reads, photo
  thumbnails, previews and EXIF metadata encrypted in the vault. Allow around
  641 MiB. Cached blocks still require a current verified revision. Turning
  the setting off stops reuse and requests removal of the cache. Private
  albums and pinned files are separate.
- **Programs remembered**: the programs you allowed or blocked for good when they opened many
  files that are on your Drive only, each with **Forget** (see
  [Folders with files on demand](#folders-with-files-on-demand)).

- **Marks and a DA Drive menu in Nemo**, **in Dolphin** and **in Files**: see
  [marks in your file manager](#marks-in-your-file-manager).
- **Many removals at once**: how many files may be removed or replaced in one sync folder, and
  within how many minutes, before DA Drive holds the rest back and asks (default: more than
  100 files within 10 minutes). Ten times that number within a day is asked about too, however
  spread out. A very high number turns this protection off in practice.
- **Ask me about editors DA Drive did not make** (off by default): see
  [the Drive page](#the-drive-page), on what an editor makes in what you share.
- **Drive history** (off by default): see [the Drive history](#the-drive-history).
- **Say on the desktop when something is shared with me** (on by default): see
  **Shared with me** under [the Drive page](#the-drive-page).
- **Detailed log** (off by default): see [Logs](#logs).

## Keeping your files safe

DA Drive's first rule is not to lose your files.

- **Nothing sync removes or replaces is destroyed.** A file removed locally because it was
  removed on the Drive goes to the desktop Trash, where you can restore it. So does the old
  version of a local file replaced by a newer one from the Drive, under its own name. A file
  removed on the Drive because you removed it locally goes to Proton's trash, and Proton keeps
  the old versions of a file replaced there. One of Proton's patches is changed so that a
  failed move to the Trash never falls back to deleting the file for good; if the Trash cannot
  be used, the file stays as it is and the download waits, and the folder's card says so.
  If something was saved into that file in the moment the new version had its name, what was
  saved is kept beside it, as "notes (kept by DA Drive).txt", and syncs like any file.
  What sync puts in the Trash stays there until you empty it: a large file changed often on
  another device adds its old version each time. In a btrfs subvolume you made
  inside another (not mounted on its own), file managers show no Trash, so what is removed
  there is copied into your home Trash, quickly where btrfs can share the content, with its
  extended attributes ("user." ones: tags, comments), and only then removed, once the copy is
  on the disk and only if the item is still as it was copied: a file or folder something
  writes into while it is copied stays where it is, and goes to the Trash on a later try. A
  home Trash on a disk that cannot keep such attributes is not used for an item that has them.
- **A folder removed on the Drive takes nothing along that was never on it.** It goes to the
  Trash whole, so it is looked through first. If it holds anything sync does not carry
  (another disk or btrfs subvolume, a link, a special file, a name that is not valid text, or a
  temporary file such as an office lock file or a partial download), the folder stays where it
  is, and the app says why. Once those are moved out, it goes to the Trash as usual. Nor
  does it take along a change of yours not yet synced: if a file in it was saved or made here
  since it was last synced (as the folder was being removed on the Drive), the folder stays,
  and the file goes up to the Drive. A file written since it was last read whose size and
  time a program put back is read and compared with what was synced first. This includes
  edits made while the Drive was confirming an upload. If the contents differ, the folder
  stays. For a file reported as damaged, choose **Restore** or **Keep this version**
  before the folder can go to the Trash.
- **A removal or a newer version on the Drive waits if the local file may have edits.**
  DA Drive checks the file before it goes to the Trash, including when a download takes
  its place. This may mean reading a large file again. If DA Drive cannot confirm the
  contents, the file stays here and the folder says "Not all synced". Keep a separate
  copy outside the sync folder and choose **Check for damage now**. If the file is
  listed as damaged, compare the copies before choosing **Restore** or **Keep this version**.
- **A file a program has open for writing is left as it is.** While a program has a file open
  to write into it (a database, a log, a disk image, an editor that saves into the file it
  opened), a newer version from the Drive is not put in its place, and a removal on the Drive
  does not take it, or a folder that holds it, to the Trash. The program would go on writing
  into the version taken away, and nothing it saved from then on would reach the Drive. (On
  Windows, where Proton's sync engine comes from, a file in use cannot be replaced at all; on
  Linux nothing stops it, so DA Drive asks the system before each one.) Meanwhile the folder
  says "Not all synced" and names the file. A few seconds after the program closes it, the
  Drive's change comes; if the program saved something in the meantime, both versions are
  kept, as with any two edits made at once. A file a program keeps open for as long as it
  runs waits as long.
- **Many removals or replacements are held.** When more files would be removed or replaced
  than the limit in Settings, in either direction, the rest are held, and the app asks you
  before passing them on. Files inside a removed folder count. This is what stops a server
  replaying old versions of everything, or a program here scrambling your files, from going
  through unasked. Each sync folder is counted, and answered, on its own. **Go ahead** lets
  through what the app showed you, no more (if what is held changed while the question was
  open, nothing goes, and you are asked again about what is held now); counting then starts again, so whatever follows is
  asked about again once it passes the limit. Removals held before a pause or a restart that
  sync has not got round to asking for again are not shown yet, so your answer is not for
  them: they stay held, and are asked about as they come up. **Keep them** leaves them where they are and
  stops asking: the folder's card then says how many you kept, which are not synced until you
  put them back on the other side, or choose **Ask me again**. If you put the files back
  instead (from the Trash, say), the question goes away by itself within about a quarter of an
  hour.
- **A missing folder is not a delete.** A folder inside a sync folder that is found missing,
  rather than seen being deleted, is never removed from your Drive without asking, however
  small. **Keep it on the Drive** answers no, in the same way as **Keep them**.
- **Only the folder that was set up is synced.** A sync folder is known by its own ID and by the
  file system it is on, so another disk mounted in its place (or the same disk reformatted, or
  a btrfs snapshot rolled back to) is not taken for it, at a start or while it syncs: nothing
  is written into it or taken from it, the folder says "Missing" within seconds, and nothing
  is synced until the right one is back. A btrfs snapshot of the folder put back in its place
  is told apart: see the next point.
- **A snapshot brought back over a sync folder** (snapper rollback, a Timeshift restore of a
  btrfs subvolume, a subvolume swapped for a snapshot of itself) is told for an earlier copy of
  the folder, not a stranger: it has the folder's own ID, and files in it are the synced ones
  as their content was recorded (ID, size and time to the tick). It says "Missing", nothing
  is synced, and its card asks what is to be done:
  - **Bring this folder up to date from the Drive.** The folder is compared with the Drive as a
    folder added again is (by content). What here is not the same as on the Drive, or is not on
    the Drive at all, goes to the Trash, and the Drive's files come down. Nothing changes on the
    Drive. If that is more files than the limit on removals, the card asks again with the number
    ("Go ahead"). An encrypted folder's files cannot be compared without fetching them all:
    all of them go to the Trash and come down again. Each item is moved only if the copy at
    the folder's path is still the one that was compared (by its filesystem, not only its file
    IDs, which a snapshot shares with what it was made from): another put in its place
    meanwhile stops it, and nothing more is moved. A folder here that is not on the Drive and
    holds something sync leaves out (a link, another disk, a name that is not valid text)
    stops it before anything is moved, and the card names that folder: move that out of it,
    then choose again. Pausing the folder or removing it stops it too, and is said done only
    once nothing more goes to the Trash; resumed, the card asks again.
  - **Put the Drive back as this folder is.** What differs here goes up as new versions, files
    that came back go up again, and what was made since goes to Proton's trash, held above the
    limit as any removals are. A file changed on the Drive since you last synced, and older here,
    is a conflict, kept twice.
  - **Keep both**, as when a folder is added again: what is the same is taken for one file, and
    every file that differs is kept twice, on both sides ("Name clash"). Not for an encrypted
    folder.
  For an [archive](#archive) only **Put the Drive back as this folder is** is taken: DA Drive
  never changes an archive's folder on this computer, and the archive's next **Update** makes
  it as the folder is anyway.
  A snapshot *restored into* the folder (`rsync`, snapper undochange, a file manager's copy)
  is still taken as your edits: the older versions go up as new ones, and files made since go
  to Proton's trash, held above the limit. Nothing is lost (Proton keeps versions and its trash).
- **Conflicts keep both versions.**
- **Items DA Drive cannot trust are held, not deleted.** See [Held items](#held-items).
- **What is held stays held.** Removals waiting for your answer, damaged files and held Drive
  items are kept on disk, so a restart, a crash or a change of settings lets none of them
  through. Changing the limits in Settings does not release what is already held: only your
  answer does. A held removal is dropped only once sync has run for a day without asking for it
  any more (you put the files back); time the computer is off, asleep or offline, or the folder
  paused, or you signed out, does not count towards that day, and nor does time another sync
  folder is missing (nothing is removed from the Drive then, but sync goes on asking). Should that record itself be unreadable, it is set aside and every removal waits
  for you until you answer, as what was held before cannot be known. The same is done when
  DA Drive stopped last time with a change to that record not yet saved (it could not be
  written, as on a full disk, and then a crash or a power cut): a mark beside the record says
  so until it is saved. Signing out keeps it
  with the sync folders, and forgets it if you have them taken off the list too.

### Ransomware and other harmful programs

Ransomware scrambles your files, or replaces them with scrambled copies and deletes the
originals, and asks for money to undo it. A sync folder carries that to your Drive like any
other change, and from there to your other computers. This is what stands in its way, what
does not, and what to do.

**What DA Drive does.**

- **Many files at once are held.** More than 100 files removed or replaced within ten
  minutes in a sync folder, or 1,000 within a day (the limits as they are set at first), and
  the rest wait for your answer (see
  **Many removals or replacements are held**, above). That holds on the computer that is hit,
  as its changes go up, and again on each of your other computers, as they come down, each by
  its own settings.
- **What does go through is not destroyed.** A file replaced on the Drive keeps its earlier
  versions there, for as long as Proton keeps them; a file removed goes to your Drive's
  trash. On your other computers, what sync replaces or removes goes to the desktop Trash.
- **Nothing is deleted for good through DA Drive until it has been in the Drive's trash for
  three days**, whichever program asks: see **The trash** under
  [the Drive page](#the-drive-page). Nor does sync ever delete anything for good. A request
  that is refused is said on the desktop, with how many items were kept and why: if you did
  not ask, a program on this computer did, and that is the moment to look at what is in the
  trash and at what is running.
- **An encrypted folder's header stays on the Drive.** Without it your code opens nothing.
  DA Drive refuses to remove it, puts it back whenever it is gone, and does not delete its
  last copy for good (see **The key** under [Encrypted folders](#encrypted-folders)).
- **A whole folder can be copied as it was at a moment you choose**, onto a disk of yours,
  from any computer signed in to your account: see
  [A copy of a folder as it was, without the Drive history](#a-copy-of-a-folder-as-it-was-without-the-drive-history).
  With the [Drive history](#the-drive-history) on, it can also be put back in place.
- **A file from the Drive is never made executable** here, so a harmful program does not
  arrive ready to run through sync.

**What it cannot do.**

- **A program running as you can do what you can.** It can read what the keyring keeps for
  you, and with that use your session with Proton directly, without DA Drive: empty the
  Drive's trash at once, or delete anything. It can also change DA Drive's own settings and
  files, or put another program in its place. The three days, and the refusals above, hold
  for what is asked of DA Drive as you installed it. They do not hold against a program
  that goes round it, and no sync client can make them. Only a backup that the computer
  cannot change protects against that.
- **A slow attack stays under the limit.** A hundred files every ten minutes, up to a
  thousand a day, in each sync folder, go through unasked. Their earlier versions and the
  trash are then what you have.
- **Proton keeps only so many versions, for so long**, by your plan. The calendar under
  **Put back as it was…** says how many and how long for your account. Damage found later
  than that cannot be undone from the Drive. A file written over many times loses its oldest
  versions sooner: the sync engine leaves up to eight minutes between two versions of one
  file, which slows that down and does not stop it.
- **A second computer is not a backup.** It receives the damage, held above the limit, with
  what was replaced in its Trash.
- **Without the Drive history, a folder cannot be put back in place.** What there is then is
  [a copy of it as it was](#a-copy-of-a-folder-as-it-was-without-the-drive-history), made on
  a disk of yours from Proton's versions and trash, which cannot know what was moved,
  renamed or deleted for good; and single files (**Versions…** on the Drive page, **Restore**
  in the trash). The history is off unless you turn it on, and is kept on the computer that
  records it: if that is the computer that was hit, do not count on it.

**Before anything happens.**

- Keep a backup that DA Drive and your computers cannot change: a disk you unplug, or a
  backup service that keeps versions and delays deletion by itself. Try restoring from it.
- Turn the Drive history on (Settings), on a computer other than the one you use most if you
  have one.
- Keep your DA Drive code and the recovery sheet away from your computers, and save the sheet
  again after each new encrypted folder.
- Leave **Many removals at once** at its default, or lower. When DA Drive asks about removals
  you did not make, do not answer **Go ahead**.

**If it happens.**

1. Take the computer that was hit off the network. On your other computers, pause the sync
   folders (Folders page), and answer **Keep them** to anything DA Drive asks about. Answer
   **Go ahead** nowhere.
2. Empty nothing: not the Drive's trash, and not the desktop Trash on any computer.
3. From a computer or phone that was not hit, change your Proton password and end every other
   session in Proton's account settings. That ends a session the program may have taken.
4. Get the files back from a computer that was not hit. Without the Drive history, and from
   any computer: [a copy of each folder as it was](#a-copy-of-a-folder-as-it-was-without-the-drive-history),
   made from Proton's own versions and trash onto a disk of yours, with nothing on the Drive
   changed. With the Drive history:
   [a copy from the history](#a-copy-of-a-folder-as-it-was-in-another-folder), which also
   knows what was moved or renamed, or
   [put the folder back as it was](#putting-a-folder-back-as-it-was) once you have looked at
   a copy. Single files: **Versions…** on the Drive page, **Restore** in the trash, and the
   desktop Trash of your other computers. Do it soon: the versions are kept only as long as
   your plan says.
5. Check what you got back before anything syncs again. Set the computer that was hit up
   afresh before DA Drive runs on it again.

### Time zones and clocks

Syncing does not depend on any time zone, so moving between zones, a change for daylight
saving, or a device elsewhere in the world changes nothing:

- Every time DA Drive keeps or compares is in UTC, and so are the file times of ext4 and btrfs
  (the only file systems it syncs). The local time is used only to show times, and to name a
  conflict copy.
- Signatures, yours and other devices', are dated by Proton's servers' clock, as Proton's own
  apps date them: neither a device's zone nor its own clock comes into it.
- A file's time, as the app that uploaded it wrote it, is read as the instant it names, with
  or without an offset ("+05:30"), and given to the file here as that instant.

What does matter is this computer's clock itself. If it is more than ten minutes from Proton's,
nothing is synced until it is right again (see [What no client can fix](#what-no-client-can-fix)), and
syncing then starts by itself; a clock set automatically never gets there. An app on another
device that dates signatures by its own clock, unlike Proton's, and has it more than an hour
slow, makes its changes look older than what came before them: they are held, shown, and not
lost, and the next change from a device with the right time goes through.

### The Drive history

Proton keeps old versions of each file, but not of the Drive as a whole: after a mistake or
an attack that touched many files, there is no "put everything back as it was on Monday".
The Drive history (called the change journal before) gives you that for your sync folders. It
is not the same as change records on the Account page, which check each change as it comes,
across your computers. When it is on, it records which version of each item was where, from
moment to moment, for 90 days (adjustable). The record holds the names of your files and
folders and when they changed, which is private in itself, so it is encrypted, stays on your
computer and is off unless you turn it on. History older than the period kept is dropped once
a day. If the journal cannot be opened (its key or files damaged), it stops recording and the
app says so; nothing else is affected, and wiping it in Settings starts it afresh.

When you turn it on, it reads each sync folder on the Drive through once, so that it knows
every folder whole from then on; a folder added later is known whole from its first sync.

#### Putting a folder back as it was

On the Folders page, **Put back as it was…** on a sync folder's card (shown while the Drive
history is on). Choose the day and time (the calendar starts at the day the history begins, and
says how long Proton keeps old versions for your account, and how many of one file; a moment
longer ago than that is warned of at once), and **Look**: DA Drive works out what it would do and
says so, with examples, before anything is changed. **Put back** then does it; **Stop** stops it
part-way (what was done stays done; a file whose version was just being made on the Drive when
you stopped may still get it a moment later, and the history then knows it for the copy it
is). **Put back** reads the Drive and the history again first: if
it would now do anything the look did not show (a file synced up since you looked, or one that
comes back from the trash inside a folder brought back), it does nothing more and shows what it
would do now, for you to put back again.

- **A file with another version since** is given the version it had then, as a new version,
  made and signed now. The versions since stay in its history on the Drive, so this too can be
  undone, within Proton's limits: the version put back is one more, so for a file that already
  has as many old versions as Proton keeps, its oldest goes for good. (Not by making the old
  version current again, as Proton's web app does: DA Drive and your other computers would take
  that for a server rolling the file back, and hold it.) A file saved again from elsewhere while
  the folder is being put back is left as it is, and listed.
- **An item moved or renamed since** is moved and renamed back. An item that has its place now
  is renamed first, with "(put aside)" in its name.
- **An item trashed since** is brought back from Proton's trash, with what was in it.
- **A folder deleted for good** is made again, and what is still on the Drive of what was in it
  is moved back into it. A file deleted for good cannot be put back: it is listed.
- **Anything made since** goes to Proton's trash, from where you can bring it back.

Nothing else is deleted for good. Everything is done on the Drive, as the Drive page does it, and
your folder here follows as it follows any change on the Drive: files given their old version
are downloaded, what went to the trash is removed here (to the desktop Trash, and held for
your answer if there are many, as any large removal is). Put a folder back while it syncs: if
it is paused, what changed here meanwhile meets what was put back on the Drive as a conflict,
and both are kept. The versions put back go up in the same queue as everything else DA Drive
uploads: behind a large file that is syncing up they wait their turn, and one is given up
only when nothing has gone up to the Drive for five minutes, of it or of anything ahead of it.

What it acts on is only what the history knows:

- **What was made since** is told by the history having known the whole folder at that moment.
  Where it did not (it was turned on later, or DA Drive could not follow every change just
  before), it cannot tell an item made since from one that was there all along, unseen: such
  items are left as they are, and the look says so. So is anything the history never saw, and
  anything that was elsewhere on your Drive then and was moved into the folder since.
- **The last minute or so before the moment** may not be known yet. The history learns of a
  change from the Drive's change feed, usually within half a minute of it, and dates it then.
  To keep something you changed just before, choose a moment a minute or more after it.
- **Changes missed since then** (the history says when it could not follow every change) are
  said too: it may not know everything that changed.
- **A version Proton no longer keeps** cannot be put back. Proton keeps old versions for a
  number of days and up to a number of versions of each file, both set by your plan (and the
  days, on a paid plan, by your own setting in Proton's web app); DA Drive asks Proton for
  both. The look then says which files' version from then is gone, without asking for each
  file's versions: from the history, which knows how many newer versions each file has had, and
  when its version from then was replaced. A copy of that version put back by DA Drive before
  (by putting a folder back, or from the file's versions on the Drive page), if Proton still
  keeps it, is as good as the version itself. You choose whether those files get **the oldest
  version Proton still keeps** instead (each is listed with that version's date, as Proton
  gives it), or are left as they are. The choice is offered at every look that gives a file a
  version back, not only where a version is said to be gone: whether a version is still kept is
  known for sure only as it is put back. The history can have seen fewer versions of a file
  than were made (two saves close together look like one to it, and so do several made while
  this computer was off), a version can have been deleted on Proton's website, and Proton may
  not have said its limits. A file whose version turns out to be gone only while putting back
  is treated as you chose. Which version is the oldest goes by what it holds, not by its date:
  a copy DA Drive put back before holds what the older version it was made from held, and
  counts as that old (it is listed as a copy, with the day it was put back). A file that
  already has that, or an older one from an earlier put-back, is left as it is (of one that has
  an older one, the look says so ahead where the history can tell): putting the folder back
  again, also after the file was saved in between, does not move it on to a later version. (One
  thing DA Drive cannot tell: a version deleted by hand on Proton's website from among a file's
  versions looks to it like one Proton dropped, and a copy put back from it is then taken to be
  older than it is.) If Proton gives no date for some of a file's versions, which is oldest
  cannot be told, and the file is left as it is; so is a file whose current version Proton's
  list of its versions does not show. A list that is not whole (more than 500 versions, or an
  entry DA Drive cannot read) is not taken as proof either: if the version from then is not in
  it, the file is left as it is and listed with that reason, and is not given another version.
  A file saved again and again does not use up its versions
  as fast as its saves: Proton's sync engine, which DA Drive runs as it is, spaces a file's new
  versions out, a little more each time it is saved soon after the last, up to eight minutes
  apart, so the saves in between go up together as one version.
- **A moment that would empty most of the folder** (more than half of what is in it now to
  the trash, as when a moment before the files were made is chosen) is said first, plainly,
  with how much the folder held then.
- Items held by DA Drive's checks, and the file that marks an encrypted folder, are never
  touched; with change records on, nor is a change none of your DA Drives recorded (one
  waiting for your answer on the Account page), nor the folders it is in.
- It puts back one sync folder at a time, and only sync folders: the history records what
  syncing sees.

#### The full list

When putting a folder back, or making a copy of it, has ended, the panel lists the files it
did not do as you asked, or did otherwise: given the oldest version Proton keeps, left as
they are, not put back, deleted for good, not in the copy, not fetched. It lists at most a
hundred lines, in a box of their own; where there are more, the last line says how many.
**Save the full list…** saves all of them as a CSV file, one item a row with its path, what
happened to it and why, with a first row that repeats what the panel said of the whole: open
it in a spreadsheet to sort or filter a large recovery. A cell that begins as a formula would
(with "=", "+", "-" or "@") gets an apostrophe in front, so that a spreadsheet shows it and does
not run it: a file's name is anyone's who can name a file in the folder.

- The list is kept until you press **OK** (or start a new look); it is not kept when DA Drive
  is started again.
- It is written as a new file, never over one that is there, and only once whole. A place that
  does not take it within twenty seconds (a share that has gone) is given up, and nothing is
  left under the name you chose. One exception: if the list already had its name when the
  place stopped answering, or the folder cannot be read to confirm it, the list is there, whole,
  and DA Drive says that it was saved but that the disk did not say it was written through
  (after a power cut it could be missing).
- The list saved is the one on show when you pressed the button. If another put-back or copy
  has ended by the time you have chosen a place (in a second window, or the same copy resumed),
  nothing is saved and DA Drive says so: press the button again for the list shown now.
- The list of an encrypted folder names its files in plain. It is not saved into a sync folder
  that is not encrypted, from where it would go up to the Drive as it is.

#### A copy of a folder as it was, in another folder

The same panel offers **Make a copy of it as it was, in another folder on this computer**
instead. **Choose folder…** picks where the copy goes, for example a USB stick or a folder
outside your sync folders. **Look** then says how many files and folders the copy would hold,
and how much they take, before anything is fetched. **Make the copy** fetches it into a new
folder there named after the sync folder and the moment, such as "Documents as it was on
1 Dec 2026 at 09.30" (with a dot rather than a colon in the time, which some disks do not
take). Nothing on the Drive or in the sync folder is changed: what was made since stays where
it is, and the copy can be made even of a folder whose Drive folder has been deleted. Use it to
get back what an attack or a mistake took without undoing what came after, or to look at an
old state before deciding to put the folder itself back.

- The copy holds what the Drive history knew was in the folder then, each file at the version
  it had. A file that has that version still is fetched as it is; for the others, the
  version from then is fetched from the file's old versions, or a copy of it that DA Drive put
  back since. Each is checked as any download is; an encrypted folder's files come out in
  plain, with their own names.
- **Files in Proton's trash** are copied too, whether they were deleted by themselves or with
  the folder they were in. Proton does not list the old versions of a file in its trash, but
  gives out the one asked for: such a file is copied at its version from then, and if Proton no
  longer keeps that version, it is listed as not in the copy (the oldest version kept cannot be
  told). A file **deleted from the Drive for good** has no versions left: it is listed as not in
  the copy.
- **A version Proton no longer keeps** is treated as when putting back: the look says which
  are likely gone, and you choose whether those files get the oldest version Proton still keeps
  or are left out of the copy. A file given its version from then keeps the date it had then;
  one given the oldest version kept is dated when it was fetched. A version that did not come,
  and that Proton's list of the file's versions cannot settle (the list is not whole), is
  neither left out as gone nor replaced: the file is listed as not fetched, and **Resume**
  asks for it again.
- **What cannot be copied** is listed: names this computer cannot hold, two items of one name
  in one folder, folders more than 100 deep, and a file whose version then the history did not
  see. Where the history did not know the whole folder at that moment, the copy holds what it
  knew of, and the look says so.
- **Where it can go:** a folder that is there, outside every sync folder (a copy inside one
  would be synced up as new files, and a copy of an encrypted folder would go up in plain) and
  outside DA Drive's own folders, and one without anything of the copy's name in it already.
  The place a folder with files on demand is shown at counts as a sync folder: what is written
  there goes up too. DA Drive checks the destination again when you start or resume. If another folder or disk
  has taken its place since the preview, choose the destination again. Each check has a
  ten-second limit.
- **While it is made**, the copy's folder has ".part" at the end of its name; it gets its own
  name once all of it has arrived. Nothing on this computer is written over. **Stop** gives
  control back within seconds, even when the folder is on a share that has stopped answering.
  What had arrived is kept, and **Resume** (or the same copy made again into the same folder)
  goes on from there. The result lists files given a substitute version, including ones kept
  from an earlier run. To change that choice, dismiss the stopped copy and preview it again.
  If you now choose to leave missing versions out, a substitute already downloaded goes to
  your desktop Trash.
- **A copy that is resumed reads the Drive history again**, which may know more by then. A
  file that had already arrived and that the history no longer has at that place goes to your
  desktop Trash only if the history knows that folder in full at that moment. Where it cannot
  tell (two items have that name by now, or it did not see the whole folder), the file stays
  in the copy. The result lists each such file, with which of the two happened.
- **Files go into the copy's own folder, wherever it is.** If the ".part" folder is moved or
  renamed while the copy is being made, the rest still arrives in it, nothing is written into
  another folder put at its old place, and the copy stops and says that the folder has moved.
  Move it back, then press **Resume**.
- **If you stop syncing the folder while its copy is being made**, the copy goes on: it changes
  nothing in the folder or on the Drive, and you may be taking the folder off the list just so
  that damage stops syncing. The Folders page then shows the copy by itself, at the top, under
  the folder's name, with **Stop** while it runs and its result and full list afterwards, until
  you press **OK**. A copy stopped after that cannot be resumed (there is no sync folder left to
  resume it for); what arrived stays in its ".part" folder. Putting a folder back *in place* is
  different: **Stop syncing…** stops it first, and the page shows what it had done by then. A
  look that was waiting for your word is simply taken away.
- **Made, but not confirmed by the disk.** Once the copy has its own name it is made, and
  there is nothing left to resume. If the disk then fails to say that it was written through
  (it does not answer in time, the folder cannot be read, or you press Stop just then), the
  result still says where the copy is and adds that after a power cut some of it could be
  missing.
- **Open the copy** opens it in the file manager once it is made. **Save the full list…** saves
  every file the copy left out, gave another version or could not fetch (see
  [The full list](#the-full-list)).

#### A copy of a folder as it was, without the Drive history

The copy above needs the Drive history, which is off unless you turned it on, and is kept on
the computer that recorded it. After an attack that is often the computer you can no longer
use. So the Drive page can make such a copy from what Proton itself keeps, **on any computer
signed in to your account**, one set up afterwards included: it needs no Drive history and no
sync folder.

On the Drive page, select a folder (or select nothing, for the folder you are in) and choose
**A copy as it was…**. Choose the day and time, and **Choose folder…** for where the copy
goes, for example a USB stick or a folder outside your sync folders. **Look** takes you to the
Folders page, where every put-back and copy is shown: it says how many files the copy would
hold and what it cannot, before anything is fetched. **Make the copy** fetches it into a new
folder named after the folder and the moment. It can be stopped and taken up again, and
**Save the full list…** saves every file it left out, with why. **Nothing on your Drive is
changed**, whatever the look finds.

How it works out what the folder held then, from what Proton says now:

- **A file that has not changed since** (its version was made by then) is copied as it is.
  It is fetched at the very version it had when you looked, so a file written over while the
  copy is made still comes as it was.
- **A file changed since** has its versions listed as its turn comes, and the newest one
  from before the moment is fetched. If Proton no longer keeps one (it keeps so many
  versions, for so long, by your plan: the panel says how many for your account), the file is
  left out and listed, with the date of the oldest version there is. Tick the box under the
  look to be given that oldest version instead; such files are listed too, as they may not be
  as they were.
- **A file made since** was not there then, and is not in the copy. This goes by when Proton
  says the file itself was made, never by its versions: a file whose older versions are gone
  is not taken for a new one.
- **A file moved to the trash since**, as it was by then, is copied from the trash.
- **What cannot be told is left out and listed, with what to do**, never guessed:
  - a folder that went to the trash since: what is in a folder in the trash cannot be listed
    while it is there. Restore the folder (**Open the trash**), then look again;
  - a file changed since and then moved to the trash: Proton lists no earlier versions of a
    file in its trash. Restore it, then look again;
  - a file for which Proton's list of versions is not whole, or gives no time for one of
    them: which version it had then cannot be told. Its versions are under **Versions…**;
  - an item that cannot be read or does not check out on this computer.
- An [encrypted folder](#encrypted-folders) is copied in plain, with its own names, on a
  computer that has its key: paste your DA Drive code first (Account page), or use **Open
  with its code…** for a folder with a code of its own.

What it cannot know, which a copy from the Drive history does:

- **What was moved or renamed since.** Such a file is copied where it is, and as it is named,
  now; one moved out of the folder you copy is not in the copy at all. Ransomware that renames
  every file leaves you the right content under the new names.
- **What was deleted from the Drive for good.** It is not there to be seen.
- **Exactly what was in each folder.** The times are Proton's word for when each item and
  version was made, not a record of the folder moment by moment.

Choose a moment well before the damage began, not the minute it started: a version that was
on its way up at that moment may count as made by then. A Proton Doc or Sheet has no content
here: the copy holds the line that stands for it, and its own history is in Proton's editor.
Look through a copy before you rely on it.

## Silent corruption

### Why

Most Linux systems use ext4, which keeps no checksums of file contents. A file can rot on
disk, from a bad sector, a failing drive, a bad cable or faulty memory, without its size or
modification time changing. Nothing notices: the sync engine looks for changes by events
and by size and time, never by content. The damaged copy stays, and the next time you edit
that file, the damage is uploaded over the good version on your Drive. (btrfs keeps checksums
and reports a rotted block as a read error, but nothing would tell you about that either.)

### What DA Drive does

- **It records what each synced file holds.** Whenever a file's whole content passes through
  DA Drive, on its way up to the Drive or down from it, DA Drive records its size, time,
  SHA-256 and SHA-1. Files synced before this record existed get one the first time they are
  checked. The record is kept by file ID, never by name, and is encrypted in DA Drive's vault.
- **It checks them again, slowly.** In the background, every file in every sync folder is read
  again every 30 days by default and compared with its record. In **Settings → Local damage
  check**, choose a full-check interval of 1–365 days and a shared limit of 10 or 40 MiB/s on
  mains power. The check starts 10 minutes after syncing starts, waits while a
  folder is busy syncing or the computer is on battery (a battery that is discharging, however
  the computer is charged), and picks up where it left off after a restart. It looks at what
  sync looks at: not through links, not into other disks or btrfs subvolumes, not at
  temporary files. When syncing starts or resumes, DA Drive also checks files whose
  system change time advanced while their size and write time stayed the same. The
  folder stays busy until this check finishes.
- **You can check a folder now.** Each folder's card on the Folders page says when it was last
  checked, and has **Check for damage now**. That reads every file of the folder at once, at
  full speed and on battery too (syncing still comes first), and the card counts the files read
  as it goes. What it finds is shown as below. The card shows the checked file count and last
  completed pass. **Delete checksum records…** in Settings starts a fresh baseline on this
  computer. Resolve any reported damage first. Until the folder has been compared with the
  Drive again, a file with no record is compared with its Drive copy when DA Drive next
  starts: one edited with its old size and time put back goes up, and one the Drive changed
  meanwhile is kept here with a notice rather than replaced, as DA Drive cannot tell that it
  holds no edit of its own. One whose Drive copy has no checksum (an old upload) is downloaded
  to be compared. One it cannot read then (its permissions, a bad block) is named on the
  folder's card as not synced until it can be, and then goes up, even if unchanged: the
  Drive keeps the version it replaces. One that cannot be compared just then (the Drive does
  not answer) is named too, and compared again every minute. And a synced file the damage
  check cannot read is named on the card until it can be read and checked.
- **It never takes a folder it cannot see properly as one whose files are gone.** If the sync
  folder is not in its place (an unplugged disk leaves an empty folder), it waits. A folder or
  file it cannot read is passed over, and records are kept: they are only dropped after a
  pass that looked at everything, and when most of a folder's files are gone at once, only
  after the next pass finds the same. A pass that fails is tried again later.
- **A file whose size and time are as recorded, but whose content is not, is reported.** So is
  a file the disk cannot read. The app shows a banner with two choices:
  - **Restore from Drive**: DA Drive downloads the Drive's copy, checks it against the
    record, puts a copy of the damaged file in the desktop Trash, and writes the good content
    back into the same file. The download shows with the other transfers and takes as long
    as it needs; it is given up only if it stops making progress for a minute, and then the
    file is left as it was. If the disk cannot read parts of the damaged file, the copy in the
    Trash has those parts blank and the rest as it was; if that copy cannot be written in full
    (a full disk), nothing is written over. If the file is saved into while it is being put
    right, it is left with what was saved, and stays held. A file with other names on the disk
    (hard links, as some backup tools make) is not written into, since that would change it
    under those names too: download the Drive's copy from the Drive page and put it in place
    yourself.
  - **Keep this version**: for the rare case where the change was yours (some tools put back
    a file's old time after changing it). The file is then synced as an ordinary edit.
- **Until you choose, the file is held.** If you edit it in the meantime, the edit is not
  uploaded over the Drive's good copy. That includes a save by an editor that writes a new
  file and renames it over the old one, as most do: the file saved in its place may carry the
  damage on, so it is held too, and the banner says it was saved over. Keep then uploads it as
  it is; Restore puts the Drive's copy back and moves it to the Trash. The hold survives a
  restart.

### Limits

- Damage that happened before a file was first recorded cannot be told from an edit.
- A file edited by a tool that restores the old modification time looks like damage. Choose
  Keep for it. Sync cannot see such an edit at all (it goes by size and time), so the check
  looks at a file about half a minute after it was last written to, if its size and time are
  still as recorded: the banner comes then, not at the next monthly pass. So it does for one
  changed while the folder was paused, or DA Drive was not running: when the folder starts
  syncing again, the check looks at each file whose change time (which every write moves, and
  no program can set) moved since it was last read. Encrypted containers
  (VeraCrypt, by default) are changed this way; better still, turn off "preserve modification
  timestamp of file containers" there, and they sync as ordinary edits.
- A file changed through a long-lived memory map (some databases and virtual machine disk
  images) can keep its size and time while its content changes, and look damaged. Choose Keep
  for it, and better, keep such files out of sync folders while they are in use: Restore would
  put back an older content under a program that has the file open. Writes through such a map
  made after the program closed the file are not noticed by Linux's change watching at all:
  the file is synced only at the next start.
- The Drive's own copies are checked each time they are downloaded, not on a schedule: checking
  them all again would mean downloading everything on the Drive.
- On upload, each encrypted block is decrypted in full and compared with what was read from
  the file before it is sent (Proton's SDK alone checks only the first 16 bytes, which proves
  the right key was used, not that the block is whole). A block that differs is encrypted
  again. It costs about a third as much again as encrypting.

## Assuming a compromised server

### What Proton's design already does

Proton Drive's design is sound. Every file has its own key; every block is encrypted with
authenticated encryption; keys, names, the list of a file's blocks and its details (size,
time, checksum) are signed by whoever made them. There is no deduplication. The connection
to Proton is TLS with Proton's certificate keys pinned in the app, so no one on the network
can read or change it. If Proton's servers behave as they should, none of what follows
matters.

### Where Proton's own clients fall short

DA Drive is built on Proton's own code: the sync engine of Proton's Windows app and Proton's
Drive SDK. Reading that code with a hostile server in mind showed that the checks are mostly
there, but their results are not acted on:

- Signature failures on folder keys, file keys, names and content keys are logged or recorded,
  and the item is used anyway.
- The keys used to check signatures come from the server. A key the server added to your
  own address, or one it hands out for any email, was accepted.
- The one check that did stop something, the signed list of a file's blocks, was caught and
  ignored by the Windows client, so a server could reorder or drop parts of a file.
- Whether an item is "anonymous" (uploaded through a public upload link, and so not signed
  by a person) was decided per field from emails the server sets.

The consequence: a compromised server could swap the key of an existing folder or file for
one it holds, and every file later put in that folder, or every later edit of that file, would
be encrypted to the server. It could plant files and folders that the client syncs as if you
had made them.

This is a gap in enforcement, not in the design, and Proton's code has notes showing it is
known ("TODO: pass the verification failure as result for marking nodes as suspicious").
Logging instead of refusing is partly a trade-off: refusing locks people out of their own old
data signed with keys they have since replaced, and Proton's early Drive did not sign
everything (names before 2021, folder hash keys before August 2021). DA Drive takes the strict
side, and will give you a way to accept such items one by one.

The Windows sync client and the C# SDK were examined in full. Proton's web app and the
JavaScript SDK it uses were compared afterwards. The JavaScript SDK computes the same checks
and leaves the decision to the app, like the C# one. The web app does more in the open: it
marks items that fail with an icon, and asks before downloading a file whose check failed.
But it still offers to download it anyway, it accepts unsigned old items based on a creation
date the server supplies, and for your own address it falls back to keys the server lists.

DA Drive also leaves out what the web app reports back: it sends Proton no counts of failed
checks (which would tell a tampering server that it had been noticed), no error reports
with item IDs, and no record of which files you open.

### What DA Drive does

**Only your own keys are trusted, and only ones that prove themselves.** An address key
counts only if it unlocks with your key password and carries a valid signature from your
user key. A key the server lists for your address that does not unlock is ignored, and can
neither stop your account loading nor become your primary key. Signatures that claim to be
yours are checked against these keys only, whatever capitals the email is written in. Nobody
else's keys are fetched or trusted: DA Drive does not share, so it never needs them.

**A signature that fails is a refusal.** When DA Drive reads an item from your Drive, the
share it belongs to, the item's key, its name, a folder's hash key, a file's content key and
its signed details must all verify. An item that is anonymous in some parts and signed in
others is refused too, so a server cannot blank one email to have part of an item checked
against a key it made. This holds on both of the paths Proton's code reads items by: the
sync engine's own, and the SDK's, which reads a folder or file again for every upload, new
version and download. So a server cannot show the checks one thing and the upload another.

<a id="held-items"></a>**Items that fail are held.** Refusing an item must not cost you data,
and must not stop everything else. A plain refusal would do both: the sync engine takes an
item missing from a listing as deleted, and one item it cannot read stops the listing of its
folder and the whole change feed. DA Drive changes Proton's engine so that such an item is
**held**: it stays exactly as it was, is not synced in either direction, is never taken as
deleted, and does not hold up anything else. The app tells you about it, and the Drive page
shows it as an unreadable item. A local copy you already had stays untouched. Held items are
read again every hour (and when you press **Read them again now** on the Account page), with
the account's keys listed afresh first: one held for a cause that has passed (a key made on
another device since, or a clock that was wrong) then passes every check, is synced as usual,
and leaves the list. One removed from the Drive leaves it too. A file held only because an
earlier version of it was made the current one, which you may have done yourself on the web,
can be taken as it is with **I put it back** (see [Versions of a file](#the-drive-page)).

**Using a held item anyway.** An item held only because signatures on it do not check out (an
old upload, signed with a key you no longer have or made before Proton signed everything) has
**Use it anyway…** on the Account page. Proton's own apps use such items with a warning; DA
Drive asks first, and you decide. It is taken exactly as it is when you say so: DA Drive keeps
a fingerprint of each part that failed (its key, name, content key, signed details and, for a
file, its current version's list of blocks), on this computer, and the item then syncs,
downloads and takes new versions like any other. If the server later changes any of those
parts without your keys, the item is held again, and you are asked again. Keep in mind what
it means: what you put into it afterwards (a new version of a file, or files in a folder) is
encrypted with its keys, and if the server made them, the server can read that. An item that
cannot be decrypted at all, a shared folder whose own key is not signed by its owner, and an
earlier name put back, cannot be used anyway: only a server makes those.

**Downloads are checked whole.** A file whose block list is unsigned, signed by a key that is
not trusted, or does not match the blocks that arrived is refused, and nothing of it is left
in your sync folder. So is one that is not as its signed details say: each block as long as
its uploader made it, and the whole file as long, and with the same SHA-1. (The block list's
signature covers a picture's thumbnails and then its blocks, in one run, so without this a
server could list a thumbnail as the first block and have it put in front of the file.) A
version whose signed details are missing (a very old upload, or a server that leaves them
out) has nothing signed to say how long each block was: it must then be laid out as Proton's
apps write it, each block but the last 4 MiB, at most a thumbnail and a preview, each fetched
and found to be one, and none on a file with no content, or it is refused. (Before
1.3.0-beta.1 that held only on a computer that had seen the file's details before: on a new
one, a server could pass a thumbnail off as a block, or a small file's only block as a
thumbnail.) The whole file is compared with the SHA-1 its uploader signed whenever there is
one, whatever the server says of having checked it. This holds for downloads by sync,
downloads from the Drive page, downloads of earlier versions, photos, files shared with you
and videos played from the Drive.

**Streaming video** checks the signed manifest and the size and hash of each block
it reads. A complete sequential pass also checks the signed whole-file SHA-1.
After a seek, DA Drive cannot check a checksum covering parts it never received.
If a later block fails a check, the player may already have shown earlier verified
blocks. DA Drive stops the stream and leaves the file on the Drive.

**The network is fixed.** Every request goes over HTTPS to `proton.me` or a subdomain of it,
whatever address the server hands out for file blocks. Anything else is refused before it is
sent. Certificates must pass the ordinary checks *and* carry one of Proton's pinned keys.

**Every protection has an attack test.** DA Drive's tests include a stand-in Drive server
that can misbehave: it swaps keys, plants items, rearranges file blocks, adds keys to your
address, strips signatures. Each attack below is a test that fails without DA Drive's change
and passes with it. Before the fixes, those tests showed the server reading a file put into a
folder whose key it had swapped; now nothing goes into that folder.

### Change records

Every check above rests on one thing the server must not have: your password, which unlocks
your keys. A server that captures it (at a sign-in on the web, in a phone app, in any Proton
app whose code it changes) can sign anything as you, and every signature check then passes.
Change records add a second key the server never sees.

**What they are.** Each of your computers running DA Drive records the changes it makes on
your Drive: a file or folder made, a new version of a file (with the SHA-256 of the content it
uploaded), a rename or move, a removal. The records are locked with a code that only your
computers know, and kept on your Drive, where your other computers read them. A change in a
sync folder that none of your DA Drives recorded (made on the web, on your phone, in another
app, or by the server itself) is **held**: the copy on this computer stays as it was, nothing
is downloaded or removed because of it, and it is listed on the Account page for you to look
at. A file a DA Drive recorded must also download with the content that DA Drive recorded for
that version, or it is refused. Proton's apps ignore the records: nothing changes for them.

**Your DA Drive code comes first.** On the Account page, **DA Drive code**, **Create a code**
on one computer. DA Drive makes a code of 32 letters and digits (160 random bits, so it
cannot be guessed from anything the server holds) and shows it, with a **Copy** button. Keep it somewhere safe, such as a password manager. On each of your other
computers, choose **Enter a generated code**. **Show the code** shows it again
on any computer that has it. The code is kept in the keyring-protected vault and is never
sent anywhere.
- The card shows a **check** of four letters and digits. It is the same on every computer
  that has the same code, and says nothing of the code itself: if two computers show
  different checks, one of them has a mistyped code.
- **A passphrase of your own.** On the first computer choose **Choose a passphrase** and type
  it twice; on the others choose **Enter your passphrase**. Use at least 16 characters, in any
  script, on one line (no line breaks or tabs, and no space at either end), and at most 1,024
  bytes. The local strength indicator estimates the guessing work in bits. DA Drive requires 70
  bits when you choose it, and recommends 160. A passphrase chosen before is taken as it is on
  the other computers, and opens what is locked with it; if it is below the minimum, it makes
  no new encrypted folder and starts no change records there. Accented letters may be typed
  either way (composed or with combining marks): they give the same keys.
  Add unrelated words or use a password manager to generate random characters. Spaces and case
  matter. The estimate knows English words best: a well-known phrase in another language can
  score more bits than it is worth, so do not use one. Change records are locked with a key
  stretched from the passphrase and your Proton account together, so the same passphrase on
  another account gives another key. The recovery sheet records which type of code you used.
  Computers opening a passphrase folder need DA Drive 1.0.0-beta.1 or later.
- **Forget it on this computer** removes the code from that computer only, and is refused
  while change records are on there. Signing out forgets it too.
- A code that was made by turning change records on, in a version of DA Drive before the
  code had its own card, is taken over as it is.

**Turning them on.** On the Account page, **Change records**, **Turn on**, on the first of
your computers to keep them. On each of the others, **Join another computer's records**.
Joining never starts afresh: if the records on the Drive do not open with this computer's
code, or there are none, it says so and changes nothing. That is why the two are separate
buttons: a server that hid the records could otherwise get a computer to start over and take
whatever is on the Drive as found.

When records are turned on, joined, or a sync folder is added, DA Drive reads everything in
that sync folder on the Drive and takes it as found: from then on, changes are checked. Until
it has read a folder through, **that folder is not synced**, in either direction: what the
Drive showed it meanwhile would otherwise go through unchecked, for as long as the reading
takes. Each folder starts syncing as soon as it has been read, whatever becomes of the others.
If the Drive cannot be read through, DA Drive keeps trying, a little later each time, and the
Account page says so, with **Sync now, unchecked until then**: the folders that wait are then
synced as with records off, and checked from the moment each has been read. That choice lasts
until DA Drive is restarted.

**Signing out** forgets the code with every other secret. What the records hold stays, with
the sync folders that stay set up (locked in the vault, as the folders' own records are), and
the folders are **not synced again until you paste the code again**: the records then go on
where they were, and a change made on the Drive while you were signed out is held like any
other, not passed through. If you no longer want them, **Sync without change records** on the
Account page turns them off here and syncs the folders. A different code does not take them
up (they are of record files it does not open): they are forgotten, and the folders wait until
you turn records on or join them with that code. The same holds when this computer no longer
has the code for any other reason, or cannot read what it kept of the records. Signing out with
"Also take my sync folders off this computer's list" ticked forgets the records too.

**What is held, and accepting.** The Account page lists each held change: the item's name,
the sync folder, and what changed (new, a new or earlier version, renamed or moved, removed,
or content that differs from what was recorded). The window shows a notice while any are
held. A change is shown after two minutes: one of your other computers may simply not have
written its records yet, and a change it recorded meanwhile goes through without being shown.
**Accept** syncs the change here and records it, so your other computers take it without
asking; a new version is recorded with the content this computer downloads. An answer counts
only for the change as it is listed: if the item changes again before you answer, your answer
is refused and the new change is listed in its place. **Accept all** accepts the changes
listed, no others. Look at a change before you accept it, on the Drive page or on the web.
The name shown is the one on the Drive, which a server that has your password can choose too.

If the Drive cannot say which Computer holds a file you accepted, its folder stays **Syncing**
and DA Drive tries again every five minutes. If the Drive answers but the change repeatedly
fails to reach the folder, the folder shows a warning. Choose **Compare with the Drive** to
check the folder again. A completed comparison covers the changes waiting when you started it.
For changes accepted in an older version, DA Drive may still need to find which folder holds
the item. If the warning remains, compare the other folders showing it too.

**Where they are kept.** In a folder called `DA Drive records` at the top of your Drive, two
files per computer: all of its records, and the changes since. Each is compressed and locked
with AES-256-GCM, under a key derived from the code (HKDF-SHA-256); the computer, its place in
its sequence and the code's group are bound into the lock. So a record file cannot be altered,
put under another computer's name, or replaced by an older one of its own without DA Drive
noticing: such a file is not used, the Account page says so (and goes on saying so until that
very file reads right again), and the changes it would have covered stay held. The server sees
only that the files change when your computers make changes, and their length, which is
padded so that it says roughly how much is recorded and nothing of the names. (A version of
DA Drive from before the padding does not read these files: update all your computers
together.) Do not delete the folder. If it
goes, each computer makes it again, or finds the one another made, and writes all its records
to it; the Account page says the folder was removed, and until every computer has written
again, the others hold its changes.

**Turning them off** on a computer passes on what that computer holds, as it is. What it
recorded stays on the Drive for the others, and the code stays on the computer. To start over
with a new code (if a computer with the code is lost, say), turn records off on every
computer and forget the code on each, then create a new code on one, paste it on the rest,
turn records on on the one and join on the rest.

**What they cannot do.**
- **Changes from your phone or the web need accepting.** Every one, on one computer.
- **Withholding.** The server can stop passing on a computer's records or changes. Nothing
  false gets through, but a computer may not learn of newer changes.
- **A computer that is itself compromised** holds the code and can vouch for anything.
- **The starting point is trusted as found.** What is on the Drive when you turn records on,
  join, or add a sync folder is not checked; only what changes after.
- **A removal is remembered for 90 days,** and for as long after that as any other computer's
  records still show the item. Once it is forgotten, the item is one no DA Drive knows of: put
  back on the Drive, it is held as new.
- **They add no privacy.** They are about changes, not secrecy.
- **Only sync folders.** The Drive page shows and downloads items as they are.
- They need a Proton account and the desktop keyring; they are not available with the Test
  Drive.

### Encrypted folders

**Written for someone deciding what to put in one.** Tried on one real Proton account, on one
computer: see "Before you rely on it" below for what that covered and what it did not.

**What they are.** Proton encrypts your files with keys it gives your account, and whoever
has your password (or serves the page you type it into) has those keys. An encrypted folder
adds a second layer with a key Proton never has: inside it, every name and every file's
content is encrypted on your computer with the folder's own key before Proton's encryption is
applied. On your computers running DA Drive the folder is an ordinary sync folder with plain
files; nothing has to be mounted or unlocked. On Proton's side, and in Proton's own apps,
there are only names like `kA3x0…` and files nobody can open.

| Proton, or whoever controls its servers | A plain sync folder | An encrypted folder |
|---|---|---|
| Reads content and names | Only with your password | **Never** |
| Learns file types | Yes | No |
| Sees how many items there are, how they nest, when they change | Yes | **Yes, still** |
| Sees each file's size and each name's length | Yes | **Yes, to the byte** |
| Sees which items in the folder share a name | Only with your password | Yes |
| Sees the folder's own name | Yes | Yes |
| Adds or changes a file | Held, unless it has your password | **Cannot, unless you let it in**: only what was made with the folder's key opens. What was not is never synced; it gets in only if you choose **Encrypt into this folder** for it (below) |
| Swaps two files, puts an old version back, removes one | Caught by [change records](#change-records) | Caught by change records only. Without change records turned on, nothing catches these |

Sizes, name lengths and the shape of the tree can together give away a well-known set of
files (a published archive, an album) without a name or a byte being read. Files on your own
computer stay plain: that is what full-disk encryption is for.

**The key.** Each encrypted folder has a random key of its own, kept on your Drive in a small
file in the folder (`.dadrive-encrypted`, the **header**), locked with your
[DA Drive code](#change-records). So opening a folder takes the code and the header.
- Each computer keeps the header and the key in its keyring-protected vault. If the header
  is removed from the Drive or replaced there, DA Drive puts its copy back and says so on the
  folder's card. It looks when the folder's sync starts, when the Drive reports a change to
  the header, and every few hours. If it cannot put the header back, the card says that
  too, and it keeps trying. A header that is gone is put back every time, however often it
  goes: none of your computers removes one, so there is nobody to give way to. If it goes
  again soon after, DA Drive leaves longer before each try (five minutes, then ten, up to
  six hours), and the card says how many times it has been. If the header keeps being
  *changed* after it is put back (three times since DA Drive started), DA Drive stops
  writing over the one that is there and says so: check that your other computers show the
  same four letters for the code.
- On a computer that has the folder's key, nothing asked of DA Drive takes the header away
  from its folder. Its file is not listed on the Drive page, and a request to move it to the
  trash, move it elsewhere or rename it is refused, whichever program sends it. A header
  that is in your Drive's trash (removed in Proton's web app) can be restored from there; it
  is deleted for good only once the folder has a header in place again, so the last copy on
  the Drive is never deleted through DA Drive. That holds whichever way the computer has the
  key: for a folder it syncs, for one you opened on the Drive page with your code, and for
  one opened with a code of its own. An item in the trash that cannot be read on this
  computer and was in such a folder is kept the same way, as it may be the header. To remove
  a whole encrypted folder, take it
  off the list of sync folders and move the folder itself to the trash: its header goes with
  it.
- If a computer loses a folder's key (but still has the code), it gets the key again from
  the header on the Drive when the folder's sync next starts, and only from that folder's
  own header: each computer writes down which encrypted folder a sync folder is when it is
  added.
- **Each encrypted folder has four check letters of its own**, shown on its card
  (`Check letters: K7QP`) and on the recovery sheet, the same on every computer that
  syncs the folder. A header says nothing of which Drive folder it belongs in, and your code
  opens all of your headers, so a server could put one of your folders' headers into
  another: nothing could be read that way, but a computer adding the folder would take the
  wrong key for it. Before a second computer adds an encrypted folder, DA Drive shows the
  letters it finds there: they should be the ones on that folder's card on the computer
  that made it. A header that is the header of another encrypted folder already synced on
  the computer is refused outright.
- On the Account page, **DA Drive code**, **Recovery sheet** shows the code and each folder's
  header as text. Keep it with the code in your password manager: with it, a download of the
  folder can be opened even if the Drive's copy of the header is gone. **Save it again after
  each new encrypted folder**: the sheet holds a folder's header only from when the folder is
  made, so a sheet saved before does not open it. DA Drive says so each time one is made.
- **If you lose the code and every computer that had it, the files in your encrypted folders
  are gone.** Proton cannot help. The same goes for losing the header together with every
  computer and every recovery sheet that had it.
- That is why DA Drive asks **Have you kept your DA Drive code?** before your first encrypted
  folder is made, each time you sign out while encrypted folders are set up or change records
  are on (the code is their key too), and when you switch this computer to another account
  whose code is kept here. It goes on only once you tick that the code (or the recovery sheet) is kept somewhere other
  than this computer. DA Drive cannot check that; it is your word.

**Making one.** Folders, **Add a folder**, choose the folder on this computer, then **A new
encrypted Drive folder** and give it a name. It is made at the top of your Drive; its own name is
not encrypted, so choose one that says nothing. What is in the
local folder goes up encrypted. Nothing is uploaded until the header has been written to the
Drive and read back.

**On your other computers.** Paste the code there (Account, DA Drive code), then Folders,
**Add a folder**, **An encrypted Drive folder from another computer**, and click it in the
list of the folders at the top of your Drive, where it is marked **Encrypted** (the folder
named beside "Sync with" is the one that is added; with none clicked there is nothing to go
on with). You say that it is encrypted; DA Drive does not work that out from what the Drive shows. If the folder
has no header, or your code does not open it, it is not added at all, and never as a plain
folder instead: a server that hid the header would otherwise get every new file unencrypted.
The local folder has to be empty, unless the encrypted folder holds nothing yet: an encrypted
folder is never added with files on both sides (see the limits of
[seeding](#sync-folders)).

When adding an existing encrypted folder whose header is missing from the Drive, paste the
header from that folder’s recovery sheet into the add screen. DA Drive checks it against your
code, restores the header when you start sync, and refuses a different header already on the Drive.

**The rules.**
- **Only at the top of your Drive, and a sync folder of its own.** Never inside another
  folder, and never inside another sync folder. A computer that syncs the whole Drive as one
  sync folder cannot also have an encrypted folder.
- **Found inside a plain sync folder** (as on a computer that syncs the whole Drive), an
  encrypted folder is not synced through it at all: nothing in it is downloaded, nothing goes
  into it, and it is not removed or moved. That folder's card says so. A file called
  `.dadrive-encrypted` is never uploaded from a plain sync folder (except back into a folder
  you told DA Drive to forget, below).
  **Forget it…** on the plain folder’s card shows which folder was found and asks for confirmation.
  Confirming syncs that folder as ordinary Drive files, including future uploads. This is for
  an encrypted folder that is not yours: one that opens with your own DA Drive code is refused
  (move it back to the top of your Drive instead). What is released is the folder and the
  folders in it at that moment, and folders this computer makes in them later. A folder that
  comes into it afterwards from elsewhere is looked at as anywhere else: if it is an encrypted
  folder, or a header turns up in one of the released folders, it is held again.
  A plain sync folder knows an encrypted folder by its header file. A server that hides the
  header from the first time the folder is seen has it synced as a plain one there: scrambled
  names and content come down as files, and what you put into it goes up unencrypted. Where
  the computer has an encrypted folder's key (it syncs that folder, or has opened it on the
  Drive page since DA Drive started), that folder's items are also known by their names,
  which only its key opens: a folder or file under such a name is not synced through a plain
  sync folder wherever it turns up, and a Drive folder holding such items is not added as a
  plain one, header or none. A computer with no key of the folder (one that syncs your whole
  Drive, say) has only the header to go by.
- **Moved away from the top** (on the web, or by the server), it is not synced until it is
  moved back; nothing on your computer is removed. It is still an encrypted folder where it
  is: what the Drive page puts into it is encrypted.
- **No converting in place.** Encrypting a plain Drive folder where it is would leave its
  plain versions in Proton's version history and trash. To protect files already on your
  Drive: make a new encrypted folder, move the files into it on your computer, then delete
  the old Drive folder and empty Proton's trash (in Proton's web app to have it done at
  once: DA Drive deletes for good only what has been in the trash for three days). Even
  then, Proton's own backups are out of anyone's reach.
- **No changing the code.** A new code would only lock the folder's key again, while the old
  header stays in Proton's version history. For a new code, the files go up again under it:
  see **If your code gets out**, below.
- **Modification times are not hidden.**
- **Never added over a copy of its files.** On another computer, an encrypted folder goes into
  an empty local folder (or, while it holds nothing yet, over a folder of files that then go
  up). This follows from how its content is encrypted: every upload of every file gets a new
  random salt, and with it a key of its own. So Proton cannot tell two files with the same
  content from two that differ, nor a file put back as it was, nor which part of a file an
  edit changed; and a file changed on the Drive does not open. The price is that nothing
  about a file on your computer says, without the Drive's copy, that it is the one on the
  Drive. Checking a copy would mean fetching part of every file first (Proton hands out at
  least a block of up to 4 MiB), which is slow and easily cut short on a poor line. That was
  built once and taken out again: not worth its complexity and risk.
  Some other services choose the other way. Seafile's encrypted libraries, for example,
  encrypt every file of a library with the same key and IV, so the same content always
  encrypts the same way and a copy can be checked without a download. By Seafile's own
  manual, its server can then see which files and parts of files are the same and which
  byte ranges an edit altered; file and folder names are not encrypted; and a change made
  to a file on the server goes unnoticed. DA Drive keeps the stronger encryption and asks
  for one empty side instead.

**What is not yours in it.** Anything in the folder that was not made by a DA Drive with the
folder's key (uploaded or renamed on the web or a phone, or put there by the server) is never
synced. The folder's card says what it is: one item by its name, several by their number and
the name of one. **Show it on the Drive page** opens the Drive page at the folder it is in,
with the item selected. There it is listed as it is on your Drive, marked **Not encrypted,
not synced**, and can be dealt with:
- **Encrypt into this folder…** takes it in, after asking: DA Drive reads it as it is on your
  Drive (checked as any download is), puts it in the same place encrypted under the same
  name, and only then moves the one that was not encrypted to your Drive's trash. From then on
  it is synced to every computer that syncs the folder, so do this only for something you put
  there yourself. A folder is taken in with everything in it. If the encrypted folder already
  has a folder of that name the two are put together, and nothing is written over: whatever
  has the name of something already there is left where it was, in plain, and you are told
  how many items that is. A file whose name is taken is not taken in at all: rename or remove
  one of the two first.
- **Download…** saves it as Proton has it, wherever you choose.
- **Move…** moves it, as it is, out of the encrypted folder to a folder that is not encrypted.
  Not a file called `.dadrive-encrypted`, nor a folder with one at its top: in a plain folder
  either would make a folder look like an encrypted one.
- **Move to trash** moves it to your Drive's trash. It was never synced, so nothing changes on
  your computers.

Taking something in is the one way anything not made with the folder's key gets into the
folder, so it is held to what you were asked about:
- What is taken in is the item under the name you were shown. If your Drive has it under
  another name by the time you say yes, nothing is taken in.
- A folder is counted on your Drive first, and the question says how many files and folders
  the yes is for. If it holds anything else by the time you answer, nothing is taken in. A
  folder with more than 2,000 items, or folders more than 32 deep, is not taken in at all:
  move it out instead.
- Every name taken in is a name whose encrypted form the server has then seen being made:
  it can recognise that name wherever it is used in the folder, then and later. That is true
  of any file whose name someone else chose; taking in a folder of many names gives away
  that many.

**One of your own names, with something else under it.** If an item has the name of one of
your files (a name DA Drive encrypted) but what your Drive holds under it is not what DA
Drive put there, it is marked **Changed on the Drive, not synced**, and the card says so by
its name. Your copies on your computers stay as they are. It can be downloaded as it is, to
look at, or moved to the trash. It is never taken into the folder or moved: with a Drive
that tells the truth there is no such item, and with one that does not, taking it in is how
something of the server's choosing would come to stand under your own file's name.

It cannot be renamed or have its versions shown here: it is not an item DA Drive made. Its
name is shown because Proton's own checks passed for it, as for any name DA Drive shows; an
item that fails those is held, without a name, as anywhere. A computer that does not have the
folder's code is shown none of this: everything in the folder is held there.
- Uploading there on the web makes a plain file in an encrypted folder. Encrypt it into the
  folder, or move it out.
- Renaming one of your items there makes it "not yours" until you give it its name back.
- Deleting one of your items there is a deletion, as in any folder: held if change records
  are on. Moving one into a folder made on the web is, for your computers, the same thing;
  encrypting that folder into the encrypted folder brings the item back among its own.

**The Drive page** works inside an encrypted folder as anywhere: it lists it in plain, and
what you upload, make, rename or move there is encrypted on the way. An item cannot be moved
into or out of an encrypted folder (download it and upload it instead), except one that was
never encrypted: see above. On a computer that
does not have the code, the folder's items show as held, and nothing can be put into it from
there. A folder that is not synced on that computer is marked as encrypted in the list all the
same: when the top of your Drive is listed, each folder there is asked whether it holds a
header (one small request each, which does not read the folder). If DA Drive cannot make out
for sure where a folder is on the Drive, it changes nothing in it and says so.

**A folder at the top that this computer cannot place.** An encrypted folder that is not set
up on a computer is known there only by its header, and a server that had your account's keys
could leave the header out of what it lists: the Drive page would then take the folder for a
plain one, and what you put into it, or a new name there, would go up with Proton's
encryption alone. So when you open a folder at the top of your Drive that this computer has
never been told about, has not made itself, does not sync, and in which no header shows, the
Drive page asks once: **Is it a plain folder, or one of your encrypted folders?** Until you
answer, nothing is put into it or renamed there from that computer. The answer is kept on that
computer (in its vault, out of the server's reach), so each folder is asked about once per
computer; folders you make on the Drive page, and plain sync folders, are known plain without
asking. A folder whose header was seen once stays known as encrypted: if its header is hidden
later, nothing is put into it from the Drive page until the header can be read again. Answers
are forgotten when you sign out.

**Signing out, and another account.** Signing out forgets the code and the folders' keys on
that computer; the code and each folder's header on the Drive open them again, so the
sign-out question asks first whether you have kept the code. A computer is
set up for one Proton account. If a session ends and the next sign-in turns out to be for
another account (your browser was signed in to another account of yours, most often), DA
Drive asks before anything else: **Which account is this computer for?** Until you answer,
nothing is synced and nothing is removed: not the sync folders, not the code, not the
folders' keys.
- **Sign in as the first account instead** signs you out again and keeps everything as it
  is. Sign out of the other account in your browser first, or use a private window.
- **Use this computer for the account signed in** switches the computer over, after saying
  what goes: the first account's sync folders are taken off the list (their files stay where
  they are), and its code and folder keys are removed from this computer, as at a sign-out.
  Have the code and the recovery sheet somewhere else before you do.

Which account a sign-in is for is something the server says, so DA Drive asks you and never
acts on it by itself.

**If your code gets out.** The code by itself opens nothing. It matters to someone who can
also get at what is on your Drive: Proton, or anyone who gets into your Proton account. Such
a reader, with the code, opens every encrypted folder made under it, and change records made
under it no longer vouch for anything. DA Drive has no button that swaps the code, because a
swap that leaves the files as they are on the Drive protects nothing: the key of each folder
would stay the same, with its old header still in Proton's version history. What does help is
to put the files up again under a new code and delete the old copies:

1. Let one computer finish syncing each encrypted folder, so that it holds everything. Its
   local folder is what goes up again. A backup of it first does no harm.
2. On every computer: take each encrypted folder off the list of sync folders (Folders page;
   the files stay where they are), turn change records off if they are on, then Account,
   **DA Drive code**, **Forget it on this computer**.
3. On the computer from step 1: **Create a code**, and keep the new code and its recovery
   sheet where you keep such things. Then **Add a folder**, the same local folder, **A new
   encrypted Drive folder**, under a name the old one does not have. Everything goes up again,
   under a new key that only the new code opens.
4. On each other computer: paste the new code, then **Add a folder**, a new, empty local
   folder, **An encrypted Drive folder from another computer**, and pick the new one.
   Everything comes down into it. (Its old local copy cannot be used for this: an encrypted
   folder is never added with files on both sides.) Once the new folder is in sync, delete
   the old local copy.
5. On the Drive page, move the old folder to the trash. To have it gone at once, delete it
   from the trash in Proton's web app: DA Drive deletes for good only what has been in the
   trash for three days (**Open the trash**, **Delete for good…**, from then on). Turn
   change records on again if you use them (on one computer, then join on the rest).

If there is room on your Drive for both, do step 5 last, as written: until the new folder is
up, the old one is your only copy on the Drive. If there is not, do it after step 2, and know
that your computers then hold the only copies until step 3 has finished.

What this cannot do: whatever was on Proton's servers under the old code may have been copied
before you deleted it, and Proton's own backups are out of anyone's reach. Someone who holds
both such a copy and the old code can read it for good. The steps protect everything you add
or change from then on, and they take the old copies out of your account.

**Getting your files back without DA Drive's sync.** Download the folder in Proton's web app
(it gives a zip), then:

    dadrive decrypt Private.zip ~/recovered

It asks for your code (not shown, and never taken on the command line) and writes the plain
files to a new folder. It needs no sign-in and no network. Leave the zip as it is: some names
in it are longer than a file system holds. If the download has no `.dadrive-encrypted` file,
add `--header` with the folder's header from your recovery sheet. Whatever in the download was
not made by DA Drive for the folder, or was changed, is left out and listed.
- **What "opened" means.** Every name and every content written is one DA Drive encrypted
  for the folder. The tool says after each run what it cannot tell: whether each content was
  the one under that name (the format does not tie the two, so whoever made the download
  could have swapped two files' contents), whether a file is its newest version, and whether
  anything is missing.
- **A file called `.dadrive-encrypted` put somewhere else in the download** does not stand in
  the way: every such file is tried with your code, and the folder's top is where its names
  open, not where a header file lies. The ones that are not the folder's are listed.
- **A download made to fill your disk** is stopped: one that lists more than a million items
  is not opened at all, and one whose files say they add up to more than the download itself
  takes (what DA Drive encrypted does not shrink when zipped) is written only as far as
  that. `--no-limits` is for a download that really is yours and that large.
[`tools/dadrive-decrypt.py`](tools/dadrive-decrypt.py) does the same with Python and its
`cryptography` package. Passphrase folders need Argon2id from that package or the system’s
`libargon2` on an older distribution, and
[the format](docs/encrypted-folders-format.md) is written down in full.

**How it is encrypted.** Standard constructions only, so that another app can read it with an
existing library: content with the streaming encryption of Google's Tink (AES-256-GCM in
segments of 1 MiB, a fresh key for every version of every file), names with AES-SIV, keys
derived from the folder key with HKDF-SHA-256. A chosen passphrase uses Argon2id to unlock the folder key. DA Drive's own code for these gives, byte for byte, what Tink
gives, and passes RFC 5297's and Project Wycheproof's test vectors for AES-SIV.

**Before you rely on it.** The automatic tests never reach Proton: they run against a stand-in
for its servers. On 2 December 2026 encrypted folders were also run on one real (free)
account, from one computer:
- **What that covered.** Proton took everything: names of 255 bytes (ASCII, Japanese, emoji),
  odd names, empty files, files of 5, 30, 60 and 300 MB, and files that end exactly at an
  encryption segment's edge. Everything came back the same byte for byte, through the Drive
  page and by adding the folder again into an empty folder as a second computer would.
  Changes made on the computer and on the Drive page went both ways. The service was killed
  in the middle of an upload, and the folder's key deleted from the computer, and both
  recovered. Change records ran with it.
- **Later, two computers.** One computer uploaded an encrypted folder; a
  second computer, set up with the same DA Drive code, added the folder and received every
  file whole.
- **A zip from Proton's web app (8 December 2026).** A new encrypted folder of 25 files and
  an empty folder (files on either side of each encryption segment's edge, a 50 MB file,
  names of 255 bytes, in Japanese, with emoji and punctuation, two differing only in case, a
  hidden file, folders eight deep) was downloaded as a zip in Proton's web app. In the zip,
  every name was unreadable and the header was there. Opened with `dadrive decrypt` and with
  `tools/dadrive-decrypt.py`, both gave every file and folder back byte for byte, names and
  all.
- **Three computers at once (8 December 2026).** Three computers (Linux Mint, Fedora and
  CachyOS, on DA Drive 1.0.0-rc.9) synced one encrypted folder, with change records on. Files
  made on one reached the other two byte for byte; edits, renames, moves and deletions went
  every way, deleted files into each computer's desktop Trash; the same file saved on two of
  them at once was kept twice, the second as an "Edit conflict" copy, on all three; a 300 MB
  upload whose service was killed half way arrived once and whole; 150 files removed on one
  were held before the Drive and again on the other two until confirmed on each; a file made
  while one computer kept no records was held on the other two until accepted; and an edit
  that kept the file's size and put its time back was held as possible damage, and put right
  with Restore from Drive. At the end the folder was the same on all three.
- **What it did not.** Nothing was put into the folder or taken from it on the web (items not
  made by DA Drive, the header removed, the folder moved). Those have run only against the
  stand-in.

So on your own account, try first, with files you have elsewhere:
1. Look at the folder in Proton's web app: only unreadable names, and a `.dadrive-encrypted`
   file.
2. Add the folder on a second computer and check that the files arrive whole.
3. Download the folder as a zip on the web and open it with `dadrive decrypt`.

## How far it goes

The yardstick is the study *End-to-End Encrypted Cloud Storage in the Wild: A Broken
Ecosystem* (Jonas Hofmann and Kien Tuong Truong, ETH Zurich, ACM CCS 2024,
<https://brokencloudstorage.info/paper.pdf>). Its Table 2 scores five providers against 13
kinds of attack by a malicious server. The best of them fails four. Columns 12 and 13 are
about what the server stores and no client can change; DA Drive aims to pass the other 11.

| # | Attack | Proton's Windows client | DA Drive now |
|---|---|---|---|
| 1 | Key material the server can swap | Fails | **Fixed**: a swapped share, folder or file key, or content key, is refused, and the item is held |
| 2 | Public keys the server can swap | Fails | **Fixed** for your own keys. Partly for the people you share with: the key Proton gives for an address is the server's word the first time (DA Drive has no key transparency yet); DA Drive keeps the keys it first saw, and a later change is not taken without your say (see [Others' keys](#others-keys)) |
| 3 | Downgrade to weaker encryption | Passes | Passes |
| 4 | Leaks through shared links | Not applicable: it makes no links | Not scored. DA Drive makes a link as Proton's own apps do: what opens the item is the part of the link after `#`, which is not sent to Proton, and whoever has the whole link can read the item (see **Sharing** under [The Drive page](#the-drive-page)) |
| 5 | Encryption without integrity | Passes | Passes: the encryption library refuses it |
| 6 | Blocks of a file reordered, dropped or swapped | Fails | **Fixed** |
| 7 | Files and names swapped, or rolled back to older versions | Partly | Partly: items cannot be moved between folders. A name or a version older than one DA Drive has seen for the item is held (an hour's allowance for clocks). What was seen is kept when the server ends the session, and forgotten when you sign out. Swapping two names for newer ones, or rolling back before DA Drive first saw an item, cannot be told apart from a real change; a local version replaced goes to the Trash all the same, and many at once are held |
| 8 | Metadata the server can change | Partly fails | **Fixed**: a changed author is refused; sizes, times and checksums are taken only from what you signed (unknown without it); the file type the server sets never renames a file, and its "checksum verified" flag is ignored |
| 9 | Files planted by the server | Fails | **Fixed**: held, not synced, and never moved or signed as yours |
| 10 | Folders planted by the server | Fails | **Fixed**: held, and nothing is uploaded into a planted folder |
| 11 | Plaintext leaks | Passes | Passes |
| 12 | Metadata visible to the server | Fails | Cannot be fixed by a client |
| 13 | Folder structure visible to the server | Fails | Cannot be fixed by a client |

"Proton's Windows client" means the sync client DA Drive is built on, as DA Drive found it at
Proton's version 3.1.0. The study did not look at Proton (its five providers are others):
this column is DA Drive's own reading of that code, by the study's 13 kinds of attack, not a
result of the study.

The table assumes the server does not have your password. A server that has it can sign as
you, and rows 1, 7, 9 and 10 then fall back to what DA Drive enforces on its own side. With
[change records](#change-records) on, a file or folder planted, swapped, renamed, moved,
rolled back or removed in a sync folder is held all the same, unless one of your DA Drives
recorded that change.

## What is not done yet

The hostile-server work is done in its planned phases: the quick fixes (downloads, the
network), the test server, trusted keys, held items, the checks on both paths that read
items, names and metadata, guards for what already passed, and accepting a held item (an
item held only because signatures on it do not check out can be used anyway, on your word:
see **Using a held item anyway** under [What DA Drive does](#what-da-drive-does)).

**Before running DA Drive against an older account:** items signed by keys that can no
longer be checked are held, and so are items from Proton Drive's early days that were never
signed (names before 2021, folder hash keys before August 2021). Run
[Check my Drive](#checking-your-drive) first to see what would be held; you can then use
each one anyway, or leave it held. A new account shows none, and neither did either of the
accounts DA Drive was tested on, once DA Drive accepted folders signed the way Proton's
older apps signed them.

[Folders with files on demand](#folders-with-files-on-demand) are new. Not planned: files on
demand for encrypted folders or folders shared with you; marks and menus in file managers other than
Nemo, Dolphin and Files, and a periodic check of every copy on the Drive (each file is checked
when it is synced or downloaded).

**A snapshot restored into a sync folder** in place (`rsync`, snapper undochange) cannot be
told from your own edits: the older versions go up as new ones, and files made since go to
Proton's trash, held above the limit. Only a snapshot brought back *over* the folder (a
subvolume rolled back or swapped) offers the choice described under Sync folders.

## What no client can fix

- **What Proton's servers see.** Proton stores your files encrypted, but it knows how many
  you have, their sizes, when they change, their file types, and how they are arranged in
  folders (columns 12 and 13). It sees your IP address and when DA Drive is active. A client
  could hide file types by sending a generic one, but that breaks icons and previews in
  Proton's own apps, and sizes and times would still show; DA Drive does not.
- **The sign-in page, wherever you sign in.** You sign in to DA Drive on a page Proton's
  servers send (see [Signing in](#signing-in)), and Proton's web apps (Drive, Mail, Calendar,
  Pass, your account) and any app whose code the server can change take the same password in
  code the server sends. A compromised server could take it there and work out your keys.
  The study leaves code served by the provider out of scope for the same reason. Only an
  [encrypted folder](#encrypted-folders) stays closed to it: its key never depends on your
  password. A server that has your password can also sign as you, so
  every signature check passes for whatever it sends, and your older files stay open to it
  after you change the password (a new password locks the same keys again). What still holds
  then is what DA Drive enforces on its own side: a file from the Drive is never made
  executable, removals and replacements over the limit are held, and what sync removes or
  replaces goes to the Trash.
- **Availability.** A server can refuse service, withhold files or delete what it stores. DA
  Drive makes sure that does not destroy your local copies without asking: removals and
  replacements over the limit are held, others go to the desktop Trash. Keep backups of what
  matters.
- **Name swaps within a folder** can be detected, not prevented, without a change to Proton's
  format.
- **The time signatures carry.** Proton's apps date and check signatures by Proton's servers'
  clock, and allow no difference, so DA Drive does too, to stay readable by them. Proton's own
  code takes that time as the server gives it; DA Drive never lets it move more than ten
  minutes from your computer's clock. When they differ by more, nothing is synced and nothing
  can be changed from the Drive page, as what was signed then would be dated wrong and come
  back held for good; the app says so, and syncing starts again by itself once the clocks agree.
  A server can shift signature times by ten minutes at most, and stop syncing by lying about
  the time, which it could do anyway. A signature dated ahead of the clock is not remembered as
  seen. Keep your computer's clock set automatically.
- **Your own computer.** DA Drive cannot protect files from someone who controls your
  computer or your user account. What it still does when a harmful program runs as you, and
  where that ends, is under
  [Ransomware and other harmful programs](#ransomware-and-other-harmful-programs).
- **DA Drive itself.** You are trusting this app. It is open source, its build is
  reproducible, and its changes to Proton's code are kept as separate, explained patches, so
  what it does can be checked.

When Proton changes its encryption model (it has announced one), DA Drive will adapt to it.
Keeping the patches small is what keeps that adaptation cheap.

**Until then, DA Drive watches for the change.** Proton has said that clients built on its
older Drive library "will not interoperate" once the new model is in use. DA Drive looks at
every answer from Proton for signs of it: an item whose key is in the new model's form, a
folder that holds items of both models, a field that names a newer crypto version, Proton's
answer that this app must be updated, and the headers in which Proton asks for a newer Drive
library. When it sees one, syncing stops on this computer, nothing here is changed, a
banner at the top of the window says to update DA Drive, and the desktop shows a notice (the
Drive page keeps working). This lasts across restarts until DA Drive is updated; the updated
build looks for itself. If you are sure it is a false alarm, **Sync anyway** on the banner
goes on with this build until the next update.

Proton's answer that this app must be updated outweighs the other signs. It has no **Sync
anyway** (nothing would go through), and it takes the place of another sign, even one you
chose to sync on past. Proton's library then sends nothing more until DA Drive is started
again, as Proton's own app does, so the Drive page says so at once instead of waiting. When
DA Drive starts and Proton takes its requests again (Proton refused it by mistake, or took
the refusal back), the refusal is let go of by itself; the sign it took the place of is held
again, and **Sync anyway** has to be chosen again for it. The signs are taken
from Proton's published code as of December 2026; what the change will really look like is
not known yet, so an item DA Drive cannot read may still show up first as a held item
(see [Held items](#held-items)): many of them at once are a reason to stop and update.

## Privacy

### What DA Drive sends

Only the requests the work needs, to Proton, over HTTPS:

- No telemetry, no crash reports, no analytics, no reports of failed pin checks, no feature
  flags. Proton's code has all of these; they are left out. The same goes for the build and
  the tests: Avalonia's build telemetry and Microsoft's test telemetry are not built in.
- The browser's sign-in page is opened through the desktop portal where
  there is one, so that its address, which carries a key, is not on a command line other
  users of the computer can read.
- Requests carry `x-pm-appversion: external-drive-dadrive@<version>-<channel>+<build>`
  (1.3.0-beta.1 sends `external-drive-dadrive@1.3.0-beta+1`, and stable releases use `-stable`), as Proton asks of
  third-party apps, and those made through Proton's Drive SDK also `x-pm-drive-sdk-version`
  (the SDK's own version). No operating system, time zone, computer or user name is sent.
- Besides the work itself, the one request that is always made is the Drive's change feed:
  every 90 seconds or so, one request for all the sync folders on the Drive, as in Proton's
  own app. Three more are made only while something is waiting: held Drive items are read
  again every hour; with change records on, the record files are read again every five
  minutes while a change is held; and Proton's time is asked for every minute while its clock
  and this computer's differ.
- With [change records](#change-records) on: this computer's record files, in the
  `DA Drive records` folder on your Drive. Besides Proton's own encryption they are locked
  with the code, which never leaves your computers; inside are this computer's name (as your
  other computers show it) and, for each change it made, the item's name and short hashes of
  its Drive IDs and content. They are read when the change feed shows another computer wrote
  its own, and, while a change is held, every five minutes as said above.

### What DA Drive keeps on your computer

- **The vault** (`~/.local/share/dadrive/vault`): the session, the key password, the account
  (its ID, name and Drive), the client ID Proton sees on uploads, when each Drive item was last
  seen signed, the record of your sync folders' content, the uploads being finished (for a
  kill or power cut at that moment, kept a week), the Drive history's key, your DA
  Drive code, the change records (what each of your computers recorded, and the changes held),
  and each encrypted folder's key with its header (an encrypted archive's too, unless you
  chose to forget its key: then only while it is going up), each in
  a file encrypted with AES-256-GCM. The key is in your desktop keyring. There is no fallback to
  anything readable, and none to memory: without the keyring, DA Drive does not sign in, and says so.
- **A restore under way** (`~/.local/share/dadrive/restore`): the Drive's copy of a file being
  put back, while it downloads; in a folder only your user account can open, and emptied when
  DA Drive starts.
- **What is held for your answer** (`~/.local/share/dadrive/safety.json`): removals waiting
  for you, damaged files and held Drive items, with the names of the folders and files
  concerned. Readable only by your user account and not encrypted, like the engine's database
  below, because it must work without the keyring too.
- **The sync engine's own database** for each sync folder
  (`~/.local/share/dadrive/engine`): the folder's tree, file names included, readable only by
  your user account. It is not encrypted, as the synced files themselves are not.
- **The Drive history**, if you turn it on: encrypted, on this computer only.
- **DA Drive's icon** (`~/.local/share/dadrive/dadrive.png`), written when you turn on starting
  at login, opening Proton Docs and Sheets, or the Nemo or Dolphin menu, which all show it by
  this file.
- **Settings** and the list of sync folders in `~/.config/dadrive`. If one of these files is
  damaged, it is set aside under a new name (never written over), and the app says so; if the
  disk will not give it, it is left as it is until a restart reads it.
- **The programs, copied out of the AppImage** (`~/.local/share/dadrive/install`): see
  [What you need](#what-you-need).
- **Before you remove DA Drive** (delete the AppImage), turn off in Settings starting at login,
  opening Proton Docs and Sheets, and the Nemo and Dolphin menus: each takes out what it wrote
  into your desktop's folders (the login entry, the file types, the extension, the plugin and
  its login script, the service menu). Left behind, they point at a program that is gone.
  Then quit DA Drive and delete `~/.local/share/dadrive/install`.
- Only your user account can open these folders. The window, the sync service and both
  recovery tools tell Linux to keep their memory out of core files and system crash
  collectors. If Linux refuses, they stop before reading your private data.
- **No tracing by other programs.** The .NET runtime DA Drive is written in offers a diagnostics
  service, through a socket in `/tmp`: any program running as you could connect to the sync
  service there and trace what its runtime does (its requests, its errors). DA Drive's
  programs run without it; nothing in DA Drive uses it. To trace DA Drive yourself (with
  `dotnet-trace`, say), start it with `DOTNET_EnableDiagnostics=1` set: a value you set is
  kept, and the programs DA Drive opens files and pages with never get DA Drive's own.
- **Keys in memory are not wiped.** Your DA Drive code and the keys of encrypted folders are
  held in the sync service's memory while it runs. At sign-out they are dropped, not
  overwritten: the runtime DA Drive is written in moves memory about and can leave copies that
  no program can find to wipe, and overwriting a key some transfer still held would encrypt
  with nothing. They are gone once the service stops (Quit, or a restart of the computer).

### Logs

DA Drive always keeps a log (`~/.local/state/dadrive/daemon.log`, in a folder only your user
can open). It names no files and not your account: Proton's components write `<private>`
instead, the text of an error that names a file is left out, and so are Proton's internal IDs
for your Drive, its folders and keys (shown as `[id]`), which would identify the account to
Proton. For tracking down a problem, Settings has a **detailed log**. It
has everything, names and addresses included, goes to a file of its own
(`daemon-detailed.log`), and is deleted when you turn it off. Look at it before you pass it on
to anyone.

The About page shows the sync service's version (it says so if it is not the same build as the
window), opens the log folder, and **Copy details for a report** puts on the clipboard what a
report about a problem needs: the versions, your system and desktop, and how syncing stands,
in numbers. It names no files, no folders and not your account.

## How it is built

- **Proton's code, at pinned versions:** the sync engine and app logic of Proton Drive for
  Windows 3.1.0 (GPLv3), Proton's Drive SDK (MIT) and its cryptography library (MIT). They are
  fetched at fixed commits and built from source; Proton's Rust crates come from Proton's own
  registry, pinned by checksum.
- **Patches,** in `build/patches`, each with a note on what it changes and why:
  1. building the app logic as plain .NET;
  2. and 4. letting DA Drive use internal parts of Proton's code;
  3. no permanent delete when moving to the Trash fails;
  5. refusing downloads whose block list fails its check;
  6. only address keys that unlock and carry a signed token;
  7. holding items that cannot be read, instead of stopping a folder or the change feed;
  8. holding items whose signatures fail;
  9. trusting only signed metadata: the SHA-1 check always on, and no file type the server
     sets renaming a file;
  10. leaving out the desktop Trash at the top of a sync folder, on both sides;
  11. holding names and versions older than ones seen before;
  12. taking an item's time only from its signed attributes, never the server's own;
  13. telling DA Drive when a held item reads correctly, or is removed, so that it leaves the
      list;
  14. telling names apart by case, as Linux and the Drive do;
  15. reading a file's time as the instant it names, in UTC, whatever this computer's zone;
  16. trying again at once what failed before, when you ask for a sync or answer what
      something was held for (the engine's own retries are left as they are);
  17. taking a file that is on both sides already, and the same, for one file (DA Drive
      compares them first; see [seeding](#sync-folders));
  18. saying how many changes are left to sync, for the progress shown while a folder syncs
      (a count only: nothing the engine does is changed);
  19. holding a file whose signed details (time, size, checksum) were seen before when they
      are missing or unreadable, so that an earlier version cannot be passed off as the
      current one by leaving them out;
  20. uploading nothing onto a Proton Doc or Sheet: its placeholder file stays a placeholder;
  21. saying, for the items of one folder, which are synced, for the marks a file manager
      shows (read from the engine's own records; nothing the engine does is changed);
  22. saying, for a move or a rename, where the item was, for the history;
  23. and 24. taking a file the change feed tells of, or an upload the Drive took and the
      engine never recorded, for the same file on the other side when the two are the same;
  25. recording what was done also when a pause comes at that moment;
  26. taking a file put in place of another (a new file ID at the same place) for a change of
      content, even with the same size and time;
  27. cutting the names it makes up (a conflict copy's) to 255 bytes, as Linux measures a name,
      not 255 characters;
  28. reading and tidying the engine's records of a folder only on the one scheduler that owns
      them;
  29. using an item whose signatures do not check out when you accepted exactly those parts of
      it (see **Using a held item anyway**);
  30. and 33. keeping a file's version when DA Drive compared its content and found it
      unchanged (a copy of the same file written or moved over it): nothing goes up;
  31. saying a new version apart from a new file, for the activity list;
  32. decoding a page of the Drive's change feed once for all the sync folders that read it.
  34. holding individual items with missing or unrecognised parts so the rest of the folder can sync.
  35. giving the SDK its own copy of an address key for Photos operations.
  36. reporting a block that fails decryption immediately as a failed check.
  37. identifying the exact revision behind a file shown on demand.
  38. pausing and resuming a file transfer started from the Drive page.
  39. applying the same exclusion rules to the local and Drive sides of a sync folder.
  40. holding the Drive's report of a file's new version until its upload is recorded.
  41. checking the new paths inside a moved folder on both sides and keeping
      downloads available while the local move waits.
  42. not deleting a folder while a file that was in it is on its way out of it, to be made
      anew elsewhere (a fault of Proton's own: see below).
  43. saying why a file could not be read for its upload, where DA Drive held it (a file held
      as damaged, or still being written): only the kind of failure was passed on.
  44. telling DA Drive the names it makes for the copies it keeps (a name clash, a delete
      conflict), so that the copies can be listed from what it did.
  45. confirming a transfer to the exact file revision that supplied the bytes once
      the destination has committed them. A failed upload cannot authorize deleting a local copy.
  46. waiting for both sides to agree on a moved folder's path before excluding
      its contents under a new local name.

  Fifteen patches go to Proton's SDK:
  1. refusing items, and shares, whose signatures fail;
  2. checking each upload block in full;
  3. refusing a downloaded block larger than any block can be, before it fills the memory;
  4. handing over an item's keys for sharing it;
  5. checking a download against its signed details (each block's length, the whole length and
     SHA-1);
  6. giving back the buffer of an upload's last, empty read;
  7. using an item you accepted as it is, part by part;
  8. giving back the transfer buffers kept between transfers, once the service is quiet;
  9. checking a thumbnail against what its uploader signed, and refusing one larger than 1 MiB;
  10. keeping the key your account signs with after a rename or a move, for what is signed next;
  11. to 13. three fixes taken from later versions of Proton's SDK: buffers released when a
      transfer fails, times read as UTC whatever this computer's zone, and the original error
      kept when one is passed on.
  14. fetching thumbnails by revision.
  15. verifying larger photo previews and the signed list of blocks before random access
      to one file revision.

  One patch to Proton's cryptography library binds the signature details (their times) its
  native code already gives.
- <a id="faults-in-protons-code"></a>**Faults in Proton's own code, fixed here.** Most patches
  are for what DA Drive does differently. These fix faults that Proton's own app has as well,
  found while testing DA Drive. Proton may fix them too, in a way of their own that may not
  agree with ours: whenever DA Drive moves to a newer version of Proton's code, each is
  checked first, with the test named here, and our patch is dropped where Proton's fix
  covers the case, or redone where theirs changed the code around it. Until then each stays
  as it is.
  - **Engine patch 40, an upload taken for an edit made elsewhere** (December 2026). When
    the Drive reported a file's new version back in the instant before the engine had
    recorded its own upload of it, the engine took that report for an edit made on another
    computer, failed every minute to bring it here, and later edits of the file stayed on
    this computer only; the folder said "Syncing" for good. The engine now holds such a
    report until the upload is recorded. Test: `UploadEchoTests`.
  - **Engine patch 42, a save into a folder removed on the Drive** (December 2026). A file
    saved here into a folder that was removed on the Drive is kept: the engine moves it out
    of the folder, to the top of the sync folder, makes it anew on the Drive, and then
    removes the folder. When the engine met the save within a few seconds of it being made
    (it uploads nothing changed in the last four seconds), making it on the Drive failed for
    the moment, but the folder was removed all the same, and with it the engine's own record
    of the file. At its next pass the engine found no record of the file it had moved,
    stopped with "Database is faulty", and synced nothing more in that sync folder; the save
    never reached the Drive. The folder's removal now waits until the file is on the Drive.
    Test: `SavedWhileRemovedTests`, "a save too new to upload".
- **DA Drive's own code:** the Linux file layer (file IDs, change watching, the desktop
  Trash), the removal gate, the vault, the corruption check, the background service, the app,
  the trusted-key provider and the network rule; and the file managers' parts: Nemo's
  extension (Python) and Dolphin's plugin (C++, the one compiled part outside .NET and Rust).
- **Dolphin's plugin** is built in a container (podman) of Debian 13, its image pinned by
  digest and its packages by version and by a date of Debian's snapshot archive, fetched over
  HTTPS only, then compiled without network. It is built against Qt 6.8 and KDE Frameworks
  6.13, so that it loads in any Plasma 6 with Qt 6.8 or later, and its tests (a small host
  that loads it as Dolphin does, against a stand-in service) run before it goes into the
  AppImage.
- **Tests:** the file layer, the engine on top of it, the vault, the service with the stand-in
  Drive and its attack tests, and the app's screens. Every change has to pass all of them on
  ext4 and on btrfs before it is merged.
- **A reproducible AppImage:** built in a pinned container (Ubuntu by digest and snapshot,
  with the C toolchain that links the crypto library and the zstd that compresses the image,
  and the list of its packages pinned by hash; Rust and .NET by checksum), every tool pinned,
  file times from the commit, packages restored only as the lock files pin them (Proton's
  projects' included), downloaded first and then compiled without the network, no build
  paths in the output (the build fails if any file holds the builder's home or project
  folder), and only a clean build of a committed tree, compared with the commit file by file,
  is named as a release; building the same commit twice gives the same file, byte for byte,
  on any x86-64 Linux with podman (the README says how to check a release, and what a build
  can and cannot reach).
  Proton's sources are checked first to be exactly the pinned commits with every patch, and
  the assemblies built from them say that DA Drive changed them.
- **Third-party notices:** `usr/share/doc/dadrive/THIRD-PARTY-NOTICES.txt` in the AppImage lists
  every other component that went in (the .NET runtime and packages, and each Rust crate of
  the crypto library) with its licence and the licence and notice texts it carries.
