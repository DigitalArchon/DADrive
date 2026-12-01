# Test vectors for encrypted folders

- `tink.json`: made once with Google's Tink (`tests/tools/make-encryption-vectors.py` says how). Content and names
  encrypted by Tink itself, under keys derived as `docs/encrypted-folders-format.md` describes. DA Drive's own code
  must give the same bytes, and open them.
- `wycheproof-aes_siv_cmac_test.json`: Project Wycheproof's vectors for AES-SIV (RFC 5297), unchanged, from
  <https://github.com/C2SP/wycheproof>, `testvectors_v1/aes_siv_cmac_test.json` at commit
  `e0df04e0c033f2d25c5051dd06230336c7822358` (SHA-256
  `8619a04fbe63c0431caaade07f94c688261a0f3ee4850d761bec1200b590930c`). Apache License 2.0. Used by the tests only;
  it is not part of what DA Drive ships.
