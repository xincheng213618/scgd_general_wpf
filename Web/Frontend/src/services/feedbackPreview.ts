import { feedbackImageLimit, feedbackImageSize, feedbackImageType } from '../utils/feedbackPreview.ts'
import { feedbackAttachmentUrl } from './admin.ts'
import { getJson, WEB_CLIENT_HEADER_NAME, WEB_CLIENT_HEADER_VALUE } from './request.ts'

export interface PreviewTarget {
  feedbackId: string
  filename: string
  entry?: string
  sizeBytes?: number
}

export interface ArchiveEntry {
  name: string
  size_bytes: number
  previewable: boolean
  reason?: string
}

export interface ArchivePreview {
  kind: 'archive'
  filename: string
  entries: ArchiveEntry[]
  total: number
  truncated: boolean
}

export interface TextPreview {
  kind: 'text'
  filename: string
  entry?: string
  size_bytes: number
  encoding: string
  text: string
  truncated: boolean
  range: 'full' | 'head' | 'tail'
  redacted_lines: number
}

export interface ImagePreview {
  kind: 'image'
  filename: string
  blob: Blob
  width: number
  height: number
}

function checkImageLength(length?: number) {
  if (length === undefined) return
  if (!Number.isSafeInteger(length) || length <= 0) throw new Error('无法确认图片大小。')
  if (length > feedbackImageLimit) throw new Error('查看原图仅支持 12 MiB 以内的图片。')
}

async function getImage({ feedbackId, filename, sizeBytes }: PreviewTarget, type: 'image/png' | 'image/jpeg',
  signal?: AbortSignal): Promise<ImagePreview> {
  checkImageLength(sizeBytes)
  signal?.throwIfAborted()
  const response = await fetch(feedbackAttachmentUrl(feedbackId, filename), {
    credentials: 'same-origin', mode: 'same-origin', cache: 'no-store', redirect: 'error', signal,
    headers: { Accept: 'application/octet-stream', [WEB_CLIENT_HEADER_NAME]: WEB_CLIENT_HEADER_VALUE },
  })
  const reader = response.body?.getReader()
  try {
    signal?.throwIfAborted()
    if (response.status === 401 || response.status === 403) throw new Error('请重新登录并确认附件下载权限。')
    if (!reader || response.status !== 200 || response.redirected || response.headers.has('content-range')) {
      throw new Error('未能读取完整的图片附件，请刷新后重试。')
    }
    const mime = response.headers.get('content-type')?.split(';')[0].trim().toLowerCase()
    if (mime !== type && mime !== 'application/octet-stream') throw new Error('附件类型与图片格式不符。')
    const header = response.headers.get('content-length')
    const declared = header === null ? undefined : Number(header)
    checkImageLength(declared)
    const expected = response.headers.has('content-encoding') ? undefined : declared
    const mismatch = '实际文件大小与附件信息不符，请刷新后重试。'
    if (sizeBytes && expected && expected !== sizeBytes) throw new Error(mismatch)
    // The header can be missing or report the compressed size. Bound the decoded response too.
    const bytes = new Uint8Array(sizeBytes ?? expected ?? feedbackImageLimit)
    let length = 0
    while (true) {
      const { value, done } = await reader.read()
      signal?.throwIfAborted()
      if (done) break
      checkImageLength(length + value.byteLength)
      if (length + value.byteLength > bytes.length) throw new Error(mismatch)
      bytes.set(value, length)
      length += value.byteLength
    }
    if ((sizeBytes || expected) && length !== bytes.length) throw new Error(mismatch)
    const body = bytes.subarray(0, length)
    const size = feedbackImageSize(body, type)
    return { kind: 'image', filename, ...size, blob: new Blob([body], { type }) }
  } finally {
    void reader?.cancel().catch(() => {})
  }
}

export async function getFeedbackPreview(target: PreviewTarget, signal?: AbortSignal) {
  const { feedbackId, filename, entry } = target
  const type = feedbackImageType(filename)
  if (type && entry === undefined) return getImage(target, type, signal)
  const params = new URLSearchParams({ filename })
  if (entry !== undefined) params.set('entry', entry)
  const url = `/api/admin/feedback/${encodeURIComponent(feedbackId)}/preview?${params}`
  const result = await getJson<ArchivePreview | TextPreview>(url, signal, { discardIfAborted: signal })
  // A login page or an old server can answer with HTTP 200 but no matching preview.
  const valid = entry === undefined && /\.zip$/i.test(filename)
    ? result?.kind === 'archive' && Array.isArray(result.entries)
      && result.entries.every((item) => typeof item?.name === 'string' && typeof item.previewable === 'boolean')
    : result?.kind === 'text' && result.entry === entry && typeof result.text === 'string'
  if (!valid || result.filename !== filename) throw new Error('无法确认附件预览内容，请刷新后重试。')
  return result
}
