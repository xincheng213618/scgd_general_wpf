import { getJson, postJson, putJson } from './request.ts'

export type RunOutcome = 'pass' | 'fail' | 'blocked'
export type SampleState = RunOutcome | 'pending'

export interface SampleDefinition {
  algorithm: string
  sampleRef: string
  fixedVersion: string
  expected: string
}

export interface SampleHeader extends SampleDefinition {
  id: string
  revision: number
  definitionRevision: number
  feedbackId: string
  archived: boolean
  updatedAt: string
}

export interface SampleItem extends SampleHeader {
  outcome: SampleState
  testedVersion: string | null
  testedAt: string | null
  testedBy: string | null
  observed: string | null
}

export interface RegressionResult {
  testedVersion: string
  observed?: string
  outcome: RunOutcome
}

interface SampleEvent {
  revision: number
  definitionRevision: number
  definition: SampleDefinition
  actor: string
  recordedAt: string
  action: 'create' | 'edit' | 'archive' | 'restore' | 'result'
  outcome: RunOutcome | null
  testedVersion: string | null
  observed: string | null
}

export interface SampleFilter {
  algorithm?: string
  query?: string
  outcome?: SampleState
  target?: string
  archived?: boolean
}

interface SampleList {
  items: SampleItem[]
  total: number
  counts: Record<SampleState, number>
  algorithms: string[]
  moreAlgorithms: boolean
  canManage: boolean
}

interface SampleChange {
  id: string
  revision: number
  changed: boolean
}

const url = '/api/admin/regression-samples'
export const samplePageSize = 10

export function getSamples(filters: SampleFilter, page: number, feedbackId: string | undefined, signal: AbortSignal) {
  const params = new URLSearchParams({ limit: String(samplePageSize), offset: String((page - 1) * samplePageSize) })
  if (feedbackId) params.set('feedbackId', feedbackId)
  if (filters.archived) params.set('archived', 'true')
  if (filters.query) params.set('query', filters.query)
  if (filters.algorithm) params.set('algorithm', filters.algorithm)
  if (filters.outcome) params.set('outcome', filters.outcome)
  if (filters.target) params.set('target', filters.target)
  return getJson<SampleList>(`${url}?${params}`, signal)
}

export function getSampleHistory(id: string, page: number, signal: AbortSignal) {
  return getJson<{ sample: SampleHeader; items: SampleEvent[]; total: number }>(
    `${url}/${encodeURIComponent(id)}/history?limit=${samplePageSize}&offset=${(page - 1) * samplePageSize}`, signal)
}

export function addSample(feedbackId: string, definition: SampleDefinition) {
  return postJson<SampleChange>(url, { feedbackId, ...definition })
}

export function changeSample(sample: SampleHeader, change: SampleDefinition | { archived: boolean }) {
  return putJson<SampleChange>(`${url}/${encodeURIComponent(sample.id)}`, { revision: sample.revision, ...change })
}

export function recordResult(sample: SampleHeader, result: RegressionResult) {
  return postJson<SampleChange>(`${url}/${encodeURIComponent(sample.id)}/results`, { revision: sample.revision, ...result })
}
