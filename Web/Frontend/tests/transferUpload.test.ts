import assert from 'node:assert/strict'
import { createHash, webcrypto } from 'node:crypto'
import test, { type TestContext } from 'node:test'

import { UploadCanceledError, uploadTransferFile } from '../src/services/transferUpload.ts'

const sampleSize = 64 * 1024
const first = new Uint8Array(sampleSize).fill(0x19)
const last = new Uint8Array(sampleSize).fill(0xe3)
const largeFileSize = Math.round(2.06 * 1024 ** 3)

for (const secureContext of [false, true]) {
  test(`transfer upload preserves SHA-256 fingerprints with Web Crypto ${secureContext ? 'available' : 'unavailable (HTTP)'}`, async (t) => {
    t.mock.getter(globalThis, 'crypto', () => (secureContext ? webcrypto : {
      getRandomValues: webcrypto.getRandomValues.bind(webcrypto),
    }) as Crypto)
    t.mock.getter(globalThis, 'localStorage', () => ({ getItem: () => null, setItem: () => {} }) as unknown as Storage)

    const ranges: [number, number][] = []
    const largeFile = {
      name: 'ColorVision_Diagnostics.zip',
      size: largeFileSize,
      lastModified: 1792972800000,
      slice(start: number, end = largeFileSize) {
        ranges.push([start, end])
        assert.ok(end - start <= sampleSize, 'fingerprinting must not read the whole multi-GB file')
        return new Blob([start === 0 ? first : last])
      },
    } as File
    const small = new Uint8Array([0, 1, 127, 128, 255])
    const fixtures = [
      { file: new File([], 'empty.zip'), first: new Uint8Array(), last: new Uint8Array() },
      { file: new File([small], '小文件.zip', { lastModified: 1792972800000 }), first: small, last: small },
      { file: largeFile, first, last },
    ]

    for (const fixture of fixtures) {
      const { file } = fixture
      const expectedFingerprint = createHash('sha256')
        .update(`${file.name}\u0000${file.size}\u0000${file.lastModified}`)
        .update(fixture.first)
        .update(fixture.last)
        .digest('hex')
      let sessionCreated = false
      t.mock.method(globalThis, 'fetch', async (url, options) => {
        if (url === '/api/auth/session') return Response.json({ csrf_token: 'test-csrf' })
        assert.equal(url, '/api/transfer/uploads')
        assert.equal(options?.method, 'POST')
        assert.deepEqual(JSON.parse(String(options?.body)), {
          filename: file.name,
          total_size: file.size,
          fingerprint: expectedFingerprint,
          max_part_size: 8 * 1024 * 1024,
        })
        const headers = options?.headers as Record<string, string>
        assert.match(headers['X-Transfer-Client'], /^[0-9a-f-]{36}$/i)
        sessionCreated = true
        return Response.json({ error: 'test stopped before body transfer' }, { status: 413 })
      })

      await assert.rejects(uploadTransferFile(file), /stopped before body transfer/)
      assert.equal(sessionCreated, true)
    }
    assert.deepEqual(ranges, [[0, sampleSize], [largeFileSize - sampleSize, largeFileSize]])
  })
}

function multipartFixture(t: TestContext, data = 'aaaabbbbccccdddde') {
  const file = new File([data], 'sample.cvraw')
  const id = 'a'.repeat(32)
  const url = '/api/transfer/uploads/' + id
  const session = {
    upload_id: id, name: file.name, total_size: file.size, part_size: 4, max_parallel_parts: 2,
    complete: false, parts: {} as Record<number, string>, sha256: '', share_url: '',
  }
  const digest = (s: string) => createHash('sha256').update(s).digest('hex')
  const requests: number[] = []
  const active = new Map<number, PartXhr>()
  const events: string[] = []
  let onSend: (xhr: PartXhr) => void = xhr => xhr.finish()
  class PartXhr {
    readonly upload: { onprogress?: (event: ProgressEvent) => void } = {}
    readonly headers = new Headers()
    number = 0
    status = 0
    response: unknown = null
    onload?: () => void
    onerror?: () => void
    onabort?: () => void
    open(method: string, path: string) {
      assert.equal(method, 'PUT')
      assert.ok(path.startsWith(url + '/parts/'))
      this.number = Number(path.split('/').pop())
    }
    setRequestHeader(name: string, value: string) {
      this.headers.set(name, value)
    }
    send(part: Blob) {
      assert.equal(this.headers.get('X-CSRF-Token'), 'test-csrf')
      assert.equal(this.headers.get('X-Transfer-Client'), '11111111-1111-4111-8111-111111111111')
      const bytes = data.slice((this.number - 1) * 4, this.number * 4)
      assert.equal(part.size, bytes.length)
      assert.equal(this.headers.get('X-Part-SHA256'), digest(bytes))
      requests.push(this.number)
      active.set(this.number, this)
      this.upload.onprogress?.({ loaded: part.size } as ProgressEvent)
      onSend(this)
    }
    finish(drop = false) {
      active.delete(this.number)
      session.parts[this.number] = this.headers.get('X-Part-SHA256')!
      this.status = 200
      this.response = { part_number: this.number, sha256: session.parts[this.number] }
      if (drop) this.onerror?.()
      else this.onload?.()
    }
    abort() {
      active.delete(this.number)
      this.onabort?.()
    }
  }
  t.mock.getter(globalThis, 'localStorage', () => ({ getItem: () => '11111111-1111-4111-8111-111111111111' }) as unknown as Storage)
  t.mock.method(globalThis, 'fetch', async (path, options) => {
    if (path === '/api/auth/session') return Response.json({ csrf_token: 'test-csrf' })
    if (path === url + '/complete') {
      assert.equal(options?.method, 'POST')
      assert.equal(Object.keys(session.parts).length, Math.ceil(data.length / 4))
      session.complete = true
      session.sha256 = digest(data)
      session.share_url = '/transfer/share/' + 'b'.repeat(32)
      events.push('complete')
    } else if (path === url) events.push('status')
    else assert.equal(path, '/api/transfer/uploads')
    return Response.json(session)
  })
  Object.defineProperty(globalThis, 'XMLHttpRequest', { configurable: true, value: PartXhr })
  t.after(() => { Reflect.deleteProperty(globalThis, 'XMLHttpRequest') })
  return { session, file, requests, events, active, digest, respond: (fn: typeof onSend) => { onSend = fn } }
}

test('a blocked first part does not block later parts; lost replies use the manifest and do not inflate progress', async (t) => {
  const f = multipartFixture(t)
  f.session.parts[3] = f.digest('cccc')
  f.respond(xhr => {
    if (xhr.number !== 1) xhr.finish(xhr.number === 5)
    if (f.session.parts[5]) f.active.get(1)?.finish()
  })
  const loaded: number[] = []
  const resumed: number[] = []
  const result = await uploadTransferFile(f.file, {
    onProgress: p => loaded.push(p.loaded), onResume: n => resumed.push(n),
  })
  assert.deepEqual(resumed, [4])
  assert.equal(result.share_url, f.session.share_url)
  assert.deepEqual(f.requests.sort(), [1, 2, 4, 5])
  assert.deepEqual(f.events, ['status', 'complete'])
  assert.equal(loaded.at(-1), f.file.size)
  assert.deepEqual(loaded, [...loaded].sort((a, b) => a - b))
})

test('cancel aborts every active part without publishing an incomplete file', async (t) => {
  const f = multipartFixture(t)
  const controller = new AbortController()
  f.respond(() => { if (f.active.size === 2) controller.abort() })
  await assert.rejects(uploadTransferFile(f.file, { signal: controller.signal }), UploadCanceledError)
  assert.equal(f.active.size, 0)
  assert.deepEqual(f.events, [])
})

test('a sampled fingerprint cannot silently reuse a different middle part', async (t) => {
  const f = multipartFixture(t)
  f.session.parts[2] = f.digest('oops')
  await assert.rejects(uploadTransferFile(f.file), /与断点内容不同/)
  assert.equal(f.session.complete, false)
})

test('an empty upload still needs an explicit completion receipt', async (t) => {
  const f = multipartFixture(t, '')
  const result = await uploadTransferFile(f.file)
  assert.equal(result.bytes_written, 0)
  assert.deepEqual(f.requests, [])
  assert.deepEqual(f.events, ['complete'])
})
