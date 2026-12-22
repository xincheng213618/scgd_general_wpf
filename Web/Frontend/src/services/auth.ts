import type {
  AccountActivityResponse,
  AccountFeedbackDevices,
  AccountProfile,
  AuthSession,
  LoginSessionsResponse,
} from '../types/site'
import { deleteJson, getJson, postJson, putJson } from './request'

export async function getSession(signal?: AbortSignal) {
  const session = await getJson<AuthSession>('/api/auth/session', signal, {
    discardIfAborted: signal,
    retryOnBadGateway: true,
  })
  if (typeof session?.authenticated !== 'boolean') throw new Error('无法确认登录状态')
  return session
}

type LoginSuccess = AuthSession & { authenticated: true; two_factor_required?: false; next: string }
type PendingLogin = { authenticated: false; two_factor_required: true; expires_in: number; csrf_token: string }

export function login(payload: { username: string; password: string; next?: string; remember?: boolean }) {
  return postJson<LoginSuccess | PendingLogin>(
    '/api/auth/login',
    payload,
    { redirectOnUnauthorized: false },
  )
}

export function verifyLoginFactor(code: string) {
  return postJson<LoginSuccess>('/api/auth/2fa/verify', { code }, { redirectOnUnauthorized: false })
}

export function cancelLoginFactor() {
  return postJson('/api/auth/2fa/cancel', {}, { redirectOnUnauthorized: false })
}

interface FactorStatus {
  enabled: boolean
  remaining: number
}

export function getFactorStatus(signal: AbortSignal) {
  return getJson<FactorStatus>('/api/account/2fa', signal)
}

export function beginFactorSetup(password: string) {
  return postJson<{ uri: string; expires_in: number }>('/api/account/2fa/setup', { password })
}

export function cancelFactorSetup() {
  return postJson('/api/account/2fa/cancel', {})
}

export function changeFactor(action: 'confirm' | 'disable' | 'recovery', code: string, password?: string) {
  return postJson<FactorStatus & { recovery_codes: string[] }>(`/api/account/2fa/${action}`, { code, password })
}

export function register(payload: {
  username: string
  password: string
  display_name?: string
  email?: string
  next?: string
}) {
  return postJson<AuthSession & { next?: string }>('/api/auth/register', payload)
}

export function requestPasswordRecovery(identifier: string) {
  return postJson<{ status: 'accepted', message: string }>(
    '/api/auth/password-recovery',
    { identifier },
    { redirectOnUnauthorized: false },
  )
}

export function logout() {
  return postJson<AuthSession>('/api/auth/logout')
}

export function getAccountProfile(signal?: AbortSignal) {
  return getJson<AccountProfile>('/api/account', signal)
}

export function updateAccountProfile(payload: { display_name: string; email: string }) {
  return putJson<AccountProfile>('/api/account', payload)
}

export function getAccountSessions(signal?: AbortSignal) {
  return getJson<LoginSessionsResponse>('/api/account/sessions', signal)
}

export function getAccountFeedbackDevices(page: number, pageSize: number, signal?: AbortSignal) {
  const query = new URLSearchParams({ limit: String(pageSize), offset: String((page - 1) * pageSize) })
  return getJson<AccountFeedbackDevices>(`/api/account/feedback-devices?${query}`, signal)
}

export function revokeAccountSession(id: string) {
  return deleteJson<{ status: 'revoked'; id: string }>(
    `/api/account/sessions/${encodeURIComponent(id)}`,
  )
}

export function revokeOtherAccountSessions() {
  return deleteJson<{ status: 'revoked'; revoked: number }>('/api/account/sessions/others')
}

export function getAccountActivity(params: { current?: number; pageSize?: number } = {}, signal?: AbortSignal) {
  const pageSize = params.pageSize ?? 8
  const current = params.current ?? 1
  const search = new URLSearchParams({
    limit: String(pageSize),
    offset: String(Math.max(0, current - 1) * pageSize),
  })
  return getJson<AccountActivityResponse>(`/api/account/activity?${search.toString()}`, signal)
}

export function changeAccountPassword(payload: { current_password: string; new_password: string }) {
  return putJson<{
    status: 'updated'
    current_session_preserved: boolean
    must_change_password: boolean
  }>(
    '/api/account/password',
    payload,
  )
}
