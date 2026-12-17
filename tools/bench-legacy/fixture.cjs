// 只校验和解析路径。真正的 require 与 Store.init 仍由计时进程在计时开始后调用。
const assert = require('node:assert/strict')
const { createHash } = require('node:crypto')
const fs = require('node:fs')
const { createRequire } = require('node:module')
const path = require('node:path')
const { commit, sources, dependency } = require('./fixture.json')

const project = path.resolve(__dirname, '..', '..')
assert.equal(process.cwd(), project, '请从项目根目录执行')
let folder = 'legacy-store'
if (require.main === module && process.argv.length > 2) {
  // 只允许 prepare.ps1 验收自己生成的临时目录，不接受外部文件路径。
  assert.equal(process.argv.length, 3)
  assert.match(process.argv[2], /^[0-9a-f]{32}$/)
  folder = 'legacy-' + process.argv[2]
}

function directory(parent, name) {
  const dir = path.join(parent, name)
  const info = fs.lstatSync(dir, { throwIfNoEntry: false })
  assert.ok(info?.isDirectory() && !info.isSymbolicLink(), '缺少普通目录，请先执行 tools/bench-legacy/prepare.ps1')
  assert.equal(fs.realpathSync.native(dir), dir)
  return dir
}

const root = directory(directory(project, 'out'), folder)
const at = name => path.join(root, name)
for (const [name, expected] of Object.entries({ ...sources, ...dependency })) {
  const pieces = name.split('/')
  const file = pieces.pop()
  const full = path.join(pieces.reduce(directory, root), file)
  const info = fs.lstatSync(full, { throwIfNoEntry: false })
  assert.ok(info?.isFile() && info.nlink === 1 && info.size > 0 && info.size <= 2 ** 20, name)
  assert.equal(fs.realpathSync.native(full), full)
  assert.equal(createHash('sha256').update(fs.readFileSync(full)).digest('hex'), expected, name)
}

// 排除中途插入的包目录、同名模块或改变 CommonJS 解析规则的额外 package.json。
assert.deepEqual(fs.readdirSync(at('src')).sort(), ['main'])
assert.deepEqual(fs.readdirSync(at('src/main')).sort(), ['autoclean.js', 'store.js'])
assert.deepEqual(fs.readdirSync(at('node_modules')).filter(n => n !== '.package-lock.json'), ['sql.js'])
assert.ok(!fs.readdirSync(at('node_modules/sql.js/dist')).some(n => n.toLowerCase() === 'package.json'))
const storeFile = at('src/main/store.js')
const autocleanFile = at('src/main/autoclean.js')
const wasmDir = at('node_modules/sql.js/dist')
const sqlEntry = path.join(wasmDir, 'sql-wasm.js')
assert.equal(createRequire(storeFile).resolve('sql.js'), sqlEntry)
assert.equal(createRequire(autocleanFile).resolve('./store'), storeFile)
const version = JSON.parse(fs.readFileSync(at('package.json'), 'utf8')).version
const sqlVersion = JSON.parse(fs.readFileSync(at('node_modules/sql.js/package.json'), 'utf8')).version
assert.equal(version, '1.0.2')
assert.equal(sqlVersion, '1.14.1')
module.exports = Object.freeze({
  commit, storeFile, autocleanFile, wasmDir, sqlEntry, version, sqlVersion, sourceHash: sources['src/main/store.js']
})
