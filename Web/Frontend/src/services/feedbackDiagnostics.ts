import { getJson } from './request.ts'

export interface DiagnosticSource {
  feedbackId: string
  filename: string
}

export interface DiagnosticWindows {
  before_start: string
  before_end: string
  after_start: string
  after_end: string
}

export interface DiagnosticOptions {
  baseline?: DiagnosticSource
  page: number
  condition?: string
  windows?: DiagnosticWindows
}

export type ExportStatus = 'ok' | 'empty' | 'partial' | 'missing' | 'blocked' | 'invalid' | 'too_large' | 'error'

export interface CameraSummary {
  status: ExportStatus
  count?: number
  from?: string | null
  to?: string | null
  zone?: string | null
  invalid_time?: number
  invalid_condition?: number
  no_timing?: number
  total_only?: number
}

export interface CameraCondition {
  key: string
  device: string
  template: string
  exposure_ms: number[]
  count: number
  baseline_count: number | null
}

export type StageName = 'capture' | 'calibration' | 'save' | 'total'
export type Statistic = 'median_ms' | 'p95_ms'

export interface TimingPeriod {
  start: string
  end: string
  count: number
  metrics: Record<StageName, { count: number, median_ms: number | null, p95_ms: number | null }>
}

export interface TimingComparison {
  conditions: CameraCondition[]
  condition_count: number
  page: number
  page_size: number
  selected_key: string | null
  manual: boolean
  before: TimingPeriod | null
  after: TimingPeriod | null
  reason: 'no_conditions' | 'no_baseline' | 'condition_mismatch' | 'different_zones' | 'no_separate_windows' | null
}

export interface DiagnosticReport {
  feedback_id: string
  filename: string
  camera: CameraSummary
  baseline: { feedback_id: string, filename: string, camera: CameraSummary } | null
  timing: TimingComparison
  databases: { name: string, attached: boolean, status: ExportStatus, tables: Record<string, number | null> }[]
  logs: { source: string, files: number, sampled: number, partial: number, warnings: number, errors: number }[]
}

function count(value: number) {
  return Number.isSafeInteger(value) && value >= 0
}

function validCamera(summary?: CameraSummary) {
  return typeof summary?.status === 'string' && (summary.from == null || typeof summary.from === 'string')
    && (summary.to == null || typeof summary.to === 'string') && (summary.zone == null || typeof summary.zone === 'string')
    && [summary.count, summary.invalid_condition, summary.invalid_time, summary.no_timing, summary.total_only]
      .every((value) => value === undefined || count(value))
}

function matchesPeriod(period: TimingPeriod | null, start?: string, end?: string) {
  if (!period) return period === null && !start && !end
  if ((start && period.start !== start) || (end && period.end !== end)) return false
  return typeof period.start === 'string' && typeof period.end === 'string' && period.start <= period.end && count(period.count)
    && (['capture', 'calibration', 'save', 'total'] as const).every((name) => {
      const value = period.metrics?.[name]
      return count(value?.count) && value.count <= period.count
        && [value.median_ms, value.p95_ms].every((n) => n === null || (Number.isFinite(n) && n >= 0))
    })
}

export async function getFeedbackDiagnostics(source: DiagnosticSource, options: DiagnosticOptions, signal?: AbortSignal) {
  const { baseline, condition, page, windows } = options
  const search = new URLSearchParams({ filename: source.filename, page: String(page) })
  if (baseline) {
    search.set('baseline_id', baseline.feedbackId)
    search.set('baseline_filename', baseline.filename)
  }
  if (condition) search.set('condition', condition)
  if (windows) for (const [name, value] of Object.entries(windows)) search.set(name, value)
  const url = '/api/admin/feedback/' + encodeURIComponent(source.feedbackId) + '/diagnostics?' + search
  const result = await getJson<DiagnosticReport>(url, signal, { discardIfAborted: signal })
  const timing = result?.timing
  if (result?.feedback_id !== source.feedbackId || result.filename !== source.filename
    || result.baseline?.feedback_id !== baseline?.feedbackId || result.baseline?.filename !== baseline?.filename
    || !validCamera(result.camera) || (baseline && !validCamera(result.baseline?.camera)) || timing?.page !== page
    || !Array.isArray(result.databases) || result.databases.some((item) => typeof item?.name !== 'string' || !item.tables
      || Object.values(item.tables).some((value) => value !== null && !count(value)))
    || !Array.isArray(result.logs) || result.logs.some((item) => typeof item?.source !== 'string'
      || ![item.files, item.partial, item.sampled, item.errors, item.warnings].every(count))
    || !Array.isArray(timing.conditions) || timing.conditions.some((item) => typeof item?.device !== 'string'
      || typeof item.template !== 'string' || !Array.isArray(item.exposure_ms) || !item.exposure_ms.every(Number.isFinite))
    || (timing.selected_key != null && !timing.conditions.some((item) => item.key === timing.selected_key))
    || (condition && condition !== timing.selected_key) || timing.manual !== !!windows
    || !matchesPeriod(timing.before, windows?.before_start, windows?.before_end)
    || !matchesPeriod(timing.after, windows?.after_start, windows?.after_end)
    || (timing.before && (!timing.after || timing.before.end >= timing.after.start))) {
    throw new Error('无法核对诊断包或时段，请重新选择。')
  }
  return result
}
