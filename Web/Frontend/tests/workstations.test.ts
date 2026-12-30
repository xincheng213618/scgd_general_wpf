import assert from 'node:assert/strict'
import test from 'node:test'
import type { AcceptanceBaseline, ComponentPreview } from '../src/types/workstations.ts'
import {
  baselineFields, batchWarning, decisionSummary, impactSearch, packageWarning, previewSummary, recordedWarning,
  deviceStationLink, historicalReport, stationFields, stationImpactLink, stationLink,
} from '../src/utils/workstations.ts'

test('feedback links only the original device and old observations remain historical', () => {
  const deviceId = 'e'.repeat(64)
  assert.equal(deviceStationLink(deviceId), '/admin/devices?view=workstations&deviceId=' + deviceId)
  assert.equal(historicalReport('before_binding'), '绑定前的设备记录')
  assert.equal(historicalReport('before_baseline'), '验收登记前的记录')
  assert.equal(historicalReport(null), '时间待核对')
  assert.equal(historicalReport('after'), '')
})

test('profile and baseline drafts exclude server fields and keep the previous acceptance immutable', () => {
  const profile = {
    customer: '甲', project: '检测', name: 'A01', deviceId: null, notes: '工位', archived: false,
    history: [], reportedVersion: '2.0', revision: 4, actor: 'operator',
  }
  assert.deepEqual(stationFields(profile), {
    customer: '甲', project: '检测', name: 'A01', deviceId: null, notes: '工位',
  })
  const last: AcceptanceBaseline & { actor: string; revision: number } = {
    acceptedOn: '2001-01-01', actor: 'other', revision: 2, appVersion: '1.0', notes: '上次验收',
    components: [{ kind: 'project', id: 'Bundle', version: '1.3' }], templates: ['White'],
  }
  const draft = baselineFields(last)
  assert.match(draft.acceptedOn, /^\d{4}-\d\d-\d\d$/)
  assert.deepEqual(draft, {
    acceptedOn: draft.acceptedOn, appVersion: '1.0', components: last.components, templates: last.templates, notes: '',
  })
  draft.components[0].version = '1.4'
  draft.templates.push('Red')
  assert.equal(last.components[0].version, '1.3')
  assert.deepEqual(last.templates, ['White'])
})

test('an archived package preview cannot override its published requirement with leftover planned values', () => {
  const selection = {
    customer: ' A & B ', project: ' 光学 ', componentId: ' Plugin ', targetVersion: '1.0.7', minimumHost: '1.4.0',
    currentVersion: ' ', query: ' A#1 ', hostVersion: '1.4.1',
  }
  const actual = Object.fromEntries(new URLSearchParams(impactSearch(selection, 3)))
  assert.deepEqual(actual, {
    customer: 'A & B', project: '光学', componentId: 'Plugin', targetVersion: '1.0.7', query: 'A#1',
    hostVersion: '1.4.1', page: '3',
  })
  assert.doesNotMatch(previewSummary(selection), /拟发布/)
  const proposed = { ...selection, planned: true }
  const search = new URLSearchParams(impactSearch(proposed, 1))
  assert.equal(search.get('planned'), 'true')
  assert.equal(search.get('minimumHost'), '1.4.0')
  assert.match(previewSummary(proposed), /Plugin 1.0.7（拟发布，主程序 ≥ 1.4.0）/)
  assert.match(previewSummary({}), /各工位验收版本/)
})

test('impact wording separates missing evidence, blocked hosts and pending package verification', () => {
  const sample: ComponentPreview = {
    id: 'Bundle', version: '1.3', kind: 'plugin', recordedMinimum: '1.4.1',
    recordedStatus: 'blocked', status: 'upgrade', alternative: null,
    candidate: { version: '1.4', requiresVersion: '', source: 'archive', hashPending: true },
  }
  assert.match(recordedWarning(sample), /保留验收包也需要主程序 ≥ 1.4.1/)
  assert.match(decisionSummary(sample), /包校验信息待补/)
  assert.match(decisionSummary({ ...sample, status: 'blocked' }), /版本过低/)
  assert.match(decisionSummary({ ...sample, candidate: null, status: 'missing' }), /未找到候选包/)
  assert.match(recordedWarning({ ...sample, recordedStatus: 'missing' }), /兼容性未知/)
  assert.equal(recordedWarning({ ...sample, recordedStatus: 'compatible' }), '')
})

test('archive detail and release preview deep links preserve their intended scope', () => {
  assert.equal(stationLink('abc'), '/admin/devices?view=workstations&id=abc')
  assert.equal(stationImpactLink('abc'), '/admin/devices?view=impact&id=abc')
  assert.equal(stationImpactLink('a&view=legacy'), '/admin/devices?view=impact&id=a%26view%3Dlegacy')
})

test('a package conflict, incomplete copy check or invalid download path is not labelled as an upgrade', () => {
  const source = { version: '2.0', source: 'archive' as const, requiresVersion: '1.5', hashPending: false }
  for (const [problem, description] of [
    ['unavailable', /文件名/], ['copyConflict', /不一致/], ['copiesPending', /校验信息不全/],
  ] as const) {
    const item: ComponentPreview = {
      version: '1.0', id: 'Demo', status: problem, recordedStatus: problem, recordedMinimum: null,
      candidate: { ...source, problem }, alternative: null,
    }
    assert.match(packageWarning(item), description)
    assert.doesNotMatch(decisionSummary(item), /满足升级要求/)
    assert.match(recordedWarning(item), /待确认/)
  }
})

test('a newer archive can be compared without claiming the desktop batch lookup will initiate an update', () => {
  const sample: ComponentPreview = {
    version: '1.2', id: 'Demo', status: 'manualOnly', recordedStatus: 'compatible', recordedMinimum: null,
    candidate: { version: '2.0', source: 'archive', requiresVersion: '1.5', hashPending: false }, alternative: null,
    batchBlock: { reason: 'notNewer', latestVersion: '1.1' },
  }
  assert.match(decisionSummary(sample), /仅供比对/)
  assert.match(batchWarning(sample), /1\.1.*1\.2.*不会触发/)
  assert.match(batchWarning({ ...sample, batchBlock: { reason: 'invalidPointer', latestVersion: '' } }), /指针缺失/)
  assert.match(batchWarning({ ...sample, batchBlock: { reason: 'idCase', requestedId: 'demo' } }), /demo.*大小写/)
  assert.equal(batchWarning({ ...sample, status: 'upgrade', batchBlock: undefined }), '')
})
