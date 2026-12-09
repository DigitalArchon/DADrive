# Roadmap

As of `1.0.0-beta.1`, 8 December 2026: what DA Drive does not do yet and is still to come, what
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

### Editing what others share, on demand and on real accounts (medium)

Editing in a folder someone shares with you works on the Drive page: uploads, renames and new
files, made with the share's keys and signed with your own address key, as Proton's apps do;
refused where you are a viewer, and never into an encrypted folder. Two things remain:

- **A live check between two real accounts.** Invitations and downloads were tried both ways
  on real accounts; that an edit DA Drive makes in someone else's share shows as it should in
  Proton's own apps (a rename included, which DA Drive sends as a move within the same folder)
  is tested only against the stand-in server so far.
- **Shared folders with files on demand,** which comes with the drive above.

### Keeping up with Proton

Proton expects to change the service's cryptography, and its SDK moves on meanwhile.
[upstream-maintenance-plan.md](upstream-maintenance-plan.md) says what DA Drive is built on now,
when a move to a newer SDK starts, and what each of the patches needs then.

### A build that does not depend on the distribution

The AppImage builds byte for byte the same on one distribution release (Linux Mint 22.3). Two
parts still come from the system that builds: the C compiler and library that link Proton's
crypto library, and the zstd library mksquashfs compresses with. A pinned build container would
close this.

## Decided against

- **Checking every copy on the Drive on a schedule.** Each file is checked when it is synced or
  downloaded, which is what matters; reading everything stored on the Drive again is excessive.
  The local damage check and **Check my Drive** stay as they are.
- **Marks and menus in more file managers.** Nemo, Dolphin and GNOME Files are enough for now;
  Caja and Thunar are not planned.
- **Packages other than the AppImage, signed releases and CI:** not yet.
