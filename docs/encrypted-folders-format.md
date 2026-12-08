# The format of an encrypted folder

Everything needed to open an encrypted folder without DA Drive, given the DA Drive code. The
[plan](encrypted-folders-plan.md) says why each choice was made; this page says only what the
bytes are. [`tools/dadrive-decrypt.py`](../tools/dadrive-decrypt.py) is this page as a script,
on Python's `cryptography` package and nothing of DA Drive's.

All of it is standard constructions: HKDF-SHA-256 (RFC 5869), AES-256-GCM, AES-SIV (RFC 5297),
and for content the streaming encryption of Google's Tink (`AES256_GCM_HKDF_1MB`). Names and
content can be read with Tink itself, given the keys below as "raw" keys.

## The code

20 random bytes. Shown as 32 characters of Crockford's base 32 (`0123456789ABCDEFGHJKMNPQRSTVWXYZ`),
five bits to the character, most significant first, in eight groups of four joined by dashes.
When read: case does not matter, dashes and spaces are skipped, `O` is `0`, and `I` and `L` are `1`.

## Keys

```
code (20 bytes)
  └─ HKDF-SHA-256(key code, salt "DA Drive", info "folder keys v1", 32 bytes) ─► wrapping key

folder key (32 random bytes) and folder ID (16 random bytes), one of each per encrypted folder
  ├─ HKDF-SHA-256(key folder key, salt folder ID, info "content v1", 32 bytes) ─► content key
  └─ HKDF-SHA-256(key folder key, salt folder ID, info "names v1", 64 bytes)   ─► names key
```

The strings are ASCII, without a terminator.

## The header file

A file called `.dadrive-encrypted` at the top of the encrypted folder, 82 bytes:

| Bytes | What |
|---|---|
| 0 to 4 | `DADRE` |
| 5 | The format's version: 1 |
| 6 to 21 | The folder ID |
| 22 to 33 | A random nonce |
| 34 to 65 | The folder key, encrypted |
| 66 to 81 | The tag |

The folder key is encrypted with AES-256-GCM under the wrapping key, with the nonce, and with
bytes 0 to 21 as associated data.

On a recovery sheet the header is written as unpadded base64url of those 82 bytes (110
characters); spaces and line breaks in it are skipped.

### Version 2 for a chosen passphrase

Normalize the complete passphrase to Unicode NFC and encode it as UTF-8. Preserve case, spaces
and punctuation. Derive a 32-byte wrapping key using Argon2id version 0x13 with the random
16-byte folder ID as salt. The supported profile uses 262144 KiB of memory, three passes and
one lane. Readers check the profile before allocating memory.

The 91-byte header starts with `DADRE`, version byte 2 and the folder ID. Bytes 22–25 and
26–29 store the memory size in KiB and pass count as little-endian uint32 values. Byte 30
stores the lane count. Bytes 31–42 hold the random nonce, bytes 43–74 the encrypted folder
key, and bytes 75–90 the authentication tag. AES-256-GCM authenticates bytes 0–30 as
associated data. The recovery sheet encodes all 91 bytes as 122 unpadded base64url characters.
The folder key gives the same name and content formats as version 1.

Change records and the short code check must work between computers before either has a
folder ID. For these uses the same Argon2id profile takes as salt the ASCII text
`DA Drive passphrase records v3`, a zero byte, and the Proton account's user ID in UTF-8.
Its 32-byte result takes the place of the generated 20-byte code in the existing
domain-separated HKDF derivations. Salted with the account, the value the records' headers
carry lets a server test guesses against one account at a time, never against all users at
once, and does not show which accounts use the same passphrase. The recovery tools open
folders only, and do not need it.

A passphrase is one line: no line breaks, tabs or other control characters, and no space at
either end; one chosen is at most 1,024 bytes of UTF-8. It is taken in NFC wherever it is
used. The tools read it as typed, or as the first line of standard input without its line
end, up to 16,384 bytes.

DA Drive 1.0.0-rc.11 ran its service without the Unicode library, where normalizing does
nothing: a passphrase typed in decomposed form was stretched as typed. A reader that cannot
open a version 2 header with the NFC form tries the text exactly as given, when that differs.
Nothing is written that way.

## Names

Every name inside the folder (not the folder's own, and not the header file's) is the name's
UTF-8 bytes encrypted with AES-SIV under the names key, with one string of associated data:
`DA Drive name v1` followed by the folder ID. The result is the 16-byte synthetic IV followed by
the ciphertext, which is as long as the name.

That result is written as text in one of two forms, by the plain name's length:

- **Up to 175 bytes:** unpadded base64url (RFC 4648, the alphabet with `-` and `_`).
- **176 to 255 bytes:** 14 bits to the character, most significant first, each character being
  the one numbered U+4E00 plus those 14 bits (so U+4E00 to U+8DFF). After the last byte comes
  one 1 bit, then 0 bits to the end of the last character.

A name is at most 255 bytes, is not `.` or `..`, and has no `/` and no NUL in it. Text that is
not exactly what these rules give for some name (padding, stray bits, the other form for its
length) is not an encrypted name.

The same name always encrypts to the same text within one folder, wherever in the folder it is.

## Content

Each version of a file is encrypted on its own:

| Bytes | What |
|---|---|
| 0 | 40, the length of this header |
| 1 to 32 | A random salt |
| 33 to 39 | A random nonce prefix |
| from 40 | The segments |

- The file's key is HKDF-SHA-256(key content key, salt the salt, info `DA Drive content v1`
  followed by the folder ID, 32 bytes).
- The encrypted file is cut into segments of 1,048,576 bytes; the 40-byte header is part of
  the first. The last segment is as short as it needs to be.
- Each segment is its content encrypted with AES-256-GCM under the file's key, followed by the
  16-byte tag, with no associated data. So a full segment holds 1,048,560 bytes of content, and
  a full first segment 1,048,520.
- A segment's 12-byte nonce is the nonce prefix, then the segment's number (from 0, four bytes,
  big-endian), then one byte: 1 for the file's last segment, 0 for every other.
- An empty file is the header and one segment holding only a tag: 56 bytes. Apart from that,
  the last segment holds at least one byte of content: content that fills its segments exactly
  ends with a full segment marked as the last.

So for content of `p` bytes the encrypted size is `p + 40 + 16 × ⌈(p + 40) / 1,048,560⌉`, and
each size follows from the other.

## Opening a folder

1. Read the code, and derive the wrapping key.
2. Read the header (from the folder, or from the recovery sheet), and decrypt the folder key
   with the folder ID as part of the associated data. If that fails, it is another code's
   folder, or the header was changed.
3. Derive the content key and the names key.
4. For every item, decrypt each part of its path as a name. One that does not decrypt was not
   made by DA Drive for this folder.
5. For every file, read the 40-byte header, derive the file's key, and decrypt segment after
   segment. Only a file whose last segment decrypted, marked as the last, is whole.

Proton's web app gives a folder as a zip file. A name in the second form takes up to 465 bytes
in UTF-8, more than a Linux file system holds, so read the zip as it is and do not unpack it.

## The two tools that do this

- **`dadrive decrypt DOWNLOAD OUTPUT`**, part of DA Drive itself (the AppImage takes the same
  arguments). It needs no sign-in, no sync service and no network. `--header TEXT` or
  `--header-file FILE` gives the header from a recovery sheet when the download has none.
- **`python3 tools/dadrive-decrypt.py DOWNLOAD OUTPUT`**, with the same arguments bar
  `--header-file`, for when DA Drive itself is not at hand.

Both ask for the code on the terminal without showing it (or read it from standard input when
that is not a terminal), and never take it on the command line, which other users of the
computer can read. Both write to a folder that must not exist yet, give a file its name only
once it has opened to its end, and leave out and list every item that was not made by DA Drive
for the folder or was changed since. They end with 0 when everything opened, 2 when something
was left out, and 1 when nothing could be done. Nothing in a download decides where anything
is written: every path in the output is made of names that decrypted.

- **One encrypted folder a run:** the one whose header file is nearest the top of the download.
  Everything outside it, another encrypted folder included, is listed as left out, never
  passed over: "all opened" is said only of a download all of which was looked at.
- **An unpacked download** is read as plain files and folders only. Links are not followed (the
  header file's neither), and a folder that cannot be listed is said.
- **Ctrl+C** ends either tool within seconds, and leaves no file that is not whole.

## What is checked against what

- `tests/DADrive.Core.Tests/EncryptionVectors/tink.json`: names and content encrypted by Tink
  itself. DA Drive's own code must give the same bytes for the same keys, salt and nonce
  prefix, and must open Tink's.
- RFC 5297's two examples, and Project Wycheproof's 442 vectors for AES-SIV (key sizes of 256,
  384 and 512 bits).
- `tools/dadrive-decrypt.py` is run by the tests against folders DA Drive's code encrypted,
  and its output compared with that of `dadrive decrypt`, on machines that have Python 3 and
  the `cryptography` package.
