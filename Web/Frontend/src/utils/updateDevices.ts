import type { DeviceUpdateOverviewItem } from '../types/admin'

export const devicesOverviewPath = '/admin/devices'
export const updateDeviceDetailPrefix = `${devicesOverviewPath}/`
const legacyDeviceDetailPrefix = '/admin/update-history/devices/'
const beijingDateTime = new Intl.DateTimeFormat('zh-CN', {
  timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit',
  hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23',
})

export function formatDeviceUpdateTime(value: string | null) {
  if (!value) return '—'
  const instant = Date.parse(value)
  return Number.isFinite(instant) ? beijingDateTime.format(instant) : '—'
}

export function isUpdateDeviceDetailPath(pathname: string): boolean {
  const path = pathname.toLowerCase()
  return path.startsWith(updateDeviceDetailPrefix) || path.startsWith(legacyDeviceDetailPrefix)
}

export function normalizeUpdateDeviceId(value: string | null | undefined): string | undefined {
  return value && /^[0-9a-f]{64}$/.test(value) ? value : undefined
}

export function deviceAppVersion(device: Pick<DeviceUpdateOverviewItem, 'installedAppVersionAfterReport' | 'lastReportedAppVersion'>) {
  return device.installedAppVersionAfterReport ?? device.lastReportedAppVersion
}

export function pendingHistoryPath(device: Pick<DeviceUpdateOverviewItem, 'machineName' | 'legacyCandidateCount'>) {
  const machine = device.machineName?.trim()
  if (!machine || (device.legacyCandidateCount ?? 0) < 2) return undefined
  return `${devicesOverviewPath}?${new URLSearchParams({ view: 'legacy', machine })}`
}

export function updateDeviceIdentity({ deviceId, machineName, feedbackSummary }: Pick<DeviceUpdateOverviewItem, 'deviceId' | 'machineName' | 'feedbackSummary'>) {
  const machine = machineName?.trim()
  const name = feedbackSummary?.machineDisplayName?.trim() || machine
  const shortId = `${deviceId.slice(0, 8)}…${deviceId.slice(-6)}`
  return {
    title: name || shortId,
    secondaryMachine: machine && machine !== name ? machine : undefined,
    shortId,
    usesIdAsTitle: !name,
  }
}

export function updateDeviceDetailPath(deviceId: string): string {
  return `${updateDeviceDetailPrefix}${encodeURIComponent(deviceId)}`
}
