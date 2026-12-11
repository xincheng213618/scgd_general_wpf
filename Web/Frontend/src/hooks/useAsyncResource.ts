import { useCallback, useEffect, useRef, useState } from 'react'

interface ResourceOptions {
  requestKey?: string | symbol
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
    requestKey?: ResourceOptions['requestKey']
    data: T | null
    loading: boolean
    error: string
    updatedAt: number | null
  }>({
    requestKey, data: null, loading: enabled, error: '', updatedAt: null,
  })
  const active = useRef<{ controller: AbortController; requestKey?: ResourceOptions['requestKey'] } | null>(null)
  const reload = useCallback(() => {
    if (!enabled) return
    active.current?.controller.abort()
    const controller = new AbortController()
    const request = { controller, requestKey }
    active.current = request
    const { signal } = controller
    setState((previous) => ({
      requestKey,
      data: previous.requestKey === requestKey ? previous.data : null,
      updatedAt: previous.requestKey === requestKey ? previous.updatedAt : null,
      loading: true,
      error: '',
    }))
    const fail = (error: unknown, timedOut: boolean) => {
      if (active.current !== request) return
      setState((previous) => ({ ...previous, loading: false, error: describeError(error, timedOut) }))
    }
    const timeout = window.setTimeout(() => {
      controller.abort()
      fail(undefined, true)
    }, timeoutMs)
    signal.addEventListener('abort', () => window.clearTimeout(timeout), { once: true })

    void Promise.resolve().then(() => {
      signal.throwIfAborted()
      return load(signal)
    }).then((data) => {
      if (!signal.aborted && active.current === request) {
        setState({ requestKey, data, loading: false, error: '', updatedAt: Date.now() })
      }
    }).catch((error: unknown) => {
      if (!signal.aborted) fail(error, false)
    }).finally(() => {
      window.clearTimeout(timeout)
      if (active.current === request) active.current = null
    })
  }, [describeError, enabled, load, requestKey, timeoutMs])

  useEffect(() => {
    let mounted = true
    queueMicrotask(() => { if (mounted) reload() })
    return () => { mounted = false; active.current?.controller.abort() }
  }, [reload])
  const current = enabled && state.requestKey === requestKey ? state : null
  const data = current?.data ?? null
  const error = current?.error ?? ''
  const updatedAt = current?.updatedAt ?? null
  const loading = current?.loading ?? enabled
  const hasResult = updatedAt !== null
  const updateData = useCallback((update: (previous: T | null) => T | null) => {
    if (!hasResult) return
    const request = active.current
    if (request && request.requestKey === requestKey) {
      active.current = null
      request.controller.abort()
    }
    // A write can update part of a snapshot. Keep its last successful read time.
    setState((previous) => previous.requestKey === requestKey && previous.updatedAt !== null
      ? { ...previous, data: update(previous.data), loading: false }
      : previous)
  }, [hasResult, requestKey])
  return {
    data, error, updatedAt, loading, reload, updateData, hasResult,
    initialLoading: loading && updatedAt === null,
    refreshing: loading && updatedAt !== null,
  }
}
