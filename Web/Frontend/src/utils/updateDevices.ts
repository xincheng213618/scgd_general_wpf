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

export function updateDeviceDetailPath(deviceId: string): string {
  return `${updateDeviceDetailPrefix}${encodeURIComponent(deviceId)}`
}
