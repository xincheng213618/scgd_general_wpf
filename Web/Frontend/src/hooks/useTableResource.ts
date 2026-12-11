import { useCallback, useEffect, useRef, useState, type RefObject } from 'react'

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

// ProTable owns the search form, sorter and page. The hook owns the HTTP read
// so only the latest query can publish its rows and associated summary.
export function useTableResource<TQuery, TResult extends TablePage>(
  load: (query: TQuery, signal: AbortSignal) => Promise<TResult>,
  actionRef: RefObject<{ reload: () => void } | null>,
) {
  const [state, setState] = useState<TableState<TQuery, TResult>>({
    key: '', data: null, query: null, updatedAt: null, loading: true, error: '',
  })
  const active = useRef<{
    key: string
    controller: AbortController
    result: Promise<TableRead<TResult>>
  } | null>(null)

  const cancel = useCallback(() => {
    active.current?.controller.abort()
    active.current = null
  }, [])
  useEffect(() => cancel, [cancel])

  const run = useCallback((query: TQuery): Promise<TableRead<TResult>> => {
    const key = JSON.stringify(query)
    if (active.current?.key === key) return active.current.result
    cancel()

    const controller = new AbortController()
    const timeout = AbortSignal.timeout(15000)
    const signal = AbortSignal.any([controller.signal, timeout])
    setState((previous) => ({
      key,
      data: previous.key === key ? previous.data : null,
      query: previous.key === key ? previous.query : null,
      updatedAt: previous.key === key ? previous.updatedAt : null,
      loading: true,
      error: '',
    }))
    const result = Promise.resolve().then(async (): Promise<TableRead<TResult>> => {
      try {
        signal.throwIfAborted()
        const data = await load(query, signal)
        signal.throwIfAborted()
        setState({ key, data, query, loading: false, error: '', updatedAt: Date.now() })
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
  }, [cancel, load])

  const reload = useCallback(() => {
    // Mutation callers must read after the write, even if the same query was
    // already pending before the write completed.
    cancel()
    actionRef.current?.reload()
  }, [actionRef, cancel])

  const { data, query, updatedAt, loading, error } = state
  const hasResult = updatedAt !== null
  return { data, query, updatedAt, loading, error, run, reload, hasResult, initialLoading: loading && !hasResult }
}
