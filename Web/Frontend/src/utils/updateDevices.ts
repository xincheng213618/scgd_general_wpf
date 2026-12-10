export const devicesOverviewPath = '/admin/devices'
export const updateDeviceDetailPrefix = `${devicesOverviewPath}/`
const legacyDeviceDetailPrefix = '/admin/update-history/devices/'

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
