const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const { storeFile, autocleanFile } = require('./fixture.cjs')
const store = require(storeFile)
const autoclean = require(autocleanFile)
const { png } = require('./workload.cjs')

// 故障只注入当前进程内对本次合成库的单个 fs 调用，不更改系统权限或磁盘状态。
async function probes(dir, wasm) {
  const file = path.join(dir, 'clipboard.db')
  const read = fs.readFileSync
  const write = fs.writeFileSync
  const log = console.error
  let failedRead = false
  let failedWrite = false
  let warnings = 0
  let writes = 0
  const result = {}

  try {
    const db = await store.init(dir, wasm)
    store.addText('synthetic sample')
    const outside = path.join(dir, 'outside-images.png')
    write(outside, png(1, 1), { flag: 'wx' })
    db.run("INSERT INTO clips (id,type,image_path,created_at) VALUES (2,'image',?,1)", [outside])
    store.deleteById(2)
    result.deletedSiblingOutsideImages = !fs.existsSync(outside)
    result.deleteMissingReturnedSuccess = store.deleteById(999).deleted
    result.percentSearchMatches = store.search('%').length
    const missing = store.addImage(path.join(dir, 'missing.png'), null)
    result.acceptedUnreadableImage = Boolean(missing.id)
    store.deleteById(missing.id)
    store.close()

    fs.writeFileSync = function (target, ...args) {
      if (target === file) {
        if (failedWrite) throw Object.assign(new Error('synthetic ENOSPC'), { code: 'ENOSPC' })
        writes++
      }
      return write(target, ...args)
    }
    await store.init(dir, wasm)
    autoclean.run()
    result.dbWritesOnOpenAndZeroExpiredCleanup = writes
    const original = read(file)
    console.error = () => { warnings++ }
    failedWrite = true
    result.returnedIdAfterWriteError = store.addText('not persisted').id
    result.memoryRowsAfterWriteError = store.count()
    result.diskUnchangedAfterWriteError = read(file).equals(original)
    store.close()
    failedWrite = false
    fs.readFileSync = function (target, ...args) {
      if (target === file) {
        failedRead = true
        throw Object.assign(new Error('synthetic EIO'), { code: 'EIO' })
      }
      return read(target, ...args)
    }
    await store.init(dir, wasm)
    result.diskReplacedAfterReadError = failedRead && !read(file).equals(original)
    result.rowsAfterReadError = store.count()
    result.errorCalls = warnings
    assert.equal(result.dbWritesOnOpenAndZeroExpiredCleanup, 2)
    assert.equal(result.memoryRowsAfterWriteError, 2)
    assert.ok(result.diskUnchangedAfterWriteError)
    assert.ok(result.diskReplacedAfterReadError)
    assert.equal(result.rowsAfterReadError, 0)
    return result
  } finally {
    fs.writeFileSync = write
    fs.readFileSync = read
    console.error = log
    store.close()
  }
}

module.exports = { probes }
