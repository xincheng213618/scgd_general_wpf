import { useCallback, useEffect, useRef, useState } from 'react'
import { getSession } from '../services/auth'
import { AUTHORIZATION_STATE_STALE_EVENT } from '../services/request'
import type { AuthSession, AuthSessionUpdater } from '../types/site'

type SessionReadReason = 'visible' | 'authorization' | 'mutation'

export function useAuthSession() {
  const [session, setSession] = useState<AuthSession | 'unavailable' | null>(null)
  const active = useRef<{ reason: SessionReadReason; controller: AbortController; result: Promise<boolean> } | null>(null)

  const synchronize = useCallback((reason: SessionReadReason) => {
    const pending = active.current
    // A check prompted by a rejected request must start after that rejection,
    // while simultaneous notifications can share that read.
    if (pending && (reason === 'visible' || (reason === 'authorization' && pending.reason !== 'visible'))) {
      return pending.result
    }
    pending?.controller.abort()
    setSession((previous) => previous === 'unavailable' ? null : previous)
    const controller = new AbortController()
    const { signal } = controller
    const result = getSession(signal)
      .then((snapshot) => {
        if (signal.aborted) return false
        setSession(snapshot)
        return true
      })
      .catch(() => {
        if (!signal.aborted) setSession((previous) => previous ?? 'unavailable')
        return false
      })
      .finally(() => {
        if (active.current?.controller === controller) active.current = null
      })
    active.current = { reason, controller, result }
    return result
  }, [])

  const refreshSession = useCallback<AuthSessionUpdater>(async (nextSession) => {
    if (!nextSession) return synchronize('mutation')
    active.current?.controller.abort()
    active.current = null
    setSession(nextSession)
    return true
  }, [synchronize])

  useEffect(() => {
    let mounted = true
    const handleAuthorizationChange = () => { void synchronize('authorization') }
    const handleVisibility = () => {
      if (document.visibilityState === 'visible') void synchronize('visible')
    }
    window.addEventListener(AUTHORIZATION_STATE_STALE_EVENT, handleAuthorizationChange)
    document.addEventListener('visibilitychange', handleVisibility)
    queueMicrotask(() => { if (mounted) void synchronize('visible') })
    return () => {
      mounted = false
      window.removeEventListener(AUTHORIZATION_STATE_STALE_EVENT, handleAuthorizationChange)
      document.removeEventListener('visibilitychange', handleVisibility)
      active.current?.controller.abort()
      active.current = null
    }
  }, [synchronize])

  return {
    session: session === 'unavailable' ? null : session,
    sessionUnavailable: session === 'unavailable',
    refreshSession,
  }
}
