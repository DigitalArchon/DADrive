// SPDX-License-Identifier: GPL-3.0-or-later
//
//! DA Drive's reader of Proton Docs.
//!
//! A Proton Doc is kept by Proton's Docs service as a list of updates, each encrypted with a key derived from the
//! document's content key, and each a Yjs update to the document as Proton's editor (Lexical, through its Yjs binding)
//! holds it. This library does the two parts DA Drive leaves to code made for them: opening an update (HKDF-SHA256,
//! then AES-256-GCM with the 16-byte IV Proton's Docs use, which .NET's own AES-GCM does not take), and merging the
//! opened updates into the document with yrs, the Rust implementation of Yjs. What comes back is the document's tree,
//! as JSON, for DA Drive to write out as Markdown. Nothing here reaches the network or the disk.
//!
//! Every entry point catches a panic and gives it back as an answer: none unwinds into .NET. What is handed in is
//! limited in size, and the tree in depth and in how much it holds, so a document made to be large or deep is refused,
//! not followed.
//!
//! Opening an update is called inside DA Drive's service (a few fixed steps of cryptography). Merging updates is not:
//! yrs reads a value nested in a value as deep as it is written, with no limit of its own, and a value nested deep
//! enough ends the process that reads it (its stack runs out, which no code can catch). So the merging is the program
//! `dadrive-docs-reader` (src/main.rs), which DA Drive starts for one document and which limits its own memory and
//! time: what such a document ends is that program. (It was a call into this library from the service itself, where
//! the depth of the tree was checked only once yrs had read it. Review of 12 December, finding 6.)

use std::collections::BTreeMap;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::slice;

use aes_gcm::aead::consts::U16;
use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::aes::Aes256;
use aes_gcm::{AesGcm, Nonce};
use hkdf::Hkdf;
use serde_json::{json, Map as JsonMap, Value};
use sha2::Sha256;
use yrs::types::text::Diff;
use yrs::types::Attrs;
use yrs::updates::decoder::Decode;
use yrs::{Any, Doc, GetString, Map, MapRef, Number, Out, ReadTxn, Text, Transact, Update, Xml, XmlElementRef, XmlFragment, XmlOut, XmlTextRef};

/// The answers. 0 is success; the others say what was wrong, and DA Drive words them.
const OK: i32 = 0;
/// A null pointer, a length out of range, a key of the wrong size.
const BAD_INPUT: i32 = 1;
/// The update does not open with this key and context: not made with them, or changed since.
const NOT_AUTHENTIC: i32 = 2;
/// An opened update is not a Yjs update yrs can read.
const UNREADABLE: i32 = 3;
/// More than is allowed: an input, the tree's depth, or what would be given back.
const TOO_LARGE: i32 = 4;
/// Code here failed (a panic, caught).
const FAILED: i32 = 5;

const SALT_LENGTH: usize = 32;
const IV_LENGTH: usize = 16;
const TAG_LENGTH: usize = 16;
const KEY_LENGTH: usize = 32;

/// The most one update may be, and all of them together: far beyond a real document's (Proton cuts an update into
/// pieces of about 500 KB, and squashes a document's history from time to time).
const MOST_UPDATE_BYTES: usize = 64 * 1024 * 1024;
const MOST_TOTAL_BYTES: usize = 256 * 1024 * 1024;
const MOST_UPDATES: usize = 200_000;

/// How deep the tree may go: a list in a list in a table cell is a handful of levels; nothing real comes near this.
const MOST_DEPTH: usize = 64;

/// How many values the tree may hold in all (elements, runs of text, attributes, entries of maps and lists): a long
/// book is some hundreds of thousands. Counted as the tree is built, so that a document made of millions of small
/// values is refused when it passes this, not once all of it has been made into JSON.
const MOST_VALUES: usize = 4_000_000;

/// The most the tree may be as JSON; the same as DA Drive takes (Docs/DocsNative.cs, `MostTreeBytes`).
pub const MOST_TREE_BYTES: usize = MOST_TOTAL_BYTES;

/// What a tree may still hold: counted down as it is built.
struct Budget {
    values: usize,
}

impl Budget {
    fn take(&mut self, count: usize) -> Result<(), i32> {
        self.values = self.values.checked_sub(count).ok_or(TOO_LARGE)?;
        Ok(())
    }
}

/// AES-256-GCM with a 16-byte IV, as Proton's Docs encrypt (its web code: `encryptDataWith16ByteIV`).
type Aes256Gcm16 = AesGcm<Aes256, U16>;

/// Opens one encrypted update: `salt (32) ‖ iv (16) ‖ ciphertext ‖ tag (16)`, with the key HKDF-SHA256 derives from
/// the document's content key, the salt and the context, and the context again as the authenticated data. What it
/// holds (Proton's `SignedPlaintextContent`) is given back as it is: DA Drive reads it and checks its signature.
///
/// # Safety
/// The pointers must be valid for their lengths; `out` and `out_length` must be writable. What is given back in
/// `out` is freed with [`dadrive_docs_free`] and nothing else.
#[no_mangle]
pub unsafe extern "C" fn dadrive_docs_open(
    key: *const u8,
    key_length: usize,
    sealed: *const u8,
    sealed_length: usize,
    context: *const u8,
    context_length: usize,
    out: *mut *mut u8,
    out_length: *mut usize,
) -> i32 {
    guarded(out, out_length, || {
        let key = bytes(key, key_length, KEY_LENGTH)?;
        let sealed = bytes(sealed, sealed_length, MOST_UPDATE_BYTES)?;
        let context = bytes(context, context_length, 4096)?;
        open(key, sealed, context)
    })
}

/// The reverse of [`dadrive_docs_open`], with the salt and IV given: for DA Drive's tests, which make documents as
/// Proton's editor would to read them back. DA Drive itself never writes a document.
///
/// # Safety
/// As [`dadrive_docs_open`]; `salt` must hold 32 bytes and `iv` 16.
#[no_mangle]
pub unsafe extern "C" fn dadrive_docs_seal(
    key: *const u8,
    key_length: usize,
    plain: *const u8,
    plain_length: usize,
    context: *const u8,
    context_length: usize,
    salt: *const u8,
    iv: *const u8,
    out: *mut *mut u8,
    out_length: *mut usize,
) -> i32 {
    guarded(out, out_length, || {
        let key = bytes(key, key_length, KEY_LENGTH)?;
        let plain = bytes(plain, plain_length, MOST_UPDATE_BYTES)?;
        let context = bytes(context, context_length, 4096)?;
        let salt = bytes(salt, SALT_LENGTH, SALT_LENGTH)?;
        let iv = bytes(iv, IV_LENGTH, IV_LENGTH)?;
        seal(key, plain, context, salt, iv)
    })
}

/// Merges Yjs updates (version 1, as Proton's editor writes them, already opened and unpacked) into one document, and
/// gives back its tree as JSON (see [`tree`]), or one of the answers above. The updates come in one buffer, each as a
/// 4-byte big-endian length and then its bytes. They may come in any order: yrs holds back one whose predecessors
/// have not come yet, and the answer says if any were still held at the end.
///
/// For `dadrive-docs-reader` only, in a process of its own: see the note at the top.
pub fn tree_of_framed(framed: &[u8]) -> Result<Vec<u8>, i32> {
    if framed.len() > MOST_TOTAL_BYTES {
        return Err(TOO_LARGE);
    }

    match catch_unwind(AssertUnwindSafe(|| tree(&unframe(framed)?))) {
        Ok(answer) => answer,
        Err(_) => Err(FAILED),
    }
}

/// The most that may be handed to [`tree_of_framed`].
pub const MOST_FRAMED_BYTES: usize = MOST_TOTAL_BYTES;

/// The updates in a buffer of them, each a 4-byte big-endian length and then its bytes.
fn unframe(mut framed: &[u8]) -> Result<Vec<&[u8]>, i32> {
    let mut updates = Vec::new();
    while !framed.is_empty() {
        if framed.len() < 4 || updates.len() >= MOST_UPDATES {
            return Err(BAD_INPUT);
        }

        let size = u32::from_be_bytes([framed[0], framed[1], framed[2], framed[3]]) as usize;
        if size > MOST_UPDATE_BYTES || framed.len() - 4 < size {
            return Err(BAD_INPUT);
        }

        updates.push(&framed[4..4 + size]);
        framed = &framed[4 + size..];
    }

    Ok(updates)
}

/// Frees what an entry point gave back.
///
/// # Safety
/// `pointer` and `length` must be exactly what one of the entry points wrote, freed once.
#[no_mangle]
pub unsafe extern "C" fn dadrive_docs_free(pointer: *mut u8, length: usize) {
    if !pointer.is_null() {
        drop(Box::from_raw(slice::from_raw_parts_mut(pointer, length)));
    }
}

/// Runs `work`, catching a panic, and hands its bytes over through `out`.
unsafe fn guarded(out: *mut *mut u8, out_length: *mut usize, work: impl FnOnce() -> Result<Vec<u8>, i32>) -> i32 {
    if out.is_null() || out_length.is_null() {
        return BAD_INPUT;
    }

    *out = std::ptr::null_mut();
    *out_length = 0;
    match catch_unwind(AssertUnwindSafe(work)) {
        Ok(Ok(result)) => {
            let boxed = result.into_boxed_slice();
            *out_length = boxed.len();
            *out = Box::into_raw(boxed) as *mut u8;
            OK
        }
        Ok(Err(code)) => code,
        Err(_) => FAILED,
    }
}

/// A slice of at most `most` bytes from a pointer and length; an empty one may come as a null pointer.
unsafe fn bytes<'a>(pointer: *const u8, length: usize, most: usize) -> Result<&'a [u8], i32> {
    if length > most {
        return Err(TOO_LARGE);
    }

    if length == 0 {
        return Ok(&[]);
    }

    if pointer.is_null() {
        return Err(BAD_INPUT);
    }

    Ok(slice::from_raw_parts(pointer, length))
}

fn derive(key: &[u8], salt: &[u8], context: &[u8]) -> Result<[u8; KEY_LENGTH], i32> {
    if key.len() != KEY_LENGTH || salt.len() != SALT_LENGTH {
        return Err(BAD_INPUT);
    }

    let mut derived = [0u8; KEY_LENGTH];
    Hkdf::<Sha256>::new(Some(salt), key).expand(context, &mut derived).map_err(|_| BAD_INPUT)?;
    Ok(derived)
}

fn open(key: &[u8], sealed: &[u8], context: &[u8]) -> Result<Vec<u8>, i32> {
    if sealed.len() < SALT_LENGTH + IV_LENGTH + TAG_LENGTH {
        return Err(NOT_AUTHENTIC);
    }

    let (salt, rest) = sealed.split_at(SALT_LENGTH);
    let (iv, ciphertext) = rest.split_at(IV_LENGTH);
    let derived = derive(key, salt, context)?;
    let cipher = Aes256Gcm16::new_from_slice(&derived).map_err(|_| BAD_INPUT)?;
    cipher
        .decrypt(Nonce::<U16>::from_slice(iv), Payload { msg: ciphertext, aad: context })
        .map_err(|_| NOT_AUTHENTIC)
}

fn seal(key: &[u8], plain: &[u8], context: &[u8], salt: &[u8], iv: &[u8]) -> Result<Vec<u8>, i32> {
    let derived = derive(key, salt, context)?;
    let cipher = Aes256Gcm16::new_from_slice(&derived).map_err(|_| BAD_INPUT)?;
    let ciphertext = cipher
        .encrypt(Nonce::<U16>::from_slice(iv), Payload { msg: plain, aad: context })
        .map_err(|_| BAD_INPUT)?;
    let mut sealed = Vec::with_capacity(salt.len() + iv.len() + ciphertext.len());
    sealed.extend_from_slice(salt);
    sealed.extend_from_slice(iv);
    sealed.extend_from_slice(&ciphertext);
    Ok(sealed)
}

/// The document after all the updates, as JSON:
///
/// ```text
/// { "root": <element>, "held": <updates' parts still waiting for others>, "roots": [<names of the document's roots>] }
/// ```
///
/// Lexical keeps its document in the root named "root", an XmlText: each element (paragraph, heading, list, …) is an
/// XmlText embedded in its parent's, with the element's properties as its attributes; each run of text is a Map embed
/// (its properties: type, format, style) followed by its characters; a decorator (image, horizontal rule, page
/// break) is an XmlElement. So an element is written as
///
/// ```text
/// { "k": "text", "a": {attributes}, "c": [children] }        an XmlText
/// { "k": "elem", "n": tag, "a": {attributes}, "c": [...] }   an XmlElement
/// { "k": "map", "v": {entries} }                             a Map embed
/// { "k": "s", "v": characters, "f": {formatting} }           characters (formatting only if there is any)
/// { "k": "any", "v": value }                                 any other embedded value
/// ```
///
/// with attributes and entries in name order, so the same document always gives the same bytes.
fn tree(updates: &[&[u8]]) -> Result<Vec<u8>, i32> {
    let doc = Doc::new();
    // The root's type is not in the updates (Yjs leaves it to whoever reads them): it is named before they are applied.
    let text = doc.get_or_insert_text("root");
    {
        let mut transaction = doc.transact_mut();
        for update in updates {
            let decoded = Update::decode_v1(update).map_err(|_| UNREADABLE)?;
            transaction.apply_update(decoded).map_err(|_| UNREADABLE)?;
        }
    }

    let transaction = doc.transact();
    let held = transaction.store().pending_update().map(|pending| pending.missing.len()).unwrap_or(0)
        + transaction.store().pending_ds().map(|_| 1).unwrap_or(0);
    let roots: Vec<Value> = transaction
        .root_refs()
        .map(|(name, _)| Value::String(name.to_string()))
        .collect();
    let mut budget = Budget { values: MOST_VALUES };
    let root = json!({
        "k": "text",
        "a": {},
        "c": chunks(&text.diff(&transaction, |_| ()), &transaction, 1, &mut budget)?,
    });
    let answer = json!({ "root": root, "held": held, "roots": roots });
    let written = serde_json::to_vec(&answer).map_err(|_| FAILED)?;
    if written.len() > MOST_TREE_BYTES {
        return Err(TOO_LARGE);
    }

    Ok(written)
}

/// An XmlText's content: runs of characters and the values embedded between them.
fn chunks<T: ReadTxn>(diff: &[Diff<()>], transaction: &T, depth: usize, budget: &mut Budget) -> Result<Vec<Value>, i32> {
    if depth > MOST_DEPTH {
        return Err(TOO_LARGE);
    }

    budget.take(diff.len())?;
    let mut children = Vec::with_capacity(diff.len());
    for part in diff {
        children.push(match &part.insert {
            Out::Any(Any::String(characters)) => {
                let mut run = JsonMap::new();
                run.insert("k".into(), "s".into());
                run.insert("v".into(), Value::String(characters.to_string()));
                if let Some(formatting) = &part.attributes {
                    if !formatting.is_empty() {
                        run.insert("f".into(), attrs(formatting, depth, budget)?);
                    }
                }
                Value::Object(run)
            }
            other => value(other, transaction, depth + 1, budget)?,
        });
    }

    Ok(children)
}

/// One embedded value, or a value in a map or attribute.
fn value<T: ReadTxn>(out: &Out, transaction: &T, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    if depth > MOST_DEPTH {
        return Err(TOO_LARGE);
    }

    budget.take(1)?;
    Ok(match out {
        Out::YXmlText(text) => xml_text(text, transaction, depth, budget)?,
        Out::YXmlElement(element) => xml_element(element, transaction, depth, budget)?,
        Out::YMap(map) => json!({ "k": "map", "v": map_entries(map, transaction, depth, budget)? }),
        Out::Any(any) => json!({ "k": "any", "v": plain(any, depth + 1, budget)? }),
        Out::YText(text) => json!({ "k": "s", "v": text.get_string(transaction) }),
        // Arrays, fragments, sub-documents: Lexical's binding makes none of them in a document's tree.
        _ => json!({ "k": "other" }),
    })
}

fn xml_text<T: ReadTxn>(text: &XmlTextRef, transaction: &T, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    Ok(json!({
        "k": "text",
        "a": attributes(text.attributes(transaction), transaction, depth, budget)?,
        "c": chunks(&text.diff(transaction, |_| ()), transaction, depth, budget)?,
    }))
}

fn xml_element<T: ReadTxn>(element: &XmlElementRef, transaction: &T, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    // An element in an element is as deep as any other nesting. (Its depth was counted, and never looked at.)
    if depth > MOST_DEPTH {
        return Err(TOO_LARGE);
    }

    let mut children = Vec::new();
    for child in element.children(transaction) {
        budget.take(1)?;
        children.push(match child {
            XmlOut::Element(inner) => xml_element(&inner, transaction, depth + 1, budget)?,
            XmlOut::Text(inner) => xml_text(&inner, transaction, depth + 1, budget)?,
            XmlOut::Fragment(_) => json!({ "k": "other" }),
        });
    }

    Ok(json!({
        "k": "elem",
        "n": element.tag().to_string(),
        "a": attributes(element.attributes(transaction), transaction, depth, budget)?,
        "c": children,
    }))
}

fn attributes<'a, T: ReadTxn>(
    attributes: impl Iterator<Item = (&'a str, Out)>,
    transaction: &T,
    depth: usize,
    budget: &mut Budget,
) -> Result<Value, i32> {
    let mut sorted = BTreeMap::new();
    for (name, out) in attributes {
        sorted.insert(name.to_string(), attribute(&out, transaction, depth, budget)?);
    }

    Ok(Value::Object(sorted.into_iter().collect()))
}

/// An attribute or map entry: a plain value as itself, a shared type as an element.
fn attribute<T: ReadTxn>(out: &Out, transaction: &T, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    match out {
        Out::Any(any) => plain(any, depth + 1, budget),
        other => value(other, transaction, depth + 1, budget),
    }
}

fn map_entries<T: ReadTxn>(map: &MapRef, transaction: &T, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    let mut sorted = BTreeMap::new();
    for (name, out) in map.iter(transaction) {
        sorted.insert(name.to_string(), attribute(&out, transaction, depth, budget)?);
    }

    Ok(Value::Object(sorted.into_iter().collect()))
}

fn attrs(formatting: &Attrs, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    let mut sorted = BTreeMap::new();
    for (name, any) in formatting.iter() {
        sorted.insert(name.to_string(), plain(any, depth + 1, budget)?);
    }

    Ok(Value::Object(sorted.into_iter().collect()))
}

/// A plain Yjs value as JSON, within the tree's depth and budget (a list in a list was followed as deep as it went,
/// and counted for nothing). Bytes are not written out: Lexical stores none in a document's tree, DA Drive reads none,
/// and as a list of numbers they came to many times their size. They are said to be there, and how many.
fn plain(any: &Any, depth: usize, budget: &mut Budget) -> Result<Value, i32> {
    if depth > MOST_DEPTH {
        return Err(TOO_LARGE);
    }

    budget.take(1)?;
    Ok(match any {
        Any::Null | Any::Undefined => Value::Null,
        Any::Bool(flag) => Value::Bool(*flag),
        Any::Number(Number::Int(number)) => Value::Number((*number).into()),
        Any::Number(Number::Float(number)) => serde_json::Number::from_f64(*number).map(Value::Number).unwrap_or(Value::Null),
        Any::String(text) => Value::String(text.to_string()),
        Any::Buffer(data) => json!({ "bytes": data.len() }),
        Any::Array(items) => {
            let mut values = Vec::new();
            for item in items.iter() {
                values.push(plain(item, depth + 1, budget)?);
            }
            Value::Array(values)
        }
        Any::Map(entries) => {
            let mut sorted = BTreeMap::new();
            for (name, any) in entries.iter() {
                sorted.insert(name.clone(), plain(any, depth + 1, budget)?);
            }
            Value::Object(sorted.into_iter().collect())
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use yrs::{XmlTextPrelim, MapPrelim};

    #[test]
    fn sealed_opens_and_changed_does_not() {
        let key = [7u8; 32];
        let sealed = seal(&key, b"hello", b"docs.rts.1.a@b.c.5", &[1u8; 32], &[2u8; 16]).unwrap();
        assert_eq!(open(&key, &sealed, b"docs.rts.1.a@b.c.5").unwrap(), b"hello");
        assert_eq!(open(&key, &sealed, b"docs.rts.1.a@b.c.6"), Err(NOT_AUTHENTIC));
        let mut changed = sealed.clone();
        *changed.last_mut().unwrap() ^= 1;
        assert_eq!(open(&key, &changed, b"docs.rts.1.a@b.c.5"), Err(NOT_AUTHENTIC));
        assert_eq!(open(&[7u8; 31], &sealed, b"x"), Err(BAD_INPUT));
    }

    #[test]
    fn a_lexical_paragraph_reads_back() {
        let source = Doc::new();
        let root = source.get_or_insert_text("root");
        {
            let mut txn = source.transact_mut();
            let paragraph = root.insert_embed(&mut txn, 0, XmlTextPrelim::new(""));
            paragraph.insert_attribute(&mut txn, "__type", "paragraph");
            paragraph.insert_embed(&mut txn, 0, MapPrelim::from([("__type", Any::from("text")), ("__format", Any::from(1.0))]));
            paragraph.insert(&mut txn, 1, "Hi");
        }
        let update = source.transact().encode_state_as_update_v1(&yrs::StateVector::default());
        let json: Value = serde_json::from_slice(&tree(&[&update]).unwrap()).unwrap();
        let paragraph = &json["root"]["c"][0];
        assert_eq!(paragraph["a"]["__type"], "paragraph");
        assert_eq!(paragraph["c"][0]["v"]["__format"], 1.0);
        assert_eq!(paragraph["c"][1]["v"], "Hi");
        assert_eq!(json["held"], 0);
    }

    fn fixture_updates(bytes: &[u8]) -> Vec<&[u8]> {
        unframe(bytes).unwrap()
    }

    /// The same JSON, numbers compared as numbers (Yjs writes 1 where yrs may read 1.0).
    fn same(a: &Value, b: &Value) -> bool {
        match (a, b) {
            (Value::Number(x), Value::Number(y)) => x.as_f64() == y.as_f64(),
            (Value::Array(x), Value::Array(y)) => x.len() == y.len() && x.iter().zip(y).all(|(x, y)| same(x, y)),
            (Value::Object(x), Value::Object(y)) => x.len() == y.len() && x.iter().all(|(k, v)| y.get(k).is_some_and(|w| same(v, w))),
            _ => a == b,
        }
    }

    /// Documents written by Proton's editor libraries (tests/tools/docs-fixtures): yrs reads each as Yjs does,
    /// two people's changes made at once included.
    #[test]
    fn yrs_reads_what_yjs_wrote_as_yjs_does() {
        for (updates, expected) in [
            (&include_bytes!("../../../tests/DADrive.Core.Tests/DocsFixtures/rich.updates")[..], &include_str!("../../../tests/DADrive.Core.Tests/DocsFixtures/rich.tree.json")[..]),
            (&include_bytes!("../../../tests/DADrive.Core.Tests/DocsFixtures/concurrent.updates")[..], &include_str!("../../../tests/DADrive.Core.Tests/DocsFixtures/concurrent.tree.json")[..]),
        ] {
            let all = fixture_updates(updates);
            let read: Value = serde_json::from_slice(&tree(&all).unwrap()).unwrap();
            let expected: Value = serde_json::from_str(expected).unwrap();
            assert!(same(&read, &expected), "yrs read:\n{read}\nYjs read:\n{expected}");

            // In the reverse order too: yrs holds each update until what it builds on has come.
            let reversed: Vec<&[u8]> = all.iter().rev().copied().collect();
            let read: Value = serde_json::from_slice(&tree(&reversed).unwrap()).unwrap();
            assert!(same(&read, &expected), "in reverse, yrs read:\n{read}");
        }
    }

    #[test]
    fn a_missing_update_is_said() {
        let all = fixture_updates(include_bytes!("../../../tests/DADrive.Core.Tests/DocsFixtures/rich.updates"));
        let without: Vec<&[u8]> = all.iter().enumerate().filter(|(i, _)| *i != 1).map(|(_, u)| *u).collect();
        let read: Value = serde_json::from_slice(&tree(&without).unwrap()).unwrap();
        assert_ne!(read["held"], 0);
    }

    #[test]
    fn garbage_is_unreadable_not_a_panic() {
        assert_eq!(tree(&[&[0xff, 0xff, 0xff]]), Err(UNREADABLE));
        assert_eq!(unframe(&[0, 0, 0, 9, 1]), Err(BAD_INPUT));
        assert_eq!(unframe(&[0, 0]), Err(BAD_INPUT));
    }

    /// A document of one paragraph that has `value` as an attribute, as an update.
    fn with_attribute(value: Any) -> Vec<u8> {
        let source = Doc::new();
        let root = source.get_or_insert_text("root");
        {
            let mut txn = source.transact_mut();
            let paragraph = root.insert_embed(&mut txn, 0, XmlTextPrelim::new(""));
            paragraph.insert_attribute(&mut txn, "held", value);
        }
        let update = source.transact().encode_state_as_update_v1(&yrs::StateVector::default());
        update
    }

    /// Lists nested `depth` deep around a null.
    fn nested_lists(depth: usize) -> Any {
        let mut value = Any::Null;
        for _ in 0..depth {
            value = Any::Array(vec![value].into());
        }
        value
    }

    #[test]
    fn a_value_nested_within_the_limit_is_read_and_one_past_it_is_refused() {
        let json: Value = serde_json::from_slice(&tree(&[&with_attribute(nested_lists(3))]).unwrap()).unwrap();
        assert_eq!(json["root"]["c"][0]["a"]["held"], json!([[[null]]]));
        assert_eq!(tree(&[&with_attribute(nested_lists(MOST_DEPTH + 5))]), Err(TOO_LARGE));
    }

    #[test]
    fn more_values_than_a_tree_may_hold_are_refused_as_they_are_counted() {
        let many = Any::Array(vec![Any::Null; MOST_VALUES + 10].into());
        assert_eq!(tree(&[&with_attribute(many)]), Err(TOO_LARGE));
        let fewer = Any::Array(vec![Any::Null; 1000].into());
        assert!(tree(&[&with_attribute(fewer)]).is_ok());
    }

    #[test]
    fn bytes_are_said_to_be_there_not_written_out() {
        let json: Value = serde_json::from_slice(&tree(&[&with_attribute(Any::Buffer(vec![9u8, 9, 9].into()))]).unwrap()).unwrap();
        assert_eq!(json["root"]["c"][0]["a"]["held"], json!({ "bytes": 3 }));
    }

    #[test]
    fn what_is_handed_over_whole_is_answered_as_the_program_answers() {
        assert_eq!(tree_of_framed(&[0, 0, 0, 9, 1]), Err(BAD_INPUT));
        assert_eq!(tree_of_framed(&[0, 0, 0, 3, 0xff, 0xff, 0xff]), Err(UNREADABLE));
        assert!(tree_of_framed(&[]).is_ok());
    }

    #[test]
    fn a_deep_tree_is_refused() {
        let source = Doc::new();
        let root = source.get_or_insert_text("root");
        {
            let mut txn = source.transact_mut();
            let mut parent = root.insert_embed(&mut txn, 0, XmlTextPrelim::new(""));
            for _ in 0..(MOST_DEPTH + 5) {
                parent = parent.insert_embed(&mut txn, 0, XmlTextPrelim::new(""));
            }
        }
        let update = source.transact().encode_state_as_update_v1(&yrs::StateVector::default());
        assert_eq!(tree(&[&update]), Err(TOO_LARGE));
    }
}
