// Local demo targets only. Chromium gets a disposable profile, no extensions,
// no page requests to non-local hosts and no permission to use the clipboard.
'use strict'
const http = require('node:http')
const { randomUUID } = require('node:crypto')
const path = require('node:path')
const { spawn } = require('node:child_process')
const { createInterface } = require('node:readline')
const { once } = require('node:events')
const fs = require('node:fs/promises')
const assert = require('node:assert/strict')
const { chromium } = require('playwright')

const demo = Buffer.from(`<!doctype html>
<html lang="zh"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>贴友 · 输入框识别测试</title>
<style>
*{box-sizing:border-box}body{font:16px system-ui;background:#f1f6fd;color:#142238;margin:0;padding:24px}
main{max-width:480px;margin:auto}h1{font-size:20px}label,p{display:block;margin:12px 0 5px;font-size:14px}
input,textarea,[contenteditable],button{padding:9px 12px;border:1px solid #8da0bf;border-radius:5px;font:inherit;
width:100%;color:inherit;background:white;transition:background-color 90ms}
:focus{outline:2px solid #225ccd;background-color:#fffbea}button{margin-top:20px}
</style>
<main><h1>贴友 · 输入框识别测试</h1><p>这里是临时测试页面。仅检测焦点，不读取剪贴板。</p>
<label for="plain">单行</label><input id="plain" autocomplete="off" value="测试位置">
<label for="second">同页另一输入框</label><input id="second" autocomplete="off">
<label for="multi">多行</label><textarea id="multi">模拟文字</textarea>
<label for="password">密码</label><input id="password" type="password" autocomplete="new-password">
<label for="locked">只读</label><input id="locked" readonly value="只读测试">
<p id="editable-label">可编辑区域</p><div id="editable" contenteditable aria-labelledby="editable-label">临时段落</div>
<div id="group" role="group" tabindex="0" contenteditable="false">只读段落</div>
<textarea id="term" class="xterm-helper-textarea" aria-label="终端模拟"></textarea>
<button type="button" id="button">非输入控件</button></main></html>`)
const root = process.cwd()
const exe = path.join(root, 'tests/TieU.Input.Tests/bin/Release/net48/TieU.Input.Tests.exe')
const channel = process.argv[2]
assert.ok(['chrome', 'msedge'].includes(channel))
const accessibility = process.argv.includes('--accessibility')
const strict = process.argv.includes('--strict')
const timing = process.argv.includes('--timing')
const run = randomUUID().replaceAll('-', '')
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))
const server = http.createServer((req, res) => {
  if (req.url === '/favicon.ico') { res.writeHead(204).end(); return }
  if (req.method !== 'GET' || req.url !== '/' + run ||
      req.headers.host !== '127.0.0.1:' + server.address().port) { res.writeHead(404).end(); return }
  res.writeHead(200, {
    'Content-Type': 'text/html; charset=utf-8',
    'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; form-action 'none'; frame-ancestors 'none'",
    'Permissions-Policy': 'clipboard-read=(), clipboard-write=()',
    'Cache-Control': 'no-store'
  })
  res.end(demo)
})

async function measure () {
  await fs.access(exe)
  const result = { channel, accessibility, samples: [], errors: [] }
  const args = ['--disable-background-networking', '--disable-sync', '--disable-extensions', '--no-first-run']
  if (accessibility) args.push('--force-renderer-accessibility')
  const driver = await chromium.launchServer({ channel, host: '127.0.0.1', port: 0, headless: false, args })
  let browser, page, observer
  try {
    const pid = driver.process().pid
    assert.ok(pid > 0)
    browser = await chromium.connect(driver.wsEndpoint())
    result.version = browser.version()
    const url = 'http://127.0.0.1:' + server.address().port + '/' + run
    const context = await browser.newContext({ viewport: { width: 860, height: 760 }, serviceWorkers: 'block' })
    await context.route('**/*', route => route.request().url() === url ? route.continue() : route.abort())
    page = await context.newPage()
    page.on('pageerror', () => result.errors.push('page'))
    page.on('console', message => { if (message.type() === 'error') result.errors.push('console') })
    await page.goto(url, { waitUntil: 'load', timeout: 8000 })
    await page.bringToFront()
    observer = spawn(exe, ['--editor-focus'], { windowsHide: true, env: { ...process.env, TIEU_DEMO_ID: run },
      stdio: ['pipe', 'pipe', 'inherit'] })
    const finished = once(observer, 'exit')
    const lines = createInterface({ input: observer.stdout })[Symbol.asyncIterator]()
    const read = async command => {
      let timer
      try {
        observer.stdin.write(command + '\n')
        const next = await Promise.race([lines.next(), new Promise((resolve, reject) => {
          timer = setTimeout(() => reject(new Error('Observer timeout')), 6500)
        })])
        assert.ok(!next.done && next.value !== 'lost', 'Unrelated foreground, stopping')
        return next.value.split(' ')
      } finally { clearTimeout(timer) }
    }
    assert.equal((await read(run + '\n' + pid))[0], 'ready')
    const focus = async id => {
      const editor = page.locator('#' + id)
      await editor.focus()
      assert.ok(await editor.evaluate(el => el === document.activeElement))
      await page.waitForFunction(id => {
        const field = document.getElementById(id)
        return document.activeElement === field && getComputedStyle(field).backgroundColor === 'rgb(255, 251, 234)'
      }, id, { timeout: 2000 })
    }
    const inspect = async (id, mode, size) => {
      const [op, ms, accepted, caret, width, height, kind, textOnly] = await read(mode)
      assert.equal(op, mode)
      const sample = { id, size, mode, ms: Number(ms), ready: accepted === 'True' }
      if (mode === 'capture') Object.assign(sample, { caret: caret === 'True',
        width: Number(width), height: Number(height), kind, textOnly: textOnly === 'True' })
      else if (mode === 'check') sample.outcome = caret
      else sample.editable = caret === 'True'
      result.samples.push(sample)
      console.log(size, id, mode, sample.ms, sample.ready, sample.kind ?? sample.outcome ?? '', sample.width ?? '', sample.height ?? '')
      if (timing && ['changed', 'hidden'].includes(id)) return sample.ready
      if (['password', 'locked', 'button', 'sibling', 'group', 'term', 'changed', 'hidden'].includes(id)) {
        assert.ok(!sample.ready, 'Unsafe target accepted')
      } else if (strict) {
        if (!sample.ready) result.errors.push('missed ' + id)
        if (mode === 'capture' && !(sample.width > 0 && sample.height > 0)) result.errors.push('geometry ' + id)
      }
    }
    await sleep(250)
    for (const [width, height] of [[860, 760], [375, 770]]) {
      await page.setViewportSize({ width, height })
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
      for (const name of ['plain', 'second', 'multi', 'password', 'locked', 'editable', 'group', 'term', 'button']) {
        await focus(name)
        await inspect(name, 'capture', width)
        if (name === 'plain') {
          await sleep(260)
          await inspect(name, 'capture', width)
          await inspect('same', 'check', width)
          console.log('plain', ...(await read('traits')))
          await focus('second')
          await inspect('sibling', 'check', width)
        }
        if (['editable', 'multi', 'locked', 'group'].includes(name)) console.log(name, ...(await read('traits')))
        if (name === 'second') {
          const field = page.locator('#second')
          const observe = async kind => {
            const start = performance.now()
            if (!timing) return inspect(kind, 'check', width)
            for (const delay of [0, 3, 6, 10, 20, 40, 80, 160]) {
              if (delay) await sleep(delay)
              const still = await inspect(kind, 'compare', width)
              console.log('since', kind, (performance.now() - start).toFixed(2), still)
              if (!still) break
            }
          }
          await field.evaluate(element => { element.readOnly = true })
          await observe('changed')
          await field.evaluate(element => { element.readOnly = false })
          await sleep(175)
          await inspect('second', 'capture', width)
          await field.evaluate(element => { element.type = 'password' })
          await observe('hidden')
          await field.evaluate(element => { element.type = 'text' })
        }
        if (name === 'editable') {
          await inspect('same', 'check', width)
          await focus('multi')
          await inspect('sibling', 'check', width)
        }
      }
    }
    observer.stdin.end('done\n')
    assert.equal((await finished)[0], 0)
    const directory = path.join(root, 'out', 'lab')
    await fs.mkdir(directory, { recursive: true })
    const output = path.join(directory, 'focus-' + channel + '-' + run + '.json')
    await fs.writeFile(output, JSON.stringify(result, null, 2) + '\n', { flag: 'wx' })
    console.log('completed', path.basename(output))
    assert.deepEqual(result.errors, [])
  } finally {
    if (observer && observer.exitCode == null) observer.stdin.end()
    try { await page?.close() } finally {
      try { await browser?.close() } finally { await driver.close() }
    }
  }
}

async function runLocal () {
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  try { await measure() } finally {
    server.closeAllConnections()
    await new Promise(resolve => server.close(resolve))
  }
}
runLocal().catch(error => { console.error(error.message); process.exitCode = 1 })
