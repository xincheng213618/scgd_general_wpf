import type { sha256 } from '@noble/hashes/sha2.js'
import { ApiRequestError, getCsrfToken, parseResponse, WEB_CLIENT_HEADER_NAME, WEB_CLIENT_HEADER_VALUE } from './request.ts'

const endpoint = '/api/account/feedback/uploads'
const minChunk = 64 * 1024
const maxChunk = 4 * 1024 * 1024
const hashChunk = 1024 * 1024
const maxRetries = 5

export interface FeedbackUploadProgress {
  phase: 'hashing' | 'uploading' | 'retrying' | 'completing' | 'done'
  confirmed: number
  total: number
  hashed: number
  retry?: number
}

type Fields = { message: string; machineName: string; appVersion: string }
type Report = (phase: FeedbackUploadProgress['phase'], retry?: number) => void
type Receipt = { offset: number; total: number; complete: boolean; feedbackId?: string | null }

export class FeedbackReceiptUnknown extends Error {
  constructor() {
    super('反馈回执已过期或不可用，请先查看“我的反馈”，避免重复提交。')
    this.name = 'FeedbackReceiptUnknown'
  }
}

export function feedbackFileError(file: File): string | undefined {
  const name = file.name
  const characters = Array.from(name)
  if (!Number.isSafeInteger(file.size) || file.size < 0) return '无法确认附件大小，请重新选择。'
  if (characters.length > 255) return '文件名不能超过 255 个字符。'
  if (/^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³]) *(?:\.|$)/i.test(name)) {
    return '文件名是 Windows 保留的设备名，请改名后再添加。'
  }
  if (!name || /[\\/]|\.$| $/.test(name) || characters.some((char) => char.charCodeAt(0) < 32)
    || /^(?:feedback\.json(?:$|\.)|\.feedback\.json\.|\.admin\.)/i.test(name)) {
    return '文件名不可用，请改名后再添加。'
  }
}

function hex(bytes: Uint8Array) {
  return Array.from(bytes, (byte) => byte.toString(16).padStart(2, '0')).join('')
}

function validId(id: unknown): id is string {
  return typeof id === 'string' && id !== '.' && id !== '..' && /^[a-zA-Z0-9_.-]{1,128}$/.test(id)
}

// The shared session request and Blob.arrayBuffer() cannot be cancelled by this upload.
// Release the UI on pause even when the network or a file on a mounted drive stops responding.
function interruptible<T>(task: Promise<T>, signal: AbortSignal): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const cancel = () => reject(signal.reason)
    signal.addEventListener('abort', cancel, { once: true })
    task.then(resolve, reject).finally(() => signal.removeEventListener('abort', cancel))
    if (signal.aborted) cancel()
  })
}

function waitForRetry(ms: number, signal: AbortSignal) {
  return new Promise<void>((resolve, reject) => {
    signal.throwIfAborted()
    const cancel = () => {
      clearTimeout(timer)
      reject(signal.reason)
    }
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', cancel)
      resolve()
    }, ms)
    signal.addEventListener('abort', cancel, { once: true })
  })
}

async function request<T>(url: string, method: 'POST' | 'PUT', signal: AbortSignal, headers: Record<string, string>, body?: BodyInit) {
  signal.throwIfAborted()
  const csrf = await interruptible(getCsrfToken(), signal)
  signal.throwIfAborted()
  const response = await fetch(url, {
    method, credentials: 'same-origin', redirect: 'error', cache: 'no-store', signal, body,
    headers: {
      [WEB_CLIENT_HEADER_NAME]: WEB_CLIENT_HEADER_VALUE,
      'X-CSRF-Token': csrf, Accept: 'application/json', ...headers,
    },
  })
  return parseResponse<T>(response, { redirectOnUnauthorized: false, discardIfAborted: signal })
}

function serverError(error: ApiRequestError) {
  switch (error.status) {
    case 400: return new Error('请检查反馈内容、附件名称和数量。')
    case 401:
    case 403: return new Error('登录状态或权限已变化，请重新登录原账号后再提交。')
    case 404: return new Error('未找到上传会话，请核对登录账号和服务版本。')
    case 409: return new Error('上传信息不一致，请重新核对附件。')
    case 410: return new FeedbackReceiptUnknown()
    case 413: return new Error('请求超过服务端大小限制，请检查附件。')
    case 422: return new Error('附件校验未通过，请确认文件未被修改后重试。')
    default: return new Error('反馈服务暂时不可用，请稍后重试。')
  }
}

// One immutable set of fields and File references per attempt. Never persist the draft or the upload key.
export class FeedbackUpload {
  readonly #fields: Fields & { clientSubmittedAt: string }
  readonly #files: File[]
  readonly #total: number
  readonly #key: string
  readonly #manifestFiles: { name: string; size: number; sha256: string }[] = []
  #hash?: ReturnType<typeof sha256.create>
  #hashPosition = 0
  #hashed = 0
  #confirmed = 0
  #completionStarted = false
  #sending = false
  #id = ''

  constructor({ message, machineName, appVersion }: Fields, files: File[]) {
    this.#fields = {
      message: message.trim(), machineName: machineName.trim(), appVersion: appVersion.trim(),
      clientSubmittedAt: new Date().toISOString(),
    }
    this.#files = [...files]
    this.#total = files.reduce((sum, file) => sum + file.size, 0)
    this.#key = hex(crypto.getRandomValues(new Uint8Array(32)))
  }

  async send(signal: AbortSignal, onProgress: (progress: FeedbackUploadProgress) => void): Promise<string> {
    signal.throwIfAborted()
    if (this.#sending) throw new Error('这条反馈正在提交中。')
    const report: Report = (phase, retry) => onProgress({
      phase, confirmed: this.#confirmed, total: this.#total, hashed: this.#hashed, retry,
    })
    this.#sending = true
    try {
      if (!this.#id) {
        const manifest = await this.#prepare(signal, report)
        this.#id = await this.#upload(manifest, signal, report)
      }
      report('done')
      return this.#id
    } finally {
      this.#sending = false
    }
  }

  async #prepare(signal: AbortSignal, report: Report) {
    if (!this.#files.length) {
      if (!this.#fields.message) throw new Error('请填写问题描述或添加附件。')
      return JSON.stringify({ ...this.#fields, files: [] })
    }
    if (this.#files.length > 10) throw new Error('最多添加 10 个附件。')
    if (!Number.isSafeInteger(this.#total)) throw new Error('附件总大小超出浏览器支持的范围。')
    for (const file of this.#files) {
      const error = feedbackFileError(file)
      if (error) throw new Error(error)
    }
    // Hash incrementally on HTTP as well as HTTPS. Keep the current hash across a same-page pause.
    if (this.#manifestFiles.length < this.#files.length) report('hashing')
    const { sha256 } = await interruptible(import('@noble/hashes/sha2.js'), signal)
    for (const file of this.#files.slice(this.#manifestFiles.length)) {
      this.#hash ??= sha256.create()
      while (this.#hashPosition < file.size) {
        signal.throwIfAborted()
        const end = Math.min(this.#hashPosition + hashChunk, file.size)
        let bytes: ArrayBuffer
        try {
          bytes = await interruptible(file.slice(this.#hashPosition, end).arrayBuffer(), signal)
        } catch (error) {
          signal.throwIfAborted()
          throw new Error('无法读取附件，请检查文件是否已移动或修改。', { cause: error })
        }
        signal.throwIfAborted()
        if (bytes.byteLength !== end - this.#hashPosition) throw new Error('附件读取不完整，请重新选择。')
        this.#hash.update(new Uint8Array(bytes))
        this.#hashPosition = end
        this.#hashed += bytes.byteLength
        report('hashing')
      }
      this.#manifestFiles.push({ name: file.name, size: file.size, sha256: hex(this.#hash.digest()) })
      this.#hash = undefined
      this.#hashPosition = 0
    }
    return JSON.stringify({ ...this.#fields, files: this.#manifestFiles })
  }

  #nextChunk(size: number) {
    let position = this.#confirmed
    for (const file of this.#files) {
      if (position < file.size) {
        const end = Math.min(file.size, position + size)
        const chunk = file.slice(position, end)
        if (chunk.size !== end - position) throw new Error('附件读取不完整，请重新选择。')
        return chunk
      }
      position -= file.size
    }
    throw new Error('无法定位附件上传位置，请重新选择文件。')
  }

  async #upload(manifest: string, signal: AbortSignal, report: Report) {
    let sync = true
    let retries = 0
    let highest = this.#confirmed
    let size = minChunk
    let limit = maxChunk
    while (true) {
      signal.throwIfAborted()
      const finishing = !sync && this.#confirmed === this.#total
      const headers: Record<string, string> = { 'X-Feedback-Upload': this.#key }
      let body: Blob | string | undefined
      if (sync) {
        body = manifest
        headers['Content-Type'] = 'application/json'
        if (this.#completionStarted) headers['X-Feedback-Require-Existing'] = '1'
      } else if (finishing) {
        // From here on a missing receipt must never cause a second session to be created.
        this.#completionStarted = true
      } else {
        body = this.#nextChunk(size)
        headers['Content-Type'] = 'application/octet-stream'
        headers['Upload-Offset'] = String(this.#confirmed)
      }
      report(finishing ? 'completing' : 'uploading')
      const deadline = AbortSignal.any([signal, AbortSignal.timeout(finishing ? 600000 : 60000)])
      const started = performance.now()
      let result: Receipt
      try {
        const method = sync || finishing ? 'POST' : 'PUT'
        result = await request<Receipt>(finishing ? endpoint + '/complete' : endpoint, method, deadline, headers, body)
      } catch (error) {
        signal.throwIfAborted()
        const status = error instanceof ApiRequestError ? error.status : 0
        if (status === 413 && body instanceof Blob && size > minChunk) {
          limit = size = size / 2
          sync = true
          continue
        }
        const temporary = deadline.aborted || error instanceof TypeError || status >= 500
          || status === 408 || status === 429 || (!sync && (status === 404 || status === 409))
        if (!temporary) {
          if (error instanceof ApiRequestError) throw serverError(error)
          throw new Error('无法读取反馈回执，请留在本页重试。', { cause: error })
        }
        if (retries >= maxRetries) throw new Error('暂时无法连接反馈服务，请留在本页，稍后继续。', { cause: error })
        // The last block, or even the final commit, might already have succeeded. Query before writing again.
        sync = true
        size = Math.max(minChunk, size / 2)
        report('retrying', ++retries)
        const retryAfter = error instanceof ApiRequestError ? error.retryAfter ?? 0 : 0
        await waitForRetry(Math.max(2 ** (retries - 1), Math.min(60, retryAfter)) * 1000, signal)
        continue
      }
      if (result?.total !== this.#total || !Number.isSafeInteger(result.offset)
        || result.offset < 0 || result.offset > this.#total || typeof result.complete !== 'boolean'
        || (body instanceof Blob && result.offset !== this.#confirmed + body.size)) {
        throw new Error('服务器返回的上传进度无效，请留在本页重试。')
      }
      if (result.complete && result.offset === this.#total && validId(result.feedbackId)) {
        this.#confirmed = result.offset
        return result.feedbackId
      }
      if (finishing || result.complete || result.feedbackId != null) {
        throw new Error('服务器尚未确认反馈编号，请留在本页重试。')
      }
      if (body instanceof Blob) {
        const elapsed = performance.now() - started
        if (elapsed > 5000) size = Math.max(minChunk, size / 2)
        else if (elapsed < 1000 && body.size === size) size = Math.min(limit, size * 2)
      }
      if (result.offset > highest) {
        highest = result.offset
        retries = 0
      }
      this.#confirmed = result.offset
      sync = false
    }
  }
}
