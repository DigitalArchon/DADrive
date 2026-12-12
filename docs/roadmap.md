# Roadmap

As of `1.0.0-beta.3`, 10 December 2026, with what was built since: what DA Drive does not do yet and is still to come, what
was decided against, and how the one large piece left is to be built.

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

## Built since the third beta

Asked for on 12 December 2026, each tried on the test account as well as on the stand-in; the
[release history](../CHANGELOG.md) has each:

- **Proton Docs written as Markdown**, read here with a small Rust library of DA Drive's own (yrs,
  the Rust implementation of Yjs), every change checked against its author's signature;
- **downloading from a public link someone gave you**, as a visitor, through a session of the
  link's own;
- **Proton Photos**: the timeline, favourites, albums, and imports that skip what is there already.
  Trying them on a real account found that Proton's SDK disposed the key every other check of the
  user's address relied on (engine patch 35).

Not done with them: a held photo cannot be accepted yet, as a held item of the Drive can; Docs
shared with you are not exported, nor Sheets; links are downloaded, not bookmarked.

## Still to come

How each item below is to be built, and in what order, is in
[plan-after-beta.md](plan-after-beta.md).

### A drive with files on demand (large)

Designed in [desktop-sharing-drive-plan.md, part 4](desktop-sharing-drive-plan.md#part-4-a-drive-with-files-on-demand).
It is an added way to use a folder: real files on disk stay the default. A file opens only once
it is whole and checked, except video in formats that can play while incomplete. In order:

1. **A trial,** before anything is built for real: Proton's engine in its on-demand mode over
   an ordinary folder (no mount), then a pass-through mount with a gate on open, on Mint,
   CachyOS, Fedora and Ubuntu, ext4 and btrfs. It decides between building on Proton's engine
   (the advice) and a second engine.
2. **The Linux on-demand file layer,** with the engine's scenario tests run against it.
3. **The helper,** a small program that mounts the store, restarted at most three times in
   five minutes, and never leaving a mount that hangs whoever touches it.
4. **Service and app:** adding a folder with files on demand, the states (on the Drive only,
   here, always kept), Keep on this computer, Free up space.
5. **Attack tests through the mount:** every download attack the suite has, by opening the
   file.
6. **File managers:** the three states as marks and menu items in Nemo, Dolphin and Files.

Still open in the design: whether the helper is written in Rust (it would need `fuse3`),
whether anything is ever freed automatically (nothing at first), and how video is told apart
and checked before it is whole.

### Shared folders with files on demand (medium)

Editing in a folder someone shares with you works on the Drive page, and was checked between
two real accounts on 9 December 2026. Shared folders with files on demand come with the drive
above.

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
- **Marks and menus in more file managers.** Nemo, Dolphin and GNOME Files are enough for now;
  Caja and Thunar are not planned.
- **Packages other than the AppImage, signed releases and CI:** not yet.
