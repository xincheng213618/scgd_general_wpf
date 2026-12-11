import type {
  BrowsePayload,
  ChangelogPayload,
  CvwsContext,
  HomeDownloads,
  PluginDetail,
  PluginListResponse,
  PublicBenchmarkComparison,
  ReleasesPayload,
  ToolsPayload,
  TransferFilesResponse,
  UpdatesPayload,
  UploadContext,
} from '../types/site'
import {
  ApiRequestError,
  AuthRequiredError,
  deleteJson,
  getCsrfToken,
  getJson,
  parseResponse,
  redirectToLogin,
  WEB_CLIENT_HEADER_NAME,
  WEB_CLIENT_HEADER_VALUE,
} from './request.ts'
import { encodeStoragePath } from '../utils/format.ts'
import { createSessionSnapshotCache } from '../utils/sessionSnapshots.ts'

function queryString(params: Record<string, string | number | undefined>) {
  const search = new URLSearchParams()
  Object.entries(params).forEach(([key, value]) => {
    if (value !== undefined && String(value).trim() !== '') {
      search.set(key, String(value))
    }
  })
  const text = search.toString()
  return text ? `?${text}` : ''
}

function isObject(value: unknown): value is Record<string, unknown> {
  return Boolean(value && typeof value === 'object' && !Array.isArray(value))
}

async function getPublicCatalog<T>(
  url: string,
  signal: AbortSignal | undefined,
  arrays: (keyof T & string)[],
  objects: (keyof T & string)[] = [],
) {
  const payload = await getJson<unknown>(url, signal, { redirectOnUnauthorized: false })
  if (!isObject(payload) || arrays.some((name) => !Array.isArray(payload[name]))
    || objects.some((name) => !isObject(payload[name]))) {
    throw new Error('目录数据格式无效')
  }
  return payload as T
}

export async function getHomeDownloads(signal?: AbortSignal) {
  const downloads = await getJson<HomeDownloads>('/api/site/home/downloads', signal, { redirectOnUnauthorized: false })
  if (!downloads || typeof downloads !== 'object' || !('latest_release' in downloads)
    || !('latest_android_release' in downloads) || !('download_assistant' in downloads)) {
    throw new Error('下载信息格式无效')
  }
  return downloads
}

export async function getPublicBenchmarkComparison(includeRunId?: string, signal?: AbortSignal) {
  const response = await fetch(`/api/benchmarks/comparison${queryString({ includeRunId })}`, {
    signal,
    credentials: 'omit',
    headers: { Accept: 'application/json' },
  })
  return parseResponse<PublicBenchmarkComparison>(response, { redirectOnUnauthorized: false })
}

export function getReleases(params: {
  major_minor?: string
  branch?: string
  kind?: string
  era?: string
  page?: number
  page_size?: number
  android_page?: number
  android_page_size?: number
}, signal?: AbortSignal) {
  return getPublicCatalog<ReleasesPayload>(`/api/site/releases${queryString({ view: 'compact', ...params })}`, signal,
    ['archive_visible_groups', 'archive_major_minor_options', 'archive_branch_options', 'archive_kind_options', 'archive_era_options'],
    ['app_info'])
}

export function getChangelog(params: { page?: number; page_size?: number }, signal?: AbortSignal) {
  return getJson<ChangelogPayload>(
    `/api/site/changelog${queryString({ view: 'compact', ...params })}`,
    signal,
  )
}

export function getUpdates(signal?: AbortSignal) {
  return getPublicCatalog<UpdatesPayload>('/api/site/updates', signal, ['update_packages', 'other_update_items'], ['update_summary'])
}

export function getTools(signal?: AbortSignal) {
  return getPublicCatalog<ToolsPayload>('/api/site/tools', signal, ['items'], ['summary', 'spectrum'])
}

export function getBrowse(
  subpath = '',
  params: { limit?: number; offset?: number; q?: string; type?: string } = {},
  signal?: AbortSignal,
) {
  const path = subpath ? `/${encodeStoragePath(subpath)}` : ''
  return getJson<BrowsePayload>(`/api/site/browse${path}${queryString(params)}`, signal)
}

export const uploadContextSnapshots = createSessionSnapshotCache<UploadContext>()

export function getUploadContext(signal?: AbortSignal) {
  return getJson<UploadContext>('/api/site/upload/context', signal)
}

export function indexedPluginIconUrl(pluginId: string, iconUrl: string) {
  const origin = window.location.origin
  try {
    const url = new URL(iconUrl, origin)
    if (url.origin !== origin || url.pathname !== `/plugins/${encodeURIComponent(pluginId)}/icon`) {
      return iconUrl
    }
    url.searchParams.set('indexed', '1')
    return `${url.pathname}${url.search}${url.hash}`
  } catch {
    return iconUrl
  }
}

export function getPlugins(params: {
  keyword?: string
  category?: string
  author?: string
  sort?: string
  sortOrder?: string
  page?: number
  pageSize?: number
}, signal?: AbortSignal) {
  return getPublicCatalog<PluginListResponse>(
    `/api/plugins${queryString({
      Keyword: params.keyword,
      Category: params.category,
      Author: params.author,
      SortBy: params.sort,
      SortOrder: params.sortOrder,
      Page: params.page,
      PageSize: params.pageSize,
    })}`,
    signal,
    ['items', 'categories'],
  )
}

export function getPluginDetail(
  pluginId: string,
  params: { archivePage?: number; archivePageSize?: number } = {},
  signal?: AbortSignal,
) {
  return getJson<PluginDetail>(
    `/api/plugins/${encodeURIComponent(pluginId)}${queryString({
      view: 'compact',
      archive_page: params.archivePage,
      archive_page_size: params.archivePageSize,
    })}`,
    signal,
  )
}

function getXhrErrorMessage(response: unknown, fallback: string) {
  if (response && typeof response === 'object' && 'error' in response) {
    return String((response as { error?: unknown }).error || fallback)
  }
  return fallback
}

function configureWebXhr(xhr: XMLHttpRequest) {
  xhr.withCredentials = true
  xhr.responseType = 'json'
  xhr.setRequestHeader(WEB_CLIENT_HEADER_NAME, WEB_CLIENT_HEADER_VALUE)
  xhr.setRequestHeader('Accept', 'application/json')
}

async function postFormWithProgress<T>(url: string, formData: FormData, onProgress?: (percent: number) => void) {
  const csrfToken = await getCsrfToken()
  return new Promise<T>((resolve, reject) => {
    const xhr = new XMLHttpRequest()
    xhr.open('POST', url)
    configureWebXhr(xhr)
    xhr.setRequestHeader('X-CSRF-Token', csrfToken)
    xhr.upload.onprogress = (event) => {
      if (event.lengthComputable && onProgress) {
        onProgress((event.loaded / event.total) * 100)
      }
    }
    xhr.onload = () => {
      if (xhr.status >= 200 && xhr.status < 300 && xhr.status !== 202) {
        onProgress?.(100)
        resolve(xhr.response as T)
        return
      }
      if (xhr.status === 401) {
        redirectToLogin()
        reject(new AuthRequiredError())
        return
      }
      reject(new ApiRequestError(
        getXhrErrorMessage(xhr.response, `请求失败（HTTP ${xhr.status}）`),
        xhr.status,
        xhr.response,
        xhr.getResponseHeader('Retry-After'),
      ))
    }
    xhr.onerror = () => reject(new ApiRequestError('发布连接中断', 0, null))
    xhr.send(formData)
  })
}

export function publishPluginPackage(formData: FormData, onProgress?: (percent: number) => void) {
  return postFormWithProgress<{ pluginId: string; version: string }>('/api/packages/publish', formData, onProgress)
}

export function getTransferFiles() {
  return getJson<TransferFilesResponse>('/api/transfer/files')
}

export function deleteTransferFile(name: string) {
  return deleteJson<{ deleted: string }>(`/api/transfer/files/${encodeURIComponent(name)}`)
}

export function getCvwsContext(signal?: AbortSignal) {
  return getJson<CvwsContext>('/api/tool/cvwindowsservice/context', signal)
}

export function publishCvwsPackage(formData: FormData, onProgress?: (percent: number) => void) {
  return postFormWithProgress('/api/tool/cvwindowsservice/publish', formData, onProgress)
}
