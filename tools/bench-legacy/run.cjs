const assert = require('node:assert/strict')
const { execFileSync } = require('node:child_process')
const { createHash, randomUUID } = require('node:crypto')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { SIZES, NOW, DAY, row, writePair, sandbox } = require('./workload.cjs')

const ROOT = path.resolve(__dirname, '..', '..')
const WASM = path.join(ROOT, 'node_modules', 'sql.js', 'dist')
const STORE_HASH = '3ad3c982334d7208607b3e74fc6725fe63384af9b9c301665057391c4e15aa30'
const args = process.argv.slice(2)
assert.equal(process.cwd(), ROOT, '请从项目根目录执行')
assert.ok(args.length === 0 || (args.length === 1 && ['--quick', '--write'].includes(args[0])))
const quick = args.includes('--quick')
const runs = quick ? 1 : 5
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex')
const sourceHash = sha256(fs.readFileSync('src/main/store.js', 'utf8').replaceAll('\r\n', '\n'))
assert.equal(sourceHash, STORE_HASH, '只运行旧版 1.0.2 Store，请按 README 复原源文件')
const store = require('../../src/main/store')
const { probes } = require('./probes.cjs')

async function isolated(fn) {
  const parent = path.join(fs.realpathSync(__dirname), 'data')
  fs.mkdirSync(parent, { recursive: true })
  assert.equal(fs.realpathSync(parent), parent)
  const dir = fs.mkdtempSync(path.join(parent, 'run-'))
  const name = path.basename(dir)
  const nonce = randomUUID()
  const marker = path.join(dir, 'nonce')
  fs.writeFileSync(marker, nonce, { flag: 'wx' })
  try {
    return await fn(dir, { name, nonce })
  } finally {
    // 清理仅限本次 mkdtemp 创建且标记未被替换的真实目录。
    assert.equal(sandbox(name), dir)
    assert.equal(fs.readFileSync(marker, 'utf8'), nonce)
    fs.rmSync(dir, { recursive: true, maxRetries: 3 })
  }
}

async function seed(dir, size) {
  const db = await store.init(dir, WASM)
  const insert = db.prepare(
    'INSERT INTO clips(id,type,content,image_path,thumb_path,content_hash,created_at,pinned) VALUES(?,?,?,?,?,?,?,?)'
  )
  let expired = 0
  let textBytes = 0
  let imageBytes = 0
  const expiredPairs = []
  try {
    db.run('BEGIN')
    db.run("INSERT INTO settings VALUES ('has_launched','1')")
    for (let id = 1; id <= size; id++) {
      const clip = row(id, size)
      const isExpired = !clip.pinned && clip.created_at < NOW - 3 * DAY
      if (isExpired) expired++
      let original = null
      let thumb = null
      let hash
      if (clip.type === 'image') {
        const pair = writePair(dir, id, clip.created_at)
        original = pair.original
        thumb = pair.thumb
        hash = sha256(pair.bytes)
        imageBytes += pair.totalBytes
        if (isExpired) expiredPairs.push(clip)
      } else {
        hash = store.hashContent(clip.content)
        textBytes += Buffer.byteLength(clip.content)
      }
      insert.run([id, clip.type, clip.content, original, thumb, hash, clip.created_at, clip.pinned])
    }
    db.run('COMMIT')
    assert.equal(store.count(), size)
    assert.equal(db.exec('SELECT count(DISTINCT content_hash) FROM clips')[0].values[0][0], size)
  } finally {
    insert.free()
    store.close()
  }
  return { expired, expiredPairs, textBytes, imageBytes }
}

function summary(groups) {
  return Object.fromEntries(Object.keys(groups[0]).map(key => {
    const samples = groups.flatMap(group => group[key]).map(value => +value.toFixed(4))
    const sorted = samples.toSorted((a, b) => a - b)
    const count = sorted.length
    const p50 = +((sorted[(count - 1) >> 1] + sorted[count >> 1]) / 2).toFixed(4)
    const p95 = count >= 20 ? sorted[Math.ceil(count * 0.95) - 1] : undefined
    return [key, { count, p50, p95, max: sorted.at(-1), samples }]
  }))
}

async function scenario(size, dir, token) {
  const { expired, expiredPairs, textBytes, imageBytes } = await seed(dir, size)
  const file = path.join(dir, 'clipboard.db')
  const snapshot = fs.readFileSync(file)
  const SQL = await require('sql.js')()
  const trials = []
  let afterBytes
  for (let index = 0; index < runs; index++) {
    if (index > 0) {
      fs.writeFileSync(file, snapshot)
      for (const clip of expiredPairs) writePair(dir, clip.id, clip.created_at)
    }
    const raw = execFileSync(process.execPath, [path.join(__dirname, 'measure.cjs')], {
      cwd: ROOT,
      windowsHide: true,
      input: JSON.stringify({ ...token, size, expired, expiredImages: expiredPairs.length }),
      encoding: 'utf8'
    })
    trials.push(JSON.parse(raw))
    // 由父进程独立检查最终磁盘快照，不把校验开销算入被测进程。
    const disk = fs.readFileSync(file)
    afterBytes = disk.length
    const check = new SQL.Database(disk)
    try {
      assert.equal(check.exec('PRAGMA quick_check')[0].values[0][0], 'ok')
      assert.equal(check.exec('SELECT count(*) FROM clips')[0].values[0][0], size - expired)
      assert.equal(check.exec("SELECT value FROM settings WHERE key='retention_days'")[0].values[0][0], '3')
    } finally {
      check.close()
    }
    console.error(`${size} rows, trial ${index + 1}/${runs} verified`)
  }
  return {
    rows: size, images: size / 100, pinned: size / 50, expired, expiredImages: expiredPairs.length,
    textBytes, imageBytes, databaseBytes: snapshot.length, databaseBytesAfter: afterBytes,
    oldestSearchable: true, copyFoundOldest: trials[0].copyFoundOldest,
    ms: summary(trials.map(trial => trial.ms)),
    rssBytes: summary(trials.map(trial => trial.rssBytes))
  }
}

async function main() {
  const report = {
    startedAt: new Date().toISOString(),
    version: require('../../package.json').version,
    storeSha256LF: sourceHash,
    node: process.version,
    sqlJs: require('../../node_modules/sql.js/package.json').version,
    host: { os: os.type(), release: os.release(), arch: os.arch(), cpu: os.cpus()[0].model.trim(),
      logicalCpus: os.cpus().length, ramBytes: os.totalmem() },
    syntheticNow: new Date(NOW).toISOString(),
    runs, probes: await isolated(dir => probes(dir, WASM)), cases: []
  }
  for (const size of quick ? [100] : SIZES) {
    report.cases.push(await isolated((dir, token) => scenario(size, dir, token)))
  }
  report.finishedAt = new Date().toISOString()
  const json = JSON.stringify(report, null, 2) + '\n'
  if (args.includes('--write')) {
    const output = path.join(ROOT, 'docs', 'benchmarks')
    fs.mkdirSync(output, { recursive: true })
    fs.writeFileSync(path.join(output, 'legacy-store.json'), json)
  } else {
    process.stdout.write(json)
  }
}

main().catch(error => {
  console.error(error)
  process.exitCode = 1
})
