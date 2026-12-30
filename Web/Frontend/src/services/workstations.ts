import type {
  AcceptanceBaseline, PreviewCatalog, PreviewResult, WorkstationDetail, WorkstationList, WorkstationProfile, WorkstationSaved,
} from '../types/workstations'
import { getJson, postJson, putJson } from './request'

const root = '/api/admin/workstations'

export function getStations(search: string, signal: AbortSignal) {
  return getJson<WorkstationList>(`${root}?${search}`, signal)
}

export function getStation(id: string, page: number, signal: AbortSignal) {
  return getJson<WorkstationDetail>(`${root}/${encodeURIComponent(id)}?page=${page}`, signal)
}

export function createStation(profile: Omit<WorkstationProfile, 'archived'>) {
  return postJson<WorkstationSaved>(root, profile)
}

export function updateStation(id: string, revision: number, profile: WorkstationProfile) {
  return putJson<WorkstationSaved>(`${root}/${encodeURIComponent(id)}`, { ...profile, revision })
}

export function recordAcceptance(id: string, revision: number, baseline: AcceptanceBaseline) {
  return postJson<WorkstationSaved>(`${root}/${encodeURIComponent(id)}/baselines`, { ...baseline, revision })
}

export function getPreviewCatalog(componentId: string, signal: AbortSignal, query = '') {
  const search = new URLSearchParams()
  if (componentId) search.set('componentId', componentId)
  if (query) search.set('query', query)
  return getJson<PreviewCatalog>(`${root}/catalog?${search}`, signal)
}

export function getReleaseImpact(search: string, signal: AbortSignal) {
  return getJson<PreviewResult>(`${root}/impact?${search}`, signal)
}
