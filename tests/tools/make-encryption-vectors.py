#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Makes the test vectors for encrypted folders with Google's Tink, the library the formats are taken from.

Run once, and again only if the formats change; the result is committed
(tests/DADrive.Core.Tests/EncryptionVectors/tink.json) and the tests read that. It needs the `tink` and
`cryptography` packages, in a virtual environment of their own:

    python3 -m venv /tmp/tink && /tmp/tink/bin/pip install tink==1.16.1 cryptography
    /tmp/tink/bin/python tests/tools/make-encryption-vectors.py > tests/DADrive.Core.Tests/EncryptionVectors/tink.json

Content and names are encrypted by Tink itself (its AES256_GCM_HKDF_1MB streaming encryption and its AES-SIV, both
with "raw" output), with keys derived as docs/encrypted-folders-format.md says. Tink chooses each file's salt and nonce
prefix at random, so each content vector gives the header Tink wrote: DA Drive's own encryption, given that header,
must give the same bytes. The header file is not Tink's (it is plain AES-256-GCM) and is made here with `cryptography`.
"""

import base64
import hashlib
import io
import json
import struct
import sys

import tink
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from tink import daead, secret_key_access, streaming_aead
from tink.proto import aes_gcm_hkdf_streaming_pb2, aes_siv_pb2, common_pb2, tink_pb2

CROCKFORD = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"

# Fixed inputs: a code, a folder's key and its ID. None of them is in use anywhere.
CODE_SECRET = bytes(range(0x10, 0x24))
FOLDER_KEY = bytes(range(0x40, 0x60))
FOLDER_ID = bytes(range(0xA0, 0xB0))
HEADER_NONCE = bytes(range(0xC0, 0xCC))

PLAIN_SIZES = [0, 1, 1000, 1048519, 1048520, 1048521, 2097080, 2097081, 4194427]
SMALL = 2000

NAMES = [
    "a",
    "report.pdf",
    ".hidden",
    "name with spaces and a trailing dot.",
    "Übergrößenträger.txt",
    "файл.txt",
    "文件.doc",
    "ملف.txt",
    "🙂 notes 🙂.md",
    "x" * 175,
    "x" * 176,
    "é" * 87 + "z",  # 175 bytes
    "é" * 88,  # 176 bytes
    "y" * 255,
    "文" * 85,  # 255 bytes
]


def hkdf(key, length, salt, info):
    return HKDF(hashes.SHA256(), length, salt, info).derive(key)


def code_text(secret):
    bits = "".join(f"{b:08b}" for b in secret)
    chars = [CROCKFORD[int(bits[i:i + 5], 2)] for i in range(0, len(bits), 5)]
    return "-".join("".join(chars[i:i + 4]) for i in range(0, len(chars), 4))


def keyset(type_url, value):
    ks = tink_pb2.Keyset(primary_key_id=1)
    key = ks.key.add()
    key.key_id = 1
    key.status = tink_pb2.ENABLED
    key.output_prefix_type = tink_pb2.RAW
    key.key_data.type_url = type_url
    key.key_data.value = value
    key.key_data.key_material_type = tink_pb2.KeyData.SYMMETRIC
    return tink.proto_keyset_format.parse(ks.SerializeToString(), secret_key_access.TOKEN)


def tink_streaming(key):
    proto = aes_gcm_hkdf_streaming_pb2.AesGcmHkdfStreamingKey(version=0, key_value=key)
    proto.params.ciphertext_segment_size = 1 << 20
    proto.params.derived_key_size = 32
    proto.params.hkdf_hash_type = common_pb2.SHA256
    handle = keyset("type.googleapis.com/google.crypto.tink.AesGcmHkdfStreamingKey", proto.SerializeToString())
    return handle.primitive(streaming_aead.StreamingAead)


def tink_siv(key):
    proto = aes_siv_pb2.AesSivKey(version=0, key_value=key)
    return keyset("type.googleapis.com/google.crypto.tink.AesSivKey", proto.SerializeToString()).primitive(daead.DeterministicAead)


class Kept(io.BytesIO):
    def close(self):
        self.kept = self.getvalue()
        super().close()


def pattern(size):
    """The plain content of a vector: byte i is (7 i + 3) mod 251."""
    period = bytes((7 * i + 3) % 251 for i in range(251))
    return (period * (size // 251 + 1))[:size]


def dense(data):
    """14 bits to the character, as U+4E00 plus the bits; a 1 bit after the last byte, then zeros."""
    bits = "".join(f"{b:08b}" for b in data) + "1"
    bits += "0" * (-len(bits) % 14)
    return "".join(chr(0x4E00 + int(bits[i:i + 14], 2)) for i in range(0, len(bits), 14))


def name_text(sealed, plain_bytes):
    if plain_bytes <= 175:
        return base64.urlsafe_b64encode(sealed).rstrip(b"=").decode()
    return dense(sealed)


def main():
    streaming_aead.register()
    daead.register()

    wrapping_key = hkdf(CODE_SECRET, 32, b"DA Drive", b"folder keys v1")
    bound = b"DADRE" + bytes([1]) + FOLDER_ID
    header = bound + HEADER_NONCE + AESGCM(wrapping_key).encrypt(HEADER_NONCE, FOLDER_KEY, bound)

    content_key = hkdf(FOLDER_KEY, 32, FOLDER_ID, b"content v1")
    names_key = hkdf(FOLDER_KEY, 64, FOLDER_ID, b"names v1")
    content_associated = b"DA Drive content v1" + FOLDER_ID
    name_associated = b"DA Drive name v1" + FOLDER_ID

    streaming = tink_streaming(content_key)
    content = []
    for size in PLAIN_SIZES:
        out = Kept()
        with streaming.new_encrypting_stream(out, content_associated) as stream:
            stream.write(pattern(size))
        encrypted = out.kept
        vector = {
            "plainSize": size,
            "encryptedSize": len(encrypted),
            "header": encrypted[:40].hex(),
            "sha256": hashlib.sha256(encrypted).hexdigest(),
        }
        if size <= SMALL:
            vector["encrypted"] = encrypted.hex()
        content.append(vector)

    siv = tink_siv(names_key)
    names = []
    for name in NAMES:
        plain = name.encode()
        sealed = siv.encrypt_deterministically(plain, name_associated)
        names.append({"name": name, "bytes": len(plain), "sealed": sealed.hex(), "encrypted": name_text(sealed, len(plain))})

    json.dump(
        {
            "about": "Made with tests/tools/make-encryption-vectors.py and Tink " + getattr(tink, "__version__", "1.16.1")
            + ". Plain content: byte i is (7 i + 3) mod 251.",
            "code": code_text(CODE_SECRET),
            "folderKey": FOLDER_KEY.hex(),
            "folderId": FOLDER_ID.hex(),
            "header": header.hex(),
            "contentKey": content_key.hex(),
            "namesKey": names_key.hex(),
            "content": content,
            "names": names,
        },
        sys.stdout,
        ensure_ascii=False,
        indent=1,
    )
    sys.stdout.write("\n")


if __name__ == "__main__":
    main()
