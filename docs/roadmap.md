# Roadmap

As of `1.3.0-beta.1`, 17 December 2026: what DA Drive does not do yet and is still to come, what was decided against,
and what of the drive with files on demand is still to be built.

The rules every item keeps, as everything before it did: nothing is lost or replaced without
going to a Trash; nothing waits without a limit; the server's word is checked, not trusted;
nothing is sent to Proton that its own apps would not send, and no more often; each change
comes with a test that fails without it, and a full run of the tests on every lab machine
before a release.

## Built for the first beta

The plan this page replaces had seven phases. These are done, and described in the
[manual](../MANUAL.md) and the [release history](../CHANGELOG.md):

- the release work: version strings in the form Proton asks of third-party apps, a way in for
  testers at the top of the README, the same advice on the welcome screen, and an AppImage that
  builds byte for byte the same from a fresh clone;
- passphrases of your own choosing for the DA Drive code, with a minimum strength;
- settings and progress for the local damage check;
- encrypted folders: adding one with the header from the recovery sheet, making a plain sync
  folder forget one found inside it, and passing on the checksum of what is uploaded;
- previews on the Drive page, and thumbnails uploaded for plain folders (never for encrypted
  ones: a thumbnail is a small copy of the picture, readable with Proton's keys);
- editing what others share with you, on the Drive page.

## Built for the second beta

Part 1 of [plan-after-beta.md](plan-after-beta.md), and what the check of Proton's sources on
9 December asked for; the [release history](../CHANGELOG.md) has each:

- a desktop notification when someone shares something with you;
- putting a folder back as it was, tried on a real account, and told ahead which files'
  versions from then Proton no longer keeps, with the oldest it keeps offered instead;
- what an editor of a folder you share makes in it reads in your Drive, once they are proven
  one (found in the live check between two real accounts, which is now done);
- the AppImage built in a pinned container, the same byte for byte on Mint, CachyOS and Fedora;
- the requests Proton has deprecated (the trash listing and thumbnails) replaced, and an item
  in Proton's coming encryption held instead of stopping the change feed;
- thumbnails made with glycin's thumbnailer on the systems that no longer have GDK-Pixbuf's.

## Built for the third beta

A review of beta.2, the day it was published; the [release history](../CHANGELOG.md) has each:

- an editor proven by the key the invitation went to, not by their address: beta.2 trusted
  every key Proton listed for a proven editor's address, which a server could have used;
- a setting to be asked about editors DA Drive did not make, since whether someone may edit
  or only view is Proton's word alone;
- notices of what is shared with you said once across restarts, opening Shared with me when
  clicked, and able to be turned off;
- putting a folder back keeping to the version from then where Proton still has it, also
  when it is done again;
- the build: every package pinned by hash, Proton's included, compiled without the network,
  and every download given a time limit;
- a second review, of those fixes, before publishing: what it found in the role setting, the
  put-back, the notices and the build is fixed, and the role setting's one limit is said in
  the manual.

## Built for 1.1.0-beta.1

Asked for on 11 and 12 December 2026, each tried on the test account as well as on the stand-in;
the [release history](../CHANGELOG.md) has each:

- **a drive with files on demand** (below: what of it is still to do);
- **a copy of a sync folder as it was**, in a folder of your choosing, and the full list of what
  a put-back or a copy did not do as asked;

- **Proton Docs written as Markdown**, read here with a small Rust library of DA Drive's own (yrs,
  the Rust implementation of Yjs), every change checked against its author's signature;
- **downloading from a public link someone gave you**, as a visitor, through a session of the
  link's own;
- **Proton Photos**: the timeline, favourites, albums, and imports that skip what is there already.
  Trying them on a real account found that Proton's SDK disposed the key every other check of the
  user's address relied on (engine patch 35).

Not done with them: a held photo cannot be accepted yet, as a held item of the Drive can; Docs
shared with you are not exported, nor Sheets; links are downloaded, not bookmarked.

## Built for 1.2.0-beta.1

Asked for on 13 December 2026; the [release history](../CHANGELOG.md) has each:

- **archives**: a folder of this computer copied to the Drive and updated (made a mirror of the
  folder) when the user says, never changing the folder here; plain in "Archives" at the top of
  the Drive, or encrypted at the top with the DA Drive code or a code of its own, whose key this
  computer keeps or forgets as the user chose; downloaded, and found on the user's other
  computers, where one with its own code opens with that code;
- **Photos on a page of its own**, in the list on the left;
- **Compare with the Drive** on each folder's card (added after the release runs found a change
  records fault that lost accepted changes): the engine lists the folder on the Drive again and
  syncs what it missed. On request only: on the test account it took 4.5 minutes for 499
  folders, with syncing waiting meanwhile.

A review of the archive work found thirteen things, and a check of its fixes four more; all are
fixed. Not done: an archive is updated only from the computer that made it.

## Built for 1.3.0-beta.1

Asked for between 14 and 16 December 2026; the [release history](../CHANGELOG.md) has each:

- **hardening against ransomware and other harmful programs running as you**: nothing is deleted
  for good through DA Drive until it has been in the Drive's trash for three days, a refused
  deletion is said on the desktop, and an encrypted folder's header is always put back and never
  deleted for good while it is the last one;
- **a copy of a Drive folder as it was** at a time you choose, from the versions and the trash
  Proton keeps, with no Drive history needed;
- **videos played straight from the Drive**, in a folder with files on demand and with **Play
  video** on the Drive and Photos pages;
- **Photos**: a timeline, a gallery, RAW and JPEG groups, private albums with a passphrase of
  their own, and a viewer;
- **Proton Computers**: registered, browsed and synced;
- **rules for what a sync folder leaves out**, written as a `.gitignore` is;
- **transfers that can be paused**, speed limits, a download cache target, **Upload now** for a
  file a program keeps open, and the list of the copies the sync engine keeps.

Two showstopper reviews on 17 December and five reviews of their fixes after them found faults in
how DA Drive tells an edit here from a move or a change on the Drive, mostly after **Delete
checksums** and after the upgrade from 1.2. All are fixed; what is left is under Known issues in
`docs/state-2026-12-17.md`. Every computer on an account moves to 1.3.0-beta.1 together.

## Still to come

How each item below is to be built, and in what order, is in
[plan-after-beta.md](plan-after-beta.md).

### A drive with files on demand (in 1.1.0-beta.1, being finished)

Designed in [desktop-sharing-drive-plan.md, part 4](desktop-sharing-drive-plan.md#part-4-a-drive-with-files-on-demand),
and built on 12 December 2026 on Proton's engine (the advice held up): an added way to use a
folder, real files on disk staying the default. Built: Proton's engine in its on-demand mode
over DA Drive's own copy of the folder; the Rust helper (`dadrive-mount`, fuser) that shows it
and waits for a file to be fetched when it is opened; adding such a folder, its card, Keep on
this computer and Free up space; the refusal of thumbnailers, indexers and sniffing, and the
brake on programs that open many files; marks and menus in Nemo, Files and Dolphin; the list of
its own that earlier versions never read. Its tests run Proton's engine against the stand-in
Drive, and the whole service with a real mount. The comparison with the other Linux client that
shaped parts of it is in the design document.

Still to do, in order:

1. **The lab:** done on 12 December, through the AppImage, with Nemo on Mint, Dolphin on CachyOS
   and GNOME Files on Ubuntu and Fedora: showing a folder fetches nothing on any of them (Nemo's
   own thumbnails were the last to be stopped). Still to do: a long run on a real account.
2. **Attack tests through the mount:** done on 12 December, every download attack the suite has,
   by opening the file. What they found is mended: a block that does not decrypt is refused at
   once as a failed check (engine patch 36), and a held file is said to be held.
3. **Writes:** a file opened only to be replaced with `O_TRUNC` (as a shell's `>` does) is not
   downloaded first, and a file open for writing through the mount goes up once it is closed (two
   minutes at most): built. Still to come, as the other client does it: a file opened for writing
   without `O_TRUNC` (.NET programs, `truncate`) waits for its first write before it is fetched.
4. **Video that plays while it downloads:** built for 1.3.0-beta.1 (each block checked against
   the signed list as it arrives). Still to come: a long run on a real account.

### An invitation tied to its address (small)

Your signature on an invitation covers its key, not whom it was for. DA Drive lets one
invitation prove under one address while it runs; it does not yet keep, for good, which address
each invitation it made was for. That needs a check with two real accounts of how Proton spells
a member's address when it differs from the one invited (an alias, say): enforced wrongly, a
real editor would be locked out.

### Keeping up with Proton

Proton expects to change the service's cryptography, and its SDK moves on meanwhile. Its
sources are checked by hand, with no tool for it.
[upstream-maintenance-plan.md](upstream-maintenance-plan.md) says what DA Drive is built on now,
when a move to a newer SDK starts, and what each of the patches needs then.

## Decided against

- **Checking every copy on the Drive on a schedule.** Each file is checked when it is synced or
  downloaded, which is what matters; reading everything stored on the Drive again is excessive.
  The local damage check and **Check my Drive** stay as they are.
- **Files on demand for encrypted folders and folders shared with you** (the owner, 12 December
  2026). Such folders are synced in full, as they are now; editing in a folder someone shares
  with you stays on the Drive page.
- **Marks and menus in more file managers.** Nemo, Dolphin and GNOME Files are enough for now;
  Caja and Thunar are not planned.
- **Packages other than the AppImage, signed releases and CI:** not yet.
