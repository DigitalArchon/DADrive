# DA Drive

**Proton Drive on Linux, from a client that does not take the server's word for it.**

> **This is a third-party application not officially supported by Proton.**
> It is not made, endorsed or supported by Proton AG. "Proton" and "Proton Drive"
> are trademarks of Proton AG.

> **Status: public beta (1.3.0-beta.1).** It runs, its tests pass on six Linux machines, and
> it has been tried on two real Proton accounts (one of them synced on three computers together),
> but it has no track record yet.
> Use it with files you also keep elsewhere, and not yet with an account that holds data you
> cannot afford to lose.

## Try the beta

DA Drive comes as one x86-64 AppImage, with a `.sha256` file beside it. Download both from
this repository's **Releases** page. It needs a Linux desktop on x86-64; for a Proton account
also a keyring (GNOME Keyring or KDE Wallet; the Test Drive needs none), and sync folders must
be on ext4 or btrfs. In the folder holding both files, run the following in a terminal. Proceed
only if the checksum command prints `OK`. Releases are not signed yet, and the `.sha256` comes from
the same page as the AppImage, so it shows only that the download is whole; rebuilding the release
from its tag (see [The AppImage](#the-appimage)) is what shows the file is the one its source
makes.

```sh
image=DADrive-1.3.0-beta.1-x86_64.AppImage
sha256sum --check "$image.sha256" &&
    chmod +x "$image" &&
    DADRIVE_BACKEND=test "./$image"
```

Sign in on the welcome screen to try the sample Test Drive on this computer. When you
are ready, quit DA Drive and run `"./$image"` to sign in to Proton with a spare account.
Use files you also keep elsewhere. Report a bug as an issue in this repository, starting
from **About → Copy details for a report**. Review any detailed logs before sharing them
because they can contain file names and addresses. A vulnerability is reported privately
instead: see [SECURITY.md](SECURITY.md). [How it was tested](docs/beta-testing.md) says what this beta
was checked against, and what was not tried.

## Two goals

**1. Proton Drive on Linux.** DA Drive syncs folders on your computer with your Drive in
both directions, as real files on disk or with files on demand (listed in full, downloaded
when opened), and lets you browse the whole Drive without syncing all of it. It is built for Linux Mint
and CachyOS first, on ext4 and btrfs.

**2. A client that assumes the server is compromised.** Proton Drive encrypts and signs
everything on your computer before it is uploaded, so in principle Proton cannot read your
files or slip in files of its own. Whether that holds depends on the app as much as on the
design: the app has to check every signature and refuse what fails. Proton's own clients
check, but often only log a failure and carry on. DA Drive refuses, and works through every
attack in a published study of end-to-end encrypted cloud storage
([Hofmann & Truong, ETH Zurich, CCS 2024](https://brokencloudstorage.info/paper.pdf)) to
close each one a client can close.

The two go together: a sync app hands the server your files every day, so it is exactly
where the server's honesty matters most.

## Against Proton itself, end-to-end encryption means little

End-to-end encryption keeps your files from anyone who gets hold of what Proton stores: an
attacker who breaks in, a leaked backup, an insider reading the disks, a demand for the data
Proton holds. **It does not keep them from Proton, if Proton (or whoever controls its servers
and its apps) sets out to read them.** Proton writes and serves the apps you use: the web
pages where you type your password, the phone and desktop apps, the code that unlocks your
keys. A version of any of them that passed your password or keys on would unlock everything
you have stored, old files included. Changing your password afterwards would not undo it: a
new password locks the same keys again, and the server keeps the copy locked with the old one.

This is true of any service whose provider also supplies the app, not of Proton alone, and it
is not a claim that Proton does it. But it is a limit of the design, and no client can remove
it. You sign in to DA Drive on Proton's own page in your browser, like any other sign-in to
Proton on the web: your password passes through Proton's code there too.

So for an ordinary sync folder, DA Drive's first aim is not to keep your files from Proton,
which in the end it cannot, but to keep Proton from changing them or slipping files onto your
computer unnoticed, which a client can enforce on its own side. For the files that must stay
closed to Proton as well, it has encrypted folders, whose key never depends on your password
(see below).

## Why the name doesn't say "Proton Drive"

The obvious name would have said what this is, something like "Proton Drive for Linux
(unofficial)". Proton's rules for third-party Drive apps say:

> Your application must not use Proton logos, trademarks, or design elements. It must be
> clearly distinguishable as an unofficial, third-party product.

([Proton Drive SDK: Product and legal requirements](https://github.com/ProtonDriveApps/sdk#product-and-legal-requirements))

The rules don't mention app names, and plenty of unofficial apps have "Proton Drive" in
their names. But "Proton" and "Proton Drive" are themselves trademarks of Proton AG, so the
rule could be read as covering the name too. An app that breaks these rules can be limited or
blocked from Proton's servers, so this app plays it safe, perhaps more than it needs to: it
has a name of its own, DA Drive, and says what it is in its description instead.

## What it does differently

**If Proton's servers were compromised, DA Drive is built so that, without your password,
they could not**
- hand it keys of their own to encrypt your files to: only your own keys are used, and only
  ones that unlock and carry a valid signature;
- slip a file or folder into your sync folders, or swap the key of one you have: an item
  whose signatures fail is held, not synced, and shown to you;
- rearrange or cut a file you download: a file whose signed list of blocks does not match is
  refused, and nothing of it is left on disk;
- send it anywhere else: every request goes over HTTPS to Proton's own domain, with Proton's
  certificate keys pinned.

**Even if the server has your password**, it cannot slip a change into your sync folders
unnoticed, if you turn on **change records**: each of your computers running DA Drive records
the changes it makes, locked with a code only your computers know, and a change none of them
made (on the web, on a phone, or by the server itself) is held for you to look at. Your other
computers' changes go through without asking.

**For the files that matter most, an encrypted folder** adds a second layer of encryption
with a key Proton never has: inside it, every name and every file's content is encrypted on
your computer before Proton's own encryption is applied, so not even a server that has your
password can read them. On your computers it is an ordinary sync folder with plain files.
`dadrive decrypt` opens a download of such a folder with your code and the folder's header
file (which is in the download). Beyond the automatic tests, which use a stand-in for
Proton's servers, it has been run on a real account: three computers synced one encrypted
folder together, and for 1.3 two computers each synced a 967 MB one.
[docs/beta-testing.md](docs/beta-testing.md) says what that covered and what it did not, and
the manual what to try first on your own.

Some of this is still in progress, and some of it no client can do. The
[manual](MANUAL.md#how-far-it-goes) has the full list, attack by attack.

**How it keeps your files.** This is beta software: keep a copy of anything that matters
somewhere DA Drive does not sync, and try it on files you can afford to lose first.
- Deletes go to the desktop Trash locally and to Proton's trash on the Drive. A local file
  replaced by a newer version from the Drive goes to the Trash too. Proton keeps a file's
  older versions for a time that depends on your plan.
- Proton's trash is on the Drive page: an item is put back with one click, and deleted for
  good only when you ask for exactly that, and only once it has been in the trash for three
  days. Sync never deletes anything for good.
- When many files are removed or replaced at once, in either direction, the rest is held
  until you say so.
- A sync folder that goes missing is never taken as "delete everything".
- When two versions conflict, both are kept.
- With the Drive history on (off unless you turn it on), a sync folder can be put back as it
  was at an earlier moment, after ransomware or a mistake that touched many files: old
  versions given back, what was trashed brought back, what was made since moved to Proton's
  trash. You see what it would do first, and nothing is deleted for good. Or a copy of the
  folder as it was can be made in another folder, leaving the Drive and the folder as they are.
  Without the Drive history, a copy of a Drive folder as it was can still be made from the
  versions and trash Proton keeps, on any computer signed in to your account.

**It notices silent corruption.** ext4, the usual Linux file system, keeps no checksums of
file contents: a file can rot on disk without its size or date changing, and the next edit
would upload the damage over the good copy. DA Drive records a checksum of every file it
syncs, re-reads them slowly in the background, and when one has changed without being
edited it holds the file and offers to restore the good copy from your Drive.

**It keeps to itself**
- No telemetry, no crash reports, no analytics. It talks to Proton only, and only for the
  work itself.
- You sign in on Proton's own page in your browser; DA Drive never sees your password, and
  gets a session of its own. That page is Proton's code, as at any sign-in on the web (see
  [above](#against-proton-itself-end-to-end-encryption-means-little)).
- The session, your keys, the checksums of your files and the Drive history are encrypted on
  disk, with the key in your desktop keyring (GNOME Keyring, KDE Wallet); there is no plain-text
  fallback, and without a keyring DA Drive does not sign in. The rest is not encrypted, as the
  synced files themselves are not: the sync engine's records (with file names), what is held for
  your answer (with the names concerned), the settings and the list of sync folders. It is kept
  in folders only your user account can open.
- The log names no files and not your account.

**You can check the app itself.** It is open source (GPLv3), built on Proton's own sync
engine and SDK at pinned versions with small, documented patches, and the AppImage build is
reproducible: the same source gives the same file, byte for byte, on any x86-64 Linux with
podman (see [The AppImage](#the-appimage) for how to check a release, and what it needs).

## Where it stands

Working now, on a stand-in Drive in the tests and on two different Proton accounts:
two-way sync, the Drive browser, held removals, conflicts, sign-in and sign-out, the
corruption check with Restore and Keep, the protections listed above except where the manual
says otherwise.

New in 1.3, and tried less than the rest: hardening against ransomware (nothing is deleted
for good until it has been in the Drive's trash for three days, and an encrypted folder's
header is always put back), **A copy as it was…** of a Drive folder at a time you choose,
videos played straight from the Drive, a Photos timeline and gallery with private albums,
Proton Computers, rules for what a sync folder leaves out, and transfers that can be paused.
**Every computer signed in to the same account moves to 1.3 at the same time, and none goes
back**: the [changelog](CHANGELOG.md) says why.
New in 1.2: archives (a folder copied to the Drive, plain or encrypted with a code of its
own, updated when you say, and found on your other computers), and **Compare with the
Drive**, which has a sync folder listed again to find what it missed.
New in 1.1: folders with files on demand (listed in full, downloaded when opened), Proton
Photos, Proton Docs written as Markdown, and downloads from a public link someone gave you.
Not there yet: long runs on real accounts. The
[manual](MANUAL.md#what-is-not-done-yet) says what is planned and what is not, and
[docs/roadmap.md](docs/roadmap.md) how it is to be built.

To try the app from source on the stand-in Drive (nothing leaves the computer; it keeps its
settings and records in folders of its own, `dadrive-test`, apart from a real setup's), first
fetch and build Proton's code as [Building and testing](#building-and-testing) says, then:

```
out=$(mktemp -d)    # a folder of your own: another user could make /tmp/dadrive first
build/publish-dev.sh "$out"
DADRIVE_BACKEND=test "$out/app/dadrive"
```

## Read more

- [The manual](MANUAL.md): how to use it, what it does and how, what it cannot do.
- [The changelog](CHANGELOG.md): what DA Drive does so far, and what changes from now on.
- [The hostile-server plan](docs/hostile-server-plan.md): the work list, with the findings
  in Proton's code that it answers.
- [The corruption-check plan](docs/integrity-plan.md).
- [Change records](docs/change-records.md): how DA Drive's computers vouch for each other's
  changes, and what they cannot do.
- [Encrypted folders](docs/encrypted-folders-plan.md): the design and its limits, and
  [their format](docs/encrypted-folders-format.md), byte for byte.
- How sync goes wrong elsewhere, as people report it, and where the safeguards here came
  from: [OneDrive, Dropbox and Google Drive](docs/research/sync-failures-onedrive-dropbox-google-drive.md),
  and [Proton Drive, Seafile and others](docs/research/sync-failures-proton-seafile-and-others.md).

## How it is built

The sync engine is the one from Proton's own
[Windows app](https://github.com/ProtonDriveApps/windows-drive) (GPLv3), on top of
Proton's [Drive SDK](https://github.com/ProtonDriveApps/sdk) (MIT). This project adds the
Linux parts (the file layer, change watching, keyring storage, sign-in and the user
interface) and the checks described above.

Proton's sources are used at pinned commits with patches kept in `build/patches`. Each one
says what it changes and why. Each script that builds DA Drive (`build/build-upstream.sh`,
`build/build-appimage.sh`, `build/publish-dev.sh` and `tests/run-all.sh`) first checks that
`./upstream` holds exactly the pinned commits with every patch applied, and nothing else
(`build/check-upstream.sh`), so none of them can leave out a security fix unseen. A plain
`dotnet build` or `dotnet test` does not check, and uses Proton's SDK and DA Drive's Rust
parts as they were last built: after pulling, run `build/fetch-upstream.sh` and
`build/build-upstream.sh` before either. The AppImage's About page shows a digest of
the pins, the patches and the lock of Proton's Rust crate, which anyone can work out from the
repository and compare. The [upstream maintenance plan](docs/upstream-maintenance-plan.md)
records how to port these patches across Proton releases and verify the resulting client.

DA Drive tells Proton what it is, as Proton asks of third-party apps: its requests carry
`x-pm-appversion: external-drive-dadrive@<version>-<channel>+<build>` in the form Proton gives:
1.3.0-beta.1 sends `external-drive-dadrive@1.3.0-beta+1`, and a stable release
`external-drive-dadrive@<version>-stable`. Besides the work itself, the most frequent
regular request is the Drive's change feed, at the pace Proton's own app uses: every 90
seconds or so, one request for all the sync folders on the Drive. The others are slower (every
ten minutes or more); the manual's [Privacy](MANUAL.md#what-da-drive-sends) section lists them
all.

## Building and testing

Needs git, bash, rootless `podman`, and the .NET SDK named in `global.json` unpacked into
`./.dotnet` for the tests (Microsoft's `dotnet-install.sh --version <that version>
--install-dir .dotnet` does it, or its `tar.gz` unpacked there).

Proton's crypto library, its SDK and the AppImage are built in a container
(`build/in-builder.sh`), the same on every distribution: Ubuntu 24.04 by digest, its packages
from a dated snapshot of Ubuntu's archive, and Rust and the .NET SDK by checksum, all pinned in
`build/toolchain.lock`. The first build makes the container (a few minutes, once per pin). The build sends nothing anywhere:
set `DOTNET_CLI_TELEMETRY_OPTOUT=1` for the .NET tools (the scripts do); Avalonia's build
telemetry is kept out of the build itself.

```
build/fetch-upstream.sh    # fetch Proton's sources at the pinned commits into ./upstream
build/build-upstream.sh    # build the crypto library, the SDK, the engine and DA Drive's Rust parts
./.dotnet/dotnet test --project tests/DADrive.Sync.Linux.Tests/DADrive.Sync.Linux.Tests.csproj   # the file layer
./.dotnet/dotnet test --project tests/DADrive.Sync.EngineTests/DADrive.Sync.EngineTests.csproj   # the engine on top of it
./.dotnet/dotnet test --project tests/DADrive.Secrets.Tests/DADrive.Secrets.Tests.csproj   # the secrets store
./.dotnet/dotnet test --project tests/DADrive.Core.Tests/DADrive.Core.Tests.csproj   # the sync service, including the attack tests
./.dotnet/dotnet test --project tests/DADrive.App.Tests/DADrive.App.Tests.csproj   # the app's screens (drawn headless)
tests/run-keyring-tests.sh [<ssh-host>]   # the keyring, on a private throwaway keyring
tests/run-all.sh [here] [<ssh-host>...]   # all suites, built once, on every machine named at the same time
```

The tests work on real files and must run on ext4 or btrfs. Set `DADRIVE_TEST_DIR` to
choose where.

`tests/run-all.sh` is the quick way to run everything: it builds the tests once (with the .NET
runtime included, so the other machines need nothing installed), runs them on all the machines
at once, the suites side by side on each, and lists the slowest test classes. The tests spend
nearly all their time waiting on the sync engine's own timers, so a machine is barely loaded by
all of them together; `--serial` runs one suite after another, to tell a real failure from one
caused by load.

### The AppImage

```
build/build-appimage.sh [--clean] [--image-only] [<output folder>]
build/check-appimage.sh [--quick] [--image-only]    # builds twice from clean and compares the SHA-256
```

Both run in the builder container above; Dolphin's plugin is compiled first, in a pinned
container of its own (Debian, by digest and snapshot). Nothing comes from the machine it is
started on but the source tree: the same commit gives the same file, byte for byte, on any
distribution with podman. Each build uses the builder twice: first with the network, only to
download what the lock files pin, then without it, to compile.

What a build can reach in the builder, and what it cannot:

- **The project is read-only but for what a step writes.** The step that downloads can write
  only `build/cache`. The step that compiles can write only Proton's checkouts (`upstream/`),
  the `bin/` and `obj/` folders of the projects, the `target/` folders of DA Drive's Rust parts,
  and the two folders of downloaded packages (`build/cache/nuget-packages`,
  `build/cache/cargo-registry`). Neither can change a script,
  a source file of DA Drive, or the history of the clone or of Proton's checkouts.
- **The builder's home folder is new for every step.** Nothing a compile step leaves there
  (a setting for MSBuild, cargo, curl or git) is there when a later step has the network.
  Only the downloaded packages are kept from step to step and from build to build.
- **The compile step runs code from the pinned packages** (code analyzers, build scripts,
  Proton's tests). Without the network it can send nothing out and fetch nothing. It can
  change what it may write: the outputs, Proton's checkouts and the downloaded packages.
  Proton's checkouts are compared with their pinned commits before every step (build outputs
  in them are not). A package's hash is taken when it is downloaded, and compared with its
  lock file's (by NuGet at every restore, by cargo at the download); the unpacked files are
  not read again, so a change made to those folders later is not noticed.
- **Hidden from the builder** are podman's store and whatever git ignores: private folders
  (`archive/`, `.claude/`), local secrets (`.env`, keys) and the like. Each is covered by an
  empty folder or an empty file, so its name is still there. **Not hidden** are the clone's
  own `.git` (read-only; it holds the remotes' addresses, with a token if one is written into
  an address, and anything stashed), `upstream/`, `build/cache` and the projects' `bin/`,
  `obj/` and `target/`.
- **What a build leaves in the folders it writes stays on this machine.** If it leaves a
  `.git` there, the build fails and names it: git would take settings from it, and a setting
  can name a program to run. Other files are not looked at. A file such as
  `obj/<project>.csproj.<name>.props`, for one, is read by the next `dotnet build` or
  `dotnet test` of that project on this machine, outside the builder.

Every input is pinned: the builder's base image by digest, its packages (the C compiler
and library, mksquashfs and its zstd) by snapshot date and by a hash of the list of packages
then installed with their versions, Rust and the .NET SDK by checksum, the
runtime packs by checksum in `build/toolchain.lock`, NuGet packages by lock file (DA Drive's
beside its projects; those of Proton's projects, the analyzers that run in the compiler and
the test packages included, in `build/nuget-locks`), Proton's sources by commit and Proton's
crates by checksum, and the AppImage runtime by version and SHA-256 in
`build/appimage/runtime.lock`. The build refuses anything else. File times come from the
commit, and the build folder leaves no trace in the output. Only a build from clean of a
committed tree, with the packages its lock files pin, is named as a release and gets a
`.sha256`; any other is named `…-trial-…`. The tree is compared with the commit file by
file, as it is on disk; the clone's own index and settings are not asked.
`build/check-appimage.sh` builds a second time from a fresh clone elsewhere, with its own
builder made again from the pins, and compares.

Every download has a hard time limit and a fixed number of attempts, and Ctrl-C ends a build
within seconds, the container with it. (A maintainer remaking the lock files of Proton's
projects, with `DADRIVE_UPDATE_LOCKS=1`, gives the compile step the network and lets it write
`build/nuget-locks`; no release is built that way.)

To check a release, build its tag and compare the result's SHA-256 with the release's
`.sha256`:

```
git clone <this repository> DADrive && cd DADrive
git checkout v<version>     # the release's tag
build/fetch-upstream.sh && build/build-upstream.sh && build/build-appimage.sh --clean
```

That needs:

- an x86-64 Linux (the builders and the AppImage are x86-64 only) with git, bash and
  rootless podman (tested with podman 4.9);
- a git clone, not an archive of the sources: file times come from the last commit, and only
  a committed tree, unchanged, is built. Proton's sources are fetched, and they and the clone
  compared with their commits, without the machine's or the user's git settings; the
  comparison does not go by the clone's own either. If a setting changed files as you checked
  them out (`core.autocrlf`, a line-end rule in `~/.config/git/attributes`), the build stops
  and names the files;
- a fresh clone, or one with no ignored files lying in it. The contents of ignored files are
  hidden from the build, but their names are still there, as empty files, and some names mean
  something to it (an ignored `X.csproj.user` beside a project stops the build). In a clone
  used for other work, `git clean -xdn` lists them;
- about 8 GB of disk, and the network, to services that must still have what is pinned:
  Docker Hub (the two base images), snapshot.ubuntu.com and snapshot.debian.org,
  static.rust-lang.org, builds.dotnet.microsoft.com, api.nuget.org, crates.io and Proton's
  crate registry, and GitHub (Proton's sources at their commits, the AppImage runtime). If one
  no longer has a pinned file, the build stops; nothing else is taken in its place.

NuGet's check for security advisories is off in these builds: an advisory published after a
release would otherwise stop anyone rebuilding it. `build/audit-packages.sh` looks for
advisories against the pinned NuGet packages (with the network, after a build); nothing checks
the Rust crates for advisories yet.

Inside the AppImage, the background service is started through the
AppImage itself (`DADrive-….AppImage --daemon`), so it keeps running after the window is
closed.

## Rules this project holds itself to

- Nothing sync removes or replaces is destroyed: the desktop Trash locally, Proton's trash
  and version history remotely (Proton keeps old versions for a time that depends on your
  plan).
- Many removals or replacements at once are held until you confirm them, in both directions.
- A missing local folder is never taken as a delete without asking you.
- When two versions conflict, both are kept.
- A signature that fails is a refusal, never a log line. An item that fails is held, not
  synced and never taken as deleted. The one exception is yours to make: an item whose only
  fault is that your keys did not sign it (an old upload, or one made with a key you no
  longer have) can be used anyway from the Account page, after a warning.
- Only your own keys are trusted, and only ones that prove themselves. The keys of people
  you share with are trusted as they are first seen (Proton's key directory is the server's
  word), and a later change of them is not taken without your say.
- The app talks only to Proton, over HTTPS. No analytics, no crash reports.
- Secrets live encrypted, with the key in the system keyring, never in a plaintext file.
  Without a keyring, DA Drive does not sign in.

Please report vulnerabilities privately as described in [SECURITY.md](SECURITY.md), not in
public issues.

## License

Copyright © 2026 Digital Archon. DA Drive is free software under the GNU General Public
License, version 3 or (at your option) any later version: see [LICENSE](LICENSE). It comes
with no warranty.

It builds on other people's work, each under its own licence:

- **Proton's code** is not in this repository. It is fetched at the commits pinned in
  `build/upstream.lock`: Proton Drive for Windows (GPL-3.0-or-later, some parts MIT), the Proton
  Drive SDK (MIT) and Proton's cryptography library (MIT), all © Proton AG. The files in
  `build/patches` are changes to that code and carry lines of it; each is under the licence of
  the file it changes.
- **Sharing, public links, Photos, the trash and Docs** (`ProtonDriveSharing*.cs`,
  `ProtonPublicLink.cs`, `ProtonPhotos.cs`, `ProtonDriveTrash.cs`, `ProtonDocuments.cs` and
  `ProtonDocsReader.cs` in `src/DADrive.Core/Backend/ProtonAccount`) follow the way Proton's
  JavaScript SDK does them (MIT, © Proton AG).
- **Reading Proton Docs** (`src/dadrive-docs`, Rust: a library, and a program that puts a
  document together in a process of its own) uses [yrs](https://github.com/y-crdt/y-crdt)
  (MIT), the Rust implementation of Yjs, and the RustCrypto crates for AES-GCM and HKDF (MIT or
  Apache-2.0), at the versions its `Cargo.lock` pins by checksum. Writing a Doc as Markdown
  (`src/DADrive.Core/Docs/DocsMarkdown.cs`) follows the Markdown export of Lexical (MIT, © Meta
  Platforms) with the transformers Proton's editor adds.
- **The mount of folders with files on demand** (`src/dadrive-mount`, Rust) uses
  [fuser](https://github.com/cberner/fuser) (MIT) and the crates its `Cargo.lock` pins by checksum.
  Parts of it follow [kosidhar/proton-drive-linux](https://github.com/kosidhar/proton-drive-linux)
  (MIT, © 2026 Gautam Chauhan): its list of thumbnailers and indexers and how they are told apart,
  its way of telling file managers of changes made behind the mount, and how GNOME names a failed
  thumbnail.
- **`third-party/`** holds the sources of two MIT libraries compiled into DA Drive, with their
  licences: Konscious.Security.Cryptography (Argon2id) and zxcvbn-cs (the strength estimate
  and its word lists). `third-party/SOURCES.md` says where each came from.
- The AppImage carries the licences of Proton's code, of `third-party/`, of kosidhar's project
  and of every Rust crate and .NET package it includes, under `usr/share/doc/dadrive`.
