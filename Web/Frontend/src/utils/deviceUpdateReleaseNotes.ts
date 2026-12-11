export interface ReleaseSection {
  version: string
  html: string
}

const versionPattern = 'v?(\\d+(?:\\.\\d+){1,3})'
const versionValue = new RegExp(`^${versionPattern}$`, 'i')
const versionHeading = new RegExp(`^(?:\\[${versionPattern}\\]|${versionPattern})(?=$|[\\s(（])`, 'i')

export function readReleaseHeading(title: string) {
  const match = versionHeading.exec(title.trim())
  return match?.[1] ?? match?.[2] ?? null
}

function versionParts(version: string | null) {
  const match = versionValue.exec(version?.trim() ?? '')
  if (!match) return null
  const parts = match[1].split('.').map(Number)
  return parts.every(Number.isSafeInteger) ? parts : null
}

function compareVersionParts(left: number[], right: number[]) {
  for (let index = 0; index < Math.max(left.length, right.length); index++) {
    const difference = (left[index] ?? -1) - (right[index] ?? -1)
    if (difference) return difference
  }
  return 0
}

export function selectReleaseSections(sections: ReleaseSection[], fromVersion: string | null, toVersion: string) {
  const target = versionParts(toVersion)
  const previous = versionParts(fromVersion)
  const matched: { section: ReleaseSection; version: number[] }[] = []
  const hasRange = target !== null && previous !== null && compareVersionParts(previous, target) < 0
  let hasTarget = false
  if (target) {
    for (const section of sections) {
      const version = versionParts(section.version)
      if (!version) continue
      const relativeToTarget = compareVersionParts(version, target)
      if (relativeToTarget === 0) hasTarget = true
      if (relativeToTarget === 0 || (relativeToTarget < 0 && hasRange && compareVersionParts(version, previous) > 0)) {
        matched.push({ section, version })
      }
    }
  }
  matched.sort((left, right) => compareVersionParts(right.version, left.version))
  return { sections: matched.map(({ section }) => section), hasTarget }
}
