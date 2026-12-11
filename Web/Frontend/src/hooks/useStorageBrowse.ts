import { useCallback, useDeferredValue, useMemo } from 'react'
import { useSearchParams } from 'react-router-dom'
import { getBrowse } from '../services/site'
import { useAsyncResource } from './useAsyncResource'

export type StorageItemFilter = 'all' | 'directory' | 'file'
export const maxStorageOffset = 100000

function integerParam(value: string | null, fallback: number, minimum: number, maximum: number) {
  const parsed = Number(value || fallback)
  return Number.isInteger(parsed) ? Math.max(minimum, Math.min(maximum, parsed)) : fallback
}

export function useStorageBrowse(subpath: string, defaultLimit: number) {
  const [searchParams, setSearchParams] = useSearchParams()
  const offset = integerParam(searchParams.get('offset'), 0, 0, maxStorageOffset)
  const limit = integerParam(searchParams.get('limit'), defaultLimit, 1, 1000)
  const query = (searchParams.get('q') || '').slice(0, 100)
  const normalized = query.trim()
  const type = searchParams.get('type')
  const itemFilter: StorageItemFilter = type === 'directory' || type === 'file' ? type : 'all'
  const desired = useMemo(() => ({ subpath, limit, offset, q: normalized, type: itemFilter }),
    [subpath, limit, offset, normalized, itemFilter])
  // Defer the whole query so resetting a page does not also request the old search.
  const deferred = useDeferredValue(desired)
  const request = deferred.subpath === subpath ? deferred : desired
  const load = useCallback((signal: AbortSignal) => {
    const { subpath, ...params } = request
    return getBrowse(subpath, params, signal)
  }, [request])
  const resource = useAsyncResource(true, load, { requestKey: subpath })
  const current = resource.data
  const previousQuery = current?.is_file === false && (
    current.query !== normalized || current.item_type !== itemFilter ||
    (current.limit ?? limit) !== limit || (current.offset ?? offset) !== offset
  )

  const updateFilters = (nextQuery: string, nextType: StorageItemFilter) => {
    if (query === nextQuery && itemFilter === nextType) return
    const next = new URLSearchParams(searchParams)
    if (nextQuery) next.set('q', nextQuery)
    else next.delete('q')
    if (nextType !== 'all') next.set('type', nextType)
    else next.delete('type')
    next.delete('offset')
    setSearchParams(next, { replace: true })
  }

  const updatePage = (nextOffset: number, nextLimit = limit) => {
    const next = new URLSearchParams(searchParams)
    if (nextLimit !== defaultLimit) next.set('limit', String(nextLimit))
    else next.delete('limit')
    if (nextOffset > 0) next.set('offset', String(Math.min(nextOffset, maxStorageOffset)))
    else next.delete('offset')
    setSearchParams(next)
  }

  return { resource, query, itemFilter, limit, offset, previousQuery, updateFilters, updatePage }
}
