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
  feedbackFiltersFromSearch,
  applyFeedbackFilters,
  statusForFeedbackFocus,
  feedbackSummaryText,
} from '../src/utils/feedback.ts'
import {
  feedbackAttachmentUrl, getFeedbackDetail, getFeedbackInbox, getPersonalFeedbackDetail, getPersonalFeedbackInbox,
  getDeviceUpdateOverview, getDeviceUpdateTimeline, getDeviceUpdateRequests, getDeviceVersionRecords,
  getDeviceUpdateHistory, getGroupedDeviceFeedback, getLegacyFeedbackMachines, getFeedbackSelection,
} from '../src/services/admin.ts'
import type { FeedbackDetail } from '../src/types/admin.ts'
import { writeClipboard } from '../src/utils/clipboard.ts'
import { deviceAppVersion, pendingHistoryPath, updateDeviceIdentity } from '../src/utils/updateDevices.ts'

test('copying feedback preserves plain text and reports a failed clipboard write', async (t) => {
  let clipboard = '上次复制的编号'
  let permitted = true
  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    value: { writeText: async (value: string) => {
      if (!permitted) throw new Error('access denied')
      clipboard = value
    } },
  })
  t.after(() => { Reflect.deleteProperty(navigator, 'clipboard') })
  const fullText = '采集超时\n  <第二次>\t📷\n' + '原始描述'.repeat(900)
  await writeClipboard(fullText)
  assert.equal(clipboard, fullText)
  permitted = false
  await assert.rejects(writeClipboard('另一个编号'), /access denied/)
  assert.equal(clipboard, fullText)
})

test('HTTP copy cleans up the temporary selection on success and failure', async (t) => {
  class Control {
    focused = false
    focus() { this.focused = true }
  }
  const trigger = new Control()
  let selection = ''
  let attached = false
  let copied = false
  const page = {
    activeElement: trigger,
    createElement: () => ({ value: '', style: {}, select() { selection = this.value }, remove() { attached = false } }),
    body: { appendChild() { attached = true } },
    execCommand: (command: string) => command === 'copy' && attached && copied,
  }
  Object.defineProperty(globalThis, 'HTMLElement', { configurable: true, value: Control })
  Object.defineProperty(globalThis, 'document', { configurable: true, value: page })
  t.after(() => {
    Reflect.deleteProperty(globalThis, 'document')
    Reflect.deleteProperty(globalThis, 'HTMLElement')
  })
  await assert.rejects(writeClipboard('编号 1'))
  assert.equal(attached, false)
  assert.ok(trigger.focused)
  copied = true
  await writeClipboard('编号 2')
  assert.equal(selection, '编号 2')
  assert.equal(attached, false)
})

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

test('the device shows a single version from the latest report, including a lower installed version', () => {
  const reported = { lastReportedAppVersion: '1.4.18.186' }
  assert.equal(deviceAppVersion(reported), '1.4.18.186')
  assert.equal(deviceAppVersion({ ...reported, installedAppVersionAfterReport: '1.4.18.187' }), '1.4.18.187')
  assert.equal(deviceAppVersion({ ...reported, installedAppVersionAfterReport: '1.4.18.125' }), '1.4.18.125')
  assert.equal(deviceAppVersion({ lastReportedAppVersion: null }), null)
})

test('the pending legacy list matches the full machine/IP overview before paging', async (t) => {
  const requests: URL[] = []
  t.mock.method(globalThis, 'fetch', async (url) => {
    requests.push(new URL(String(url), 'http://localhost'))
    return Response.json({ items: [], total: 0, page: 2, pageSize: 20 })
  })
  const query = { machine: '五号 & A', page: 2, pageSize: 20 }
  await getDeviceUpdateOverview({ ...query, includeUpdateSource: true }, false)
  await getDeviceUpdateOverview({ ...query, includeUpdateSource: true, groupBy: 'machineIp' }, true)
  await getLegacyFeedbackMachines(query)
  assert.equal(requests[0].searchParams.has('includeFeedback'), false)
  assert.equal(requests[0].searchParams.has('groupBy'), false)
  assert.equal(requests[1].searchParams.get('groupBy'), 'machineIp')
  assert.equal(requests[1].searchParams.get('includeUpdateSource'), 'true')
  assert.equal(requests[1].searchParams.get('includeFeedback'), 'true')
  assert.equal(requests[1].searchParams.has('view'), false)
  assert.equal(requests[2].pathname, '/api/admin/stats/update-devices')
  assert.deepEqual(Object.fromEntries(requests[2].searchParams), {
    machine: query.machine, page: '2', pageSize: '20', includeFeedback: 'true', view: 'legacy', groupBy: 'machineIp',
  })
})

test('ambiguous names return to pending history without using a device ID', () => {
  const machineName = 'PC-1 & A'
  const target = new URL(pendingHistoryPath({ machineName, legacyCandidateCount: 2 })!, 'http://localhost')
  assert.equal(target.pathname, '/admin/devices')
  assert.deepEqual(Object.fromEntries(target.searchParams), { view: 'legacy', machine: machineName })
  assert.equal(pendingHistoryPath({ machineName }), undefined)
  assert.equal(pendingHistoryPath({ machineName, legacyCandidateCount: 1 }), undefined)
})

test('merged device links use a single representative ID on every detail tab', async (t) => {
  const requests: URL[] = []
  t.mock.method(globalThis, 'fetch', async (url) => {
    requests.push(new URL(String(url), 'http://localhost'))
    return Response.json({ items: [], total: 0, page: 1, pageSize: 20 })
  })
  const query = { machine: 'a'.repeat(64), page: 1, pageSize: 20, groupBy: 'machineIp' as const }
  for (const load of [getDeviceUpdateTimeline, getDeviceUpdateRequests, getDeviceVersionRecords, getDeviceUpdateHistory, getGroupedDeviceFeedback]) {
    await load(query)
  }
  for (const url of requests) {
    assert.equal(url.searchParams.get('machine'), query.machine)
    assert.equal(url.searchParams.get('groupBy'), 'machineIp')
  }
  assert.equal(requests[4].searchParams.get('includeFeedback'), 'true')
  assert.equal(requests[4].searchParams.get('view'), 'feedback')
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

test('feedback detail links share only the destination, valid inbox status and stable ID', () => {
  const search = '?view=inbox&status=in_progress&query=internal&machine=LAB&device_id=serial&app_version=private&id=old'
  assert.equal(feedbackDetailPath('/feedback', 'new', search), '/feedback?view=inbox&status=in_progress&id=new')
  assert.equal(feedbackDetailPath('/admin/feedback', 'new', search), '/admin/feedback?status=in_progress&id=new')
  assert.equal(feedbackDetailPath('/feedback', 'new', '?view=secret&status=internal'), '/feedback?id=new')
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

test('feedback age distinguishes waiting, in-progress and resolved items', () => {
  const now = Date.parse('2026-08-13T12:00:00Z')
  const recent = feedbackAgeInfo('new', '2026-08-13T09:00:00Z', now)
  const backlog = feedbackAgeInfo('new', '2026-08-05T12:00:00Z', now)
  const resolved = feedbackAgeInfo('resolved', '2026-01-01T00:00:00Z', now)
  assert.equal(recent.label, '等待 3 小时')
  assert.equal(feedbackAgeInfo('in_progress', '2026-08-13T09:00:00Z', now).label, '提交 3 小时')
  assert.equal(backlog.label, '等待 8 天')
  assert.equal(feedbackAgeInfo('in_progress', '2026-08-05T12:00:00Z', now).label, '提交 8 天')
  assert.equal(resolved.label, '已解决')
  assert.notEqual(backlog.color, recent.color)
  assert.notEqual(backlog.color, resolved.color)
  assert.equal(feedbackAgeInfo('new', 'unknown', now).label, '等待时间未知')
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

test('queue links preserve the device, exact filters and real Beijing dates across edits', () => {
  const deviceId = 'e'.repeat(64)
  const original = new URLSearchParams({ status: 'in_progress', device_id: deviceId })
  const filters = {
    machine: '检测台 A+B', exactMachine: true, appVersion: '1.4.19+local', exactVersion: true,
    start: '2024-02-29', end: '2024-03-01', sort: 'largest', focus: 'only_files',
  } as const
  const search = applyFeedbackFilters(original, filters)
  assert.deepEqual(feedbackFiltersFromSearch(new URLSearchParams(String(search)), true), filters)
  assert.deepEqual(Object.fromEntries(applyFeedbackFilters(search, {})), Object.fromEntries(original))
  assert.equal(feedbackFiltersFromSearch(search, false).focus, undefined)
  assert.equal(feedbackFiltersFromSearch(search, false).exactMachine, false)
  const unknown = feedbackFiltersFromSearch(new URLSearchParams('focus=constructor&sort=bad&start=2026-02-29'), true)
  assert.equal(unknown.focus, undefined)
  assert.equal(unknown.sort, undefined)
  assert.equal(unknown.start, undefined)
  assert.equal(feedbackDateBounds('2026-02-29').createdFrom, undefined)
  assert.equal(statusForFeedbackFocus('new', 'unverified'), 'resolved')
  assert.equal(statusForFeedbackFocus('resolved', 'week_open'), 'open')
  assert.equal(statusForFeedbackFocus('in_progress', 'week_open'), 'in_progress')
  assert.equal(statusForFeedbackFocus('all', 'unverified'), 'all')
})

test('queue selection keeps every active filter and never expands one status to all unresolved records', async (t) => {
  const requests: URL[] = []
  t.mock.method(globalThis, 'fetch', async (url) => {
    requests.push(new URL(String(url), 'http://localhost'))
    return Response.json({ access: { scope: 'all', can_manage: true }, focus_counts: {}, breakdown: {}, feedback_ids: [], total: 0 })
  })
  const filter = {
    queue: true, status: 'new', current: 2, pageSize: 10, query: '同一 & 处理人', deviceId: 'a'.repeat(64),
    focus: 'has_files', machine: 'PC+1', exactMachine: true, appVersion: '1.2', exactVersion: true,
    sort: 'oldest', ...feedbackDateBounds('2026-12-23', '2026-12-23'),
  } as const
  await getFeedbackInbox(filter)
  await getFeedbackSelection(filter)
  await getFeedbackSelection({ ...filter, status: 'in_progress' })
  await getFeedbackSelection({ ...filter, status: 'all' })
  assert.deepEqual(await getFeedbackSelection({ ...filter, status: 'resolved' }), { feedback_ids: [], total: 0 })
  assert.equal(requests.length, 4)
  assert.ok(requests.every((request) => request.pathname === '/api/admin/feedback-queue'))
  const common = {
    query: filter.query, device_id: filter.deviceId, focus: 'has_files', sort: 'oldest', machine: 'PC+1',
    exact_machine: 'true', app_version: '1.2', exact_version: 'true',
    created_from: '2026-12-22T16:00:00.000Z', created_to: '2026-12-23T16:00:00.000Z',
  }
  assert.deepEqual(Object.fromEntries(requests[0].searchParams), { ...common, status: 'new', limit: '10', offset: '10' })
  for (const [index, status] of ['new', 'in_progress', 'open'].entries()) {
    assert.deepEqual(Object.fromEntries(requests[index + 1].searchParams), { ...common, status, view: 'selection' })
  }
})

test('privileged queue never falls back to a page with unknown or personal search scope', async (t) => {
  for (const payload of [{ access: { scope: 'all' } }, { access: { scope: 'own' }, focus_counts: {}, breakdown: {} }]) {
    const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json(payload))
    await assert.rejects(getFeedbackInbox({ queue: true, query: '结论' }), /筛选结果/)
    fetch.mock.restore()
  }
})

test('copying a triage summary includes the issue, never private handling or account fields', () => {
  const detail = {
    feedback_id: 'feedback-1234', message: '启动超时', created_at: '2026-12-23T00:00:00Z', status: 'in_progress',
    machine_name: 'LINE-A', app_version: '1.2.3', attachment_count: 2, owner_username: 'private-user', user_name: 'private-user',
    client_ip: 'private-ip', update_device_id: 'private-id', handling: { conclusion: 'private-conclusion' },
  } as unknown as FeedbackDetail
  const text = feedbackSummaryText(detail)
  for (const word of ['feedback-1234', '启动超时', '08:00:00 BJT', '处理中', 'LINE-A', '1.2.3', '2 个']) {
    assert.ok(text.includes(word))
  }
  assert.ok(!text.includes('private'))
})
