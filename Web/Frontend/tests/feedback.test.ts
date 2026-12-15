import assert from 'node:assert/strict'
import test from 'node:test'
import {
  feedbackAgeInfo,
  feedbackBeijingTime,
  feedbackDateBounds,
  feedbackDateRangeUtc,
  feedbackStatusLabels,
  applyFeedbackStatusUpdate,
  feedbackFilterFromSearch,
  feedbackDetailPath,
  deviceFeedbackPath,
  feedbackUpdateFilterFromSearch,
  feedbackUpdateHistoryPath,
  feedbackDownloadCutoff,
} from '../src/utils/feedback.ts'
import {
  feedbackAttachmentUrl, getFeedbackDetail, getFeedbackInbox, getPersonalFeedbackDetail, getPersonalFeedbackInbox,
  getDeviceUpdateOverview, getLegacyFeedbackMachines,
} from '../src/services/admin.ts'
import type { FeedbackDetail } from '../src/types/admin.ts'
import { updateDeviceIdentity } from '../src/utils/updateDevices.ts'

test('device titles prefer the display name, then Windows machine name, then short ID', () => {
  const device = { deviceId: 'a'.repeat(64), machineName: 'DESKTOP-TEST001' }
  const plain = updateDeviceIdentity(device)
  assert.equal(plain.title, device.machineName)
  assert.equal(plain.secondaryMachine, undefined)
  assert.equal(plain.usesIdAsTitle, false)
  const named = updateDeviceIdentity({ ...device, feedbackSummary: { count: 0, machineDisplayName: '检测工位' } })
  assert.equal(named.title, '检测工位')
  assert.equal(named.secondaryMachine, device.machineName)
  assert.equal(updateDeviceIdentity({ ...device, feedbackSummary: { count: 1, machineDisplayName: ' ' } }).title, device.machineName)
  assert.equal(updateDeviceIdentity({ ...device, machineName: null }).title, 'aaaaaaaa…aaaaaa')
})

test('the device overview opts into feedback and legacy name groups have a separate paged query', async (t) => {
  const requests: URL[] = []
  t.mock.method(globalThis, 'fetch', async (url) => {
    requests.push(new URL(String(url), 'http://localhost'))
    return Response.json({ items: [], total: 0, page: 2, pageSize: 20 })
  })
  const query = { machine: '五号 & A', page: 2, pageSize: 20 }
  await getDeviceUpdateOverview(query, false)
  await getDeviceUpdateOverview(query, true)
  await getLegacyFeedbackMachines(query)
  assert.equal(requests[0].searchParams.has('includeFeedback'), false)
  assert.equal(requests[1].searchParams.get('includeFeedback'), 'true')
  assert.equal(requests[1].searchParams.has('view'), false)
  assert.equal(requests[2].pathname, '/api/admin/stats/update-devices')
  assert.deepEqual(Object.fromEntries(requests[2].searchParams), {
    machine: query.machine, page: '2', pageSize: '20', includeFeedback: 'true', view: 'legacy',
  })
})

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

test('personal feedback requests explicitly scope pages, detail and attachments without changing admin requests', async (t) => {
  const requests: URL[] = []
  t.mock.method(globalThis, 'fetch', async (url) => {
    const request = new URL(String(url), 'http://localhost')
    requests.push(request)
    const own = request.searchParams.get('scope') === 'own'
    return Response.json({ access: { scope: own ? 'own' : 'all', can_manage: !own } })
  })
  const page = await getPersonalFeedbackInbox({
    current: 3, pageSize: 10, machine: 'A & B', appVersion: '1.4', status: 'new', query: '图像',
    ...feedbackDateBounds('2026-01-01'),
  })
  assert.equal(page.access.scope, 'own')
  assert.equal(requests[0].pathname, '/api/feedback')
  assert.deepEqual(Object.fromEntries(requests[0].searchParams), {
    scope: 'own', machine: 'A & B', app_version: '1.4', status: 'new', query: '图像', limit: '10', offset: '20',
    created_from: '2025-12-31T16:00:00.000Z',
  })
  await getPersonalFeedbackDetail('abc & 3')
  assert.equal(requests[1].pathname, '/api/feedback/abc%20%26%203')
  assert.equal(requests[1].searchParams.get('scope'), 'own')
  assert.equal(requests[1].searchParams.get('include_hashes'), 'false')
  assert.equal(feedbackAttachmentUrl('abc & 3', 'A#1.zip', 'own'), '/api/feedback/abc%20%26%203/attachments/A%231.zip?scope=own')
  assert.equal(feedbackAttachmentUrl('abc', 'A#1.zip'), '/api/feedback/abc/attachments/A%231.zip')
  assert.equal((await getFeedbackInbox({})).access.scope, 'all')
  assert.equal((await getFeedbackDetail('abc')).access.can_manage, true)
  assert.ok(requests.slice(2).every((request) => !request.searchParams.has('scope')))
})

test('personal feedback rejects unscoped, full or writable results even with successful HTTP status', async (t) => {
  for (const access of [undefined, { scope: 'all', can_manage: false }, { scope: 'own', can_manage: true }]) {
    const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json({ access }))
    await assert.rejects(getPersonalFeedbackInbox({}), /当前账号/)
    await assert.rejects(getPersonalFeedbackDetail('test'), /当前账号/)
    fetch.mock.restore()
  }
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

test('feedback statuses use explicit localized labels', () => {
  assert.deepEqual(feedbackStatusLabels, { new: '待处理', in_progress: '处理中', resolved: '已解决' })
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
  assert.deepEqual(feedbackDateBounds(undefined, '2026-09-16'), {
    createdFrom: undefined, createdTo: '2026-09-16T16:00:00.000Z',
  })
})

test('feedback receive time is rendered explicitly in Beijing time', () => {
  assert.equal(feedbackBeijingTime('2026-09-15T16:01:02Z'), '2026-09-16 00:01:02 BJT')
  assert.equal(feedbackBeijingTime('unknown'), '-')
})
