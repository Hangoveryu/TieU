// 旧版 Store 只创建合成输入，正式 C# Store 执行全部被测动作。禁止传入用户数据路径。
const assert = require('node:assert/strict')
const { execFileSync } = require('node:child_process')
const { createHash, randomUUID } = require('node:crypto')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { DatabaseSync } = require('node:sqlite')
const { SIZES, NOW, DAY, row, png, writePair } = require('../bench-legacy/workload.cjs')

const args = process.argv.slice(2)
assert.ok(!args.length || (args.length === 1 && ['--quick', '--write'].includes(args[0])))
const quick = args.includes('--quick')
const runs = quick ? 1 : 5
const ROOT = path.resolve(__dirname, '..', '..')
const BIN = path.resolve(__dirname, 'bin', 'Release', 'net48')
const EXE = path.join(BIN, 'TieU.Storage.Bench.exe')
const archived = path.join(__dirname, 'obj', 'legacy')
const fixtureRoot = fs.existsSync(archived) ? archived : ROOT
const storeFile = path.join(fixtureRoot, 'src', 'main', 'store.js')
const sqlJs = path.join(fixtureRoot, 'node_modules', 'sql.js')
const hash = data => createHash('sha256').update(data).digest('hex')
assert.equal(process.cwd(), ROOT, '请从项目根目录执行')
assert.equal(fs.realpathSync(BIN), BIN)
assert.equal(fs.realpathSync(fixtureRoot), fixtureRoot)
assert.equal(hash(fs.readFileSync(path.join(BIN, 'sqlite3.dll'))), '1f6993a4eb45403b6bf7145a1f08193634aea21b69b84ee8ce5ce2861e7ac94d')
assert.equal(hash(fs.readFileSync(storeFile, 'utf8').replaceAll('\r\n', '\n')),
  '3ad3c982334d7208607b3e74fc6725fe63384af9b9c301665057391c4e15aa30')
assert.equal(require(path.join(sqlJs, 'package.json')).version, '1.14.1')
const legacy = require(storeFile)

async function fixture(dir, size) {
  const db = await legacy.init(dir, path.join(sqlJs, 'dist'))
  const statement = db.prepare(
    'INSERT INTO clips(id,type,content,image_path,thumb_path,content_hash,created_at,pinned) VALUES(?,?,?,?,?,?,?,?)'
  )
  let expired = 0
  let expiredImages = 0
  let imageBytes = 0
  try {
    db.run('BEGIN')
    db.run("INSERT INTO settings VALUES('has_launched','1')")
    for (let id = 1; id <= size; id++) {
      const clip = row(id, size)
      const pair = clip.type === 'image' ? writePair(dir, id, clip.created_at) : null
      if (pair) imageBytes += pair.totalBytes
      if (!clip.pinned && clip.created_at < NOW - 3 * DAY) {
        expired++
        if (pair) expiredImages++
      }
      statement.run([id, clip.type, clip.content, pair?.original ?? null, pair?.thumb ?? null,
        hash(pair?.bytes ?? clip.content), clip.created_at, clip.pinned])
    }
    db.run('COMMIT')
    assert.equal(legacy.count(), size)
  } finally {
    statement.free()
    legacy.close()
  }
  fs.writeFileSync(path.join(dir,'original.png'),png(10,4))
  fs.writeFileSync(path.join(dir,'next.png'),png(size + 2,4))
  fs.writeFileSync(path.join(dir,'next-thumb.png'),png(size + 2,1))
  fs.writeFileSync(path.join(dir,'next.txt'),row(size + 1,size).content)
  return { expired, expiredImages, imageBytes }
}

function check(file, rows, images, pinned, retention) {
  const db = new DatabaseSync(file, { readOnly: true })
  try {
    assert.equal(db.prepare('PRAGMA quick_check').get().quick_check, 'ok')
    assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), [])
    assert.equal(db.prepare('SELECT count(*) AS n FROM clips').get().n, rows)
    assert.equal(db.prepare('SELECT count(*) AS n FROM image_data').get().n, images)
    assert.equal(db.prepare('SELECT count(*) AS n FROM clips WHERE pinned=1').get().n, pinned)
    assert.equal(db.prepare("SELECT value FROM settings WHERE key='retention_days'").get()?.value, retention)
  } finally {
    db.close()
  }
}

function summarize(groups) {
  return Object.fromEntries(Object.keys(groups[0]).map(key => {
    const samples = groups.flatMap(group => group[key]).map(value => +value.toFixed(4))
    const values = samples.toSorted((a,b) => a-b)
    const count = values.length
    const p50 = +((values[(count-1) >> 1] + values[count >> 1]) / 2).toFixed(4)
    const p95 = count >= 20 ? values[Math.ceil(count * 0.95) - 1] : undefined
    return [key, { count, p50, p95, max: values.at(-1), samples }]
  }))
}

async function scenario(size) {
  const dir = fs.mkdtempSync(path.join(BIN,'sample-'))
  const nonce = randomUUID()
  const marker = path.join(dir, 'nonce')
  fs.writeFileSync(marker, nonce, { flag: 'wx' })
  const call = mode => JSON.parse(execFileSync(EXE, [mode, path.basename(dir), String(size), nonce],
    { cwd: ROOT, encoding: 'utf8', windowsHide: true }))
  try {
    const old = await fixture(dir,size)
    const oldFile = path.join(dir,'clipboard.db')
    const originalDigest = hash(fs.readFileSync(oldFile))
    const seed = path.join(dir,'seed.db')
    const snapshots = ['trial.db', 'interactive.db']
    const setup = call('seed')
    assert.equal(hash(fs.readFileSync(oldFile)), originalDigest)
    check(seed, size, size / 100, size / 50, '5')
    check(path.join(dir,'export.db'), size, size / 100, size / 50, '5')
    check(path.join(dir,'before.db'), 0, 0, 0)
    check(path.join(dir,'before2.db'), 0, 0, 0)
    check(path.join(dir,'imported.db'), size / 50, 0, size / 50, '5')
    console.error(size + ' migrated, traversed, backed up, reimported and cleared')
    const trials = []
    for (let i = 0; i < runs; i++) {
      // 不能把上一轮的 WAL 应用到新快照。每轮使用独立的数据库文件名空间。
      for (const name of snapshots) {
        const file = path.join(dir, name)
        if (i > 0) {
          for (const suffix of ['', '-wal', '-shm']) {
            if (fs.existsSync(file + suffix)) fs.renameSync(file + suffix, path.join(dir, i + '-' + name + suffix))
          }
        }
        fs.copyFileSync(seed, file, fs.constants.COPYFILE_EXCL)
      }
      trials.push(call('trial'))
      for (const name of snapshots) {
        check(path.join(dir, name), size - old.expired, size / 100 - old.expiredImages, size / 50, '3')
      }
      console.error(size + ' verified trial ' + (i + 1) + '/' + runs)
    }
    return {
      rows: size, images: size / 100, pinned: size / 50, ...old,
      databaseBytes: fs.statSync(seed).size,
      exportBytes: fs.statSync(path.join(dir,'export.db')).size,
      oneOffMs: Object.fromEntries(Object.entries(setup.ms).map(([key, values]) => [key,+values[0].toFixed(4)])),
      ms: summarize(trials.map(trial => trial.ms)),
      bytes: summarize(trials.map(trial => trial.bytes))
    }
  } finally {
    const resolved = fs.realpathSync(dir)
    assert.equal(path.dirname(resolved), BIN)
    assert.equal(resolved, dir)
    assert.match(path.basename(dir), /^sample-[a-zA-Z0-9_-]{6}$/)
    assert.equal(fs.readFileSync(marker,'utf8'), nonce)
    fs.rmSync(resolved, { recursive: true, maxRetries: 3 })
  }
}

async function main() {
  const report = {
    startedAt: new Date().toISOString(),
    framework: '.NET Framework 4.8', configuration: 'Release x64',
    sqlite: '3.55.0', microsoftDataSqliteCore: '10.0.16', providerSqlite3: '3.0.5',
    fixtureNode: process.version, fixtureSqlJs: require(path.join(sqlJs, 'package.json')).version,
    fixtureCommit: 'd6cae31f4850f3f2c432f8dcd963462d97445293',
    storageAssemblySha256: hash(fs.readFileSync(path.join(BIN,'TieU.Storage.dll'))),
    host: { os: os.type(), release: os.release(), cpu: os.cpus()[0].model.trim(), ramBytes: os.totalmem() },
    syntheticNow: new Date(NOW).toISOString(), runs, cases: []
  }
  for (const size of quick ? [100] : SIZES) report.cases.push(await scenario(size))
  report.finishedAt = new Date().toISOString()
  const json = JSON.stringify(report,null,2) + '\n'
  if (args.includes('--write')) fs.writeFileSync(path.join(ROOT,'docs','benchmarks','storage-v2.json'),json)
  else process.stdout.write(json)
}

main().catch(error => {
  console.error(error)
  process.exitCode = 1
})
