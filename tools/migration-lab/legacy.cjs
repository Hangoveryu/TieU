// Run the verified 1.0.2 Store with its own packaged SQL.js, never the Electron main process.
'use strict'

const fs = require('node:fs')
const path = require('node:path')
const crypto = require('node:crypto')
const assert = require('node:assert/strict')
const root = __dirname
const label = path.basename(root)
const action = process.argv[2]
assert.match(label, /^[0-9a-f]{32}$/)
assert.equal(root, path.resolve('out/reviews/migration', label))
assert.equal(fs.realpathSync(root), root)
assert.equal(fs.readFileSync(path.join(root, 'isolation.txt'), 'ascii'), label)
assert.ok(process.permission && ['generate', 'rollback', 'oversize', 'fallback'].includes(action))
const store = require('./legacy/src/main/store.js')
const wasm = path.join(root, 'legacy', 'wasm')
const original = path.join(root, 'old')
const folder = action === 'generate' ? original :
  action === 'rollback' ? path.join(root, 'rollback-old') : path.join(root, 'inputs', action)
assert.equal(fs.realpathSync(folder), folder)
assert.equal(process.permission.has('fs.write', folder), true)
assert.equal(process.permission.has('fs.write', path.join(root, 'legacy')), false)
if (action === 'rollback') assert.equal(process.permission.has('fs.write', original), false)
const sha = b => crypto.createHash('sha256').update(b).digest('hex')
const fixture = name => fs.readFileSync(path.join(root, 'samples', name))
const texts = JSON.parse(fixture('texts.json').toString('utf8'))
const settings = { retention_days: '1', theme: 'dark', autostart: 'true', has_launched: '1' }

function putPicture(index, stamp) {
  const name = String(stamp) + '.png'
  const png = path.join(folder, 'images', 'originals', name)
  const thumb = path.join(folder, 'images', 'thumbs', name)
  fs.writeFileSync(png, fixture(index + '.png'), { flag: 'wx' })
  fs.writeFileSync(thumb, fixture(index + '-thumb.png'), { flag: 'wx' })
  const record = store.addImage(png, thumb)
  assert.equal(record.content_hash, sha(fixture(index + '.png')))
  return { record, png, thumb }
}

async function main() {
  const file = path.join(folder, 'clipboard.db')
  assert.equal(fs.existsSync(file), action === 'rollback')
  const db = await store.init(folder, wasm)
  const version = db.exec('SELECT sqlite_version()')[0].values[0][0]
  if (action === 'oversize' || action === 'fallback') {
    store.addText(texts[0])
    if (action === 'oversize') {
      store.addText('x'.repeat(1048577))
    } else {
      // In 1.0.2 a failed read substitutes a timestamp for SHA-256. Put a valid file back afterwards.
      const name = Date.now() + '.png'
      const file = path.join(folder, 'images', 'originals', name)
      const thumb = path.join(folder, 'images', 'thumbs', name)
      const row = store.addImage(file, thumb)
      assert.match(row.content_hash, /^[0-9]{13}$/)
      fs.writeFileSync(file, fixture('1.png'), { flag: 'wx' })
      fs.writeFileSync(thumb, fixture('1-thumb.png'), { flag: 'wx' })
    }
    assert.equal(store.count(), 2)
    store.close()
    process.stdout.write(JSON.stringify({ action, sqlite: version, rows: 2 }) + '\n')
    return
  }
  if (action === 'generate') {
    for (const [key, value] of Object.entries(settings)) store.setSetting(key, value)
    const items = texts.map(t => store.addText(t))
    assert.equal(items[0].id, 1)
    assert.equal(store.togglePin(items[0].id).pinned, 1)
    const now = Date.now()
    const image1 = putPicture(1, now)
    const image2 = putPicture(2, now + 1)
    assert.equal(store.togglePin(image2.record.id).pinned, 1)
    const duplicate = putPicture(1, now + 2)
    assert.equal(duplicate.record.id, image1.record.id)
    assert.equal(fs.existsSync(duplicate.png) || fs.existsSync(duplicate.thumb), false)
    assert.equal(store.addText(texts[0]).id, items[0].id)
  }

  const rows = store.getAll(1000)
  assert.equal(store.count(), texts.length + 2)
  assert.equal(rows.length, texts.length + 2)
  assert.equal(store.search('追溯').length, 1)
  assert.deepEqual(rows.filter(r => r.pinned).map(r => r.id).sort(), [1, texts.length + 2])
  for (const [key, expected] of Object.entries(settings)) assert.equal(store.getSetting(key), expected)
  assert.equal(store.getSetting('shortcut'), 'Ctrl+Shift+Z')
  for (let i = 0; i < texts.length; ++i) assert.equal(rows.find(r => r.id === i + 1).content, texts[i])
  for (const r of rows.filter(r => r.type === 'image')) {
    const index = r.id - texts.length
    for (const [sub, key, suffix] of [['originals', 'image_path', ''], ['thumbs', 'thumb_path', '-thumb']]) {
      const name = path.basename(r[key])
      assert.match(name, /^[0-9]{13}\.png$/)
      assert.equal(r[key], path.join(original, 'images', sub, name))
      assert.deepEqual(fs.readFileSync(path.join(folder, 'images', sub, name)), fixture(index + suffix + '.png'))
    }
  }
  store.close()
  process.stdout.write(JSON.stringify({ action, sqlite: version, rows: rows.length, images: 2, pinned: 2 }) + '\n')
}

main().catch(err => {
  console.error('legacy check failed', err.name, err.code || '')
  process.exitCode = 1
})
