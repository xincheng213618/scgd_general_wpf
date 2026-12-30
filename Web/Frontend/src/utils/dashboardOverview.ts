import type {
  DeploymentHistoryEntry,
  IndexStatusResponse,
  TrafficHealth,
  UserAccountSummary,
  ScheduledJobOverview,
  DatabaseBackupInventory,
} from '../types/admin'
import { indexDefinitions } from './indexMaintenance.ts'
import { jobNeedsAttention } from './jobOperations.ts'

export function summarizeDashboardJobs(jobs: ScheduledJobOverview[] | null): DashboardHealthSummary {
  if (!jobs) return { level: 'unknown', label: '读取未完成', detail: '尚未取得任务状态' }
  if (!jobs.length) return { level: 'warning', label: '尚无任务定义', detail: '请检查任务调度是否完成初始化' }
  const abnormal = jobs.filter(jobNeedsAttention)
  if (abnormal.length) return {
    level: abnormal.some((job) => job.latest_run?.status === 'error') ? 'error' : 'warning',
    label: `${abnormal.length} 项最近执行异常`, detail: '按最近一次执行判断，恢复成功后不再计入当前异常',
  }
  const neverRun = jobs.filter((job) => !job.latest_run).length
  if (neverRun) return { level: 'unknown', label: `${neverRun} 项尚未运行`, detail: '暂无执行结果的任务不能确认是否正常' }
  return { level: 'ok', label: '最近执行无失败', detail: '' }
}

export function summarizeDashboardBackup(inventory: DatabaseBackupInventory | null, jobs: ScheduledJobOverview[] | null): DashboardHealthSummary {
  if (!inventory) return { level: 'unknown', label: '读取未完成', detail: '尚未取得备份清单' }
  const backupJob = jobs?.find((job) => job.job_type === 'database_backup')
  if (backupJob && jobNeedsAttention(backupJob)) return { level: 'error', label: '最近自动备份异常', detail: backupJob.latest_run?.error || backupJob.latest_run?.summary || '请查看备份任务运行历史' }
  if (!inventory.backups.length) return { level: 'warning', label: '暂无备份文件', detail: '请进入备份管理检查或创建备份' }
  if (backupJob && !backupJob.enabled) return { level: 'warning', label: '自动备份已停用', detail: '已有备份保留；请确认是否需要恢复定时执行' }
  return { level: 'ok', label: '已有备份文件', detail: `保留 ${inventory.count} 份` }
}

export function summarizeRestoreDrill(inventory: DatabaseBackupInventory | null): DashboardHealthSummary {
  const result = inventory?.latest_drill
  if (!result || !inventory) {
    return { level: 'unknown', label: result === null ? '尚未演练' : '暂无演练信息', detail: '' }
  }
  const source = inventory.backups.find(backup => backup.name === result.backup_name)
  const cleanupError = result.checks.find(check => check.stage === 'cleanup' && check.status === 'failed')
  if (cleanupError) return { level: 'error', label: '演练副本清理失败', detail: cleanupError.detail }
  if (!source || !source.stamp || source.stamp !== result.file_stamp) {
    return { level: 'warning', label: '已演练的文件已变化或轮换', detail: result.backup_name }
  }
  if (result.status === 'failed') {
    return { level: 'error', label: '最近恢复演练未通过', detail: result.checks.find(c => c.status === 'failed')?.detail || result.backup_name }
  }
  if (source.drill_blocked) return { level: 'warning', label: '上次通过的备份当前不可演练', detail: source.drill_blocked }
  if (inventory.backups[0] !== source) {
    return { level: 'warning', label: '上次演练通过，已有更新备份', detail: result.backup_name }
  }
  return { level: 'ok', label: '最新数据库备份演练通过', detail: result.backup_name }
}

export type DashboardHealthLevel = 'ok' | 'warning' | 'error' | 'unknown'

export interface DashboardHealthSummary {
  level: DashboardHealthLevel
  label: string
  detail: string
}

export interface DashboardIndexSummary extends DashboardHealthSummary {
  ready: number
  total: number
  problemScopes: string[]
}

export interface DashboardAccountTaskSummary extends DashboardHealthSummary {
  pending: number
  passwordChanges: number
  passwordRecoveries: number
}

export function summarizeDashboardAccountTasks(
  summary?: UserAccountSummary | null,
): DashboardAccountTaskSummary {
  if (!summary) {
    return {
      level: 'unknown',
      label: '待加载',
      detail: '尚未取得账号安全摘要',
      pending: 0,
      passwordChanges: 0,
      passwordRecoveries: 0,
    }
  }
  const passwordChanges = summary.pending_password_changes
  const passwordRecoveries = summary.pending_password_recovery
  const pending = passwordChanges + passwordRecoveries
  if (pending === 0) {
    return {
      level: 'ok',
      label: '无需处理',
      detail: '当前没有密码找回或待改密账号',
      pending,
      passwordChanges,
      passwordRecoveries,
    }
  }
  const parts: string[] = []
  if (passwordRecoveries > 0) parts.push(`${passwordRecoveries} 个找回申请`)
  if (passwordChanges > 0) parts.push(`${passwordChanges} 个待改密账号`)
  return {
    level: 'warning',
    label: `待处理 ${pending}`,
    detail: parts.join('，'),
    pending,
    passwordChanges,
    passwordRecoveries,
  }
}

export function summarizeDashboardIndexes(
  status?: IndexStatusResponse | null,
): DashboardIndexSummary {
  const total = indexDefinitions.length
  if (!status) {
    return {
      level: 'unknown',
      label: '待加载',
      detail: '尚未取得索引运行状态',
      ready: 0,
      total,
      problemScopes: [],
    }
  }

  const problemScopes: string[] = []
  let hasError = Boolean(status.error)
  let ready = 0
  for (const definition of indexDefinitions) {
    const state = status.states[definition.scope]
    if (state?.status === 'ready' && !state.last_error) {
      ready += 1
      continue
    }
    problemScopes.push(definition.name)
    if (state?.status === 'error' || Boolean(state?.last_error)) hasError = true
  }

  if (hasError) {
    return {
      level: 'error',
      label: '存在异常',
      detail: `需要检查：${problemScopes.join('、')}`,
      ready,
      total,
      problemScopes,
    }
  }
  if (problemScopes.length > 0) {
    return {
      level: 'warning',
      label: '未全部就绪',
      detail: `待就绪：${problemScopes.join('、')}`,
      ready,
      total,
      problemScopes,
    }
  }
  return {
    level: 'ok',
    label: '全部就绪',
    detail: `${total} 项索引运行正常`,
    ready,
    total,
    problemScopes,
  }
}

export function summarizeDashboardTraffic(
  traffic?: TrafficHealth | null,
): DashboardHealthSummary {
  if (!traffic) {
    return { level: 'unknown', label: '待加载', detail: '尚未取得今日访问统计' }
  }
  if (traffic.recorder.lastError) return { level: 'error', label: '统计记录异常', detail: '最近一次统计写入失败，请进入访问统计检查' }
  if (!traffic.recent) return { level: 'unknown', label: '近期状态未知', detail: '只有今日累计数据，不能确认当前是否正常' }
  const groups = Object.values(traffic.recent.groups)
  const requests = groups.reduce((sum, group) => sum + group.requests, 0)
  const serverErrors = groups.reduce((sum, group) => sum + group.server_errors, 0)
  const clientErrors = groups.reduce((sum, group) => sum + group.client_errors, 0)
  const window = `最近 ${traffic.recent.window_seconds / 60} 分钟`
  if (!requests) return { level: 'unknown', label: '近期无请求样本', detail: '暂无近期请求，不能据此确认业务正常' }
  if (serverErrors) return { level: 'error', label: '近期出现 5xx', detail: `${window} ${serverErrors}/${requests} 次请求返回 5xx（${(serverErrors / requests * 100).toFixed(1)}%）` }
  if (clientErrors) return { level: 'warning', label: '近期有请求侧错误', detail: `${window} ${clientErrors}/${requests} 次 4xx，需结合权限、路径和限流原因判断` }
  return { level: 'ok', label: '近期未见 HTTP 错误', detail: `${window}已观测 ${requests} 次请求；今日历史错误保留在下方` }
}

export function summarizeDashboardDeployment(
  deployment?: DeploymentHistoryEntry | null,
): DashboardHealthSummary {
  if (!deployment) {
    return { level: 'unknown', label: '暂无记录', detail: '尚无可用的 NAS 部署历史' }
  }
  if (deployment.status === 'failed') {
    return {
      level: 'error',
      label: '最近部署失败',
      detail: deployment.failure_reason || '请打开部署历史查看恢复记录',
    }
  }
  if (deployment.status === 'success' || deployment.status === 'already_current') {
    if (deployment.ready !== true) {
      return { level: 'warning', label: '就绪未确认', detail: '部署完成，但没有就绪证据' }
    }
    return {
      level: 'ok',
      label: deployment.status === 'success' ? '部署成功' : '已是最新',
      detail: '健康检查已通过',
    }
  }
  return { level: 'warning', label: deployment.status || '未知状态', detail: '请打开部署历史确认' }
}
