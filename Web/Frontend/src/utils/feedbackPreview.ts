import type { ArchiveEntry } from '../services/feedbackPreview.ts'

export const feedbackImageLimit = 12 * 1024 * 1024

export function feedbackImageType(filename: string) {
  if (/\.png$/i.test(filename)) return 'image/png'
  if (/\.jpe?g$/i.test(filename)) return 'image/jpeg'
}

export function supportsFeedbackPreview(filename: string) {
  return !!feedbackImageType(filename) || /\.(?:zip|log(?:\.[0-9]+)?|txt)$/i.test(filename)
}

// Check dimensions before decoding. The browser remains responsible for the actual image data.
function pngSize(view: DataView) {
  const end = view.byteLength
  if (end < 45 || view.getUint32(0) !== 0x89504e47 || view.getUint32(4) !== 0x0d0a1a0a
    || view.getUint32(8) !== 13 || view.getUint32(12) !== 0x49484452) return
  let pixels = false
  for (let position = 33; position + 12 <= end;) {
    const length = view.getUint32(position)
    const tag = view.getUint32(position + 4)
    position += 12 + length
    // Reject another IHDR or APNG animation control / frame chunks.
    if (tag === 0x49484452 || tag === 0x6163544c || tag === 0x6663544c || tag === 0x66644154) return
    if (tag === 0x49444154 && length) pixels = true // IDAT
    if (tag === 0x49454e44) { // IEND
      if (length || position !== end || !pixels) return
      return { width: view.getUint32(16), height: view.getUint32(20) }
    }
  }
}

function jpegSize(view: DataView) {
  const end = view.byteLength
  if (end < 12 || view.getUint16(0) !== 0xffd8 || view.getUint16(end - 2) !== 0xffd9) return
  let frame: { width: number; height: number } | undefined
  for (let position = 2; position + 4 < end;) {
    if (view.getUint8(position++) !== 0xff) return
    while (position < end && view.getUint8(position) === 0xff) position++
    if (position + 3 > end) return
    const marker = view.getUint8(position++)
    const length = view.getUint16(position)
    if (length < 2 || position + length >= end - 2) return
    if (marker === 0xda) return frame // Start of scan, beyond this point bytes are entropy-coded.
    if (marker >= 0xc0 && marker <= 0xc2) {
      if (frame || length < 11 || length !== 8 + 3 * view.getUint8(position + 7)) return
      frame = { width: view.getUint16(position + 5), height: view.getUint16(position + 3) }
    } else if (!(marker >= 0xe0 && marker <= 0xef) && ![0xc4, 0xdb, 0xdd, 0xfe].includes(marker)) {
      return
    }
    position += length
  }
}

export function feedbackImageSize(bytes: Uint8Array, type: 'image/png' | 'image/jpeg') {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength)
  const size = type === 'image/png' ? pngSize(view) : jpegSize(view)
  if (!size?.width || !size.height) throw new Error('仅支持格式完整的静态 PNG 和 JPEG 图片。')
  if (size.width > 8192 || size.height > 8192 || size.width * size.height > 16 * 1024 * 1024) {
    throw new Error('图片分辨率过高，单边上限为 8192 像素，总像素上限为 16,777,216。')
  }
  return size
}

export function filterArchiveEntries(entries: ArchiveEntry[], query: string, onlyPreviewable: boolean) {
  const needle = query.trim().replaceAll('\\', '/').toLowerCase()
  return entries.filter((entry) => (!onlyPreviewable || entry.previewable)
    && entry.name.replaceAll('\\', '/').toLowerCase().includes(needle))
}

type LogHit = { start: number; length: number }

export function findPreviewText(text: string, query: string): LogHit[] {
  if (!query) return []
  const pattern = new RegExp(query.replace(/[.*+?^{}()$|[\]\\]/g, '\\$&'), 'giu')
  return Array.from(text.matchAll(pattern), (match) => ({ start: match.index, length: match[0].length }))
}

export function feedbackSearchExcerpt(text: string, query: string) {
  const hit = findPreviewText(text, query.trim())[0]
  if (!hit) return
  const end = hit.start + hit.length
  const before = Array.from(text.slice(0, hit.start))
  const after = Array.from(text.slice(end))
  return {
    prefix: (before.length > 8 ? '…' : '') + before.slice(-8).join(''),
    match: text.slice(hit.start, end),
    suffix: after.slice(0, 20).join('') + (after.length > 20 ? '…' : ''),
  }
}

export function previewLevelHits(text: string) {
  const error: LogHit[] = []
  const warning: LogHit[] = []
  let start = 0
  for (const line of text.split('\n')) {
    // Use the first level on each line. An INFO message mentioning ERROR is still informational.
    const token = /\b(?:trace|debug|info|warning|warn|error|fatal|critical|\w*exception)\b|错误|异常|警告|告警/i.exec(line)
    if (token && !/^(trace|debug|info)$/i.test(token[0])) {
      const group = /^(warn|警告|告警)/i.test(token[0]) ? warning : error
      group.push({ start: start + token.index, length: token[0].length })
    }
    start += line.length + 1
  }
  return { error, warning }
}
