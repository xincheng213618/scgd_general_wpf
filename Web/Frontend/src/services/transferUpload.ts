import {
  ApiRequestError,
  AuthRequiredError,
  getCsrfToken,
  parseResponse,
  redirectToLogin,
  WEB_CLIENT_HEADER_NAME,
  WEB_CLIENT_HEADER_VALUE,
} from './request.ts'

const FILE_SAMPLE_SIZE = 64 * 1024
const SMALL_PART_SIZE = 1024 * 1024
const MAX_PART_SIZE = 8 * SMALL_PART_SIZE
const MAX_ATTEMPTS = 3
const MAX_PARALLEL_PARTS = 4
const DIGEST = /^[0-9a-f]{64}$/
const TRANSFER_CLIENT_HEADER_NAME = 'X-Transfer-Client'
const TRANSFER_CLIENT_STORAGE_KEY = 'colorvision.transfer.client-id'
const TRANSFER_CLIENT_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i

let fallbackTransferClientId = ''

export type TransferUploadProgress = {
  loaded: number
  total: number
  percent: number
}

export type TransferUploadOptions = {
  onProgress?: (progress: TransferUploadProgress) => void
  onResume?: (confirmedBytes: number) => void
  signal?: AbortSignal
}

export type TransferUploadResult = {
  name: string
  bytes_written: number
  replaced: boolean
  download_url: string
  share_url: string
  expires_at?: string | null
  temporary?: boolean
}

type TransferUploadSession = {
  upload_id: string
  name: string
  total_size: number
  parts: Record<number, string>
  sha256: string
  complete: boolean
  replaced: boolean
  download_url: string
  share_url: string
  expires_at?: string | null
  temporary?: boolean
  part_size: number
  max_parallel_parts: number
}

export class UploadCanceledError extends Error {
  constructor() {
    super('上传已取消，断点已保留')
    this.name = 'UploadCanceledError'
  }
}

function throwIfCanceled(signal?: AbortSignal) {
  if (signal?.aborted) throw new UploadCanceledError()
}

function joinBytes(parts: Uint8Array[]) {
  const result = new Uint8Array(parts.reduce((total, part) => total + part.byteLength, 0))
  let offset = 0
  parts.forEach((part) => {
    result.set(part, offset)
    offset += part.byteLength
  })
  return result
}

function createTransferClientId() {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  const bytes = crypto.getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  const hex = Array.from(bytes, (byte) => byte.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

function getTransferClientId() {
  try {
    const stored = localStorage.getItem(TRANSFER_CLIENT_STORAGE_KEY)
    if (stored && TRANSFER_CLIENT_ID_PATTERN.test(stored)) return stored
    const created = createTransferClientId()
    localStorage.setItem(TRANSFER_CLIENT_STORAGE_KEY, created)
    return created
  } catch {
    if (!fallbackTransferClientId) fallbackTransferClientId = createTransferClientId()
    return fallbackTransferClientId
  }
}

async function fileFingerprint(file: File, signal?: AbortSignal) {
  throwIfCanceled(signal)
  const metadata = new TextEncoder().encode(`${file.name}\u0000${file.size}\u0000${file.lastModified}`)
  const first = new Uint8Array(await file.slice(0, FILE_SAMPLE_SIZE).arrayBuffer())
  throwIfCanceled(signal)
  const lastStart = Math.max(0, file.size - FILE_SAMPLE_SIZE)
  const last = new Uint8Array(await file.slice(lastStart).arrayBuffer())
  throwIfCanceled(signal)
  const fingerprint = await sha256Hex(joinBytes([metadata, first, last]))
  throwIfCanceled(signal)
  return fingerprint
}

async function sha256Hex(bytes: Uint8Array<ArrayBuffer>) {
  // HTTP deployments do not expose SubtleCrypto.
  const digest = crypto.subtle
    ? new Uint8Array(await crypto.subtle.digest('SHA-256', bytes))
    : (await import('@noble/hashes/sha2.js')).sha256(bytes)
  return Array.from(digest, (byte) => byte.toString(16).padStart(2, '0')).join('')
}

function webHeaders(extra: Record<string, string> = {}) {
  return {
    [WEB_CLIENT_HEADER_NAME]: WEB_CLIENT_HEADER_VALUE,
    [TRANSFER_CLIENT_HEADER_NAME]: getTransferClientId(),
    Accept: 'application/json',
    ...extra,
  }
}

function validateSession(file: File, session: TransferUploadSession, previous?: TransferUploadSession) {
  if (!session || !/^[a-f0-9]{32}$/.test(session.upload_id) || session.total_size !== file.size ||
      session.name !== file.name || !Number.isInteger(session.part_size) || session.part_size <= 0 ||
      session.part_size > MAX_PART_SIZE || !Number.isInteger(session.max_parallel_parts) || session.max_parallel_parts < 1 ||
      !session.parts || typeof session.parts !== 'object' || Array.isArray(session.parts) ||
      (previous && (previous.upload_id !== session.upload_id || previous.part_size !== session.part_size))) {
    throw new Error('服务器返回的上传会话不匹配，请刷新页面并确认服务端已更新')
  }
  const count = Math.ceil(file.size / session.part_size)
  const entries = Object.entries(session.parts)
  if (entries.some(([key, digest]) => !/^[1-9]\d*$/.test(key) || Number(key) > count || !DIGEST.test(digest)) ||
      (session.complete && (entries.length !== count || !DIGEST.test(session.sha256) || !/^\/transfer\/share\/[a-f0-9]{32}$/.test(session.share_url)))) {
    throw new Error('服务器返回的上传清单或完成回执无效')
  }
  return session
}

async function sessionRequest(path: string, csrf: string, signal: AbortSignal, body?: object) {
  const timeout = AbortSignal.timeout(path.endsWith('/complete') ? 300_000 : 30_000)
  const response = await fetch(path, {
    credentials: 'same-origin',
    method: body ? 'POST' : 'GET',
    headers: webHeaders(body ? { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf } : {}),
    cache: 'no-store',
    body: body ? JSON.stringify(body) : undefined,
    signal: AbortSignal.any([signal, timeout]),
  })
  return parseResponse<TransferUploadSession>(response, { discardIfAborted: signal })
}

function uploadPart(url: string, number: number, part: Blob, digest: string, csrf: string,
  signal: AbortSignal, report: (bytes: number) => void) {
  return new Promise<void>((resolve, reject) => {
    throwIfCanceled(signal)
    const xhr = new XMLHttpRequest()
    const abort = () => xhr.abort()
    // Measure inactivity, not total transfer time on a slow uplink.
    let timer: ReturnType<typeof setTimeout>
    const resetTimer = () => {
      clearTimeout(timer)
      timer = setTimeout(() => xhr.abort(), 60_000)
    }
    const cleanup = () => {
      clearTimeout(timer)
      signal.removeEventListener('abort', abort)
    }
    xhr.open('PUT', url + '/parts/' + number)
    xhr.withCredentials = true
    xhr.responseType = 'json'
    const headers = webHeaders({
      'Content-Type': 'application/octet-stream',
      'X-Part-SHA256': digest,
      'X-CSRF-Token': csrf,
    })
    for (const [name, value] of Object.entries(headers)) xhr.setRequestHeader(name, value)
    xhr.upload.onprogress = (event) => {
      resetTimer()
      report(Math.min(part.size, event.loaded))
    }
    xhr.onload = () => {
      cleanup()
      if (xhr.status >= 200 && xhr.status < 300) {
        if (xhr.response?.part_number !== number || xhr.response?.sha256 !== digest) {
          reject(new Error('服务器返回的分片校验值不匹配'))
        } else resolve()
      } else if (xhr.status === 401) {
        redirectToLogin()
        reject(new AuthRequiredError())
      } else {
        reject(new ApiRequestError(xhr.response?.error || '分片上传失败 HTTP ' + xhr.status, xhr.status, xhr.response))
      }
    }
    xhr.onerror = xhr.onabort = () => {
      cleanup()
      reject(signal.aborted ? new UploadCanceledError() : new TypeError('网络连接中断'))
    }
    signal.addEventListener('abort', abort, { once: true })
    resetTimer()
    xhr.send(part)
  })
}

function waitBeforeRetry(delayMs: number, signal?: AbortSignal) {
  return new Promise<void>((resolve, reject) => {
    throwIfCanceled(signal)
    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', cancelWait)
      resolve()
    }, delayMs)
    const cancelWait = () => {
      clearTimeout(timer)
      reject(new UploadCanceledError())
    }
    signal?.addEventListener('abort', cancelWait, { once: true })
  })
}

function completedResult(session: TransferUploadSession): TransferUploadResult {
  return {
    name: session.name,
    bytes_written: session.total_size,
    replaced: session.replaced,
    download_url: session.download_url,
    share_url: session.share_url,
    expires_at: session.expires_at,
    temporary: session.temporary,
  }
}

async function retry<T>(request: (attempt: number) => Promise<T>, signal: AbortSignal) {
  for (let attempt = 0; ; attempt++) {
    throwIfCanceled(signal)
    try {
      return await request(attempt)
    } catch (error) {
      throwIfCanceled(signal)
      const transient = error instanceof ApiRequestError
        ? error.status >= 500 || [408, 429].includes(error.status)
        : error instanceof TypeError || (error instanceof DOMException && error.name === 'TimeoutError')
      if (!transient) throw error
      if (attempt + 1 >= MAX_ATTEMPTS) throw new Error('网络连接持续中断，请稍后重试以恢复上传', { cause: error })
      await waitBeforeRetry(500 * 2 ** attempt, signal)
    }
  }
}

async function sendParts(file: File, session: TransferUploadSession, csrf: string, options: TransferUploadOptions) {
  const { part_size: size, parts } = session
  const count = Math.ceil(file.size / size)
  const url = '/api/transfer/uploads/' + session.upload_id
  const stop = new AbortController()
  const signal = options.signal ? AbortSignal.any([options.signal, stop.signal]) : stop.signal
  const length = (number: number) => Math.min(size, file.size - (number - 1) * size)
  let loaded = Object.keys(parts).reduce((sum, key) => sum + length(Number(key)), 0)
  const report = () => options.onProgress?.({ loaded, total: file.size, percent: file.size ? 100 * loaded / file.size : 100 })
  if (loaded) options.onResume?.(loaded)
  report()

  let next = 1
  async function worker() {
    while (next <= count) {
      throwIfCanceled(signal)
      const number = next++
      const start = (number - 1) * size
      const part = file.slice(start, start + length(number))
      const digest = await sha256Hex(new Uint8Array(await part.arrayBuffer()))
      throwIfCanceled(signal)
      if (parts[number]) {
        // First/last samples identify a possible session. Check every reused part before publication.
        if (parts[number] !== digest) throw new Error('文件与断点内容不同，请更名后重新上传')
        continue
      }
      let sent = 0
      const advance = (bytes: number) => {
        if (signal.aborted || bytes <= sent) return
        loaded += bytes - sent
        sent = bytes
        report()
      }
      await retry(async (attempt) => {
        if (attempt > 0) {
          const current = validateSession(file, await sessionRequest(url, csrf, signal), session)
          if (current.parts[number]) {
            if (current.parts[number] !== digest) throw new Error('已上传分片与原文件不一致')
            return
          }
        }
        await uploadPart(url, number, part, digest, csrf, signal, advance)
      }, signal)
      advance(part.size)
    }
  }

  const workers = Array.from({ length: Math.min(session.max_parallel_parts, MAX_PARALLEL_PARTS, count) }, worker)
  try {
    await Promise.all(workers)
  } catch (error) {
    stop.abort()
    await Promise.allSettled(workers)
    throw error
  }
}

export async function uploadTransferFile(file: File, options: TransferUploadOptions = {}) {
  const signal = options.signal ?? new AbortController().signal
  throwIfCanceled(signal)
  const fingerprint = await fileFingerprint(file, signal)
  const csrf = await getCsrfToken()
  const create = (maxPartSize: number) => retry(async () => validateSession(file,
    await sessionRequest('/api/transfer/uploads', csrf, signal, {
      filename: file.name, total_size: file.size, fingerprint, max_part_size: maxPartSize,
    })), signal)
  let session = await create(MAX_PART_SIZE)
  let repaired = false
  while (!session.complete) {
    try {
      await sendParts(file, session, csrf, options)
    } catch (error) {
      if (!(error instanceof ApiRequestError) || error.status !== 413 || session.part_size <= SMALL_PART_SIZE) throw error
      session = await create(SMALL_PART_SIZE)
      if (session.part_size > SMALL_PART_SIZE) throw error
      continue
    }
    const url = '/api/transfer/uploads/' + session.upload_id
    try {
      session = validateSession(file, await retry(() => sessionRequest(url + '/complete', csrf, signal, {}), signal), session)
      if (!session.complete) throw new Error('服务器尚未确认上传完成，断点已保留')
    } catch (error) {
      if (repaired || !(error instanceof ApiRequestError) || error.status !== 409) throw error
      session = validateSession(file, await retry(() => sessionRequest(url, csrf, signal), signal), session)
      if (!session.complete && Object.keys(session.parts).length === Math.ceil(file.size / session.part_size)) throw error
      repaired = true
    }
  }
  options.onProgress?.({ loaded: file.size, total: file.size, percent: 100 })
  return completedResult(session)
}
