import assert from 'node:assert/strict'
import test from 'node:test'
import type { FollowupDetail, RetestEntry } from '../src/types/feedbackFollowup.ts'
import { getFollowups, getFollowupSummary } from '../src/services/feedbackFollowup.ts'
import {
  appTarget, checkFollowup, checkFollowupSummary, checkRetest, closeFollowup, followupSearch, retestPayload,
} from '../src/utils/feedbackFollowup.ts'

const target = '1.4.18.204'
const other = '1.4.18.205'
const device = 'a'.repeat(64)
const date = '2026-02-09T06:00:00Z'
const record: FollowupDetail = {
  feedback_id: 'demo', device_id: device, created_at: date, fixed_version: target, target, revision: 0,
  handling_revision: 3, history: [], as_of: date, checks_retained_from: date, checks_enabled: true,
  observation: { state: 'running', checked_at: date, last_version: target }, retest: 'none',
}
const values = { result: 'passed' as const, note: ' 现场重测 ', tested_version: ' ' + target }
const entry: RetestEntry = {
  target, note: '现场重测', device_id: device, result: 'passed', tested_version: target, revision: 1,
  actor_type: 'user', actor_id: 'qa', recorded_at: date,
}

test('follow-up accepts only a complete unambiguous app target, never a version inside free text', () => {
  assert.equal(appTarget(' ' + target + '\n'), target)
  for (const value of [null, '', '1.0.0', '1.4.18.001', '1.4.18.2147483648', '插件 ' + target, 'v' + target, target + '-' + other]) {
    assert.equal(appTarget(value), undefined)
  }
})

test('release board preserves the inbox filters when changing version, page, and group or returning', () => {
  const filters = new URLSearchParams({ id: 'demo', machine: 'PC', status: 'new', app_version: '1.4.18.199' })
  const board = followupSearch(filters, target, 'attention', 3, 'older_again')
  assert.equal(board.get('followup'), '1')
  assert.equal(board.get('target'), target)
  assert.equal(board.get('followup_page'), '3')
  assert.equal(board.get('followup_group'), 'attention')
  assert.equal(board.get('followup_state'), 'older_again')
  assert.equal(board.has('id'), false)
  const changed = followupSearch(board, other)
  assert.equal(changed.has('followup_page'), false)
  assert.equal(changed.has('followup_group'), false)
  assert.equal(changed.has('followup_state'), false)
  assert.equal(changed.get('target'), other)
  assert.deepEqual(Object.fromEntries(closeFollowup(changed)), { machine: 'PC', status: 'new', app_version: '1.4.18.199' })
  assert.equal(filters.get('id'), 'demo')
})

test('the dashboard distinguishes a genuinely empty release from a malformed follow-up summary', () => {
  const summary = { target, ready: 2, older_again: 1 }
  assert.deepEqual(checkFollowupSummary(summary), summary)
  assert.equal(checkFollowupSummary({ target: null, ready: 0, older_again: 0 }).target, null)
  for (const override of [{ target: null }, { target: 'beta' }, { ready: -1 }, { older_again: 0.5 }]) {
    assert.throws(() => checkFollowupSummary({ ...summary, ...override }))
  }
})

test('dashboard requests only the summary and ignores late responses, list filters stay independent', async (t) => {
  const controller = new AbortController()
  const urls: URL[] = []
  let response: unknown = { target, ready: 2, older_again: 1 }
  t.mock.method(globalThis, 'fetch', async (url) => {
    urls.push(new URL(String(url), 'http://localhost'))
    return Response.json(response)
  })
  assert.equal((await getFollowupSummary(controller.signal)).older_again, 1)
  assert.equal(urls[0].pathname, '/api/admin/feedback-followups')
  assert.equal(urls[0].search, '?summary=1')
  const page = {
    target, state: 'older_again', state_counts: { older_again: 1 }, group: 'attention', counts: { attention: 1 },
    limit: 20, offset: 0, total: 1, versions: [{ target, count: 1 }],
    items: [{ ...record, observation: { state: 'older_again' } }],
  }
  response = page
  assert.equal((await getFollowups(target, 'attention', 'older_again', 1, controller.signal)).total, 1)
  assert.deepEqual(Object.fromEntries(urls[1].searchParams), {
    target, state: 'older_again', group: 'attention', limit: '20', offset: '0',
  })
  await assert.rejects(getFollowups(target, 'attention', 'running', 1, controller.signal))
  controller.abort()
  await assert.rejects(getFollowupSummary(controller.signal), { name: 'AbortError' })
})

test('a temporary target is explicit and a response for a different feedback, revision or target is rejected', () => {
  const temporary = { ...record, target: other }
  assert.equal(checkFollowup(temporary, 'demo', other).fixed_version, target)
  assert.throws(() => checkFollowup(temporary, 'demo'))
  assert.throws(() => checkFollowup(record, 'another'))
  assert.throws(() => checkFollowup({ ...record, revision: 1 }, 'demo'))
  assert.throws(() => checkFollowup({ ...record, revision: 1, history: [{ ...entry, result: 'auto' } as unknown as RetestEntry] }, 'demo'))
  assert.equal(checkFollowup(record, 'demo').retest, 'none')
})

test('manual results include both revisions and actual version without changing status or handling fields', () => {
  assert.deepEqual(retestPayload(record, { ...values, tested_version: other }), {
    target, device_id: device, handling_revision: 3, revision: 0, result: 'passed', note: '现场重测', tested_version: other,
  })
  assert.throws(() => retestPayload(record, { ...values, tested_version: '' }))
  assert.throws(() => retestPayload(record, { ...values, tested_version: '插件 ' + target }))
  assert.throws(() => retestPayload(record, { ...values, note: '🧪'.repeat(501) }))
  assert.equal(retestPayload(record, { result: 'inconclusive', tested_version: '', note: '🧪'.repeat(500) }).tested_version, '')
})

test('mismatched write receipts cannot silently dismiss a manual retest draft', () => {
  const saved = { feedback_id: 'demo', entry }
  assert.equal(checkRetest(record, values, saved).revision, 1)
  assert.throws(() => checkRetest(record, values, { ...saved, feedback_id: 'wrong' }))
  for (const change of [{ target: other }, { tested_version: other }, { device_id: null }, { revision: 2 }, { note: '' }]) {
    assert.throws(() => checkRetest(record, values, { ...saved, entry: { ...entry, ...change } }))
  }
})
