import type {
  AcceptanceBaseline, ComponentPreview, PreviewQuery, StationPeriod, WorkstationIdentity, WorkstationProfile,
} from '../types/workstations'
import { devicesOverviewPath } from './updateDevices.ts'

export const workstationPath = `${devicesOverviewPath}?view=workstations`
export const impactPath = `${devicesOverviewPath}?view=impact`

export function historicalReport(period: StationPeriod | null) {
  if (period === 'after') return ''
  if (period === 'before_binding') return '绑定前的设备记录'
  if (period === 'before_baseline') return '验收登记前的记录'
  return '时间待核对'
}

export function stationLink(id: string) {
  return `${workstationPath}&id=${encodeURIComponent(id)}`
}

export function deviceStationLink(deviceId: string) {
  return `${workstationPath}&deviceId=${encodeURIComponent(deviceId)}`
}

export function stationImpactLink(id: string) {
  return `${impactPath}&id=${encodeURIComponent(id)}`
}

export function stationTitle(profile: WorkstationIdentity) {
  return [profile.customer, profile.project, profile.name].join(' / ')
}

export function shortDeviceId(id: string) {
  return `${id.slice(0, 10)}…${id.slice(-6)}`
}

// Do not send observations, history or an operator supplied by the browser on writes.
export function stationFields({ customer, project, name, notes, deviceId }: WorkstationProfile) {
  return { customer, project, name, notes, deviceId: deviceId ?? null }
}

export function baselineFields(source?: AcceptanceBaseline | null): AcceptanceBaseline {
  const acceptedOn = new Intl.DateTimeFormat('sv-SE', {
    timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit',
  }).format(new Date())
  return {
    acceptedOn, appVersion: source?.appVersion ?? '', notes: '', templates: [...(source?.templates ?? [])],
    components: (source?.components ?? []).map((item) => ({ ...item })),
  }
}

export function impactSearch(query: PreviewQuery, page: number) {
  const search = new URLSearchParams({ page: String(page) })
  for (const key of ['id', 'query', 'customer', 'project', 'hostVersion', 'componentId', 'targetVersion', 'currentVersion'] as const) {
    const value = query[key]?.trim()
    if (value) search.set(key, value)
  }
  if (query.planned) {
    search.set('planned', 'true')
    if (query.minimumHost?.trim()) search.set('minimumHost', query.minimumHost.trim())
  }
  return search.toString()
}

export const decisionLabels: Record<ComponentPreview['status'], string> = {
  blocked: '主程序版本过低',
  invalidRequirement: '宿主要求无效',
  missing: '未找到候选包',
  unknownHost: '主程序版本未知',
  pending: '索引尚未就绪',
  ambiguous: '组件 ID 有歧义',
  unavailable: '下载路径缺包或文件为空',
  copyConflict: '同版副本冲突',
  copiesPending: '同版副本待核验',
  manualOnly: '宿主符合，仅供比对',
  unknown: '无法判断版本',
  upgrade: '满足升级要求',
  same: '版本相同',
  ahead: '验收版高于目录',
  downgrade: '低于验收版本',
}

export function decisionSummary(item: ComponentPreview) {
  if (item.candidate?.hashPending && item.status === 'upgrade') return '宿主符合，包校验信息待补'
  return decisionLabels[item.status]
}

export function packageWarning(item: ComponentPreview) {
  switch (item.candidate?.problem) {
    case 'copyConflict':
      return '同一下载版本的副本内容或宿主要求不一致。下载优先取主目录中的包，请先核对主目录和历史目录。'
    case 'copiesPending':
      return '同一版本有多份文件，校验信息不全，暂时无法确认下载内容一致。'
    case 'unavailable':
      return '请核对包索引中的文件名、位置和大小。下载只识别「组件 ID-版本号.cvxp」，优先取主目录中的包。'
    default: return ''
  }
}

export function batchWarning(item: ComponentPreview) {
  const block = item.batchBlock
  if (!block) return ''
  if (block.reason === 'idCase') {
    return '登记的组件 ID ' + block.requestedId + ' 与目录大小写不同。批量查版按实际组件 ID 精确匹配，请核实。'
  }
  const pointer = block.reason === 'notNewer'
    ? '发布指针 ' + block.latestVersion + ' 不高于起始版 ' + item.version
    : '发布指针缺失或版本格式无效'
  return pointer + '，桌面批量查版不会触发该组件升级。请核对发布指针。'
}

export function recordedWarning(item: ComponentPreview) {
  switch (item.recordedStatus) {
    case 'compatible': return ''
    case 'blocked': return `保留验收包也需要主程序 ≥ ${item.recordedMinimum}`
    case 'missing': return '目录缺少验收包，原包兼容性未知'
    default: return `验收包兼容性待确认（${decisionLabels[item.recordedStatus]}）`
  }
}

export function previewSummary(query: PreviewQuery) {
  const host = query.hostVersion?.trim() || '各工位验收版本'
  const component = query.componentId?.trim()
  const target = query.targetVersion?.trim() || '目录最高版'
  const minimum = query.minimumHost?.trim()
  const proposed = query.planned ? `（拟发布，${minimum ? '主程序 ≥ ' + minimum : '无最低要求'}）` : ''
  return `目标主程序 ${host} · ${component ? component + ' ' + target + proposed : '验收清单中的所有组件'}`
}
