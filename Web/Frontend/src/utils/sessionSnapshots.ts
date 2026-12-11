const reuseForMs = 10_000
const maxQueriesPerSession = 8

interface SessionSnapshot<T> {
  data: T
  updatedAt: number
  reusableUntil: number
}

interface SessionSnapshots<T> {
  revision: number
  snapshots: Map<string, SessionSnapshot<T>>
  clearListeners: Set<() => void>
}

export function createSessionSnapshotCache<T>() {
  const sessions = new WeakMap<object, SessionSnapshots<T>>()
  const getSession = (owner: object | null) => owner ? sessions.get(owner) : undefined
  const ensureSession = (owner: object) => {
    const existing = sessions.get(owner)
    if (existing) return existing
    const session: SessionSnapshots<T> = { revision: 0, snapshots: new Map(), clearListeners: new Set() }
    sessions.set(owner, session)
    return session
  }

  return {
    get(owner: object | null, key = '') {
      return getSession(owner)?.snapshots.get(key)
    },

    set(owner: object | null, data: T, key = '', revision?: number) {
      const snapshot = { data, updatedAt: Date.now(), reusableUntil: performance.now() + reuseForMs }
      if (!owner) return snapshot
      const session = ensureSession(owner)
      if (revision !== undefined && session.revision !== revision) return undefined
      session.snapshots.delete(key)
      session.snapshots.set(key, snapshot)
      const oldest = session.snapshots.keys().next().value
      if (session.snapshots.size > maxQueriesPerSession && oldest !== undefined) session.snapshots.delete(oldest)
      return snapshot
    },

    invalidate(owner: object | null, key = '') {
      const session = getSession(owner)
      const snapshot = session?.snapshots.get(key)
      if (snapshot) session?.snapshots.set(key, { ...snapshot, reusableUntil: 0 })
    },

    getRevision(owner: object | null) {
      return getSession(owner)?.revision ?? 0
    },

    subscribe(owner: object | null, onClear: () => void) {
      if (!owner) return () => {}
      const { clearListeners } = ensureSession(owner)
      clearListeners.add(onClear)
      return () => { clearListeners.delete(onClear) }
    },

    clear(owner: object | null) {
      if (!owner) return
      const session = ensureSession(owner)
      session.revision += 1
      session.snapshots.clear()
      for (const onClear of session.clearListeners) onClear()
    },
  }
}
