import { useCallback, useEffect, useRef, useState } from 'react'

interface ResourceOptions {
  requestKey?: string
  timeoutMs?: number
  describeError?: (error: unknown, timedOut: boolean) => string
}

function defaultError(error: unknown, timedOut: boolean) {
  if (timedOut) return '加载超时，请重试'
  return error instanceof Error ? error.message : '请求失败'
}

export function useAsyncResource<T>(enabled: boolean, load: (signal: AbortSignal) => Promise<T>, options: ResourceOptions = {}) {
  const { requestKey, timeoutMs = 15000, describeError = defaultError } = options
  const [state, setState] = useState<{
    requestKey?: string
    data: T | null
    loading: boolean
    error: string
    updatedAt: number | null
  }>({
    requestKey, data: null, loading: enabled, error: '', updatedAt: null,
  })
  const active = useRef<AbortController | null>(null)
  const reload = useCallback(() => {
    if (!enabled) return
    active.current?.abort()
    const controller = new AbortController()
    active.current = controller
    const { signal } = controller
    setState((previous) => ({
      requestKey,
      data: previous.requestKey === requestKey ? previous.data : null,
      updatedAt: previous.requestKey === requestKey ? previous.updatedAt : null,
      loading: true,
      error: '',
    }))
    const fail = (error: unknown, timedOut: boolean) => {
      setState((previous) => ({ ...previous, loading: false, error: describeError(error, timedOut) }))
    }
    const timeout = window.setTimeout(() => {
      controller.abort()
      fail(undefined, true)
    }, timeoutMs)
    signal.addEventListener('abort', () => window.clearTimeout(timeout), { once: true })

    void Promise.resolve().then(() => load(signal)).then((data) => {
      if (!signal.aborted) setState({ requestKey, data, loading: false, error: '', updatedAt: Date.now() })
    }).catch((error: unknown) => {
      if (!signal.aborted) fail(error, false)
    }).finally(() => {
      window.clearTimeout(timeout)
      if (active.current === controller) active.current = null
    })
  }, [describeError, enabled, load, requestKey, timeoutMs])

  useEffect(() => {
    let mounted = true
    queueMicrotask(() => { if (mounted) reload() })
    return () => { mounted = false; active.current?.abort() }
  }, [reload])
  return state.requestKey === requestKey
    ? { data: state.data, loading: state.loading, error: state.error, updatedAt: state.updatedAt, reload }
    : { data: null, loading: enabled, error: '', updatedAt: null, reload }
}
