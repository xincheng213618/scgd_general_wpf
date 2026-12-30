import type {
  AccountSettingsResponse,
  AccountSettingsUpdateResponse,
  AccountSettingsValues,
  ActivationDevice,
  ActivationLicense,
  AdminStats,
  AllIndexRefreshResult,
  ApiKeyItem,
  ApiKeyScopeCatalog,
  ApiKeyUsage,
  AuditLogResponse,
  CacheStatus,
  DatabaseBackupInventory,
  DatabaseBackupItem,
  DatabaseBackupResult,
  RestoreDrill,
  CreateUserPayload,
  CreateApiKeyPayload,
  CreateApiKeyResult,
  DocsStatus,
  DeploymentHistoryResponse,
  DeviceUpdateHistoryItem,
  DeviceUpdateHistoryQuery,
  DeviceUpdateOverviewItem,
  LegacyFeedbackMachine,
  DeviceUpdatePage,
  FeedbackItem,
  DeviceUpdateRequestItem,
  DeviceUpdateTimelineItem,
  DeviceVersionRecord,
  FeedbackDetail,
  FeedbackDrawerDetail,
  FeedbackHandling,
  FeedbackHandlingValues,
  FeedbackFocus,
  FeedbackSort,
  FeedbackBulkStatusResponse,
  FeedbackInboxFilter,
  FeedbackInboxResponse,
  FeedbackStatus,
  FeedbackStatusUpdate,
  HostBenchmarkDeviceHistory,
  HostBenchmarkLeaderboard,
  PublishIntegrityReport,
  PerformanceSummary,
  IndexRefreshResult,
  IndexScope,
  IndexStatusResponse,
  JobRunPage,
  JobRunResult,
  LoginSecurityListParams,
  LoginSecurityPage,
  LoginSecurityUnlockResult,
  OperationsOverview,
  PermissionMatrix,
  ScheduledJob,
  ScheduledJobOverview,
  RetentionSettingsResponse,
  RetentionSettingsUpdateResponse,
  RetentionSettingsValues,
  RegistrationSecurityClearResult,
  RegistrationSecurityListParams,
  RegistrationSecurityPage,
  TrafficStatsResponse,
  TrafficHealth,
  UserAccount,
  UserAccountDetails,
  UserAccountPage,
  UserBulkSecurityAction,
  UserBulkSecurityResult,
  UserDeleteResult,
  UserListParams,
  UserPasswordResetResult,
  UserPasswordChangeRequiredResult,
  UserProfilePayload,
  UserRole,
  UserSessionsRevokeResult,
  UserStatusUpdateResult,
} from '../types/admin'
import type { AccountFeedbackDevices, FeedbackDevice } from '../types/site'
import { buildUserDetailsSearchParams, buildUserListSearchParams } from '../utils/userAccounts.ts'
import {
  buildLoginSecuritySearchParams,
  buildRegistrationSecuritySearchParams,
} from '../utils/loginSecurity.ts'
import { deleteJson, getJson, postJson, putJson } from './request.ts'

export function getAdminStats(signal?: AbortSignal) {
  return getJson<AdminStats>('/api/admin/stats/overview', signal)
}

function updateHistorySearch(query: DeviceUpdateHistoryQuery) {
  const search = new URLSearchParams({
    page: String(query.page),
    pageSize: String(query.pageSize),
  })
  if (query.machine) search.set('machine', query.machine)
  if (query.groupBy) search.set('groupBy', query.groupBy)
  if (query.componentType) search.set('componentType', query.componentType)
  return search
}

export function getDeviceUpdateHistory(query: DeviceUpdateHistoryQuery, signal?: AbortSignal, options?: { redirectOnUnauthorized?: boolean }) {
  const search = updateHistorySearch(query)
  if (query.before) search.set('before', query.before)
  return getJson<DeviceUpdatePage<DeviceUpdateHistoryItem>>(`/api/admin/stats/update-history?${search}`, signal, options)
}

export function getDeviceUpdateRequests(query: DeviceUpdateHistoryQuery, signal?: AbortSignal) {
  const search = updateHistorySearch(query)
  return getJson<DeviceUpdatePage<DeviceUpdateRequestItem>>(`/api/admin/stats/update-requests?${search}`, signal)
}

export function getDeviceUpdateTimeline(query: DeviceUpdateHistoryQuery, signal?: AbortSignal) {
  const search = updateHistorySearch(query)
  search.set('view', 'timeline')
  return getJson<DeviceUpdatePage<DeviceUpdateTimelineItem>>(`/api/admin/stats/update-history?${search}`, signal)
}

export function getDeviceVersionRecords(query: DeviceUpdateHistoryQuery, signal?: AbortSignal) {
  const search = updateHistorySearch(query)
  search.set('view', 'versions')
  return getJson<DeviceUpdatePage<DeviceVersionRecord>>(`/api/admin/stats/update-history?${search}`, signal)
}

export function getDeviceUpdateOverview(query: DeviceUpdateHistoryQuery & { includeUpdateSource?: boolean }, includeFeedback: boolean, signal?: AbortSignal) {
  const search = updateHistorySearch(query)
  if (query.machineMatch) search.set('machineMatch', query.machineMatch)
  if (query.includeUpdateSource) search.set('includeUpdateSource', 'true')
  if (includeFeedback) search.set('includeFeedback', 'true')
  return getJson<DeviceUpdatePage<DeviceUpdateOverviewItem>>(`/api/admin/stats/update-devices?${search}`, signal, { retryOnBadGateway: true })
}

export function getGroupedDeviceFeedback(query: DeviceUpdateHistoryQuery, signal?: AbortSignal) {
  const search = updateHistorySearch(query)
  search.set('view', 'feedback')
  search.set('includeFeedback', 'true')
  return getJson<DeviceUpdatePage<FeedbackItem>>(`/api/admin/stats/update-devices?${search}`, signal)
}

export function getLegacyFeedbackMachines(query: Pick<DeviceUpdateHistoryQuery, 'machine' | 'page' | 'pageSize'>, signal?: AbortSignal) {
  const search = updateHistorySearch({ ...query, groupBy: 'machineIp' })
  search.set('includeFeedback', 'true')
  search.set('view', 'legacy')
  return getJson<DeviceUpdatePage<LegacyFeedbackMachine>>(`/api/admin/stats/update-devices?${search}`, signal, { retryOnBadGateway: true })
}

export function saveDeviceDisplayName(deviceId: string, payload: {
  machineName: string
  previousDisplayName: string | null
  displayName: string
}) {
  return putJson<{ changed: boolean, machineDisplayName: string }>(
    `/api/admin/update-devices/${encodeURIComponent(deviceId)}/display-name`, payload,
  )
}

export function getActivationLicenses(params: { current?: number; pageSize?: number; q?: string; status?: string }, signal?: AbortSignal) {
  const limit = params.pageSize ?? 20
  const search = new URLSearchParams({ limit: String(limit), offset: String(((params.current ?? 1) - 1) * limit) })
  if (params.q?.trim()) search.set('q', params.q.trim())
  if (params.status) search.set('status', params.status)
  return getJson<{ licenses: ActivationLicense[]; total: number }>(`/api/admin/activation/licenses?${search}`, signal)
}

export function getActivationDevices(licenseId: string, current = 1, limit = 20, signal?: AbortSignal) {
  const search = new URLSearchParams({ limit: String(limit), offset: String((current - 1) * limit) })
  return getJson<{ devices: ActivationDevice[]; total: number }>(`/api/admin/activation/licenses/${encodeURIComponent(licenseId)}/devices?${search}`, signal)
}

export function getTrafficStats(days: number, limit = 10, signal?: AbortSignal) {
  const search = new URLSearchParams({ days: String(days), limit: String(limit) })
  return getJson<TrafficStatsResponse>(`/api/admin/stats/traffic?${search.toString()}`, signal)
}

export function getTrafficHealth(signal?: AbortSignal) {
  return getJson<TrafficHealth>('/api/admin/stats/traffic?view=health', signal)
}

export function getFeedbackSummary(signal?: AbortSignal) {
  return getJson<Pick<FeedbackInboxResponse, 'summary' | 'access'>>('/api/feedback?view=summary&limit=1', signal)
    .then((value) => value.summary)
}

export function getPerformanceSummary(signal?: AbortSignal) {
  return getJson<PerformanceSummary>('/api/admin/perf/summary', signal)
}

export function getHostBenchmarkLeaderboard(signal?: AbortSignal) {
  return getJson<HostBenchmarkLeaderboard>('/api/admin/benchmarks/leaderboard', signal)
}

export function getHostBenchmarkDeviceHistory(deviceId: string, signal?: AbortSignal) {
  return getJson<HostBenchmarkDeviceHistory>(`/api/admin/benchmarks/devices/${encodeURIComponent(deviceId)}`, signal)
}

export function getOperationsOverview(signal?: AbortSignal, params: { hostLimit?: number; activityLimit?: number; hostId?: string } = {}) {
  const search = new URLSearchParams({ hostLimit: String(params.hostLimit ?? 100), activityLimit: String(params.activityLimit ?? 100) })
  if (params.hostId) search.set('hostId', params.hostId)
  return getJson<OperationsOverview>(
    `/api/admin/operations/overview?${search}`,
    signal,
  )
}

export function getOperationsHostSummary(signal?: AbortSignal) {
  return getJson<{ onlineHosts: number; totalHosts: number }>('/api/admin/operations/overview?view=hosts-summary', signal)
}

export function getCacheStatus(signal?: AbortSignal) {
  return getJson<CacheStatus>('/api/admin/cache/status', signal)
}

export function getIndexStatus(signal?: AbortSignal) {
  return getJson<IndexStatusResponse>('/api/admin/index/status', signal)
}

export function getDocsStatus(signal?: AbortSignal) {
  return getJson<DocsStatus>('/api/admin/docs/status', signal)
}

export function getPublishIntegrity(signal?: AbortSignal) {
  return getJson<PublishIntegrityReport>('/api/admin/publish/integrity', signal)
}

export function refreshAllIndexes() {
  return postJson<AllIndexRefreshResult>('/api/admin/index/refresh-all')
}

const indexRefreshPaths: Record<IndexScope, string> = {
  plugins: '/api/admin/index/plugins/refresh',
  releases: '/api/admin/index/releases/refresh',
  updates: '/api/admin/index/updates/refresh',
  tools: '/api/admin/index/tools/refresh',
  docs: '/api/admin/index/docs/refresh',
}

export function refreshIndex(scope: IndexScope) {
  return postJson<IndexRefreshResult>(indexRefreshPaths[scope])
}

export function refreshDocsIndex() {
  return postJson<{ status: string; indexed_count: number; duration_ms: number; errors?: string[] }>('/api/admin/index/docs/refresh')
}

export function cleanupCache() {
  return postJson<{ deleted_count: number }>('/api/admin/cache/cleanup')
}

export function listDatabaseBackups(signal?: AbortSignal) {
  return getJson<DatabaseBackupInventory>('/api/admin/backup/db', signal)
}

export function backupDatabase() {
  return postJson<DatabaseBackupResult>('/api/admin/backup/db')
}

export function getRestoreDrills(signal: AbortSignal) {
  return getJson<{ items: RestoreDrill[] }>('/api/admin/backup/db/drills', signal)
}

export function runRestoreDrill({ name, stamp }: DatabaseBackupItem) {
  return postJson<RestoreDrill>('/api/admin/backup/db/drills', { name, stamp })
}

export function getRetentionSettings(signal?: AbortSignal) {
  return getJson<RetentionSettingsResponse>('/api/admin/settings/retention', signal)
}

export function updateRetentionSettings(values: RetentionSettingsValues) {
  return putJson<RetentionSettingsUpdateResponse>('/api/admin/settings/retention', { values })
}

export function getAccountSettings(signal?: AbortSignal) {
  return getJson<AccountSettingsResponse>('/api/admin/settings/accounts', signal)
}

export function updateAccountSettings(values: AccountSettingsValues) {
  return putJson<AccountSettingsUpdateResponse>('/api/admin/settings/accounts', values)
}

export function listJobs(signal?: AbortSignal) {
  return getJson<ScheduledJob[]>('/api/admin/jobs', signal)
}

export function listJobOverview(signal?: AbortSignal) {
  return getJson<ScheduledJobOverview[]>('/api/admin/jobs?view=overview', signal)
}

export function runJob(jobId: string) {
  return postJson<JobRunResult>(`/api/admin/jobs/${encodeURIComponent(jobId)}/run`)
}

export function getJobRuns(jobId: string, params: {
  current?: number
  pageSize?: number
  status?: string
}, signal?: AbortSignal) {
  const pageSize = params.pageSize ?? 20
  const current = params.current ?? 1
  const search = new URLSearchParams({
    limit: String(pageSize),
    offset: String((current - 1) * pageSize),
  })
  if (params.status && params.status !== 'all') search.set('status', params.status)
  return getJson<JobRunPage>(
    `/api/admin/jobs/${encodeURIComponent(jobId)}/runs?${search.toString()}`,
    signal,
  )
}

export function setJobEnabled(jobId: string, enabled: boolean) {
  return postJson(`/api/admin/jobs/${encodeURIComponent(jobId)}/${enabled ? 'enable' : 'disable'}`)
}

export function listApiKeys(signal?: AbortSignal) {
  return getJson<ApiKeyItem[]>('/api/admin/api-keys', signal)
}

export function getApiKeyScopeCatalog(signal?: AbortSignal) {
  return getJson<ApiKeyScopeCatalog>('/api/admin/api-keys/scopes', signal)
}

export function getApiKeyUsage(id: number, signal?: AbortSignal) {
  return getJson<ApiKeyUsage>(`/api/admin/api-keys/${id}/usage`, signal)
}

export function createApiKey(payload: CreateApiKeyPayload) {
  return postJson<CreateApiKeyResult>('/api/admin/api-keys', payload)
}

export function revokeApiKey(id: number) {
  return postJson(`/api/admin/api-keys/${id}/revoke`)
}

export function rotateApiKey(id: number) {
  return postJson<CreateApiKeyResult>(`/api/admin/api-keys/${id}/rotate`)
}

export function getAuditLog(params: {
  current?: number
  pageSize?: number
  action?: string
  actor?: string
  target?: string
  since?: string
  until?: string
}, signal?: AbortSignal) {
  const pageSize = params.pageSize ?? 20
  const current = params.current ?? 1
  const search = new URLSearchParams()
  search.set('limit', String(pageSize))
  search.set('offset', String((current - 1) * pageSize))
  if (params.action) search.set('action', params.action)
  if (params.actor) search.set('actor', params.actor)
  if (params.target) search.set('target', params.target)
  if (params.since) search.set('since', params.since)
  if (params.until) search.set('until', params.until)
  return getJson<AuditLogResponse>(`/api/admin/audit-log?${search.toString()}`, signal)
}

export function getDeploymentHistory(params: {
  current?: number
  pageSize?: number
  status?: string
  source?: string
  commit?: string
}, signal?: AbortSignal) {
  const pageSize = params.pageSize ?? 20
  const current = params.current ?? 1
  const search = new URLSearchParams()
  search.set('limit', String(pageSize))
  search.set('offset', String((current - 1) * pageSize))
  if (params.status) search.set('status', params.status)
  if (params.source) search.set('source', params.source)
  if (params.commit) search.set('commit', params.commit)
  return getJson<DeploymentHistoryResponse>(`/api/admin/deployments?${search.toString()}`, signal)
}

export function listUsers(params: UserListParams = {}, signal?: AbortSignal) {
  const search = buildUserListSearchParams(params)
  return getJson<UserAccountPage>(`/api/admin/users?${search.toString()}`, signal)
}

interface UserDetailsQuery {
  current?: number
  pageSize?: number
}

export function getUserDetails(
  userId: number,
  params: UserDetailsQuery = {},
  signal?: AbortSignal,
) {
  const search = buildUserDetailsSearchParams(params)
  return getJson<UserAccountDetails>(
    `/api/admin/users/${userId}/details?${search.toString()}`,
    signal,
  )
}

export function getUserDetailsActivity(userId: number, params: UserDetailsQuery, signal?: AbortSignal) {
  const search = buildUserDetailsSearchParams(params)
  search.set('view', 'activity')
  return getJson<Pick<UserAccountDetails, 'activity'>>(
    `/api/admin/users/${userId}/details?${search.toString()}`,
    signal,
  ).then(({ activity }) => activity)
}

export function listLoginSecurity(params: LoginSecurityListParams = {}, signal?: AbortSignal) {
  const search = buildLoginSecuritySearchParams(params)
  return getJson<LoginSecurityPage>(`/api/admin/login-security?${search.toString()}`, signal)
}

export function unlockLoginSecurity(username: string) {
  return postJson<LoginSecurityUnlockResult>('/api/admin/login-security/unlock', { username })
}

export function listRegistrationSecurity(params: RegistrationSecurityListParams = {}, signal?: AbortSignal) {
  const search = buildRegistrationSecuritySearchParams(params)
  return getJson<RegistrationSecurityPage>(
    `/api/admin/registration-security?${search.toString()}`,
    signal,
  )
}

export function clearRegistrationSecurity(ipAddress: string) {
  return postJson<RegistrationSecurityClearResult>('/api/admin/registration-security/clear', {
    ip_address: ipAddress,
  })
}

export interface FeedbackInboxParams {
  current?: number
  pageSize?: number
  status?: FeedbackInboxFilter
  query?: string
  machine?: string
  deviceId?: string
  legacyMachine?: string
  appVersion?: string
  createdFrom?: string
  createdTo?: string
  fullText?: boolean
  queue?: boolean
  focus?: FeedbackFocus
  sort?: FeedbackSort
  exactMachine?: boolean
  exactVersion?: boolean
  sameDescription?: string
}

function feedbackInboxFilters(params: FeedbackInboxParams): URLSearchParams {
  const search = new URLSearchParams()
  if (params.status && params.status !== 'all') search.set('status', params.status)
  if (params.query) search.set('query', params.query)
  if (params.machine) search.set('machine', params.machine)
  if (params.deviceId) search.set('device_id', params.deviceId)
  if (params.legacyMachine) search.set('legacy_machine', params.legacyMachine)
  if (params.appVersion) search.set('app_version', params.appVersion)
  if (params.createdFrom) search.set('created_from', params.createdFrom)
  if (params.createdTo) search.set('created_to', params.createdTo)
  if (params.queue) {
    if (params.focus) search.set('focus', params.focus)
    if (params.sort && params.sort !== 'newest') search.set('sort', params.sort)
    if (params.machine && params.exactMachine) search.set('exact_machine', 'true')
    if (params.appVersion && params.exactVersion) search.set('exact_version', 'true')
    if (params.sameDescription) search.set('same_description', params.sameDescription)
  } else if (params.fullText) search.set('search', 'full')
  return search
}

function feedbackPageFilters(params: FeedbackInboxParams) {
  const pageSize = params.pageSize ?? 20
  const current = params.current ?? 1
  const search = feedbackInboxFilters(params)
  search.set('limit', String(pageSize))
  search.set('offset', String((current - 1) * pageSize))
  return search
}

function feedbackInboxUrl(params: FeedbackInboxParams) {
  return params.queue ? '/api/admin/feedback-queue' : '/api/feedback'
}

export async function getFeedbackInbox(params: FeedbackInboxParams, signal?: AbortSignal) {
  const result = await getJson<FeedbackInboxResponse>(`${feedbackInboxUrl(params)}?${feedbackPageFilters(params)}`, signal)
  if (params.queue && (result.access?.scope !== 'all' || !result.focus_counts || !result.breakdown)) {
    throw new Error('无法确认收件箱筛选结果，请刷新后重试。')
  }
  return result
}

// Older servers may ignore scope=own and return the full inbox for a privileged account.
async function readPersonalFeedback<T extends FeedbackInboxResponse | FeedbackDetail>(url: string, signal?: AbortSignal) {
  const result = await getJson<T>(url, signal)
  if (result?.access?.scope !== 'own' || result.access.can_manage !== false) {
    throw new Error('无法确认反馈仅属于当前账号，请刷新后重试。')
  }
  return result
}

export function getPersonalFeedbackInbox(params: Omit<FeedbackInboxParams,
  'deviceId' | 'legacyMachine' | 'queue' | 'focus' | 'sort' | 'exactMachine' | 'exactVersion' | 'sameDescription'>, signal?: AbortSignal) {
  const search = feedbackPageFilters(params)
  search.set('scope', 'own')
  return readPersonalFeedback<FeedbackInboxResponse>(`/api/feedback?${search}`, signal)
}

export function getPersonalFeedbackDetail(feedbackId: string, signal?: AbortSignal) {
  return readPersonalFeedback<FeedbackDetail>(
    `/api/feedback/${encodeURIComponent(feedbackId)}?include_hashes=false&scope=own`, signal,
  )
}

export function getFeedbackSelection(params: FeedbackInboxParams, signal?: AbortSignal) {
  // Never widen a single status to all open feedback, even when the page spans several hundred records.
  if (params.status === 'resolved') return Promise.resolve({ feedback_ids: [] as string[], total: 0 })
  const status = !params.status || params.status === 'all' ? 'open' : params.status
  const search = feedbackInboxFilters({ ...params, status })
  search.set('view', 'selection')
  return getJson<{ feedback_ids: string[]; total: number }>(`${feedbackInboxUrl(params)}?${search.toString()}`, signal)
}

export function getFeedbackDetail(feedbackId: string, signal?: AbortSignal) {
  // The server resolves this stable ID across flat and machine-grouped storage.
  return getJson<FeedbackDetail>(
    `/api/feedback/${encodeURIComponent(feedbackId)}?include_hashes=false`,
    signal,
  )
}

export function getFeedbackDrawer(feedbackId: string, signal?: AbortSignal) {
  return getJson<FeedbackDrawerDetail>(`/api/admin/feedback/${encodeURIComponent(feedbackId)}/drawer`, signal)
}

export function updateFeedbackStatus(feedbackId: string, status: FeedbackStatus) {
  return putJson<FeedbackStatusUpdate>(
    `/api/admin/feedback/${encodeURIComponent(feedbackId)}/status`,
    { status },
    AbortSignal.timeout(20000),
  )
}

export function getFeedbackHandling(feedbackId: string, signal?: AbortSignal) {
  return getJson<FeedbackHandling>(`/api/admin/feedback/${encodeURIComponent(feedbackId)}/handling`, signal)
}

export function saveFeedbackHandling(feedbackId: string, values: FeedbackHandlingValues, revision: number) {
  return putJson<FeedbackHandling>(`/api/admin/feedback/${encodeURIComponent(feedbackId)}/handling`, {
    ...values, revision,
  }, AbortSignal.timeout(20000))
}

export function updateFeedbackStatuses(feedbackIds: string[], status: FeedbackStatus) {
  return putJson<FeedbackBulkStatusResponse>('/api/admin/feedback/status', {
    feedback_ids: feedbackIds,
    status,
  }, AbortSignal.timeout(20000))
}

export function feedbackAttachmentUrl(feedbackId: string, filename: string, scope?: 'own') {
  const path = `/api/feedback/${encodeURIComponent(feedbackId)}/attachments/${encodeURIComponent(filename)}`
  return scope === 'own' ? `${path}?scope=own` : path
}

export async function downloadFeedbackAttachment(feedbackId: string, filename: string, scope?: 'own') {
  const response = await fetch(feedbackAttachmentUrl(feedbackId, filename, scope), {
    credentials: 'same-origin',
    headers: { Accept: 'application/octet-stream', 'X-ColorVision-Web': '1' },
  })
  if (!response.ok) {
    const payload = (response.headers.get('content-type') || '').includes('application/json')
      ? await response.json()
      : await response.text()
    const detail = typeof payload === 'object' && payload && 'error' in payload
      ? String((payload as { error?: unknown }).error)
      : `下载失败 (${response.status})`
    throw new Error(detail)
  }
  const blob = await response.blob()
  const url = URL.createObjectURL(blob)
  try {
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `${feedbackId}__${filename}`
    anchor.click()
  } finally {
    URL.revokeObjectURL(url)
  }
}

export function getUserFeedbackDevices(id: number, page: number, pageSize: number, signal?: AbortSignal) {
  const query = new URLSearchParams({ limit: String(pageSize), offset: String((page - 1) * pageSize) })
  return getJson<AccountFeedbackDevices<FeedbackDevice & { update_device_id: string }>>(
    `/api/admin/users/${id}/feedback-devices?${query}`, signal,
  )
}

export function createUserAccount(payload: CreateUserPayload) {
  return postJson<UserAccount>('/api/admin/users', payload)
}

export function setUserEnabled(id: number, enabled: boolean) {
  return postJson<UserStatusUpdateResult>(`/api/admin/users/${id}/${enabled ? 'enable' : 'disable'}`)
}

export function updateUserRole(id: number, role: UserRole) {
  return putJson<UserAccount>(`/api/admin/users/${id}/role`, { role })
}

export function updateUserProfile(id: number, payload: UserProfilePayload) {
  return putJson<UserAccount>(`/api/admin/users/${id}/profile`, payload)
}

export function resetUserPassword(id: number, password: string) {
  return postJson<UserPasswordResetResult>(`/api/admin/users/${id}/password`, { password })
}

export function requireUserPasswordChange(id: number) {
  return postJson<UserPasswordChangeRequiredResult>(
    `/api/admin/users/${id}/password-change-required`,
  )
}

export function revokeUserSessions(id: number) {
  return postJson<UserSessionsRevokeResult>(`/api/admin/users/${id}/sessions/revoke`)
}

export function deleteUserAccount(id: number, username: string) {
  return deleteJson<UserDeleteResult>(`/api/admin/users/${id}`, { username })
}

export function bulkUserSecurityAction(
  userIds: number[],
  action: UserBulkSecurityAction,
) {
  return postJson<UserBulkSecurityResult>('/api/admin/users/bulk-security', {
    user_ids: userIds,
    action,
  })
}

export function getPermissionMatrix(signal?: AbortSignal) {
  return getJson<PermissionMatrix>('/api/admin/permissions', signal)
}

export function updateRolePermissions(role: UserRole, permissions: string[], expectedRevision: string) {
  return putJson<PermissionMatrix>(`/api/admin/roles/${encodeURIComponent(role)}/permissions`, {
    permissions,
    expected_revision: expectedRevision,
  })
}
