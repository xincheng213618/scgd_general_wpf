import { Typography } from 'antd'
import { createContext, useContext, useEffect, useState, type ReactNode } from 'react'
import { formatLoginRetryCountdown, loginLockRemainingSeconds } from '../utils/authSecurity'

const CountdownContext = createContext<number | null>(null)

export function SecurityCountdownClock({ active, children }: { active: boolean; children: ReactNode }) {
  const [clock, setClock] = useState(() => Date.now())
  useEffect(() => {
    if (!active) return
    let interval: number | undefined
    const tick = () => setClock(Date.now())
    const schedule = () => {
      window.clearInterval(interval)
      if (document.visibilityState !== 'visible') return
      tick()
      interval = window.setInterval(tick, 1000)
    }
    const initial = window.setTimeout(schedule, 0)
    document.addEventListener('visibilitychange', schedule)
    return () => {
      window.clearTimeout(initial)
      window.clearInterval(interval)
      document.removeEventListener('visibilitychange', schedule)
    }
  }, [active])
  return <CountdownContext.Provider value={clock}>{children}</CountdownContext.Provider>
}

export function SecurityCountdown({ until }: { until: string | null }) {
  const clock = useContext(CountdownContext)
  return (
    <Typography.Text type="danger">
      剩余 {formatLoginRetryCountdown(loginLockRemainingSeconds(until, clock ?? undefined))}
    </Typography.Text>
  )
}
