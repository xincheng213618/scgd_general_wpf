import { useCallback, useEffect, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getPublishIntegrity } from '../services/admin'
import { getCvwsContext, getUploadContext, uploadContextSnapshots } from '../services/site'
import type { PublishIntegrityReport } from '../types/admin'
import type { CvwsContext } from '../types/site'
import { createSessionSnapshotCache } from '../utils/sessionSnapshots'

export interface PublishResource<T> {
  data: T | null
  error: string
  hasResult: boolean
  initialLoading: boolean
  loading: boolean
  updatedAt: number | null
  invalidateAfterWrite: () => void
  reload: () => void
}

const integritySnapshots = createSessionSnapshotCache<PublishIntegrityReport>()
const cvwsSnapshots = createSessionSnapshotCache<CvwsContext>()

function usePublishResource<T>(
  owner: object | null,
  enabled: boolean,
  read: (signal: AbortSignal) => Promise<T>,
  snapshots: ReturnType<typeof createSessionSnapshotCache<T>>,
): PublishResource<T> {
  const [initial] = useState(() => snapshots.get(owner))
  const load = useCallback(async (signal: AbortSignal) => {
    const cached = snapshots.get(owner)
    if (cached && cached.reusableUntil > performance.now()) return cached

    const revision = snapshots.getRevision(owner)
    const data = await read(signal)
    signal.throwIfAborted()
    const snapshot = snapshots.set(owner, data, '', revision)
    if (!snapshot) throw new Error('发布数据已更新，请重试')
    return snapshot
  }, [owner, read, snapshots])
  const { data, loading, error, reload } = useAsyncResource(enabled, load)
  useEffect(() => {
    if (owner && enabled) return snapshots.subscribe(owner, reload)
  }, [enabled, owner, reload, snapshots])
  const invalidateAfterWrite = useCallback(() => {
    snapshots.clear(owner)
  }, [owner, snapshots])
  const refresh = useCallback(() => {
    snapshots.invalidate(owner)
    reload()
  }, [owner, reload, snapshots])
  const snapshot = enabled ? data ?? initial : undefined

  return {
    data: snapshot?.data ?? null,
    updatedAt: snapshot?.updatedAt ?? null,
    hasResult: snapshot !== undefined,
    initialLoading: loading && !snapshot,
    loading,
    error,
    invalidateAfterWrite,
    reload: refresh,
  }
}

export function usePublishPageResources(owner: object | null, enabled: {
  integrity: boolean
  plugin: boolean
  cvws: boolean
}) {
  const integrity = usePublishResource(owner, enabled.integrity, getPublishIntegrity, integritySnapshots)
  const plugin = usePublishResource(owner, enabled.plugin, getUploadContext, uploadContextSnapshots)
  const cvws = usePublishResource(owner, enabled.cvws, getCvwsContext, cvwsSnapshots)
  return { integrity, plugin, cvws }
}
