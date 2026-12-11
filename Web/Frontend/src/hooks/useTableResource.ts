import { useCallback, useEffect, useRef, useState, type RefObject } from 'react'
import type { createSessionSnapshotCache } from '../utils/sessionSnapshots'

interface TablePage {
  items: unknown[]
  total: number
}

interface TableRead<TResult extends TablePage> {
  data?: TResult['items']
  total?: number
  success: boolean
}

interface TableState<TQuery, TResult> {
  key: string
  data: TResult | null
  query: TQuery | null
  updatedAt: number | null
  loading: boolean
  error: string
}

interface TableCache<TResult> {
  owner: object | null
  snapshots: ReturnType<typeof createSessionSnapshotCache<TResult>>
}

// ProTable owns the search form, sorter and page. The hook owns the HTTP read
// so only the latest query can publish its rows and associated summary.
export function useTableResource<TQuery, TResult extends TablePage>(
  load: (query: TQuery, signal: AbortSignal) => Promise<TResult>,
  actionRef: RefObject<{ reload: () => void } | null>,
  cache?: TableCache<TResult>,
) {
  const owner = cache?.owner ?? null
  const snapshots = cache?.snapshots
  const [state, setState] = useState<TableState<TQuery, TResult>>({
    key: '', data: null, query: null, updatedAt: null, loading: true, error: '',
  })
  const active = useRef<{
    key: string
    controller: AbortController
    result: Promise<TableRead<TResult>>
  } | null>(null)
  const forceNextRead = useRef(false)
  const observedRevision = useRef<number | undefined>(undefined)

  const cancel = useCallback(() => {
    active.current?.controller.abort()
    active.current = null
  }, [])
  useEffect(() => cancel, [cancel])

  const reload = useCallback(() => {
    const action = actionRef.current
    if (!action) return
    cancel()
    forceNextRead.current = true
    action.reload()
  }, [actionRef, cancel])

  useEffect(() => {
    if (!owner || !snapshots) return
    const refreshIfInvalidated = () => {
      const revision = snapshots.getRevision(owner)
      if (observedRevision.current === undefined || observedRevision.current === revision) return
      observedRevision.current = revision
      reload()
    }
    const unsubscribe = snapshots.subscribe(owner, refreshIfInvalidated)
    refreshIfInvalidated()
    return unsubscribe
  }, [owner, reload, snapshots])

  const run = useCallback((query: TQuery): Promise<TableRead<TResult>> => {
    const key = JSON.stringify(query)
    if (active.current?.key === key) return active.current.result
    cancel()

    const force = forceNextRead.current
    forceNextRead.current = false
    const revision = snapshots?.getRevision(owner)
    observedRevision.current = revision
    const cached = snapshots?.get(owner, key)
    if (!force && cached && cached.reusableUntil > performance.now()) {
      const { data, updatedAt } = cached
      setState({ key, data, query, loading: false, error: '', updatedAt })
      return Promise.resolve({ data: data.items, total: data.total, success: true })
    }
    if (force) snapshots?.invalidate(owner, key)
    const controller = new AbortController()
    const timeout = AbortSignal.timeout(15000)
    const signal = AbortSignal.any([controller.signal, timeout])
    setState((previous) => ({
      key,
      data: cached?.data ?? (previous.key === key ? previous.data : null),
      query: cached ? query : previous.key === key ? previous.query : null,
      updatedAt: cached?.updatedAt ?? (previous.key === key ? previous.updatedAt : null),
      loading: true,
      error: '',
    }))
    const result = Promise.resolve().then(async (): Promise<TableRead<TResult>> => {
      try {
        signal.throwIfAborted()
        const data = await load(query, signal)
        signal.throwIfAborted()
        const snapshot = snapshots?.set(owner, data, key, revision)
        if (snapshots && !snapshot) {
          if (active.current?.controller === controller) reload()
          return { success: false }
        }
        const updatedAt = snapshot?.updatedAt ?? Date.now()
        setState({ key, data, query, loading: false, error: '', updatedAt })
        return { data: data.items, total: data.total, success: true }
      } catch (error) {
        if (!controller.signal.aborted) {
          const message = timeout.aborted ? '加载超时，请重试' : error instanceof Error ? error.message : '请求失败'
          setState((previous) => ({ ...previous, loading: false, error: message }))
        }
        return { success: false }
      } finally {
        if (active.current?.controller === controller) active.current = null
      }
    })
    active.current = { key, controller, result }
    return result
  }, [cancel, load, owner, reload, snapshots])

  const reloadAfterMutation = useCallback(() => {
    // The cache notifies the mounted table, which may be a newer route instance.
    if (owner && snapshots) snapshots.clear(owner)
    else reload()
  }, [owner, reload, snapshots])

  const { data, query, updatedAt, loading, error } = state
  const hasResult = updatedAt !== null
  return { data, query, updatedAt, loading, error, run, reload, reloadAfterMutation, hasResult, initialLoading: loading && !hasResult }
}
