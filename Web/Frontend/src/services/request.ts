export class AuthRequiredError extends Error {
  constructor() {
    super('登录状态已失效，正在返回登录页')
    this.name = 'AuthRequiredError'
  }
}

function payloadNumber(payload: unknown, key: string): number | null {
  if (!payload || typeof payload !== 'object') return null
  const value = (payload as Record<string, unknown>)[key]
  const numberValue = typeof value === 'number' ? value : Number(value)
  return Number.isFinite(numberValue) ? numberValue : null
}

export class ApiRequestError extends Error {
  readonly status: number
  readonly payload: unknown
  readonly retryAfter: number | null
  readonly attemptsRemaining: number | null

  constructor(message: string, status: number, payload: unknown, retryAfterHeader?: string | null) {
    super(message)
    this.name = 'ApiRequestError'
    this.status = status
    this.payload = payload
    const retryAfterSeconds = Number(retryAfterHeader)
    this.retryAfter = payloadNumber(payload, 'retry_after')
      ?? (retryAfterHeader && Number.isFinite(retryAfterSeconds) ? retryAfterSeconds : null)
    this.attemptsRemaining = payloadNumber(payload, 'attempts_remaining')
  }
}

let csrfToken = ''
let csrfTokenRequest: Promise<string> | null = null
let authRedirectStarted = false

export const WEB_CLIENT_HEADER_NAME = 'X-ColorVision-Web'
export const WEB_CLIENT_HEADER_VALUE = '1'
export const AUTHORIZATION_STATE_STALE_EVENT = 'colorvision:authorization-state-stale'

const webClientHeader = { [WEB_CLIENT_HEADER_NAME]: WEB_CLIENT_HEADER_VALUE }

interface ResponseOptions {
  redirectOnUnauthorized?: boolean
  discardIfAborted?: AbortSignal
}

export function redirectToLogin() {
  if (window.location.pathname === '/login' || authRedirectStarted) return
  authRedirectStarted = true
  const next = `${window.location.pathname}${window.location.search}${window.location.hash}`
  window.location.replace(`/login?${new URLSearchParams({ next }).toString()}`)
}

function captureCsrfToken(payload: unknown) {
  if (payload && typeof payload === 'object' && 'csrf_token' in payload) {
    const token = String((payload as { csrf_token?: unknown }).csrf_token || '')
    if (token) csrfToken = token
  }
}

function payloadCode(payload: unknown): string {
  if (!payload || typeof payload !== 'object' || !('code' in payload)) return ''
  return String((payload as { code?: unknown }).code || '')
}

export function authorizationStateNeedsRefresh(status: number, payload: unknown): boolean {
  if (status !== 403) return false
  return ['insufficient_scope', 'password_change_required'].includes(payloadCode(payload))
}

function notifyAuthorizationStateStale() {
  if (typeof window === 'undefined') return
  window.dispatchEvent(new Event(AUTHORIZATION_STATE_STALE_EVENT))
}

export async function getCsrfToken() {
  if (csrfToken) return csrfToken
  if (!csrfTokenRequest) {
    csrfTokenRequest = getJson<{ csrf_token?: string }>('/api/auth/session')
      .then(() => {
        if (!csrfToken) throw new Error('CSRF token unavailable')
        return csrfToken
      })
      .finally(() => {
        csrfTokenRequest = null
      })
  }
  return csrfTokenRequest
}

export async function parseResponse<T>(response: Response, options: ResponseOptions = {}): Promise<T> {
  const contentType = response.headers.get('content-type') || ''
  const payload = contentType.includes('application/json')
    ? await response.json()
    : await response.text()
  options.discardIfAborted?.throwIfAborted()
  captureCsrfToken(payload)

  if (!response.ok) {
    if (authorizationStateNeedsRefresh(response.status, payload)) {
      notifyAuthorizationStateStale()
    }
    if (response.status === 401 && options.redirectOnUnauthorized !== false) {
      redirectToLogin()
      throw new AuthRequiredError()
    }
    const message =
      typeof payload === 'object' && payload && 'error' in payload
        ? String((payload as { error?: unknown }).error)
        : `Request failed with ${response.status}`
    throw new ApiRequestError(message, response.status, payload)
  }

  return payload as T
}

export async function getJson<T>(url: string, signal?: AbortSignal, options: ResponseOptions & { retryOnBadGateway?: boolean } = {}): Promise<T> {
  const request = () => fetch(url, {
    credentials: 'same-origin',
    headers: { ...webClientHeader, Accept: 'application/json' },
    signal,
  })
  try {
    return await parseResponse<T>(await request(), options)
  } catch (error) {
    if (!options.retryOnBadGateway || signal?.aborted || !(error instanceof ApiRequestError) || error.status !== 502) throw error
    return parseResponse<T>(await request(), options)
  }
}

export async function postJson<T = unknown>(
  url: string,
  body?: unknown,
  options: ResponseOptions = {},
): Promise<T> {
  const token = await getCsrfToken()
  const response = await fetch(url, {
    method: 'POST',
    credentials: 'same-origin',
    headers: {
      ...webClientHeader,
      Accept: 'application/json',
      'Content-Type': 'application/json',
      'X-CSRF-Token': token,
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  return parseResponse<T>(response, options)
}

export async function putJson<T = unknown>(url: string, body?: unknown, signal?: AbortSignal): Promise<T> {
  const token = await getCsrfToken()
  const response = await fetch(url, {
    method: 'PUT',
    credentials: 'same-origin',
    headers: {
      ...webClientHeader,
      Accept: 'application/json',
      'Content-Type': 'application/json',
      'X-CSRF-Token': token,
    },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal,
  })
  return parseResponse<T>(response)
}

export async function deleteJson<T = unknown>(url: string, body?: unknown): Promise<T> {
  const token = await getCsrfToken()
  const response = await fetch(url, {
    method: 'DELETE',
    credentials: 'same-origin',
    headers: {
      ...webClientHeader,
      Accept: 'application/json',
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
      'X-CSRF-Token': token,
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  return parseResponse<T>(response)
}

export async function postForm<T = unknown>(url: string, formData: FormData): Promise<T> {
  const token = await getCsrfToken()
  const response = await fetch(url, {
    method: 'POST',
    credentials: 'same-origin',
    headers: { ...webClientHeader, Accept: 'application/json', 'X-CSRF-Token': token },
    body: formData,
  })
  return parseResponse<T>(response)
}
