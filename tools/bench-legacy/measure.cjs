// 每个样本都在新 Node 进程内载入旧版 Store。禁止传入用户数据目录。
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const { performance } = require('node:perf_hooks')
const { SIZES, NOW, QUERIES, row, writePair, sandbox } = require('./workload.cjs')

async function measure({ name, nonce, size, expired, expiredImages }) {
  const dir = sandbox(name)
  assert.ok(SIZES.includes(size))
  assert.equal(fs.readFileSync(path.join(dir, 'nonce'), 'utf8'), nonce)
  const wasm = path.resolve('node_modules', 'sql.js', 'dist')
  const ms = {}
  const rssBytes = { before: process.memoryUsage.rss() }
  function time(key, fn) {
    const start = performance.now()
    const output = fn()
    const elapsed = performance.now() - start
    if (!ms[key]) ms[key] = []
    ms[key].push(elapsed)
    return output
  }

  // 冻结的是业务时间，计时器保留真实单调时钟。
  let now = NOW
  Date.now = () => now
  const start = performance.now()
  const store = require('../../src/main/store')
  const autoclean = require('../../src/main/autoclean')
  const db = await store.init(dir, wasm)
  const opened = performance.now()
  autoclean.run()
  const cleaned = performance.now()
  const first = store.getAll(200, 0)
  const loaded = performance.now()
  ms.open = [opened - start]
  ms.startCleanup = [cleaned - opened]
  ms.first200 = [loaded - cleaned]
  ms.ready200 = [loaded - start]
  rssBytes.ready200 = process.memoryUsage.rss()

  assert.equal(store.count(), size)
  assert.equal(first.length, Math.min(size, 200))
  assert.equal(first[0].id, size - 48)
  assert.equal(first[0].pinned, 1)
  assert.equal(store.getSetting('retention_days'), '5')

  // 首次单独计时，以下热读每项先预热一次，再交替采样四轮。
  const queries = {
    firstPage50: [() => store.getAll(50, 0), 50],
    firstPage200: [() => store.getAll(200, 0), Math.min(200, size)],
    lastPage200: [() => store.getAll(200, Math.max(0, size - 200)), Math.min(200, size)],
    searchCommon: [() => store.search(QUERIES.common, 200), Math.min(200, size * 0.99)],
    searchRare: [() => store.search(QUERIES.rare, 200), Math.min(200, size / 100)],
    searchMiss: [() => store.search(QUERIES.miss, 200), 0]
  }
  for (const [query, length] of Object.values(queries)) assert.equal(query().length, length)
  for (let round = 0; round < 4; round++) {
    for (const [key, [query, length]] of Object.entries(queries)) {
      assert.equal(time(key, query).length, length)
    }
  }
  assert.equal(store.search('#000001', 200)[0].id, 1)
  // 复现 clips:copy 取记录的表达式，终止于查找，不调用系统剪贴板。
  const oldest = time('copyLookup', () => store.getAll(10000).find(c => c.id === 1))
  assert.equal(Boolean(oldest), size <= 10000)
  const text = row(size - 48, size)
  now++
  const refreshed = time('refreshText', () => store.addText(text.content))
  assert.equal(refreshed.id, text.id)
  assert.equal(refreshed.created_at, now)
  assert.equal(refreshed.pinned, 1)
  assert.equal(store.count(), size)
  now++
  const added = time('addText', () => store.addText(row(size + 1, size).content))
  assert.equal(added.id, size + 1)
  assert.equal(time('togglePin', () => store.togglePin(added.id)).pinned, 1)
  time('deleteText', () => store.deleteById(added.id))
  assert.equal(store.count(), size)

  now++
  const pair = writePair(dir, size + 2, now)
  const image = time('addImage', () => store.addImage(pair.original, pair.thumb))
  assert.equal(image.id, size + 2)
  now++
  const dup = writePair(dir, size + 2, now)
  const again = time('refreshImage', () => store.addImage(dup.original, dup.thumb))
  assert.equal(again.id, image.id)
  assert.equal(again.created_at, now)
  assert.equal(again.image_path, pair.original)
  assert.ok(!fs.existsSync(dup.original) && !fs.existsSync(dup.thumb))
  assert.ok(fs.existsSync(pair.original) && fs.existsSync(pair.thumb))
  time('deleteImage', () => store.deleteById(image.id))
  assert.ok(!fs.existsSync(pair.original) && !fs.existsSync(pair.thumb))
  assert.equal(store.count(), size)

  time('setRetention', () => store.setSetting('retention_days', '3'))
  assert.equal(time('countExpired', () => store.countExpired(3)), expired)
  assert.equal(time('cleanExpired', () => store.cleanExpired(3)).deleted, expired)
  assert.equal(store.count(), size - expired)
  assert.equal(store.countExpired(3), 0)
  assert.equal(db.exec('SELECT count(*) FROM clips WHERE pinned=1')[0].values[0][0], size / 50)
  for (const subdir of ['originals', 'thumbs']) {
    assert.equal(fs.readdirSync(path.join(dir, 'images', subdir)).length, size / 100 - expiredImages)
  }
  time('close', () => store.close())
  rssBytes.peak = process.resourceUsage().maxRSS * 1024
  return { ms, rssBytes, copyFoundOldest: Boolean(oldest) }
}

if (require.main === module) {
  measure(JSON.parse(fs.readFileSync(0, 'utf8'))).then(result => {
    process.stdout.write(JSON.stringify(result))
  }).catch(error => {
    console.error(error)
    process.exitCode = 1
  })
}
