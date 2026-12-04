export function humanSize(value?: number) {
  let size = Number(value || 0)
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  for (const unit of units) {
    if (Math.abs(size) < 1024 || unit === units[units.length - 1]) {
      return `${size.toFixed(size >= 10 || unit === 'B' ? 0 : 1)} ${unit}`
    }
    size /= 1024
  }
  return '0 B'
}

export function shortDate(value?: string) {
  if (!value) return '-'
  const normalized = value.trim()
  if (/(?:Z|[+-]\d{2}:?\d{2})$/i.test(normalized)) {
    const date = new Date(normalized)
    if (!Number.isNaN(date.getTime())) {
      const pad = (part: number) => String(part).padStart(2, '0')
      return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`
    }
  }
  return normalized.replace('T', ' ').slice(0, 16)
}

export function encodeStoragePath(relativePath: string) {
  return relativePath.split('/').map(encodeURIComponent).join('/')
}

export function browsePath(relativePath = '') {
  return relativePath ? `/browse/${encodeStoragePath(relativePath)}` : '/browse'
}

export function storagePathFromBrowseLocation(pathname: string) {
  // Router splats interpret a literal %2F in a filename as a path separator.
  return pathname.slice('/browse'.length).replace(/^\/+/, '').split('/').map((segment) => {
    try {
      return decodeURIComponent(segment)
    } catch {
      return segment
    }
  }).join('/')
}

export function downloadPath(relativePath?: string) {
  return relativePath ? `/download/${encodeStoragePath(relativePath)}` : '#'
}

export function exactInstallerDownloadPath(relativePath?: string, reportedVersion?: string) {
  const version = /^ColorVision-([0-9]+(?:\.[0-9]+)+)\.exe$/i.exec(relativePath ?? '')?.[1]
  return version && version === reportedVersion ? `/api/app/releases/${version}/download` : undefined
}

export function fileIconName(isDir?: boolean) {
  return isDir ? '目录' : '文件'
}
