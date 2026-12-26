import assert from 'node:assert/strict'
import test from 'node:test'
import { getFeedbackPreview } from '../src/services/feedbackPreview.ts'
import { ApiRequestError } from '../src/services/request.ts'
import {
  feedbackImageLimit, feedbackImageSize, feedbackSearchExcerpt, filterArchiveEntries, findPreviewText, previewLevelHits, supportsFeedbackPreview,
} from '../src/utils/feedbackPreview.ts'

test('search excerpts keep the literal match and trim surrounding text by Unicode code point', () => {
  const prefix = '🔧重新连接后出现'
  const suffix = '复'.repeat(19) + '📸'
  assert.deepEqual(feedbackSearchExcerpt('…前文' + prefix + 'Err[1]+' + suffix + '后文', ' err[1]+ '), {
    prefix: '…' + prefix, match: 'Err[1]+', suffix: suffix + '…',
  })
  assert.deepEqual(feedbackSearchExcerpt('中' + '文'.repeat(200), '文'.repeat(200)), {
    prefix: '中', match: '文'.repeat(200), suffix: '',
  })
  assert.equal(feedbackSearchExcerpt('无匹配', ' '), undefined)
  assert.equal(feedbackSearchExcerpt('无匹配', '.*'), undefined)
})

test('preview routes preserve literal names and request only the selected ZIP entry', async (t) => {
  const feedbackId = 'test #01'
  const filename = '诊断 & 1+.ZIP'
  const entry = 'AppLogs/工位+1/A?b=5#test.txt'
  const requests: URL[] = []
  const archive = {
    kind: 'archive', filename, entries: [{ name: entry, size_bytes: 48, previewable: true }], total: 1, truncated: false,
  }
  const text = {
    kind: 'text', filename, entry, size_bytes: 48, encoding: 'utf-8', text: 'ERROR <test>', truncated: true,
    range: 'tail', redacted_lines: 1,
  }
  t.mock.method(globalThis, 'fetch', async (path) => {
    const url = new URL(path, 'http://localhost')
    requests.push(url)
    return Response.json(url.searchParams.has('entry') ? text : archive)
  })
  assert.deepEqual(await getFeedbackPreview({ feedbackId, filename }), archive)
  assert.equal(requests.length, 1)
  assert.equal(requests[0].pathname, '/api/admin/feedback/test%20%2301/preview')
  assert.deepEqual(Object.fromEntries(requests[0].searchParams), { filename })
  assert.deepEqual(await getFeedbackPreview({ feedbackId, filename, entry }), text)
  assert.deepEqual(Object.fromEntries(requests[1].searchParams), { filename, entry })
})

test('wrong targets, legacy responses and late canceled previews never supply log content', async (t) => {
  const target = { feedbackId: 'sample', filename: 'diagnostics.zip', entry: 'events.txt' }
  for (const body of [
    '<html>登录</html>',
    { kind: 'text', filename: target.filename, text: 'wrong item' },
    { kind: 'text', filename: 'other.zip', entry: target.entry, text: 'wrong archive' },
    { kind: 'archive', filename: target.filename, entries: [] },
  ]) {
    const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json(body))
    await assert.rejects(getFeedbackPreview(target), /无法确认/)
    fetch.mock.restore()
  }
  const controller = new AbortController()
  t.mock.method(globalThis, 'fetch', async () => {
    controller.abort()
    return Response.json({ kind: 'text', filename: target.filename, entry: target.entry, text: 'late' })
  })
  await assert.rejects(getFeedbackPreview(target, controller.signal), { name: 'AbortError' })
})

test('preview failure stays separate from downloading an attachment', async (t) => {
  const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json({
    error: '不支持该格式', code: 'preview_unsupported',
  }, { status: 415 }))
  await assert.rejects(getFeedbackPreview({ feedbackId: 'sample', filename: 'binary.txt' }),
    (error) => error instanceof ApiRequestError && error.status === 415 && error.message === '不支持该格式')
  assert.equal(fetch.mock.callCount(), 1)
})

test('archive search respects server previewability and keeps the original path', () => {
  for (const name of ['bundle.zip', 'APP.LOG', 'App.log.12', '20261222.TXT']) assert.ok(supportsFeedbackPreview(name))
  for (const name of ['config.json', 'database.db', 'app.log.old', 'app.txt.exe']) assert.ok(!supportsFeedbackPreview(name))
  const entries = [
    { name: 'AppLogs/AppData/20261222.txt', size_bytes: 1, previewable: true },
    { name: 'AppLogs/AppData/secret.txt', size_bytes: 2, previewable: false },
    { name: 'WindowsEvents/Application.txt', size_bytes: 3, previewable: true },
  ]
  assert.deepEqual(filterArchiveEntries(entries, '  logs\\AppData ', true), [entries[0]])
  assert.deepEqual(filterArchiveEntries(entries, 'AppData', false), entries.slice(0, 2))
  assert.deepEqual(filterArchiveEntries(entries, 'secret', true), [])
})

test('preview text search treats punctuation as literal text and returns precise original offsets', () => {
  const text = 'İ😀 [a+b] C:\\temp\\x.log\n[A+B] .*$?{}()^|'
  const find = (query: string) => findPreviewText(text, query).map(({ start, length }) => text.slice(start, start + length))
  assert.deepEqual(find('[a+b]'), ['[a+b]', '[A+B]'])
  assert.deepEqual(find('C:\\temp\\x.log'), ['C:\\temp\\x.log'])
  assert.deepEqual(find('.*$?{}()^|'), ['.*$?{}()^|'])
  assert.deepEqual(find(''), [])
})

test('level navigation retains log context and distinguishes application and Windows event levels', () => {
  const text = [
    '2026-12-12 09:20:30,150 [43] INFO Camera - reset ERROR latch',
    '2026-12-12 09:20:31,192 [43] WARN Camera - failed: ERROR',
    '[2026-12-12 09:20:32] Error',
    'System.InvalidOperationException: Device',
    '[2026-12-12 09:20:33] Warning',
    '告警：重试中',
    '设备错误',
    'FATAL Camera',
  ].join('\r\n')
  const hits = previewLevelHits(text)
  const tokens = (kind: keyof typeof hits) => hits[kind].map(({ start, length }) => text.slice(start, start + length))
  assert.deepEqual(tokens('error'), ['Error', 'InvalidOperationException', '错误', 'FATAL'])
  assert.deepEqual(tokens('warning'), ['WARN', 'Warning', '告警'])
})

const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=', 'base64')
const imageTarget = { feedbackId: 'sample #1', filename: '工位 + 1.PNG', sizeBytes: png.length }

test('standalone pictures use the authenticated download route and never expand ZIP image entries', async (t) => {
  for (const name of ['screen.jpg', '工位.PNG', '2.JPEG']) assert.ok(supportsFeedbackPreview(name))
  for (const name of ['x.jpg.htm', 'vector.svg', 'x.webp', 'a.gif']) assert.ok(!supportsFeedbackPreview(name))
  const urls: string[] = []
  t.mock.method(globalThis, 'fetch', async (path: string, options: RequestInit) => {
    urls.push(path)
    if (path.includes('/preview?')) return Response.json({ error: '仅下载原包' }, { status: 415 })
    assert.equal(options.credentials, 'same-origin')
    assert.equal(options.mode, 'same-origin')
    assert.equal(options.cache, 'no-store')
    assert.equal(options.redirect, 'error')
    assert.equal(new Headers(options.headers).get('X-ColorVision-Web'), '1')
    return new Response(png, { headers: { 'Content-Type': 'application/octet-stream' } })
  })
  const result = await getFeedbackPreview(imageTarget)
  assert.equal(result.kind, 'image')
  assert.equal(result.blob.type, 'image/png')
  assert.deepEqual(Buffer.from(await result.blob.arrayBuffer()), png)
  assert.deepEqual([result.width, result.height], [1, 1])
  await assert.rejects(getFeedbackPreview({ ...imageTarget, filename: 'bundle.zip', entry: 'screen.png' }), /仅下载/)
  assert.deepEqual(urls, [
    '/api/feedback/sample%20%231/attachments/%E5%B7%A5%E4%BD%8D%20%2B%201.PNG',
    '/api/admin/feedback/sample%20%231/preview?filename=bundle.zip&entry=screen.png',
  ])
})

test('invalid responses, mixed formats and stale metadata never become an image', async (t) => {
  for (const response of [
    Response.json({ error: 'no access' }, { status: 403 }),
    new Response(png, { status: 206, headers: { 'Content-Type': 'image/png' } }),
    new Response(png, { headers: { 'Content-Type': 'text/html' } }),
    new Response(png, { headers: { 'Content-Type': 'image/svg+xml' } }),
    new Response(png, { headers: { 'Content-Type': 'image/jpeg' } }),
    new Response(png, { headers: { 'Content-Type': 'image/png', 'Content-Length': String(png.length + 1) } }),
    new Response(png.subarray(0, -1), { headers: { 'Content-Type': 'image/png' } }),
    new Response('<svg></svg>'.padEnd(png.length), { headers: { 'Content-Type': 'image/png' } }),
    new Response('<html>login</html>'.padEnd(png.length), { headers: { 'Content-Type': 'application/octet-stream' } }),
  ]) {
    const fetch = t.mock.method(globalThis, 'fetch', async () => response)
    await assert.rejects(getFeedbackPreview(imageTarget), /权限|完整|类型|大小|格式/)
    fetch.mock.restore()
  }
})

test('size bounds apply before download and to the stream without Content-Length', async (t) => {
  const block = new Uint8Array(1024 * 1024)
  let cancelled = false
  const fetch = t.mock.method(globalThis, 'fetch', async () => new Response(new ReadableStream({
    pull(controller) { controller.enqueue(block) },
    cancel() { cancelled = true },
  }), { headers: { 'Content-Type': 'image/png' } }))
  await assert.rejects(getFeedbackPreview({ ...imageTarget, sizeBytes: feedbackImageLimit + 1 }), /12 MiB/)
  assert.equal(fetch.mock.callCount(), 0)
  await assert.rejects(getFeedbackPreview({ ...imageTarget, sizeBytes: undefined }), /12 MiB/)
  assert.equal(cancelled, true)
  fetch.mock.restore()
  const abort = new AbortController()
  t.mock.method(globalThis, 'fetch', async () => {
    abort.abort()
    return new Response(png, { headers: { 'Content-Type': 'image/png' } })
  })
  await assert.rejects(getFeedbackPreview(imageTarget, abort.signal), { name: 'AbortError' })
})

test('image headers reject animation, invalid frame sizes, truncated segments and mismatched signatures before decode', () => {
  const resized = (width: number, height: number) => {
    const bytes = Buffer.from(png)
    bytes.writeUInt32BE(width, 16)
    bytes.writeUInt32BE(height, 20)
    return bytes
  }
  const animation = Buffer.concat([png.subarray(0, 33), Buffer.from('000000086163544c', 'hex'), Buffer.alloc(12), png.subarray(33)])
  for (const data of [resized(8193, 1), resized(4096, 4097), resized(0, 100), animation, png.subarray(0, -1)]) {
    assert.throws(() => feedbackImageSize(data, 'image/png'))
  }
  // Minimal progressive JPEG structure. Pixel decoding is delegated to the browser.
  const jpeg = Buffer.from('ffd8 ffe1000600010002 ffc2000b080438078001011100 ffda0008010100003f00 00ffd9'.replaceAll(' ', ''), 'hex')
  assert.deepEqual(feedbackImageSize(jpeg, 'image/jpeg'), { width: 1920, height: 1080 })
  const large = Buffer.from(jpeg)
  large.writeUInt16BE(8193, 17)
  for (const bytes of [large, jpeg.subarray(0, -2), png, Buffer.from('ffd8ffe1ffffffd9', 'hex')]) {
    assert.throws(() => feedbackImageSize(bytes, 'image/jpeg'))
  }
})
