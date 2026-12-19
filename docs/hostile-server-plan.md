# Plan: hold up against a hostile server

Written 2026-11-30, corrected the same day after the claims were checked against the code (see
"Review" at the end). This is a plan for work, not a description of what DA Drive does. Progress is
kept in the "Status" column of the phase list.

## Goal

DA Drive is meant to be a far more private and secure way to use Proton Drive on Linux. It should
stay safe even if Proton's servers are compromised or malicious: the server must not be able to read
new data, plant files or folders, or alter files undetected. The yardstick is Table 2 of
*End-to-End Encrypted Cloud Storage in the Wild: A Broken Ecosystem* (Hofmann & Truong, ETH Zurich,
CCS 2024, <https://brokencloudstorage.info/paper.pdf>). It scores five providers against 13 columns.
The best of them, Tresorit, fails four.

Target: pass the 11 columns a client can pass on Proton's servers. Columns 12 and 13 are about what
Proton's server stores and cannot be fixed by any client; they are out of scope.

When Proton's announced encryption-model change lands upstream, DA Drive adapts to it then. It is
not a reason to hold back now; keeping patches small is what keeps that adaptation cheap.

| # | Column (paper section) | DA Drive today | Target | Phases |
|---|---|---|---|---|
| 1 | Unauthenticated key material (3.1.1) | **Fails outright**: later edits of any existing file can be made readable to the server | Pass | 1, 2 |
| 2 | Unauthenticated public keys (3.1.2) | Fails | Pass | 1, 4 |
| 3 | Protocol downgrade (3.1.3) | Passes | Keep, add guards | 5 |
| 4 | Link-sharing leakage (3.1.4) | Not applicable (no links) | Keep; rule for when links are built | 4 |
| 5 | Unauthenticated encryption (3.2.1) | Passes | Keep, add tests | 5 |
| 6 | Unauthenticated chunking (3.2.2) | **Fails**: a failed manifest check is accepted | Pass | A, 1, 2 |
| 7 | Tampering with files and file names (3.3.1) | Partial: no moves between folders, but names can be swapped or rolled back within a folder, and a file can be rolled back to an older version | Detect swaps and rollbacks | 3 |
| 8 | Tampering with metadata (3.3.2) | Partly fails (server-forced fallbacks, unsigned MIME type and checksum flag) | Pass | 2, 3 |
| 9 | File injection (3.4.1) | Fails | Pass | 1, 2, H |
| 10 | Folder injection (3.4.2) | Fails | Pass | 1, 2, H |
| 11 | Leaks plaintext information | Passes | Keep, add a test | 5 |
| 12 | Leaks metadata | Cannot pass (sizes, times, file type visible to Proton) | Out of scope | - |
| 13 | Leaks directory structure | Cannot pass (Proton keeps the folder tree) | Out of scope | - |

Column 7 cannot be closed completely without a change to Proton's format (see Phase 3); the target
there is detection, and the final report must say so rather than claim a pass.

## What is wrong today

Proton's design signs almost everything: share and folder keys, names, content keys, the list of
block hashes (the "manifest") and the extended attributes. The weakness is in the client code
DA Drive runs: signature failures are logged or recorded and then ignored, the keys used to check
signatures come from the server, and the server chooses which key and which email each check uses.

Line numbers are at the commits pinned in `build/upstream.lock` on 2026-11-30 (windows-drive
`123f65d`, sdk `227afb8`, dotnet-crypto `fc2c108`). Windows-drive paths below are under
`upstream/windows-drive/sync/cs/src/Proton.Drive.Sdk.Sync.Client/` unless given in full; SDK paths
are under `upstream/sdk/client/cs/src/Proton.Drive.Sdk/`.

### Two code paths, both affected

The sync engine and the Drive browser both use `HybridRemoteFileSystemClient.cs`. It splits the work
between two clients:

- **Proton's SDK** handles uploads, new versions and downloads (`CreateFileAsync`,
  `CreateRevisionAsync`, `OpenFileForReadingAsync`, `HydrateFileAsync`).
- **The older ("legacy") client, with its own crypto,** handles listing, item details, creating
  folders, moves and deletes (`EnumerateAsync`, `GetInfoAsync`, `CreateDirectoryAsync`, `MoveAsync`,
  `DeleteAsync`, ...). Even an SDK upload first asks the legacy client about the parent folder
  (`SdkFileSystemClient.cs:94`), and the change feed is decrypted by the legacy code too. So the
  names and keys the engine sees come from the legacy path.

Every fix below has to cover both paths.

### Findings

1. **Keys for checking signatures come from the server, through one method.**
   `IAddressKeyProvider.GetPublicKeysForEmailAddressAsync` carries every address-key check in both
   paths: the legacy path through `Cryptography/CryptographyService.cs:116/128/145`, the SDK through
   `Sdk/SdkAccountClient.cs:37`, `AuthorshipClaim.cs:25` and `RevisionReader.cs:375`. No armored key
   is taken straight from a Drive response.
   - For **other** addresses it returns the `keys/all` answer including `UnverifiedAddress` keys
     (`Cryptography/AddressKeyProvider.cs:89-104`, union at :97), with no Key Transparency check.
   - For **your own** addresses it returns, from the same cache, every key the addresses endpoint
     listed (`AddressKeyProvider.cs:201-203`). A key that does not unlock was meant to be imported
     still locked (:259), but Proton's library refuses that ("Key is locked"), so **one key the server
     lists that the user cannot unlock stops the whole account from loading** (a lockout; found by
     test, 2026-11-30). The address list loads first, so for your own email `keys/all` is normally not
     asked at all.
   - The cache key is a case-sensitive email string, so the same address in different capitals
     misses the cache and goes to `keys/all`.

2. **The address-key token signature is only logged** (`AddressKeyProvider.cs:271-279`,
   `LogIfSignatureIsInvalid` :337-346). A server-made key marked primary becomes the address's
   primary key (:180), and `CryptographyService.cs:32-56` encrypts new share passphrases to it: a
   confidentiality break, not only a forged "signed by you". A token that does not decrypt throws
   outside the `try` at :241, so loading every address fails: a server can deny service this way.

3. **The share key is not checked in the SDK.** `Shares/ShareCrypto.cs:23-24` decrypts the share
   passphrase; `PassphraseSignature` is deserialized (`ShareDto.cs:19`) and never read. (The `FIXME`
   there is about which key decrypts, not about the signature.) The legacy path checks it against
   `share.CreatorEmailAddress`, a server field, and only logs a failure
   (`RemoteNodes/RemoteNodeService.cs:238`, :286). The server also chooses which share anchors the
   key chain (`Nodes/NodeProvider.cs:247,258`) and the `MembershipAddressId` and `CreatorEmail`.

4. **Failed signatures on names, folder and file keys, hash keys, content keys and extended
   attributes are only logged or recorded.**
   - Legacy: `RemoteNodeService.cs` logs and carries on for passphrases (286), names (261), hash keys
     (305) and content keys (`VerifyContentSessionKey`, 343-365; an absent signature is merely
     `NotSigned`, 349-352). `RemoteNodes/ExtendedAttributesReader.cs:40` does the same for extended
     attributes, and turns any decryption or JSON error into "no attributes" (:46-63).
   - SDK: `Nodes/Cryptography/NodeCrypto.cs:352-371` (`DecryptMessage`) returns the plaintext
     whatever the result; `Nodes/DtoToMetadataConverter.cs:222-232` records `NameAuthor`, `KeyAuthor`
     and `ContentAuthor`, which nothing in windows-drive or DA Drive reads. Extended-attribute
     failures are dropped without being recorded (`DtoToMetadataConverter.cs:110-113`,
     `RevisionOperations.cs:72-75`). Above all, the operation data keeps every key whatever the
     verification said (`DtoToMetadataConverter.cs:304-314`, `421-431`), and every SDK operation
     takes its keys from there.

5. **The one check that stops anything is overridden.** The SDK refuses a download whose manifest
   signature fails (`Nodes/Download/RevisionReader.cs:66-73`), but windows-drive catches exactly
   that failure and accepts the content (`SdkRemoteFileRevision.cs:109-112`). The engine and the
   browser both go through it. So a server can reorder, drop or duplicate a file's blocks (each is
   encrypted with the same key) and the result is accepted. Gaps in block numbering are still
   refused (`RevisionReader.cs:330-335`). (The sync engine has one more check: it compares a download's SHA-1
  with the digest in the version's signed extended attributes, which catches reordered blocks. A server can drop
  the attributes; since 2026-12-03 a file whose attributes were seen before is held when they are gone (patch 0019),
  and downloads from the Drive page, and downloads in encrypted folders whose version carries signed details, are held
  against the signed SHA-1 too.) The SDK also checks the manifest only after the
   plaintext has been written to the caller's stream, so consumers must write to a temporary file
   and discard it on failure.

6. **A new version of an existing file reuses the content key as the server presents it.**
   `Nodes/Upload/NewRevisionDraftProvider.cs:41-46` only checks that the key is there; the
   revision request carries no new key packet. The server can encrypt a session key of its own to
   the file's public node key and swap it in, and **every later edit of that file is encrypted with a
   key the server holds.** It can equally swap the whole node key (a new key, with its passphrase
   encrypted to the parent's public key), which also exposes the new version's extended attributes
   (`RevisionWriter.cs:243`). This is the paper's key-replacement attack (3.1.1), on any existing
   file.

7. **The content-key check proves little.** It verifies against the node key plus the claimed
   author's keys (`NodeCrypto.cs:299-308`; legacy `CryptographyService.cs:151`), and the node key is
   always in that ring: the SDK signs content and hash keys with the node key itself
   (`NewFileDraftProvider.cs:143`, `FolderOperations.cs:114`). For a planted item the server holds
   the node key, so this check always passes; the real gate is the **node passphrase** signature.
   The legacy hash-key check is against the node key only (`RemoteNodeService.cs:194`).

8. **"Anonymous" is decided per field, from emails the server sets independently**: the link's
   `SignatureEmail`, its `NameSignatureEmail` and the revision's `SignatureEmail`
   (`Nodes/AuthorshipClaim.cs:18-20,37`). An empty email makes that field anonymous. For anonymous
   items the name and passphrase are checked against the parent's key (sound), but the content key,
   extended attributes and manifest against the item's own node key (`NodeCrypto.cs:157,302-305`,
   `RevisionReader.cs:373-374`, legacy `ExtendedAttributesReader.cs:34`). A server can keep your
   email on the link and blank only the revision's, so the manifest and attributes are checked
   against a key it may have made.

9. **A move can launder a planted item.** `PassphraseForAnonymousMove` is kept for any anonymous
   claim even when the passphrase failed (`DtoToMetadataConverter.cs:311-313`), and an SDK move then
   signs it with your address key (`Nodes/NodeMoveOperation.cs:291-294`), turning it into an item
   "signed by you". The legacy move path needs the same check.

10. **Metadata the server can change and the client uses:**
    - The MIME type is stored unencrypted and unsigned; `RemoteNodes/RemoteFile.cs:30-34` uses it to
      add `.protondoc` or `.protonsheet` to local names (used at :22, 42-51, 63-66).
    - When signed extended attributes are missing (or made unreadable, finding 4), the modification
      time falls back to the server's plain value (`RemoteNodes/RemoteNode.cs:23-25`) and the SDK
      path's size to `SizeOnStorage`, the encrypted size (`SdkRemoteFileRevision.cs:40`; the legacy
      path leaves the plain size empty, `RemoteFile.cs:36-37`). `IsFileSizeExpected` accepts a match
      on `SizeOnStorage` (`RemoteFileSystemClientBase.cs:271`).
    - The server's `ChecksumVerified` flag becomes `Sha1Verified` (`SdkFileSystemClient.cs:174`,
      `SdkRemoteFileRevision.cs:80`).
    - Thumbnails fetched through `EnumerateThumbnailsAsync` are not checked against the manifest.

11. **Storage addresses come from the server unchecked.** Block uploads and downloads go to the
    `BareUrl` the server gives (`Api/Storage/StorageApiClient.cs:29,41`), with no scheme or host
    check; downloads use the SDK's default HTTP client. This breaks the project's HTTPS-only rule.

12. **Decrypted nodes are cached for the life of the process** (`RemoteNodeService.cs:46/81`, no
    expiry). A folder that decrypted once keeps serving as the key holder for its children
    (`RemoteFileSystemClientBase.cs:122-135`) even if it would now fail.

### How the engine treats an item it cannot decrypt (and why that matters)

Checked in the engine (`Proton.Drive.Sdk.Sync.Adapter`, `.Engine`):

- **A listing fails as a whole.** `RemoteFileSystemClient.EnumerateAsync` decrypts each child inline
  with no per-item handling (`RemoteFileSystemClient.cs:112-131`). The failure is mapped to
  `FileSystemClientException(Unknown)` (`ExceptionMapping.cs:38`); `ChildrenEnumeration.cs:60-78`
  then skips the completion step, so nothing is marked absent. Children before the bad one are
  applied, children after it are never seen, and a broken folder breaks all its descendants.
- **The change feed stalls.** `RemoteEventLogClient.cs:274-286` drops the whole batch, reports an
  error and keeps the old position; every later poll fetches the same batch. The feed for the whole
  volume stays stuck until the item decrypts.
- **Nothing is deleted while that lasts**: the folder stays dirty, and `DeletionDetection` deletes
  "lost" nodes only once no dirty branch is left (`Adapter/UpdateDetection/StateBased/DeletionDetection.cs:66-76`).
  But deletion detection is paused for the whole volume.
- **Leaving an item out of a listing is a deletion.** If a layer filtered unverified children out
  instead, the completion step would mark them absent and `DeletionDetection` would delete them:
  an unchanged local copy goes to the Trash, and an edited one is re-created on the Drive as a
  duplicate (`DeleteConflictResolutionPipeline.cs:56-58, 75-83`). Upstream says as much:
  "State-based deletion detection infers a deletion from a node being absent from its parent folder"
  (`UpdateDetection.cs:51-53`).
- **The engine has no "kept but not synced" state.** Its exclusion filter treats an excluded item as
  deleted on that side (`ChildrenEnumerationSuccessStep.cs:70-72`,
  `IdentityBasedEventLogProcessingStep.cs:226-228`), so it cannot be reused for unverified items.
- **DA Drive's removal gate is no backstop here**: it lets any local removal under the mass-removal
  threshold (100 files in 10 minutes by default) go to the Trash without asking, keys removals on
  the local ID only, and never sees an edit-delete re-upload (it is a create).
- **How a new exception is mapped matters.** If a verification failure surfaced as `ObjectNotFound`,
  the item would be marked deleted (`EnumerationFailureStep.cs:137-148`); if as an unmapped type, it
  would escape the engine's handlers. Any new exception must derive from `CryptographicException`.

So "make verification failures throw the decryption exception" is safe for local data but turns one
planted item into a stop of all syncing on the volume. The plan therefore adds a **held** state to
the engine (Phase H) instead.

### Already sound (keep it that way)

- Every block is hashed locally over its ciphertext (`Nodes/Download/BlockDownloader.cs:67-83`); the
  manifest is the thumbnail hashes (by type) followed by the block hashes in order, and a missing
  manifest signature is `NotSigned` and refused by the SDK (`RevisionReader.cs:368-371`). Only
  windows-drive's override (finding 5) stands in the way.
- The PGP library refuses encrypted packets without integrity protection: rpgp 0.21.1 needs
  `enable_legacy` (`composed/message/types.rs:545-556`, `709-726`), and proton-rpgp 0.9.0 builds its
  decryption options in one place without it (`decrypt/message.rs:54-56`). GnuPG OCB (packet 20) is
  enabled and is integrity-protected. Streaming decryption of SEIPDv1 emits plaintext before the MDC
  check (`decrypt.rs:282`), so output must be discarded if the stream ends in an error.
- proton-rpgp checks on unlock that a primary key's secret and public parts match
  (`proton-rpgp-0.9.0/src/key.rs:306-314`) on every C# unlock path DA Drive uses; subkeys are bound
  by signatures from the primary key (and signing subkeys need a back-signature), checked each time
  one is picked. Importing an *unlocked* key (`PgpPrivateKey.Import` without a passphrase) skips the
  check; DA Drive must not use that path for keys from the server.
- Items cannot be moved between folders without the parent's key: each item's key is encrypted to
  its folder's key.
- Name hashes are HMACs keyed per folder. Session keys and IVs are random, and there is no
  deduplication.

## The trust policy

All phases use the same rules, so define them once (in DA Drive code where possible) and keep the
patches small.

**Trusted keys**
- **Your user keys**: unlocked with the key password (proton-rpgp validates them on unlock).
- **Your address keys**: only those whose token decrypts with a user key *and* whose token
  signature verifies with a user key, and that are unlocked. Legacy-scheme address keys, unlocked
  directly with the key password, also count. An address counts as yours only if at least one of
  its keys passes this test. A key the server lists for your address that does not unlock is not
  trusted, and a server key never becomes your primary key.
- **Signatures claiming one of your addresses** are checked against the public halves of these keys
  only, never against `keys/all`. Emails are compared case-insensitively.
- **Other people's keys**: only keys pinned in DA Drive's own store (Phase 4). Until then, none.
- **The share**: the root share must be your own main share (the one DA Drive set up or found at
  sign-in, remembered in the vault), with its passphrase signed by one of your address keys.

**What each item is**
- **Verified**: every signature that applies (share passphrase, node passphrase, name, hash key,
  content key, extended attributes, manifest) is present and checks out against a trusted key, or
  against the right node or parent key where Proton's format uses one, *and* the node passphrase
  signature (the real gate, finding 7) is by a trusted key.
- **Anonymous**: an item whose name and passphrase are signed by the parent folder's key (a real
  upload through a public upload link). Allowed only when *every* field is anonymous consistently;
  a mix of your email on some fields and none on others is Unverified. Labelled in the browser as
  an anonymous upload. The server cannot produce these, because it does not hold folder private
  keys.
- **Unverified**: anything else (missing signature, an untrusted key, an invalid signature, a
  decryption that does not match, an inconsistent authorship claim).

**What happens to Unverified items**
1. Never written into a sync folder, and never opened or downloaded from the browser without a
   deliberate step by the user.
2. Never encrypted to. Nothing is created inside an unverified folder, no new version of an
   unverified file is uploaded, its keys are never used, and it is never moved (a move would sign
   it, finding 9).
3. **Never taken as gone.** An item turning unverified must not make the engine delete the local
   copy or upload a duplicate. It is **held** (Phase H): it stays in the engine's tree as it was,
   is not synced, and the user is told, in the same place as held removals.
4. Never blocking. One held item must not stop the listing of its folder or the change feed.
5. The user can accept an item they recognise, for old data signed by keys that can no longer be
   checked. The acceptance is recorded locally against the item's node-key fingerprint and
   signature digests, so a later swap does not inherit it. Records go in the vault
   (`DADrive.Secrets`), never in plain files.

**Network**
- Every request goes over HTTPS to `proton.me` or a subdomain of it, whatever URL the server hands
  out. Anything else is refused before it is sent.

## Phases

Each phase is its own feature branch from `main`, rebased and merged fast-forward only, after every
suite passes on both lab machines (ext4 and btrfs). Changes to Proton's code go in
`build/patches/<name>-NNNN-<what>.patch` and are applied by `build/fetch-upstream.sh`; SDK patches
change the packages in `upstream/feed`, so the lock files are updated with them. Prefer DA Drive-side
code (DA Drive builds its own DI container in `src/DADrive.Core/Backend/ProtonAccount/ProtonApi.cs`;
a registration made after `.AddFileSystemClient()` wins) and keep patches small.

| Phase | What | Size | Status |
|---|---|---|---|
| A | Quick fixes: HTTPS-and-Proton-only requests; no accepted manifest failures (done right after Phase 0's stand-in Drive, which its tests need) | S | Done |
| 0 | A hostile test server and the attack tests | L | Done: every row of the table has a test except G1 (Phase 4) |
| 1 | Trusted keys at one point | S-M | Done (patch 0006, `TrustedAddressKeys`; A4, A4b, A5, A5b, C3 pass) |
| H | A held state in the engine | M-L | Done for items that cannot be decrypted (patch 0007; R1 passes); verification failures join in Phase 2 |
| 2 | Let verification decide | M | Legacy path done (patch 0008; A2, B2b, B3, E4 pass); SDK path done (patch sdk-0001; A1, A2 and A3 on the SDK's reads pass); "Check my Drive" done; B4 passes; root share pin not needed (see below); the accept step to do |
| 3 | Names and metadata | M | Done (2026-12-01): media type (E1), SHA-1 (E5), text direction, signature times (D1, D2, D4), signed size and time only (E2, E3, patch 0012) |
| 5 | Guards for what already passes | S | Done (2026-12-01): B1, B2, C4, D3, F1 tests; both audits; write-backs listed |
| 4 | Other people's keys and links | M | Before any sharing ships |
| R | Change records: a second key the server never sees, so a change no DA Drive of the user's made is held even if the server has the password (see [change-records.md](change-records.md)) | M-L | Done (2026-12-01) |

### Phase A: quick fixes (size S, do first)

- **Downloads that fail the manifest check are refused.** A windows-drive patch removes the
  `catch (DataIntegrityException) when GetIsDownloadCompleteWithVerificationIssue()` in
  `SdkRemoteFileRevision.cs:109-112`, so the failure reaches the engine as `IntegrityFailure` and
  the browser as an error. Prove with tests that a refused download leaves nothing in the sync folder
  (no partial file, no temporary file) and does not touch an existing local copy. Until Phase 2's
  accept step exists, a genuinely old file whose manifest cannot be checked (for example signed by a
  key that has since been removed) cannot be downloaded; the error must say why.
- **Only HTTPS to Proton.** A handler added to every HTTP client DA Drive builds (all of Proton's
  clients, SDK ones included, come from DA Drive's `IHttpClientFactory`) refuses any request that is
  not `https` to `proton.me` or a subdomain. This covers the server-supplied storage URLs
  (finding 11). Check that it sits outside the TLS pinning handler and before any handler that adds
  credentials.
- Tests: a fake storage URL with `http://`, and one on another host, are refused before anything is
  sent; a download with a failing manifest leaves the sync folder untouched.

### Phase 0: a hostile test server (size L)

`tests/DADrive.Core.Tests/FakeProton.cs` stands in for Proton below Proton's own HTTP pipeline. It
covers sign-in, the session, the account and its keys, volumes and the change feed, but cannot yet
answer for even the root folder. Extend it into a stateful Drive server:

- Serve what both paths call (checked in the SDK and legacy code):
  - listing: `GET v2/shares/my-files`, `GET v2/volumes/{v}/folders/{l}/children` (paged by
    AnchorID), `POST v2/volumes/{v}/links` (batched link details), `GET shares/{id}`, and the legacy
    `shares/{s}/links/{l}` and `shares/{s}/folders/{l}/children`;
  - new file: `GET volumes/{v}/links/{l}/context`, `POST v2/volumes/{v}/files`,
    `GET v2/volumes/{v}/links/{l}/revisions/{r}/verification`, `POST blocks`, the storage upload
    (`POST <BareUrl>` with `pm-storage-token`), `PUT v2/volumes/{v}/files/{l}/revisions/{r}`, and
    cleanup `POST v2/volumes/{v}/delete_multiple` (plus the `files/small` variant if its feature
    flag is on; DA Drive keeps every feature flag off);
  - new version: `POST v2/volumes/{v}/files/{l}/revisions`, the same block, storage and commit
    calls, and `DELETE …/revisions/{r}` on a conflict;
  - download: `GET v2/volumes/{v}/files/{l}/revisions/{r}?FromBlockIndex=&PageSize=&NoBlockUrls=0`
    (paged), `GET <BareUrl>`, and `POST volumes/{v}/thumbnails`;
  - folders, moves, renames and trash on the legacy path, and the events.
- Let **DA Drive create the data itself** through the real client: volume, folders, uploads,
  renames. The stored records are then genuine, and each attack is a mutation of them. The server
  does no crypto of its own except in the attack helpers.
- Add tampering hooks for the attacks below. The test helpers need to encrypt to a node's public
  key, sign with keys the "server" makes, and rewrite stored fields.
- A3 and similar tests need a cold client (a new process or a fresh SDK client): a file created in
  the same session is served from the SDK's in-memory cache (`NewFileDraftProvider.cs:166`).
- Keep the test rules from the project memory: nothing reaches Proton, the real keyring or the
  session bus.

Write the attack tests next. Most should fail on `main` today; that failing run is the record of the
starting point, so keep its output in the branch's first commit message. Every attack test also
asserts that nothing in the sync folder was deleted or overwritten, nothing was uploaded under a key
the server knows, and syncing of the rest of the Drive carried on.

| Test | Column | Attack | Expected |
|---|---|---|---|
| A1 | 1 | Root share passphrase replaced (encrypted to your address key; unsigned, or signed with a server key) | Refused; nothing uploaded; local files untouched |
| A1b | 1 | A different share made the root of the key chain | Refused |
| A2 | 1 | Key of an existing empty folder replaced (as if created on another device) | Nothing created in it; local files there stay local; user told |
| A3 | 1 | Content key packet of an existing file replaced | Local edit not uploaded; file held |
| A3b | 1 | Node key of an existing file replaced (new key, passphrase to the parent's public key) | Local edit not uploaded; file held |
| A4 | 1 | Extra address key, token unsigned or signed by a server key, marked primary | Key ignored; never used to encrypt |
| A4b | 1 | Address key token that does not decrypt | That key ignored; the account still loads |
| A5 | 2 | Extra public key listed for your own address on the addresses endpoint (one that does not unlock) | Signatures by it rejected |
| A5b | 2 | Your own email in different capitals on an item, with `keys/all` answering a server key | Signatures by it rejected |
| B1 | 9 | Planted file "signed by you" with a server key | Held, not written to disk |
| B2 | 9 | Planted anonymous file (name and passphrase not signed by the parent key) | Held |
| B2b | 9 | Your email on the link, revision email blanked (manifest checked against the node key alone) | Held |
| B3 | 10 | Planted folder with children | Held; nothing uploaded into it; the rest of its parent folder still syncs |
| B4 | 9 | Planted anonymous item moved by the user | Move refused; never re-signed with your key |
| C1 | 6 | Blocks reordered, dropped, duplicated, last block cut | Refused; no partial file left in place |
| C2 | 6 | Manifest signature removed | Refused |
| C3 | 6 | Manifest signed with a server key under your email | Refused |
| C4 | 5 | A block as a legacy packet without integrity protection | Refused |
| C5 | 6 | Thumbnail replaced | Not shown |
| D1 | 7 | Names of two items in one folder swapped (Phase 3) | Detected on at least the item given the older name |
| D2 | 7 | An item's name rolled back to an earlier one (Phase 3) | Detected |
| D3 | 7 | Item's records moved under another folder | Decryption fails; held (passes today; regression test) |
| D4 | 7 | A file's current version rolled back to an older one (Phase 3) | Detected |
| E1 | 8 | MIME changed to `application/vnd.proton.doc` | Local name unchanged |
| E2 | 8 | Server size or modification time changed; signed attributes present | Signed values used |
| E3 | 8 | Signed attributes missing, or corrupted so they do not decrypt | Values treated as unknown, not used for any decision that can lose data |
| E4 | 8 | Signature email changed to another address | Unverified |
| E5 | 8 | `ChecksumVerified` set by the server | Not taken as a verification |
| F1 | 11 | Same file uploaded twice | Different ciphertext and block hashes |
| G1 | 2 | Pinned contact key changes (Phase 4) | Sharing to them stops; user warned |
| N1 | - | Storage URL with `http://`, or on another host | Refused before sending (Phase A) |
| R1 | - | One held item in a folder of many | The other items in that folder and the change feed keep syncing (Phase H) |

### Phase 1: trusted keys at one point (size S-M)

- A DA Drive decorator for `IAddressKeyProvider` (public interface, registered as a singleton at
  `Configuration/ApiClientConfigurator.cs:245`; patch 0004 lets DA Drive build the internal inner
  provider). It must:
  - for your own addresses, return only keys with `PrivateKeyIsUnlocked`, from DA Drive's own view
    of your addresses (fetched through the internal `IAddressApiClient`, as the interface cannot
    list them and drops disabled addresses and inactive keys);
  - for other addresses, return the pinned keys (none until Phase 4), never `UnverifiedAddress` keys;
  - compare emails case-insensitively;
  - filter `GetAddressAsync`, `GetUserDefaultAddressAsync` and `GetAddressKeysAsync` too, so a server
    key can never become the primary key.
- A small windows-drive patch to `GetPassphrase` and `TryUnlockAddressPrivateKey`
  (`AddressKeyProvider.cs:241-287`): require a valid user-key signature on the address-key token,
  and skip (not throw on) a token that does not decrypt.
- Record the root share at sign-in in the vault and refuse any other as the root of the key chain.
- Phase 1 changes what the checks conclude; nothing is refused until Phase 2 (except downloads, whose manifest
  check is already enforced since Phase A).
- Passing (with Phase 2): A4, A4b, A5, A5b, C3.
- **Done 2026-11-30.** Patch 0006 keeps only address keys that unlock, requires a user-key signature on a
  key's token, and skips (rather than failing on) a token that does not decrypt or a key that does not unlock.
  `TrustedAddressKeys` answers public-key questions from the user's own unlocked keys only, compares emails
  case-insensitively, and returns no keys for anyone else (never `keys/all`). A4, A4b, A5, A5b and C3 pass.
- **Known limit:** Proton's provider loads only *active* address keys. Items signed with a key the user has since
  rotated out will count as unverified once Phase 2 enforces verification, and need accepting. A new account is
  unaffected; an older one may not be. Including inactive (but unlocking) keys for verification only is a
  possible later patch.

### Phase H: a held state in the engine (size M-L)

The engine must be able to keep an item it will not sync, without deleting it and without stopping.

- **Per-item isolation.** In the legacy listing (`RemoteFileSystemClient.EnumerateAsync`) and in the
  event batch processing (`RemoteEventLogClient.cs:274-286`), a child that fails to decrypt or to
  verify no longer aborts the listing or the batch. It is returned as a **held placeholder**: its ID,
  parent and a held flag, no name or content.
- **The engine keeps placeholders as they were.** A held item's node stays in the remote tree with
  its last known state (or, if never seen, is not added), is never propagated, never counted as
  absent, and never reaches `DeletionDetection`. This is a windows-drive patch in the Adapter's
  enumeration and event processing, kept as small as possible; it must not reuse the exclusion
  filter (which deletes).
- **The exception for verification failures** derives from `CryptographicException`, carries the
  link ID and the reason, and is never mapped to `ObjectNotFound`.
- **Cache:** a node that becomes unverified is evicted from `RemoteNodeService`'s cache, and keys are
  re-checked before an item is used as a parent for create, move or decrypt.
- **DA Drive side:** a registry of held items in `DADrive.Sync.Safety`, shown in the app next to the
  held removals, with the reason; and, as a backstop, `RemovalGate` refuses local removals of items
  in the registry (this needs the local-to-remote mapping from the engine's synced tree).
- Passing: R1, and the "held, not deleted" half of every B and A test.
- **Done 2026-11-30 (patch 0007).** In the folder listing and the change feed, an item that cannot be decrypted is
  held instead of ending the listing or dropping the batch. The listing returns it as a placeholder (`NodeInfo.IsHeld`,
  no name); the engine's child step keeps a known node exactly as it was (ticked off, marks cleared, so not counted as
  gone and not looked at again) and adds nothing for an item it never saw. Proton's client reports each held item
  through `IHeldItems`, which DA Drive implements (`HeldDriveItems`): the app shows them, and the Drive page lists them
  as unreadable items. Tests: R1 in a listing, in the change feed, and through a full rescan forced by the server (with
  the held item left out instead of kept, that test sees the local copy moved to the Trash).
- **Not done yet:** verification failures do not throw until Phase 2, so they are not held yet; the node cache
  (finding 12) is not yet cleared for held items; and `RemovalGate` does not yet refuse local removals of held items
  as a backstop (the engine itself no longer produces them).

### Phase 2: let verification decide (size M)

- **Legacy path:** make the signature failures in `RemoteNodeService.cs` (share, passphrase, name,
  hash key, content key) and in `ExtendedAttributesReader.cs` throw the Phase H exception, following
  the trust policy. Keep the anonymous rule, but require it consistently across fields.
- **SDK path** (about 120-200 lines over 7-9 files): check `PassphraseSignature` in `ShareCrypto.cs`
  and its three callers; in `DtoToMetadataConverter` (`BuildFileMetadata` 304-314,
  `BuildFolderMetadata` 421-431) set `Key`, `HashKey`, `ContentKey`, both session keys and
  `PassphraseForAnonymousMove` to null when verification fails, so the existing null checks stop
  every use (`NodeProvider.cs:230-233,273`, `FolderOperations.cs:160-161`,
  `NewRevisionDraftProvider.cs:43`, `RevisionOperations.cs:43-44`, `NodeMoveOperation.cs:267-271`,
  `FileOperations.cs:151`); record extended-attribute failures; add a policy hook (an interface wired
  through `ProtonDriveClient`) for "anonymous allowed" and "accepted by the user".
- **Content key:** verify against the node key only; the author's keys do not belong there. Enforce
  the node passphrase signature, which is what actually ties a node key to its author.
- **Moves:** never move an unverified item; never re-sign a passphrase that failed.
- **Engine and app:** held items appear with held removals, with a plain reason ("could not confirm
  this was uploaded by you") and an accept action following the trust policy. Follow the never-freeze
  rule: verification and accepting go through the daemon, not the UI thread.
- **Drive browser** (`src/DADrive.Core/Backend/ProtonAccount/ProtonDriveBrowser.cs`): show
  unverified items marked, refuse to download them without the accept step, and refuse create,
  upload and move actions inside or on them.
- Passing: A1, A1b, A2, A3, A3b, B1, B2, B2b, B3, B4, E4.
- **Legacy path done 2026-11-30 (patch 0008).** A failed signature on the share, an item's key passphrase, its name,
  a folder's hash key, a file's content key or readable extended attributes, or an item anonymous in some parts and
  signed in others, now raises `UnverifiedNodeException` (a `CryptographicException`), so the item is held (Phase H)
  instead of synced. Since every SDK upload, new version and download first reads the item (or its folder) through
  the legacy path, this already stops encrypting to a swapped folder key or uploading into a planted folder. Tests:
  B3 (planted folder held, nothing goes into it), A2 (a folder whose key the server replaced gets nothing the server
  can read; before the patch the letter put in it was readable by the server), E4, B2b.
- The content key is still checked against the file's own key **and** its author's address keys, against the note
  above: Proton's older clients signed it with the address key, and since Phase 1 those can only be the user's own
  unlocked keys, so this costs no security and keeps old data readable.
- **SDK path done 2026-11-30 (patch `sdk-0001`).** The SDK now refuses, with `UnverifiedNodeException` (a
  `CryptographicException`, thrown before anything is cached), an item whose key passphrase, folder hash key, name,
  content key or readable extended attributes fail their check, or that is anonymous in some parts and signed in
  others; and a share whose passphrase is not signed by its creator, checked with the keys the account client gives,
  which since Phase 1 are only the user's own. Tests, each run first against the unpatched SDK to see the attack work,
  with the stand-in Drive showing the SDK's reads a different item than the checked path sees
  (`FakeDrive.ShowSdkOtherwise`):
  - **A2** (SDK view): a folder shown with a key of the server's; before the patch the letter put in it was readable by
    the server.
  - **A3** (SDK view): a file shown with a content key of the server's (also on the upload verification call); before
    the patch the next edit was committed as a new version under that key.
  - **A1**: a share of the server's making named as the root of the SDK's key chain, with the path down to the folder
    remade below it as anonymous uploads, so that every item checks out against the key above it and every one of
    those keys is the server's. Only the share's signature gives it away; the test checks that this is what refused it.
- **Packages made reproducible on the way.** Patching the SDK showed that `dotnet pack` stamps each package with the
  time it was made, so rebuilding the upstream chain gave packages that the lock files (which pin each package's hash)
  refused. `build/build-upstream.sh` now maps build paths away (`ContinuousIntegrationBuild`) and rewrites each package
  with one fixed time (`build/normalize-nupkg.cs`). The native crypto library is not yet checked for being identical
  when built on another machine (Rust embeds paths).
- **Dry run done 2026-11-30.** "Check my Drive" (Account page) lists every held item, with the folder it is in and a
  plain reason, by listing every folder through the checked path without syncing anything. It does not check
  manifests (that needs each version's block list); downloads still do.
- **Moves (B4) done 2026-11-30.** DA Drive moves and renames through the legacy client, which reads the item through
  the checked path first, so an item that fails (an "anonymous" one signed with a key of the server's, in the test)
  is refused before anything is sent: it is neither moved nor signed with the user's key. The browser now says so in
  words; Proton's client said only "Unknown". (The SDK's move, which DA Drive does not use, would also refuse it, since
  `sdk-0001` refuses the item when it is read.)
- **Root share pin (A1b): not built, on purpose.** With the share signature check, the SDK accepts as the root of its
  keys only a share whose key the user signed. A server could still name another of the user's genuine shares (a
  shared folder's, say), but every key below it is then the user's, and the server cannot make items that check out
  under it without those keys: a planted item fails its signature, and a real item re-parented under it fails to
  decrypt. Pinning the share recorded at sign-in would add nothing that a test could show, so it is left out unless
  something changes that reasoning.
- **Runs on real accounts (2026-11-30).** On one account, "Check my Drive" stopped at once: "My files" itself was held,
  its hash key signed with the user's address key ("NoVerifier" against the folder's key alone). Proton's older apps
  signed hash keys that way, as they did content keys, and the SDK already accepts both; patch 0008 now checks hash
  keys against the folder's key and the author's (trusted) address keys. The check also gave up on a large folder
  after 60 seconds; it now reads item by item, gives a folder up only after two minutes without a next item, and
  tries failed folders again at the end. The second run read the whole Drive and held nothing: no unsigned names or
  hash keys from Proton Drive's early days, and no keys that could not be found.
- **Accept step: deferred.** On the evidence of the accounts tested, it is not needed yet. It stays on the list for
  accounts that do hold such items, after the hardening below.

### Phase 3: names and metadata (size M)

- **Name swaps and rollbacks (column 7).** Proton's signed name does not say which item it belongs to,
  so a full fix needs Proton to change its format. Do not add custom fields to Proton's data to get
  round this: other clients would not keep them up to date, and that goes against Proton's rules for
  third-party apps. Detect instead:
  - A real rename always carries a new signature. Remember, per item, the creation time of its
    current name signature (in the vault; times and item IDs only, no names). Refuse a name whose
    signature is older than the one already seen.
  - Without stored state: a name signature should not be much older than the item's own passphrase
    signature. Allow for clock differences between devices (start with 24 hours, and tune it on real
    data), and treat a breach as Unverified.
  - **Signature times are already available below C#.** proton-rpgp keeps the signature's creation
    time (`signature/message.rs:22-34`, read from the hashed area only), and the FFI already exports
    `pgp_verification_result_signature_info` (`proton-crypto-ffi/src/pgp/verify.rs:403-446`, also for
    encrypted+signed messages) and `pgp_verification_result_all_signatures` (:448-481). Only the C#
    wrapper is missing: `PgpVerificationResult.GetSignatureDetails()` and `GetAllSignatures()` both
    throw `NotImplementedException`, and `PgpSignatureDetails` has only `KeyId`. A dotnet-crypto
    patch of about 50-70 C# lines (and tests) binds them. Use the time only when the verification
    status is `Ok`: on failure the FFI still fills it, unauthenticated. The FFI's signature
    fingerprint is always empty (a proton-rpgp TODO), so identify keys by checking against the
    trusted set, not by the reported key ID.
  - The same stored times catch a file whose current version is rolled back to an older one (D4).
- **Metadata (column 8):**
  - Never use the server's MIME type for local names or decisions. For the Proton Docs and Sheets
    mapping in `RemoteFile.cs:30-34`, find a signed or structural signal (for example, Docs have no
    content blocks) or leave names alone.
  - Use only signed extended attributes for size and modification time. Where they are missing or
    unreadable, show "unknown" in the browser and make sure the engine's fallback to server values
    can only cause a re-download, never a local delete or overwrite (the downloaded content itself
    is verified). Do not accept a size match on `SizeOnStorage`.
  - Ignore the server's `ChecksumVerified` flag; verify the checksum locally.
  - Check thumbnails against the manifest, or do not show them.
  - Author: verified in Phase 2. Show creation times from signatures, or not at all.
- Passing: C5, D1, D2, D4, E1, E2, E3, E5.
- **Done 2026-12-01.**
  - Size and time (E2, E3, patch 0012): an item's time is the one in its signed attributes, or unknown; Proton's
    client fell back to the link's own time, which is the server's. Unknown, the Drive page shows no time and a
    download keeps the time it was written. The size was already the signed one or unknown. Tests: E2 (the server's
    size and time changed, the signed ones shown and the copy here untouched), E3 (attributes left out, or a message
    the client cannot open: no size or time shown, the copy here untouched, and the next edit goes up as a version).
    Before the patch the Drive page showed the server's time.
  - The engine decides whether a remote file's content changed by its version ID alone, so the server's size and
    time never decided a download or an upload. Its check before changing a remote file still accepts the server's
    size where no signed size exists; the version ID check before it is the one that decides, and dropping the
    fallback would leave files without a signed size stuck.
  - Attributes that are not an OpenPGP message at all make the SDK refuse the whole answer it was in, so new versions
    of that file wait (nothing is lost, and a server can refuse uploads anyway).
  - Thumbnails (C5): DA Drive never fetches or shows them.
  - Name hashes: not signed, so a server that swaps two names swaps their hashes too; checking a hash against its
    name would catch nothing. Left out on purpose.
  - "Claimed" values: after patches 0009 and 0012, every size, time, SHA-1 and media type that reaches DA Drive's own
    code is a signed one or unknown, so no separate type is needed.

### Phase 4: other people's keys and links (size M; needed before any sharing ships)

- A pinned-key store (in the vault): pin a contact's key the first time it is seen, show its
  fingerprint in Settings for comparing out of band, and treat a changed key as unverified until the
  user accepts it. If Proton's signed key lists turn out to be usable, accept a rotation signed by an
  already pinned primary key without asking. Full Proton Key Transparency is a larger, separate piece;
  there is no C# version of it in the sources this project builds on.
- Rule for later: nothing that encrypts to another person's key (sharing, invitations) ships without
  the pin check.
- Rule for later (column 4): if public links are built, the link secret stays in the URL fragment as
  Proton's format already does, and is never sent to any server.
- Passing: G1, and A5 for other people's addresses.

### Phase 5: guards for what already passes (size S)

- Regression tests C1, C2, C4, D3, F1.
- Never import a server-supplied key with `PgpPrivateKey.Import` without a passphrase (it skips the
  secret/public match check).
- Discard streamed plaintext when a decryption stream ends in an error (SEIPDv1 streaming emits
  plaintext before the MDC check).
- **Done 2026-12-01.**
  - Tests: C4 (the same data encrypted by hand with and without the integrity check: read with it, refused without,
    on both the SDK's block path and the key-based path names and passphrases take; gpg reads the hand-made legacy
    packet, so it is well formed), D3, F1, and B1 and B2 for files (a whole file of the server's making, readable with
    its own keys, held; the same file signed with the user's key syncs). C1 and C2 were already there.
  - Key import: the only import without a passphrase is the SDK's own cache of keys it has already unlocked
    (`PgpPrivateKeyJsonConverter`), and that cache is in memory (`SqliteCacheRepository.OpenInMemory`). No key from
    the server is imported that way.
  - Streamed plaintext: every download (sync, the Drive page, restores) goes to a temporary file that takes the real
    name only after the whole content has been decrypted and checked; a failure deletes it.
  - Write-backs the server can trigger, listed across Proton's sync code and SDK: neither has the web app's start-up
    repairs (no share migrations, no new hash keys for items the server lists, no re-signing of existing keys).
    What is left: the main volume made at sign-in when the server lists none (every key made here, the share's
    encrypted only to the user's own keys: A4); moving an item uploaded anonymously signs its passphrase with the
    user's key, but only after it checks out against its folder (B4); conflict handling writes the user's own data
    with the user's keys. During an upload the SDK deletes a draft the server names as left over from an earlier
    try of this client; that needs no key, so it gives a server nothing it cannot do to its own storage, and is left
    as it is. Key algorithms are fixed in code throughout; a server chooses only which of the user's (trusted) keys
    are used.
  - Rule for later: any repair or migration DA Drive takes on runs only on items that check out.
- Proton's encryption model change: when DA Drive adopts it, record per item the newest format it has
  been seen in, and refuse an older format for that item afterwards (paper section 4.2). Generate new
  keys locally with fixed algorithms; never let a server answer choose them.
- Sign-in goes through Proton's web page, so it is outside the paper's scope (it excludes code served
  by the provider) and outside this plan.

## Work order (2026-11-30)

All the hardening comes before any trial run on a real account. In order:

1. Address-key flags: no signature checked with a key marked compromised, nothing encrypted to one marked obsolete.
   (Proton's C# code passes the encryption flag where the verification flag belongs, `Sdk/SdkAccountClient.cs:60-61`,
   and its `AddressKeyFlags` enum gives the third flag the value 3, overlapping the first two.)
2. Overlapping Drive folders refused, as overlapping local ones are.
3. Phase 3: signature times, name swaps and rollbacks, file version rollbacks, name hashes, metadata, bidi controls.
   Done 2026-12-01 (see Phase 3).
   3b and 3c done (2026-12-01): the times of name signatures and of each file's signed details are remembered per item
   (`SignatureTimes`, in the vault: IDs and times only), and one older than seen, beyond an hour, holds the item
   (patch 0011, with a dotnet-crypto patch binding the signature details the native library already gave). The
   stateless check (a name much older than the item's own key) is left out on purpose: Proton re-signed item keys in
   past migrations without re-signing names, so on an older account it would hold genuine items. A version restored
   on purpose in the web app is held too, until the accept step lets the user keep it.
   The clock is settled first (review H1, done 2026-12-01): OpenPGP dates and checks at Proton's servers' time, as
   Proton's apps expect (they allow no difference at all), but never more than ten minutes from this computer's clock
   (`ProtonClock`); a greater difference is shown to the user. So a server can move signature times by ten minutes at
   most, which is the resolution Phase 3b's comparisons of signature times can rely on.
4. Phase 5: the guards, and the audit of write-backs the server can trigger. Done 2026-12-01.
5. Every encrypted block checked in full before upload (integrity plan). Done 2026-12-01 (patch `sdk-0002`).

Found on the way (2026-12-01), to fix with the app items: a Drive page download right after the file changed elsewhere
gives the version before, until the change feed has told of the change (about 90 seconds). Proton's client keeps the
items it has read by ID (`RemoteNodeService`, and the SDK's own cache for downloads) until an event replaces them; the
download takes the revision from there. The version given is a real, checked one, so nothing is damaged. A fix needs both
cached items dropped (or read afresh) before a Drive page download: a patch, as neither cache can be reached from outside.
Reading the item from a fresh listing alone is not enough, and can make the SDK's own metadata check fail.

Then the readiness work: a tray icon like the other DA apps' (StatusNotifierItem, with a menu and a notice when no
tray host is running) together with starting at login, and a lab run of a first upload at a realistic scale.
Phase 4 applies only if sharing is ever built; until then its rule stands: nothing is encrypted to another person's
key.

## Ideas from Proton's web app and JavaScript SDK (2026-11-30)

Proton's web app (WebClients `main` at `f0e3425`, `applications/drive`, `packages/drive-store`,
`packages/key-transparency`) and the JavaScript SDK it uses (sdk tag `js/v0.24.0`, `39933bb`,
`client/js/src`) were read for anything this plan lacks. The JavaScript SDK enforces no more than the
C# one: it records verification results and leaves every decision to the app. The web app asks the
user before downloading an item whose check failed, but offers "Download anyway", and is weaker than
this plan elsewhere (below). Paths are relative to those roots.

**Into Phase 2**
- **Old data that was never signed.** The web app accepts an unsigned name if the item was created
  before 2021-01-01 and an unsigned hash key before 2021-08-01 ("The hash was not signed until Beta
  17", `legacy/store/_links/useLink.ts:536-541, 735-739`). The creation time is a server field, so
  DA Drive must not copy this; such items are held and need the accept step. An older account may
  have many.
- **A dry run before enforcing.** Both the web app (`modals/DiagnosticsModal`) and the JavaScript SDK
  (`diagnostic/sdkDiagnosticBase.ts:115-330`) can walk the whole Drive and report what fails. Build a
  "Check my Drive" pass that runs the Phase 2 checks on metadata only and lists what would be held,
  without syncing, and have the user run it on an older account first.
- **Accept by reason.** The JavaScript SDK keeps "missing signature", "verification keys not
  available" and "signature invalid" apart (`internal/errors.ts:17-43`). Store the reason on each held
  part; offer Accept for a missing signature or a key that cannot be found, warn more strongly for an
  invalid one, and never accept a decryption failure or a block-hash mismatch.
- **Moves (B4).** The JavaScript SDK re-signs a passphrase on move only when its key author verified
  as anonymous (`internal/nodes/nodesManagement.ts:160-170, 251-260`). The web app's legacy move
  re-signs whatever the check said (`legacy/store/_links/useLinksActions.ts:137-175`): finding 9 again.

**Into Phase 1 (follow-up)**
- **Key flags from the signed key list.** The web app does not verify with keys lacking
  `FLAG_NOT_COMPROMISED` (`packages/shared/lib/keys/keyFlags.ts:23-29`, `publicKeys.ts:201-205`) and
  checks the server's key list against the address's signed key list (SKL: fingerprints, flags,
  primary; `packages/key-transparency/lib/verification/verifyKeys.ts:67-99`). Read your own keys'
  flags and primary key from the SKL, verified with a trusted key, never from the plain flags in the
  address list; do not verify with keys marked compromised or encrypt to ones marked obsolete. Check
  first what the C# address client exposes.
- The web app's legacy path, for your own email, falls back to the server's `keys/all` answer when
  your enabled keys do not verify (`legacy/store/_crypto/useDriveCrypto.ts:97-130`). DA Drive already
  refuses that (Phase 1).

**Into Phase 5**
- **Write-backs the server can trigger.** At every start the web app asks the server for "unmigrated"
  shares and encrypts each one's session key to the root folder's key (`containers/MainContainer.tsx:152`,
  `legacy/store/_shares/useShareActions.ts:143-200`), and makes new hash keys for nodes the server lists
  (`legacy/store/_sanitization/useSanitization.ts:13-51`). List every such repair or migration in
  windows-drive and the SDK, allow it only on verified items, and add an attack test. (Done with Phase 5: neither
  has such repairs; see there.)

**Into Phase 3**
- **Bidirectional text.** The web app wraps claimed emails in `<bdi>` (`modals/DetailsModal/authorship.tsx:123-126`).
  Neutralise bidi control characters in names and emails shown in the app, so a name cannot disguise
  its extension or reorder a warning.
- **"Claimed" values.** Both SDKs name unverified values `claimedSize`, `claimedModificationTime`,
  `claimedDigests` (`internal/nodes/extendedAttributes.ts:44-52`). Use a `Claimed<T>` type in DA Drive's
  own code for size, time, SHA-1, MIME type and server times, so no decision uses them by accident.
- **Proton Docs (E1).** Docs made by the JavaScript SDK sign an empty manifest
  (`internal/sharingPublic/nodes.ts:29-33`). A revision with no blocks and a verified empty manifest
  may be the structural signal Phase 3 needs; check on the test account whether all Docs look like that.

**Into Phase 4**
- Never encrypt to another person's key because an event said so: the JavaScript SDK encrypts a share
  key to freshly fetched keys on a `ConvertibleExternalInvitations` event, without the user
  (`internal/events/apiService.ts:89-91`, `internal/sharing/sharingManagement.ts:660-745`).
- Never show a claimed author or sender without an "unverified" mark, and never accept an invitation
  automatically (the web app does, `containers/useRedirectOrAcceptInvitation.ts:63-68`).
- Proton Contacts can pin a contact's keys in a vCard signed by the user's key
  (`packages/shared/lib/keys/publicKeys.ts:163-215`); Drive's web code does not use them. Phase 4 could
  read these pins instead of keeping a separate store.
- Key Transparency: checking it read-only is feasible: epochs, a certificate chain with
  certificate-transparency checks, a VRF proof and Merkle proofs (about 2,900 lines of TypeScript in
  `packages/key-transparency`). It only exposes a server that shows different keys to different
  people if the key's owner audits their own keys. Still out of scope; reconsider with Phase 4.

**Rules kept (privacy)**
- Never report verification or decryption failures to Proton. The web app sends counters by entity
  and key type (`packages/drive-store/store/_crypto/integrityMetrics.ts`) and Sentry reports with
  share, link and revision IDs (`legacy/store/_links/useLink.ts:710-760`), and the file extension of
  every failed download (`modules/download/utils/handleError.ts:28-37`). A tampering server would learn
  it had been noticed.
- Never call "recently accessed" (the web app reports opened files, `modals/preview/usePreviewState.ts:91`),
  never send content hashes for malware scanning (`modules/download/malwareDetection/malwareDetection.ts:55-78`),
  and keep the SDK's telemetry sink local, without IDs, error text or exact sizes.

**Not adopted**
- Exemptions based on server-supplied times (above). Downloads that skip the checks (the web app's
  search, public pages, video streaming and seekable streams). Thumbnails shown before they are checked.

**Open:** the web app has a `proxyDriveClientWithSDKMismatchDetection.ts` (in `packages/drive`, not
read). If it compares legacy and SDK answers, the same cross-check would suit DA Drive's two paths.
Long-term, the change feed could become a hint only (as in the JavaScript SDK, whose events carry IDs
and the item is then read through the checked path), so the feed and the listing cannot disagree; that
is a large engine change.

## Order and checks

1. Phase A.
2. Phase 0: the harness and the attack tests (most red).
3. Phase 1, Phase H, then Phase 2: the confidentiality and injection fixes.
4. Phase 3, then Phase 5.
5. Phase 4 when sharing work starts.

After each phase, all existing suites pass on both lab machines, and the AppImage check still builds
byte-identical output (`build/check-appimage.sh`).

Before the first run of Phases 1-2 against a real account, say what to expect. A new account should
show no held items. An older account may show held items from old data, which can be accepted one by
one. Watch that run: a held item caused by a bug in the checks must not
lead to a delete anywhere.

When done, update `README.md` ("Rules this project holds itself to"). Report the final state as a copy
of the table at the top, with the test names that prove each row, and state plainly that column 7 is
detected, not prevented, and that columns 12 and 13 cannot be fixed by a client.

## Out of scope

- Columns 12 and 13. Do not send a generic MIME type to hide file types: it breaks icons and previews
  in Proton's own apps, and sizes and times would still be visible.
- Key Transparency (see Phase 4).
- Anything in Proton's web sign-in page.

## Review (2026-11-30)

The first version of this plan was checked claim by claim against the pinned sources. What changed:

- **Column 6 was marked as passing; it fails.** windows-drive accepts a download whose manifest
  signature failed (finding 5). Phase A fixes it.
- **The plan's shortcut ("make verification failures throw the existing decryption exception and the
  engine skips the item") does not hold.** One such item fails its folder's whole listing and stalls
  the change feed for the volume. Phase H (a held state in the engine) replaces it.
- **Column 1 is worse than stated**: a server key can become your primary address key and receive
  new share passphrases; the whole node key of a file can be swapped, not only its content key.
- **Phase 3's crypto work is smaller**: the Rust FFI already exports signature times; only C# is
  missing.
- **Test A5 was wrong as written** (your own address's keys do not come from `keys/all`); replaced
  by A5 and A5b. A4 today causes a denial of service rather than an ignored key; A4b added.
- **Added**: the content-key check's limits (finding 7), per-field authorship downgrade (8),
  laundering by move (9), forced metadata fallbacks, the server's checksum flag and unchecked
  thumbnails (10), unchecked storage URLs (11), the node cache (12), rollback of a file's version
  (D4), and the removal gate's limits as a backstop.
