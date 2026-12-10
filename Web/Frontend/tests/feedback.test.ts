import assert from 'node:assert/strict'
import test from 'node:test'
import {
  feedbackAgeInfo,
  feedbackBeijingTime,
  feedbackDateRangeUtc,
  feedbackStatusAction,
  feedbackStatusLabels,
  nextFeedbackStatus,
  applyFeedbackStatusUpdate,
  feedbackFilterFromSearch,
  feedbackDetailPath,
  deviceFeedbackPath,
  feedbackUpdateFilterFromSearch,
  feedbackUpdateHistoryPath,
  feedbackDownloadCutoff,
} from '../src/utils/feedback.ts'
import type { FeedbackDetail } from '../src/types/admin.ts'

test('feedback links preserve selected filter and encode the stable record ID', () => {
  const path = feedbackDetailPath('/admin/feedback', '20260920_BJT_PC', '?status=resolved')
  const url = new URL(path, 'http://localhost')
  assert.equal(url.searchParams.get('id'), '20260920_BJT_PC')
  assert.equal(feedbackFilterFromSearch(url.search), 'resolved')
  assert.equal(feedbackFilterFromSearch('?status=unknown'), 'open')
  assert.equal(feedbackFilterFromSearch('?status=new'), 'new')
  assert.equal(feedbackFilterFromSearch('?status=all'), 'all')
  assert.equal(feedbackFilterFromSearch('?status=in_progress'), 'in_progress')
})

test('feedback associations keep exact device IDs distinct from legacy machine names', () => {
  const deviceId = 'e'.repeat(64)
  const exact = new URL(deviceFeedbackPath({ deviceId })!, 'http://localhost')
  assert.deepEqual(feedbackUpdateFilterFromSearch(exact.searchParams), { deviceId })
  assert.equal(feedbackFilterFromSearch(exact.search, true), 'all')
  assert.equal(feedbackFilterFromSearch('', true), 'all')
  assert.equal(feedbackFilterFromSearch('?status=open', true), 'open')
  assert.equal(feedbackFilterFromSearch(''), 'open')
  assert.equal(feedbackUpdateFilterFromSearch(new URLSearchParams({ device_id: deviceId.toUpperCase() })), undefined)
  assert.equal(deviceFeedbackPath({ legacyMachine: 'x'.repeat(256) }), undefined)

  const legacy = new URL(deviceFeedbackPath({ legacyMachine: '  PC+A & B  ' })!, 'http://localhost')
  assert.deepEqual(feedbackUpdateFilterFromSearch(legacy.searchParams), { legacyMachine: 'PC+A & B' })
  const overview = new URL(feedbackUpdateHistoryPath({ update_device_id: deviceId, machine_name: 'PC' })!, 'http://localhost')
  assert.equal(overview.pathname, `/admin/devices/${deviceId}`)
  assert.equal(overview.search, '')
  const candidates = new URL(feedbackUpdateHistoryPath({ machine_name: deviceId })!, 'http://localhost')
  assert.equal(candidates.pathname, '/admin/devices')
  assert.deepEqual(Object.fromEntries(candidates.searchParams), { machine: deviceId, machineMatch: 'exact' })
  assert.equal(feedbackUpdateHistoryPath({ machine_name: ' ' }), undefined)
  assert.equal(feedbackDetailPath('/admin/feedback', 'safe', exact.search), '/admin/feedback?status=all&id=safe')
})

test('download comparison prefers a zoned submission time, then a zoned receive time', () => {
  const created_at = '2026-12-10T03:00:00Z'
  const client_submitted_at = '2026-12-10T09:45:00.1234567+08:00'
  assert.equal(feedbackDownloadCutoff({ client_submitted_at, created_at }), client_submitted_at)
  assert.equal(feedbackDownloadCutoff({ client_submitted_at: '2026-12-10T09:45:00', created_at }), created_at)
  assert.equal(feedbackDownloadCutoff({ client_submitted_at: '2026-02-30T09:45:00Z', created_at }), created_at)
  assert.equal(feedbackDownloadCutoff({ client_submitted_at: null, created_at: 'invalid' }), undefined)
})

test('status updates preserve drawer permissions and attachments without accepting stale targets', () => {
  const detail = {
    feedback_id: 'first', status: 'new', updated_at: null,
    access: { scope: 'all', can_manage: true }, attachments: [{ name: 'large.zip' }],
  } as FeedbackDetail
  const updated = applyFeedbackStatusUpdate(detail, { feedback_id: 'first', status: 'in_progress', updated_at: '2026-09-20T00:00:00Z' })!
  assert.equal(updated.status, 'in_progress')
  assert.equal(updated.access.can_manage, true)
  assert.equal(updated.attachments, detail.attachments)
  const resolved = applyFeedbackStatusUpdate(updated, { feedback_id: 'first', status: 'resolved', updated_at: '2026-09-20T00:01:00Z' })!
  assert.equal(resolved.status, 'resolved')
  assert.equal(resolved.access, detail.access)
  assert.equal(applyFeedbackStatusUpdate(detail, { feedback_id: 'other', status: 'resolved', updated_at: null }), detail)
  assert.equal(applyFeedbackStatusUpdate(null, { feedback_id: 'first', status: 'resolved', updated_at: null }), null)
})

test('feedback lifecycle follows the operator workflow', () => {
  assert.equal(nextFeedbackStatus('new'), 'in_progress')
  assert.equal(nextFeedbackStatus('in_progress'), 'resolved')
  assert.equal(nextFeedbackStatus('resolved'), null)
})

test('feedback actions use explicit localized labels', () => {
  assert.equal(feedbackStatusLabels.new, '待处理')
  assert.equal(feedbackStatusAction('new'), '标记为处理中')
  assert.equal(feedbackStatusAction('in_progress'), '标记为已解决')
  assert.equal(feedbackStatusAction('resolved'), null)
})

test('feedback age highlights unresolved backlog without mislabeling resolved items', () => {
  const now = Date.parse('2026-08-13T12:00:00Z')
  assert.deepEqual(
    feedbackAgeInfo('new', '2026-08-13T09:00:00Z', now),
    { label: '等待 3 小时', color: 'blue' },
  )
  assert.deepEqual(
    feedbackAgeInfo('in_progress', '2026-08-13T09:00:00Z', now),
    { label: '提交 3 小时', color: 'blue' },
  )
  assert.deepEqual(
    feedbackAgeInfo('new', '2026-08-05T12:00:00Z', now),
    { label: '等待 8 天', color: 'orange' },
  )
  assert.deepEqual(
    feedbackAgeInfo('in_progress', '2026-08-05T12:00:00Z', now),
    { label: '提交 8 天', color: 'orange' },
  )
  assert.deepEqual(
    feedbackAgeInfo('resolved', '2026-01-01T00:00:00Z', now),
    { label: '已解决', color: 'green' },
  )
  assert.deepEqual(feedbackAgeInfo('new', 'unknown', now), { label: '等待时间未知' })
})

test('feedback date filters use Beijing calendar-day boundaries across UTC dates', () => {
  assert.deepEqual(feedbackDateRangeUtc(['2026-09-16', '2026-09-16']), {
    createdFrom: '2026-09-15T16:00:00.000Z',
    createdTo: '2026-09-16T16:00:00.000Z',
  })
  assert.deepEqual(feedbackDateRangeUtc(undefined), {})
})

test('feedback receive time is rendered explicitly in Beijing time', () => {
  assert.equal(feedbackBeijingTime('2026-09-15T16:01:02Z'), '2026-09-16 00:01:02 BJT')
  assert.equal(feedbackBeijingTime('unknown'), '-')
})
