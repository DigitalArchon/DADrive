// SPDX-License-Identifier: GPL-3.0-or-later
//
// Makes the Proton Docs fixtures DA Drive's tests read (tests/DADrive.Core.Tests/DocsFixtures): documents written the
// way Proton's editor writes them, by the same libraries (Lexical with its Yjs binding, Yjs itself, at the versions
// package.json pins), with Proton's node set: its "custom-list" in place of Lexical's list, tables, code, links,
// horizontal rules. For each document it writes
//
//   <name>.updates   the Yjs updates, in the order a commit holds them (each: 4-byte big-endian length, then the bytes)
//   <name>.tree.json the document's tree as Yjs itself reads it, in the form DA Drive's reader gives (src/dadrive-docs)
//   <name>.md        the Markdown Proton's own export makes of it: Lexical's $convertToMarkdownString with Proton's
//                    transformers (WebClients, docs-editor's Utils/MarkdownTransformers.ts)
//
// Not part of the build or the tests: run by hand when a fixture is to change, and the output committed.
//
//   cd tests/tools/docs-fixtures && npm ci --ignore-scripts && node generate.mjs ../../DADrive.Core.Tests/DocsFixtures

import fs from 'node:fs'
import path from 'node:path'
import * as Y from 'yjs'
import { createHeadlessEditor } from '@lexical/headless'
import { createYjsBinding, syncLexicalUpdateToYjs, syncYjsChangesToLexical } from '@lexical/yjs'
import { HeadingNode, QuoteNode } from '@lexical/rich-text'
import { ListItemNode, ListNode } from '@lexical/list'
import { LinkNode, AutoLinkNode } from '@lexical/link'
import { CodeNode, CodeHighlightNode } from '@lexical/code'
import {
  TableNode, TableRowNode, TableCellNode, TableCellHeaderStates,
  $createTableNode, $createTableRowNode, $createTableCellNode, $isTableNode, $isTableRowNode, $isTableCellNode,
} from '@lexical/table'
import { HorizontalRuleNode, $createHorizontalRuleNode, $isHorizontalRuleNode } from '@lexical/extension'
import {
  $convertFromMarkdownString, $convertToMarkdownString,
  CHECK_LIST, ELEMENT_TRANSFORMERS, MULTILINE_ELEMENT_TRANSFORMERS, TEXT_FORMAT_TRANSFORMERS, TEXT_MATCH_TRANSFORMERS,
} from '@lexical/markdown'
import { $getRoot, $createParagraphNode, $createTextNode, $createLineBreakNode, $isParagraphNode, $isTextNode } from 'lexical'

// Proton's CustomListNode (docs-editor, Plugins/CustomList), as far as its stored form goes: a ListNode of its own type
// with two properties more.
class CustomListNode extends ListNode {
  constructor(listType, start, listStyleType, listMarker, key) {
    super(listType, start, key)
    if (listType === 'number') {
      this.__listStyleType = listStyleType
      this.__listMarker = listMarker
    }
  }
  static getType() { return 'custom-list' }
  static clone(node) { return new CustomListNode(node.__listType, node.__start, node.__listStyleType, node.__listMarker, node.__key) }
  static importJSON(serialized) { return new CustomListNode(serialized.listType, serialized.start).updateFromJSON(serialized) }
}

// Proton's Markdown transformers (Utils/MarkdownTransformers.ts): Lexical's, a horizontal rule written as ***, and a
// table with a divider after a header row and <br/> for a line break in a cell.
const HorizontalRule = {
  dependencies: [HorizontalRuleNode],
  export: (node) => ($isHorizontalRuleNode(node) ? '***' : null),
  regExp: /^(-{3,}|\*{3,}|_{3,})\s?$/,
  replace: (parentNode) => { parentNode.replace($createHorizontalRuleNode()) },
  type: 'element',
}
const TABLE_ROW_REG_EXP = /^(?:\|)(.+)(?:\|)\s?$/
const TABLE = {
  dependencies: [TableNode, TableRowNode, TableCellNode],
  export: (node) => {
    if (!$isTableNode(node)) return null
    const output = []
    for (const row of node.getChildren()) {
      if (!$isTableRowNode(row)) continue
      const rowOutput = []
      let isHeaderRow = false
      for (const cell of row.getChildren()) {
        if ($isTableCellNode(cell)) {
          rowOutput.push($convertToMarkdownString(MarkdownTransformers, cell).replace(/\n/g, '<br/>'))
          if (cell.__headerState === TableCellHeaderStates.ROW) isHeaderRow = true
        }
      }
      output.push(`| ${rowOutput.join(' | ')} |`)
      if (isHeaderRow) output.push(`| ${rowOutput.map(() => '---').join(' | ')} |`)
    }
    return output.join('\n')
  },
  regExp: TABLE_ROW_REG_EXP,
  replace: () => false,
  type: 'element',
}
const MarkdownTransformers = [TABLE, CHECK_LIST, ...ELEMENT_TRANSFORMERS, ...TEXT_FORMAT_TRANSFORMERS, ...TEXT_MATCH_TRANSFORMERS, ...MULTILINE_ELEMENT_TRANSFORMERS, HorizontalRule]

const nodes = [
  HeadingNode, QuoteNode, ListItemNode, ListNode, CustomListNode,
  { replace: ListNode, with: (node) => new CustomListNode(node.__listType, node.__start), withKlass: CustomListNode },
  LinkNode, AutoLinkNode, CodeNode, CodeHighlightNode, TableNode, TableRowNode, TableCellNode, HorizontalRuleNode,
]

const quietProvider = {
  awareness: {
    getLocalState: () => null, getStates: () => new Map(), on() {}, off() {}, setLocalState() {}, setLocalStateField() {},
  },
  connect() {}, disconnect() {}, on() {}, off() {},
}

/** An editor joined to a Y.Doc of its own, as Proton's collaboration plugin joins them. */
function collaborator(clientId) {
  const doc = new Y.Doc()
  doc.clientID = clientId
  const editor = createHeadlessEditor({ nodes, onError: (error) => { throw error } })
  const binding = createYjsBinding({ editor, id: 'main', doc, docMap: new Map([['main', doc]]) })
  editor.registerUpdateListener(({ prevEditorState, editorState, dirtyElements, dirtyLeaves, normalizedNodes, tags }) => {
    if (tags.has('collaboration')) return
    syncLexicalUpdateToYjs(binding, quietProvider, prevEditorState, editorState, dirtyElements, dirtyLeaves, normalizedNodes, tags)
  })
  binding.root.getSharedType().observeDeep((events, transaction) => {
    if (transaction.origin !== binding) syncYjsChangesToLexical(binding, quietProvider, events, false)
  })
  const updates = []
  doc.on('update', (update) => updates.push(update))
  return { doc, editor, binding, updates }
}

function edit(who, change) {
  who.editor.update(change, { discrete: true })
}

/** Lets the editor take in what came through Yjs: the binding applies it in an update of its own, a moment later. */
const settle = () => new Promise((resolve) => setTimeout(resolve, 0))

/** The tree as DA Drive's reader writes it, read with Yjs. */
function tree(doc) {
  const sorted = (entries) => Object.fromEntries([...entries].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)))
  const plain = (value) => {
    if (value instanceof Uint8Array) return [...value]
    if (Array.isArray(value)) return value.map(plain)
    if (value && typeof value === 'object') return sorted(Object.entries(value).map(([k, v]) => [k, plain(v)]))
    return value === undefined ? null : value
  }
  const attribute = (value) => (value instanceof Y.AbstractType ? element(value) : plain(value))
  const element = (value) => {
    if (value instanceof Y.XmlText) {
      return {
        k: 'text',
        a: sorted(Object.entries(value.getAttributes()).map(([k, v]) => [k, attribute(v)])),
        c: value.toDelta().map((part) => typeof part.insert === 'string'
          ? (part.attributes && Object.keys(part.attributes).length ? { k: 's', v: part.insert, f: plain(part.attributes) } : { k: 's', v: part.insert })
          : element(part.insert)),
      }
    }
    if (value instanceof Y.XmlElement) {
      return {
        k: 'elem', n: value.nodeName,
        a: sorted(Object.entries(value.getAttributes()).map(([k, v]) => [k, attribute(v)])),
        c: value.toArray().map(element),
      }
    }
    if (value instanceof Y.Map) return { k: 'map', v: sorted([...value.entries()].map(([k, v]) => [k, attribute(v)])) }
    if (value instanceof Y.Text) return { k: 's', v: value.toString() }
    if (value instanceof Y.AbstractType) return { k: 'other' }
    return { k: 'any', v: plain(value) }
  }
  const root = doc.get('root', Y.XmlText)
  return { root: { k: 'text', a: {}, c: element(root).c }, held: 0, roots: [...doc.share.keys()].sort() }
}

function markdown(editor) {
  return editor.getEditorState().read(() => $convertToMarkdownString(MarkdownTransformers))
}

function write(folder, name, updates, doc, editor) {
  const parts = []
  for (const update of updates) {
    const length = Buffer.alloc(4)
    length.writeUInt32BE(update.length)
    parts.push(length, Buffer.from(update))
  }
  fs.writeFileSync(path.join(folder, `${name}.updates`), Buffer.concat(parts))
  fs.writeFileSync(path.join(folder, `${name}.tree.json`), JSON.stringify(tree(doc), null, 1) + '\n')
  fs.writeFileSync(path.join(folder, `${name}.md`), markdown(editor))
}

const folder = process.argv[2]
if (!folder) {
  console.error('usage: node generate.mjs <output folder>')
  process.exit(2)
}
fs.mkdirSync(folder, { recursive: true })

// 1. Everything Proton's export knows, typed in by one person a piece at a time (so as many updates as a real
//    document's history has), from Markdown as Proton's own import reads it.
{
  const writer = collaborator(1001)
  const pieces = [
    '# A document\n\nWritten by **DA Drive**\'s tests, *as Proton\'s editor* would ~~not~~ write it, with `code` and a [link](https://proton.me/drive).',
    '## Lists\n\n- one\n- two\n    - two and a half\n- three\n\n1. first\n2. second\n\n- [ ] to do\n- [x] done',
    '> A quote\n> over two lines\n\n```javascript\nconst x = 1\nconsole.log(`x is ${x}`)\n```',
    '***\n\nStars * and _underscores_ and [brackets] and <angles> & ampersands stay as they were.',
  ]
  let text = ''
  for (const piece of pieces) {
    text = text ? `${text}\n\n${piece}` : piece
    edit(writer, () => { $convertFromMarkdownString(text, MarkdownTransformers) })
  }
  // A table with a header row, a line break in a paragraph, and a paragraph left empty.
  edit(writer, () => {
    const table = $createTableNode()
    const rows = [['Name', 'Size'], ['photo.jpg', '2 MB'], ['notes', 'one\ntwo']]
    rows.forEach((cells, index) => {
      const row = $createTableRowNode()
      for (const content of cells) {
        const cell = $createTableCellNode(index === 0 ? TableCellHeaderStates.ROW : TableCellHeaderStates.NO_STATUS)
        const paragraph = $createParagraphNode()
        content.split('\n').forEach((line, i) => {
          if (i > 0) paragraph.append($createLineBreakNode())
          paragraph.append($createTextNode(line))
        })
        cell.append(paragraph)
        row.append(cell)
      }
      table.append(row)
    })
    const broken = $createParagraphNode()
    broken.append($createTextNode('first line'), $createLineBreakNode(), $createTextNode('second line'))
    $getRoot().append(table, broken, $createParagraphNode(), $createParagraphNode().append($createTextNode('The end.')))
  })
  write(folder, 'rich', writer.updates, writer.doc, writer.editor)
}

// 2. Two people writing in the same paragraph at the same time, each without the other's change, then both changes
//    arriving: the order of the merged text is Yjs's to decide, and yrs must decide it the same way.
{
  const alice = collaborator(2001)
  edit(alice, () => { $getRoot().clear().append($createParagraphNode().append($createTextNode('Hello world'))) })
  const bob = collaborator(2002)
  Y.applyUpdate(bob.doc, Y.encodeStateAsUpdate(alice.doc))
  await settle()
  const before = { alice: alice.updates.length, bob: bob.updates.length }
  edit(alice, () => {
    const text = $getRoot().getFirstChild().getFirstChild()
    text.setTextContent('Hello brave world')
  })
  edit(bob, () => {
    const text = $getRoot().getFirstChild().getFirstChild()
    text.setTextContent('Hello world, again')
    $getRoot().append($createParagraphNode().append($createTextNode('Bob was here.')))
  })
  const fromAlice = alice.updates.slice(before.alice)
  const fromBob = bob.updates.slice(before.bob)
  for (const update of fromBob) Y.applyUpdate(alice.doc, update, 'remote')
  for (const update of fromAlice) Y.applyUpdate(bob.doc, update, 'remote')
  await settle()
  // Bob's changes are listed before Alice's, though she made hers first: each was made without the other.
  const commit = [...alice.updates.slice(0, before.alice), ...fromBob, ...fromAlice]
  const reader = collaborator(2003)
  for (const update of commit) Y.applyUpdate(reader.doc, update, 'remote')
  await settle()
  if (JSON.stringify(tree(reader.doc)) !== JSON.stringify(tree(alice.doc))) throw new Error('the two did not converge')
  write(folder, 'concurrent', commit, reader.doc, reader.editor)
}

console.log(`written to ${folder}`)
