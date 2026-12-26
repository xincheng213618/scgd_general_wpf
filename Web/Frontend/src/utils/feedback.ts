import type { FeedbackDetail, FeedbackFocus, FeedbackInboxFilter, FeedbackMatch, FeedbackSort, FeedbackStatus, FeedbackStatusUpdate } from '../types/admin'
import { devicesOverviewPath, normalizeUpdateDeviceId, updateDeviceDetailPath } from './updateDevices.ts'

const HOUR_MS = 60 * 60 * 1000
const DAY_MS = 24 * HOUR_MS

export function feedbackFilterFromSearch(search: string, defaultToAll = false): import('../types/admin').FeedbackInboxFilter {
  const value = new URLSearchParams(search).get('status')
  return value === 'open' || value === 'new' || value === 'in_progress' || value === 'resolved' || value === 'all'
    ? value
    : defaultToAll ? 'all' : 'open'
}

export function feedbackDetailPath(pathname: string, feedbackId: string, search = ''): string {
  // A shared detail link must not include a workstation, device ID, search terms or unrelated query values.
  const current = new URLSearchParams(search)
  const params = new URLSearchParams()
  if (pathname === '/feedback' && current.get('view') === 'inbox') params.set('view', 'inbox')
  const status = feedbackFilterFromSearch(search)
  if (current.get('status') === status) params.set('status', status)
  params.set('id', feedbackId)
  return `${pathname}?${params.toString()}`
}

type FeedbackUpdateFilter = { deviceId: string; legacyMachine?: never } | { deviceId?: never; legacyMachine: string }

function feedbackLegacyMachine(value: string | null | undefined): string | undefined {
  const name = value?.trim()
  return name && name.length <= 255 ? name : undefined
}

export function feedbackUpdateFilterFromSearch(search: URLSearchParams): FeedbackUpdateFilter | undefined {
  const deviceId = normalizeUpdateDeviceId(search.get('device_id'))
  const legacyMachine = feedbackLegacyMachine(search.get('legacy_machine'))
  if (deviceId) return { deviceId }
  return legacyMachine ? { legacyMachine } : undefined
}

export function deviceFeedbackPath(filter: FeedbackUpdateFilter): string | undefined {
  const search = new URLSearchParams({ status: 'all' })
  if (filter.deviceId && normalizeUpdateDeviceId(filter.deviceId)) search.set('device_id', filter.deviceId)
  else if (filter.legacyMachine && feedbackLegacyMachine(filter.legacyMachine)) search.set('legacy_machine', filter.legacyMachine.trim())
  else return undefined
  return `/admin/feedback?${search}`
}

export function feedbackUpdateHistoryPath(detail: Pick<FeedbackDetail, 'update_device_id' | 'machine_name'>): string | undefined {
  const deviceId = normalizeUpdateDeviceId(detail.update_device_id)
  if (deviceId) return updateDeviceDetailPath(deviceId)
  const machine = feedbackLegacyMachine(detail.machine_name)
  if (!machine) return undefined
  const search = new URLSearchParams({ machine, machineMatch: 'exact' })
  return `${devicesOverviewPath}?${search}`
}

export function feedbackDownloadCutoff(detail: Pick<FeedbackDetail, 'client_submitted_at' | 'created_at'>): string | undefined {
  for (const timestamp of [detail.client_submitted_at, detail.created_at]) {
    const parts = timestamp?.match(/^(\d{4}-\d{2}-\d{2})T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?(?:Z|[+-](?:[01]\d|2[0-3]):[0-5]\d)$/)
    if (!parts || parts[1].startsWith('0000-')) continue
    const date = new Date(`${parts[1]}T00:00:00Z`)
    if (Number.isFinite(date.getTime()) && date.toISOString().startsWith(parts[1])) return timestamp ?? undefined
  }
  return undefined
}

export function applyFeedbackStatusUpdate(detail: FeedbackDetail | null, update: FeedbackStatusUpdate): FeedbackDetail | null {
  if (!detail || detail.feedback_id !== update.feedback_id) return detail
  // A status response is not a new detail/permission response. Keep the current drawer and access.
  return { ...detail, status: update.status, updated_at: update.updated_at }
}

export interface FeedbackAgeInfo {
  label: string
  color?: string
}

export const feedbackStatusLabels: Record<FeedbackStatus, string> = {
  new: '待处理',
  in_progress: '处理中',
  resolved: '已解决',
}

export const feedbackStatusColors: Record<FeedbackStatus, string> = {
  new: 'red',
  in_progress: 'gold',
  resolved: 'green',
}

export const feedbackQueueLabels: Record<FeedbackInboxFilter, string> = {
  open: '未解决', ...feedbackStatusLabels, all: '全部',
}

export const feedbackFocusLabels: Record<FeedbackFocus, string> = {
  week_open: '超过 7 天未解决',
  repeated: '有相同描述',
  only_files: '仅有附件',
  has_files: '有附件',
  no_files: '无附件',
  no_handling: '未填处理记录',
  unverified: '已解决未填验证',
  invalid: '记录异常',
}

export const feedbackMatchLabels: Record<FeedbackMatch, string> = {
  message: '问题描述', feedback_id: '编号', user_name: '客户端用户名', owner_username: '提交账号',
  machine_name: '机器名', app_version: '上报版本', attachment: '附件名称', display_name: '设备显示名',
  conclusion: '处理结论', fixed_version: '修复版本', verification: '验证结果', editor: '记录修改人',
}

export interface FeedbackFilters {
  machine?: string
  exactMachine?: boolean
  appVersion?: string
  exactVersion?: boolean
  start?: string
  end?: string
  focus?: FeedbackFocus
  sort?: FeedbackSort
}

// Selecting a shortcut should never combine resolved records with an open-only condition.
export function statusForFeedbackFocus(status: FeedbackInboxFilter, focus?: FeedbackFocus): FeedbackInboxFilter {
  if (focus === 'week_open' && status === 'resolved') return 'open'
  if (focus === 'unverified' && status !== 'all') return 'resolved'
  return status
}

function calendarDay(value: string | null) {
  if (!value || !/^\d{4}-\d{2}-\d{2}$/.test(value) || value.startsWith('0000-')) return undefined
  const date = new Date(value + 'T00:00:00Z')
  return Number.isFinite(date.getTime()) && date.toISOString().startsWith(value) ? value : undefined
}

export function feedbackFiltersFromSearch(params: URLSearchParams, queue: boolean): FeedbackFilters {
  const focus = params.get('focus') as FeedbackFocus | null
  const sort = params.get('sort')
  const machine = params.get('machine')?.trim() || undefined
  const appVersion = params.get('app_version')?.trim() || undefined
  return {
    machine, appVersion,
    exactMachine: !!machine && queue && params.get('exact_machine') === 'true',
    exactVersion: !!appVersion && queue && params.get('exact_version') === 'true',
    start: calendarDay(params.get('start')), end: calendarDay(params.get('end')),
    focus: queue && focus && Object.hasOwn(feedbackFocusLabels, focus) ? focus : undefined,
    sort: queue && (sort === 'oldest' || sort === 'largest') ? sort : undefined,
  }
}

export function applyFeedbackFilters(current: URLSearchParams, filters: FeedbackFilters): URLSearchParams {
  const next = new URLSearchParams(current)
  const values = {
    machine: filters.machine?.trim(), app_version: filters.appVersion?.trim(),
    exact_machine: filters.machine?.trim() && filters.exactMachine ? 'true' : undefined,
    exact_version: filters.appVersion?.trim() && filters.exactVersion ? 'true' : undefined,
    start: filters.start, end: filters.end, focus: filters.focus,
    sort: filters.sort === 'newest' ? undefined : filters.sort,
  }
  for (const [key, value] of Object.entries(values)) {
    if (value) next.set(key, value)
    else next.delete(key)
  }
  return next
}

export function feedbackSummaryText(detail: FeedbackDetail) {
  // The operator chooses when to copy this. Do not include IP, account, device ID or internal notes.
  return [
    `反馈编号  ${detail.feedback_id}`,
    `接收时间  ${feedbackBeijingTime(detail.created_at)}`,
    `机器  ${detail.machine_name || '未提供'}`,
    `上报版本  ${detail.app_version || '未提供'}`,
    `状态  ${feedbackStatusLabels[detail.status]}`,
    `诊断附件  ${detail.attachment_count} 个`,
    '', detail.message || '未填写问题描述',
  ].join('\n')
}

export function feedbackAgeInfo(
  status: FeedbackStatus,
  createdAt: string,
  now = Date.now(),
): FeedbackAgeInfo {
  if (status === 'resolved') return { label: '已解决', color: 'green' }

  const created = Date.parse(createdAt)
  if (!Number.isFinite(created)) return { label: '等待时间未知' }

  const elapsed = Math.max(0, now - created)
  if (elapsed < HOUR_MS) return { label: '刚提交', color: 'blue' }
  if (elapsed < DAY_MS) {
    const hours = Math.floor(elapsed / HOUR_MS)
    return { label: status === 'new' ? `等待 ${hours} 小时` : `提交 ${hours} 小时`, color: 'blue' }
  }

  const days = Math.floor(elapsed / DAY_MS)
  const color = days >= 30 ? 'red' : days >= 7 ? 'orange' : days >= 2 ? 'gold' : 'blue'
  return {
    label: status === 'new' ? `等待 ${days} 天` : `提交 ${days} 天`,
    color,
  }
}

export function feedbackDateBounds(start?: string, end?: string) {
  const boundary = (date: string | undefined, offset: number) => {
    if (!calendarDay(date ?? null)) return undefined
    const instant = Date.parse(`${date}T00:00:00+08:00`)
    return Number.isFinite(instant) ? new Date(instant + offset).toISOString() : undefined
  }
  return { createdFrom: boundary(start, 0), createdTo: boundary(end, DAY_MS) }
}

export function feedbackDateRangeUtc(value: unknown): { createdFrom?: string, createdTo?: string } {
  if (!Array.isArray(value) || value.length !== 2) return {}
  const calendarDate = (item: unknown) => {
    if (item && typeof item === 'object' && 'format' in item && typeof item.format === 'function') {
      return item.format('YYYY-MM-DD')
    }
    return String(item || '').slice(0, 10)
  }
  const bounds = feedbackDateBounds(calendarDate(value[0]), calendarDate(value[1]))
  return bounds.createdFrom && bounds.createdTo ? bounds : {}
}

export function feedbackBeijingTime(value: string): string {
  const instant = Date.parse(value)
  if (!Number.isFinite(instant)) return '-'
  return `${new Date(instant + 8 * HOUR_MS).toISOString().slice(0, 19).replace('T', ' ')} BJT`
}
