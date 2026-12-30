import type {
  FollowupDetail, FollowupGroup, FollowupPage, FollowupState, FollowupSummary, RetestEntry, RetestValues,
} from '../types/feedbackFollowup.ts'
import {
  appTarget, checkFollowup, checkFollowupSummary, checkRetest, observedState, retestPayload, retestStatus,
} from '../utils/feedbackFollowup.ts'
import { getJson, putJson } from './request.ts'

function endpoint(id: string) {
  return '/api/admin/feedback/' + encodeURIComponent(id) + '/followup'
}

export async function getFollowup(id: string, target: string | undefined, signal: AbortSignal) {
  const url = endpoint(id) + (target ? '?' + new URLSearchParams({ target }) : '')
  return checkFollowup(await getJson<FollowupDetail>(url, signal, { discardIfAborted: signal }), id, target)
}

export async function recordRetest(base: FollowupDetail, values: RetestValues) {
  const saved = await putJson<{ feedback_id: string; entry: RetestEntry }>(
    endpoint(base.feedback_id), retestPayload(base, values), AbortSignal.timeout(20000),
  )
  return checkRetest(base, values, saved)
}

export async function getFollowupSummary(signal: AbortSignal): Promise<FollowupSummary> {
  const data = await getJson<FollowupSummary>('/api/admin/feedback-followups?summary=1', signal, { discardIfAborted: signal })
  return checkFollowupSummary(data)
}

export async function getFollowups(
  target: string | undefined, group: FollowupGroup, state: FollowupState | undefined, page: number, signal: AbortSignal,
) {
  const limit = 20
  const offset = (page - 1) * limit
  const params = new URLSearchParams({ group, limit: String(limit), offset: String(offset) })
  if (target) params.set('target', target)
  if (state) params.set('state', state)
  const result = await getJson<FollowupPage>('/api/admin/feedback-followups?' + params, signal, { discardIfAborted: signal })
  if (!result || (target && result.target !== target) || result.group !== group || result.offset !== offset
    || (result.target !== null && !appTarget(result.target))
    || result.state !== (state ?? null) || !result.state_counts || !result.counts
    || Object.keys(result.state_counts).some((key) => !Object.hasOwn(observedState, key))
    || result.counts[group] !== result.total || !Number.isSafeInteger(result.total) || result.total < 0
    || !Array.isArray(result.versions) || !Array.isArray(result.items)
    || result.items.some((item) => !item?.feedback_id || item.target !== result.target
      || (state && item.observation?.state !== state)
      || !Object.hasOwn(observedState, item.observation?.state) || !Object.hasOwn(retestStatus, item.retest))) {
    throw new Error('无法确认回访清单的目标版本或筛选结果。')
  }
  return result
}
