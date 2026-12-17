// 确定性合成样本，不依赖 Electron、数据库驱动或本机剪贴板。
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const { crc32, deflateSync } = require('node:zlib')

const SIZES = [100, 1000, 10000, 100000]
const NOW = Date.UTC(2026, 11, 17)
const DAY = 86400000
const QUERIES = { common: '剪贴板', rare: 'probe', miss: '无匹配项' }

function row(id, size) {
  const isImage = id % 100 === 10
  const suffix = id % 100 === 1 ? ' PROBE' : ''
  return {
    id,
    type: isImage ? 'image' : 'text',
    content: isImage ? null : `剪贴板样本 #${String(id).padStart(6, '0')} · 进度更新\nLocal history, sample text for repeated searches. 项目记录 ${id}。${suffix}`,
    created_at: NOW - Math.floor((size - id + 0.5) * 4 * DAY / size),
    pinned: Number(id % 50 === 2)
  }
}

function chunk(name, bytes) {
  const buffer = Buffer.alloc(12 + bytes.length)
  buffer.writeUInt32BE(bytes.length)
  buffer.write(name, 4, 'ascii')
  bytes.copy(buffer, 8)
  buffer.writeUInt32BE(crc32(buffer.subarray(4, -4)), buffer.length - 4)
  return buffer
}

// 每幅图是带编号图案的 1 位灰度 PNG。固定为无压缩 DEFLATE，以稳定文件大小。
function png(id, scale) {
  const width = 200 * scale
  const height = 160 * scale
  const header = Buffer.alloc(13)
  header.writeUInt32BE(width)
  header.writeUInt32BE(height, 4)
  header[8] = 1
  const stride = 1 + width / 8
  const pixels = Buffer.alloc(stride * height)
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x += 8 * scale) {
      const byte = ((id >>> ((x / (8 * scale) % 3) * 8)) ^ Math.floor(y / scale)) & 255
      if (scale === 1) pixels[y * stride + 1 + x / 8] = byte
      else pixels.writeUInt32BE(EXPANDED[byte], y * stride + 1 + x / 8)
    }
  }
  return Buffer.concat([
    Buffer.from('89504e470d0a1a0a', 'hex'),
    chunk('IHDR', header),
    chunk('IDAT', deflateSync(pixels, { level: 0 })),
    chunk('IEND', Buffer.alloc(0))
  ])
}

const EXPANDED = Array.from({ length: 256 }, (_, byte) => {
  let result = 0
  for (let bit = 7; bit >= 0; bit--) result = result * 16 + ((byte >> bit) & 1) * 15
  return result
})

function writePair(dir, id, name) {
  const original = path.join(dir, 'images', 'originals', name + '.png')
  const thumb = path.join(dir, 'images', 'thumbs', name + '.png')
  const bytes = png(id, 4)
  const preview = png(id, 1)
  fs.writeFileSync(original, bytes, { flag: 'wx' })
  fs.writeFileSync(thumb, preview, { flag: 'wx' })
  return { original, thumb, bytes, totalBytes: bytes.length + preview.length }
}

// 只接受本工具刚创建的随机子目录，拒绝绝对输入路径和目录重定向。
function sandbox(name) {
  assert.match(name, /^run-[A-Za-z0-9_-]{6}$/)
  const dir = path.join(fs.realpathSync(__dirname), 'data', name)
  assert.equal(fs.realpathSync(dir), dir)
  return dir
}

module.exports = { SIZES, NOW, DAY, QUERIES, row, png, writePair, sandbox }
