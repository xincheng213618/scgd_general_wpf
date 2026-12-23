import assert from 'node:assert/strict'
import { createHash, webcrypto } from 'node:crypto'
import test, { type TestContext } from 'node:test'
import { feedbackFileError, FeedbackReceiptUnknown, FeedbackUpload, type FeedbackUploadProgress } from '../src/services/feedbackUpload.ts'

const fields = { message: '  报错  ', machineName: ' TEST-PC ', appVersion: '1.2.3' }
const endpoint = '/api/account/feedback'
const id = '20261223_191000_BJT_aabbccddeeff'
const signal = () => new AbortController().signal
const ignore = () => {}

function serve(t: TestContext, handler: (path: string, headers: Headers, request: RequestInit) => Response | Promise<Response>) {
  t.mock.method(globalThis, 'fetch', async (url: string, request: RequestInit) => {
    if (url === '/api/auth/session') return Response.json({ csrf_token: 'test-csrf' })
    assert.equal(request.redirect, 'error')
    assert.equal(request.credentials, 'same-origin')
    assert.equal(request.cache, 'no-store')
    const headers = new Headers(request.headers)
    assert.equal(headers.get('X-ColorVision-Web'), '1')
    assert.equal(headers.get('X-CSRF-Token'), 'test-csrf')
    assert.ok(request.signal)
    assert.ok(url === endpoint + '/uploads' || url === endpoint + '/uploads/complete')
    assert.match(headers.get('X-Feedback-Upload') ?? '', /^[a-f0-9]{64}$/)
    return handler(url, headers, request)
  })
}

function ack(offset: number, total: number, complete = false) {
  return Response.json({ offset, total, complete, feedbackId: complete ? id : null }, { status: complete ? 201 : 200 })
}

test('text-only submissions preserve newlines and wait for one authenticated receipt', async (t) => {
  let submitted = 0
  const message = '报'.repeat(3998) + '\n错'
  serve(t, (url, headers, request) => {
    assert.equal(request.method, 'POST')
    if (url.endsWith('/complete')) {
      submitted++
      return ack(0, 0, true)
    }
    assert.equal(headers.get('Content-Type'), 'application/json')
    const values = JSON.parse(String(request.body))
    assert.deepEqual(values, {
      message, machineName: 'TEST-PC', appVersion: '1.2.3', clientSubmittedAt: values.clientSubmittedAt, files: [],
    })
    assert.match(String(values.clientSubmittedAt), /T.*Z$/)
    return ack(0, 0)
  })
  const draft = new FeedbackUpload({ ...fields, message }, [])
  const progress: string[] = []
  assert.equal(await draft.send(signal(), (p) => progress.push(p.phase)), id)
  assert.deepEqual(progress, ['uploading', 'completing', 'done'])
  assert.equal(await draft.send(signal(), ignore), id)
  assert.equal(submitted, 1)
})

test('an ambiguous text-only commit recovers its ID without creating another receipt', async (t) => {
  let commits = 0
  const keys = new Set<string>()
  serve(t, (url, headers) => {
    keys.add(headers.get('X-Feedback-Upload')!)
    if (url.endsWith('/complete')) {
      commits++
      return Response.json({ offset: 0, total: 0, complete: true, feedbackId: '../invalid' })
    }
    assert.equal(headers.get('X-Feedback-Require-Existing'), commits ? '1' : null)
    return ack(0, 0, commits > 0)
  })
  const draft = new FeedbackUpload(fields, [])
  await assert.rejects(draft.send(signal(), (p) => assert.notEqual(p.phase, 'done')), /编号/)
  assert.equal(await draft.send(signal(), ignore), id)
  assert.equal(keys.size, 1)
  assert.equal(commits, 1)
})

test('reserved attachment names are rejected before hashing, empty files and duplicate names are allowed', async (t) => {
  for (const name of ['CON', 'aux .log', 'Nul.dat', 'prn.txt', 'CONIN$.log', 'CONOUT$', 'com1.log.2', 'lpt³.log']) {
    assert.match(feedbackFileError(new File([], name)) ?? '', /Windows 保留的设备名/, name)
  }
  for (const name of ['console.log', 'com10.log', 'COM1-1.txt', 'my.NUL.dat', 'lpt?2.txt']) {
    assert.equal(feedbackFileError(new File([], name)), undefined, name)
  }
  for (const name of ['FEEDBACK.JSON', '.Admin.json', 'feedback.json.tmp', '.feedback.json.part', '.admin.tmp',
    'dir/trace.log', '..', 'invalid.', 'x'.repeat(256)]) {
    assert.ok(feedbackFileError(new File([], name)), name)
  }
  const files = [new File([], 'empty.txt'), new File([], 'empty.txt')]
  assert.equal(feedbackFileError(files[0]), undefined)
  let requests = 0
  serve(t, (path, _, request) => {
    requests++
    assert.equal(request.method, 'POST')
    if (path.endsWith('/complete')) return ack(0, 0, true)
    const empty = { name: 'empty.txt', size: 0, sha256: createHash('sha256').digest('hex') }
    assert.deepEqual(JSON.parse(String(request.body)).files, [empty, empty])
    return ack(0, 0)
  })
  await assert.rejects(new FeedbackUpload(fields, [new File([], '.admin.json')]).send(signal(), ignore))
  await assert.rejects(new FeedbackUpload(fields, Array(11).fill(files[0])).send(signal(), ignore))
  await assert.rejects(new FeedbackUpload({ ...fields, message: '' }, []).send(signal(), ignore))
  assert.equal(requests, 0)
  assert.equal(await new FeedbackUpload({ ...fields, message: '' }, files).send(signal(), ignore), id)
  assert.equal(requests, 2)
})

test('HTTP uploads resume incremental hashing, honor individual file boundaries and only count acknowledged bytes', async (t) => {
  t.mock.getter(globalThis, 'crypto', () => ({ getRandomValues: webcrypto.getRandomValues.bind(webcrypto) }) as Crypto)
  const first = new Uint8Array(1024 * 1024 + 13).fill(0x43)
  const last = new Uint8Array([0, 1, 9, 255])
  const total = first.length + last.length
  const file = new File([first], '现场日志.zip')
  const files = [file, new File([], 'empty.txt'), new File([last], '现场日志.zip')]
  const slice = file.slice.bind(file)
  const reads: number[] = []
  t.mock.method(file, 'slice', (start: number, end: number) => {
    reads.push(start)
    assert.ok(end - start <= 1024 * 1024)
    return slice(start, end)
  })
  let offset = 0
  let key = ''
  let published = false
  serve(t, async (path, headers, request) => {
    key ||= headers.get('X-Feedback-Upload')!
    assert.equal(headers.get('X-Feedback-Upload'), key)
    if (path.endsWith('/complete')) {
      assert.equal(offset, total)
      published = true
      return ack(total, total, true)
    }
    if (request.method === 'POST') {
      assert.equal(headers.get('Content-Type'), 'application/json')
      const manifest = JSON.parse(String(request.body))
      assert.equal(manifest.message, '报错')
      assert.deepEqual(manifest.files, [first, new Uint8Array(), last].map((data, index) => ({
        name: files[index].name, size: data.length, sha256: createHash('sha256').update(data).digest('hex'),
      })))
      return ack(offset, total)
    }
    assert.equal(request.method, 'PUT')
    assert.equal(headers.get('Content-Type'), 'application/octet-stream')
    assert.equal(headers.get('Upload-Offset'), String(offset))
    assert.ok(request.body instanceof Blob)
    const data = new Uint8Array(await request.body.arrayBuffer())
    assert.ok(data.length > 0 && data.length <= 4 * 1024 * 1024)
    assert.deepEqual(data, offset < first.length ? first.slice(offset, offset + data.length) : last)
    offset += data.length
    return ack(offset, total)
  })
  const draft = new FeedbackUpload(fields, files)
  const pause = new AbortController()
  await assert.rejects(draft.send(pause.signal, (p) => {
    if (p.hashed) pause.abort()
  }), { name: 'AbortError' })
  assert.deepEqual(reads, [0])
  assert.equal(key, '')
  const progress: FeedbackUploadProgress[] = []
  const result = await draft.send(signal(), (p) => {
    if (p.phase === 'hashing') assert.ok(p.hashed > 0 && p.hashed <= total)
    else assert.equal(p.hashed, total)
    assert.equal(p.confirmed, offset)
    assert.equal(p.phase === 'done', published)
    progress.push(p)
  })
  assert.equal(reads[1], 1024 * 1024)
  assert.equal(result, id)
  assert.deepEqual(progress.slice(-2).map((p) => p.phase), ['completing', 'done'])
})

test('re-query a lost block, resume after pause, and recover a lost final response with the original receipt only', async (t) => {
  const draft = new FeedbackUpload(fields, [new File(['abcd'], 'trace.log'), new File(['ef'], 'b.txt')])
  const pause = new AbortController()
  const queries: string[] = []
  const keys = new Set<string>()
  const offsets: number[] = []
  let accepted = 0
  let commits = 0
  serve(t, (path, headers, request) => {
    keys.add(headers.get('X-Feedback-Upload')!)
    if (path.endsWith('/complete')) {
      commits++
      return Response.json({ error: 'lost receipt' }, { status: 503 })
    }
    if (request.method === 'POST') {
      queries.push(String(request.body))
      assert.equal(headers.get('X-Feedback-Require-Existing'), commits ? '1' : null)
      return ack(accepted, 6, commits > 0)
    }
    assert.equal(headers.get('Upload-Offset'), String(accepted))
    offsets.push(accepted)
    accepted += (request.body as Blob).size
    if (accepted === 4) throw new TypeError('lost block acknowledgment')
    return ack(accepted, 6)
  })
  await assert.rejects(draft.send(pause.signal, (p) => {
    if (p.phase === 'uploading' && p.confirmed === 4) pause.abort()
  }), { name: 'AbortError' })
  assert.equal(await draft.send(signal(), ignore), id)
  assert.equal(keys.size, 1)
  assert.equal(new Set(queries).size, 1)
  assert.equal(queries.length, 4)
  assert.deepEqual(offsets, [0, 4])
  assert.equal(commits, 1)
})

test('a paused final request can never recreate an expired session', async (t) => {
  const pause = new AbortController()
  const draft = new FeedbackUpload(fields, [new File([], 'trace.log')])
  let attempted = false
  serve(t, (path, headers) => {
    if (path.endsWith('/complete')) {
      attempted = true
      pause.abort()
      return ack(0, 0, true)
    }
    if (!attempted) return ack(0, 0)
    assert.equal(headers.get('X-Feedback-Require-Existing'), '1')
    return Response.json({ error: 'gone' }, { status: 410 })
  })
  await assert.rejects(draft.send(pause.signal, ignore), { name: 'AbortError' })
  await assert.rejects(draft.send(signal(), ignore), FeedbackReceiptUnknown)
})

test('pause also interrupts a pending file read without sending any data', async (t) => {
  const pause = new AbortController()
  const file = new File(['a'], 'trace.log')
  const unreadable = file.slice()
  t.mock.method(file, 'slice', () => unreadable)
  t.mock.method(unreadable, 'arrayBuffer', () => {
    queueMicrotask(() => pause.abort())
    return new Promise<ArrayBuffer>(() => {})
  })
  const fetch = t.mock.method(globalThis, 'fetch', () => assert.fail('cancelled read must not reach the server'))
  await assert.rejects(new FeedbackUpload(fields, [file]).send(pause.signal, ignore), { name: 'AbortError' })
  assert.equal(fetch.mock.callCount(), 0)
})

test('bad progress, empty IDs, wrong block offsets and incomplete commits are never accepted', async (t) => {
  let response: () => Response
  serve(t, () => response())
  for (const responses of [
    [ack(0, 2)], [ack(0.5, 1)], [ack(-1, 1)], [ack(2, 1)], [ack(0, 1, true)],
    [Response.json({ offset: 0, total: 1 })], [Response.json({ offset: 1, total: 1, complete: true, feedbackId: ' ' })],
    [ack(0, 1), ack(0, 1)], [ack(1, 1), ack(1, 1)],
  ]) {
    response = () => responses.shift()!
    const draft = new FeedbackUpload(fields, [new File(['a'], 'trace.log')])
    await assert.rejects(draft.send(signal(), (p) => assert.notEqual(p.phase, 'done')), /进度无效|尚未确认/)
    assert.equal(responses.length, 0)
  }
})

test('a missing account or interrupted backoff does not fall back to anonymous submission', async (t) => {
  const draft = new FeedbackUpload(fields, [new File(['x'], 'trace.log')])
  let requests = 0
  serve(t, () => Response.json({ error: 'unavailable' }, { status: ++requests === 1 ? 401 : 503 }))
  await assert.rejects(draft.send(signal(), ignore), /重新登录/)
  const pause = new AbortController()
  await assert.rejects(draft.send(pause.signal, (p) => {
    if (p.phase === 'retrying') {
      assert.equal(p.retry, 1)
      queueMicrotask(() => pause.abort())
    }
  }), { name: 'AbortError' })
  assert.equal(requests, 2)
})

test('a smaller proxy limit rechecks the server offset and a concurrent send cannot race the same session', async (t) => {
  const proxyLimit = 64 * 1024
  const total = 5 * proxyLimit
  const draft = new FeedbackUpload(fields, [new File([new Uint8Array(total)], 'trace.log')])
  let accepted = 0
  let rejected = 0
  let queries = 0
  serve(t, (path, headers, request) => {
    if (path.endsWith('/complete')) return ack(accepted, total, true)
    if (request.method === 'POST') {
      queries++
      return ack(accepted, total)
    }
    assert.equal(Number(headers.get('Upload-Offset')), accepted)
    const block = request.body as Blob
    if (block.size > proxyLimit) {
      rejected++
      return Response.json({ error: 'body too large' }, { status: 413 })
    }
    accepted += block.size
    return ack(accepted, total)
  })
  const uploading = draft.send(signal(), ignore)
  await assert.rejects(draft.send(signal(), ignore), /正在提交/)
  assert.equal(await uploading, id)
  assert.deepEqual({ accepted, rejected, queries }, { accepted: total, rejected: 1, queries: 2 })
})

test('repeated block conflicts without forward progress exhaust the retry budget', async (t) => {
  const draft = new FeedbackUpload(fields, [new File(['x'], 'trace.log')])
  t.mock.method(globalThis, 'setTimeout', (callback: () => void) => queueMicrotask(callback))
  let attempts = 0
  serve(t, (_, __, request) => {
    if (request.method === 'POST') return ack(0, 1)
    return Response.json({ error: 'conflict' }, { status: ++attempts > 6 ? 400 : 409 })
  })
  const retries: number[] = []
  await assert.rejects(draft.send(signal(), (p) => {
    if (p.retry) retries.push(p.retry)
  }), /稍后继续/)
  assert.equal(attempts, 6)
  assert.deepEqual(retries, [1, 2, 3, 4, 5])
})
