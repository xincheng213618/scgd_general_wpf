import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiRequestError, getJson } from '../src/services/request.ts'
import { handleChunkFailureLocally, installChunkRecovery } from '../src/utils/chunkRecovery.ts'

const devicesUrl = '/api/admin/stats/update-devices?page=1&pageSize=50'

test('chunk recovery leaves the import rejected and limits automatic reloads', (t) => {
  const browser = new EventTarget()
  const saved = new Map<string, string>()
  const reload = t.mock.fn()
  let now = 100_000
  t.mock.method(Date, 'now', () => now)
  Object.defineProperty(globalThis, 'window', {
    configurable: true,
    value: Object.assign(browser, {
      location: { reload },
      sessionStorage: { getItem: (key: string) => saved.get(key), setItem: (key: string, value: string) => saved.set(key, value) },
    }),
  })
  t.after(() => { Reflect.deleteProperty(globalThis, 'window') })
  installChunkRecovery()

  const reportFailure = () => browser.dispatchEvent(new Event('vite:preloadError', { cancelable: true }))
  assert.equal(reportFailure(), true)
  assert.equal(reportFailure(), true)
  assert.equal(reload.mock.callCount(), 1)
  now += 60_000
  assert.equal(reportFailure(), true)
  assert.equal(reload.mock.callCount(), 2)
})

test('chunk recovery skips the rejection handled by a panel but reloads for an unrelated failure', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const browser = new EventTarget()
  const reload = t.mock.fn()
  Object.defineProperty(globalThis, 'window', {
    configurable: true,
    value: Object.assign(browser, {
      location: { reload },
      sessionStorage: { getItem: () => null, setItem: () => {} },
    }),
  })
  t.after(() => { Reflect.deleteProperty(globalThis, 'window') })
  installChunkRecovery()

  const handled = new TypeError('Panel chunk failed')
  browser.dispatchEvent(Object.assign(new Event('vite:preloadError'), { payload: handled }))
  await Promise.reject(handled).catch(handleChunkFailureLocally)
  t.mock.timers.tick(0)
  assert.equal(reload.mock.callCount(), 0)

  browser.dispatchEvent(Object.assign(new Event('vite:preloadError'), { payload: new TypeError('Other chunk failed') }))
  t.mock.timers.tick(0)
  assert.equal(reload.mock.callCount(), 1)
})

test('an opted-in device query retries a gateway error with the same URL and signal', async (t) => {
  const { signal } = new AbortController()
  let attempts = 0
  t.mock.method(globalThis, 'fetch', async (url, options) => {
    assert.equal(url, devicesUrl)
    assert.equal(options?.signal, signal)
    attempts++
    return attempts === 1 ? new Response('Bad Gateway', { status: 502 }) : Response.json({ items: [] })
  })

  assert.deepEqual(await getJson(devicesUrl, signal, { retryOnBadGateway: true }), { items: [] })
  assert.equal(attempts, 2)
})

test('gateway retries stop after one attempt and respect cancellation and opt-in', async (t) => {
  const controller = new AbortController()
  const fetch = t.mock.method(globalThis, 'fetch', async () => new Response('Bad Gateway', { status: 502 }))
  const isBadGateway = (error: unknown) => error instanceof ApiRequestError && error.status === 502

  await assert.rejects(getJson(devicesUrl), isBadGateway)
  assert.equal(fetch.mock.callCount(), 1)
  await assert.rejects(getJson(devicesUrl, controller.signal, { retryOnBadGateway: true }), isBadGateway)
  assert.equal(fetch.mock.callCount(), 3)

  fetch.mock.mockImplementationOnce(async () => {
    controller.abort()
    return new Response('Bad Gateway', { status: 502 })
  })
  await assert.rejects(getJson(devicesUrl, controller.signal, { retryOnBadGateway: true }), isBadGateway)
  assert.equal(fetch.mock.callCount(), 4)
})
