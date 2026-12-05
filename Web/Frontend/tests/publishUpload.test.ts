import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiRequestError, AuthRequiredError } from '../src/services/request.ts'
import { publishCvwsPackage, publishPluginPackage } from '../src/services/site.ts'
import { publishRequestError } from '../src/utils/publishRequestError.ts'

test('multipart publishing keeps browser authentication and distinguishes retryable and pending responses', async (t) => {
  let status = 503
  let response: unknown = { error: 'Index unavailable', retryable: true }
  let path = ''
  let redirect = ''
  const form = new FormData()
  form.append('package', new File(['fixture'], 'Example-1.0.cvxp'))

  class PublishXhr {
    readonly upload: { onprogress?: (event: ProgressEvent) => void } = {}
    readonly headers = new Headers()
    onload?: () => void
    status = 0
    response: unknown = null
    responseType = ''
    withCredentials = false

    open(method: string, url: string) {
      assert.equal(method, 'POST')
      assert.equal(url, path)
    }

    setRequestHeader(name: string, value: string) {
      this.headers.set(name, value)
    }

    getResponseHeader(name: string) {
      return name === 'Retry-After' && status === 503 ? '5' : null
    }

    send(body: FormData) {
      assert.equal(body, form)
      assert.equal(this.withCredentials, true)
      assert.equal(this.responseType, 'json')
      assert.equal(this.headers.get('X-ColorVision-Web'), '1')
      assert.equal(this.headers.get('Accept'), 'application/json')
      assert.equal(this.headers.get('X-CSRF-Token'), 'test-csrf')
      this.status = status
      this.response = response
      this.upload.onprogress?.({ lengthComputable: true, total: 10, loaded: 10 } as ProgressEvent)
      this.onload?.()
    }
  }

  t.mock.method(globalThis, 'fetch', async (url) => {
    assert.equal(url, '/api/auth/session')
    return Response.json({ csrf_token: 'test-csrf' })
  })
  Object.defineProperty(globalThis, 'XMLHttpRequest', { configurable: true, value: PublishXhr })
  Object.defineProperty(globalThis, 'window', {
    configurable: true,
    value: { location: { pathname: '/admin/publish', search: '', hash: '', replace: (url: string) => { redirect = url } } },
  })
  t.after(() => {
    Reflect.deleteProperty(globalThis, 'XMLHttpRequest')
    Reflect.deleteProperty(globalThis, 'window')
  })

  path = '/api/packages/publish'
  const progress: number[] = []
  await assert.rejects(publishPluginPackage(form, (percent) => progress.push(percent)), (error) => {
    assert.ok(error instanceof ApiRequestError)
    assert.equal(error.status, 503)
    assert.equal(error.payload, response)
    assert.match(publishRequestError(error), /文件已保留，请在 5 秒后重试/)
    return true
  })
  assert.deepEqual(progress, [100])

  status = 409
  response = { error: 'Publication in progress', retryable: true }
  await assert.rejects(publishPluginPackage(form), (error) => {
    assert.match(publishRequestError(error), /正在发布.*稍后重试/)
    return true
  })
  response = { error: '该版本已存在', retryable: false }
  await assert.rejects(publishPluginPackage(form), (error) => {
    assert.match(publishRequestError(error), /核对目标版本.*该版本已存在/)
    return true
  })

  path = '/api/tool/cvwindowsservice/publish'
  status = 202
  response = { status: 'pending' }
  await assert.rejects(publishCvwsPackage(form), (error) => {
    assert.match(publishRequestError(error), /正在处理.*核对目标版本/)
    return true
  })

  status = 201
  response = { result: { version: '1.0' } }
  assert.equal(await publishCvwsPackage(form), response)

  status = 401
  response = { error: 'Authentication required' }
  await assert.rejects(publishCvwsPackage(form), AuthRequiredError)
  assert.equal(redirect, '/login?next=%2Fadmin%2Fpublish')
})
