import { useCallback, useEffect, useRef } from 'react'

interface SecuritySnapshot {
  data: object | null
  loading: boolean
  error: string
  reload: () => void
}

export function earliestSecurityExpiry(
  values: Iterable<string | null>,
  observedAt: number | null,
): number | null {
  if (observedAt === null) return null
  let earliest = Infinity
  for (const value of values) {
    const deadline = value ? Date.parse(value) : NaN
    if (deadline > observedAt && deadline < earliest) earliest = deadline
  }
  return Number.isFinite(earliest) ? earliest : null
}

// Reconcile a displayed snapshot once when its first server window expires.
// An explicit refresh already reconciles it, even if that request fails.
export function useSecurityExpiryRefresh(
  { data, loading, error, reload }: SecuritySnapshot,
  deadline: number | null,
  active: boolean,
) {
  const reconciled = useRef<object | null>(null)
  const refresh = useCallback(() => {
    reconciled.current = data
    reload()
  }, [data, reload])

  useEffect(() => {
    if (!active || !data || loading || error || deadline === null || reconciled.current === data) return
    let timer: number | undefined

    function schedule() {
      window.clearTimeout(timer)
      if (document.visibilityState !== 'visible' || reconciled.current === data || deadline === null) return
      timer = window.setTimeout(() => {
        if (document.visibilityState === 'visible' && reconciled.current !== data) refresh()
      }, Math.max(0, deadline - Date.now() + 250))
    }

    schedule()
    document.addEventListener('visibilitychange', schedule)
    return () => {
      window.clearTimeout(timer)
      document.removeEventListener('visibilitychange', schedule)
    }
  }, [active, data, deadline, error, loading, refresh])

  return refresh
}
