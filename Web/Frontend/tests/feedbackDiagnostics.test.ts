import assert from 'node:assert/strict'
import test from 'node:test'
import {
  getFeedbackDiagnostics, type DiagnosticOptions, type DiagnosticReport, type TimingPeriod,
} from '../src/services/feedbackDiagnostics.ts'
import { conditionName, durationText, localWindows, timingAdvice, timingSummary } from '../src/utils/feedbackDiagnostics.ts'

const target = { feedbackId: 'A-123', filename: '诊断+现场 #1.zip' }
const baseline = { feedbackId: 'B-456', filename: '诊断 & 2.zip' }
const condition = '0123456789abcdef01234567'
const windows = {
  before_start: '2026-12-15T08:00:00', before_end: '2026-12-15T08:15:59',
  after_start: '2026-12-16T08:00:00', after_end: '2026-12-16T08:15:59',
}
const options: DiagnosticOptions = { page: 1, condition, windows, baseline }

function period(before: boolean): TimingPeriod {
  const metric = (value: number) => ({ count: 12, median_ms: value, p95_ms: null })
  return {
    start: before ? windows.before_start : windows.after_start, end: before ? windows.before_end : windows.after_end,
    count: 12,
    metrics: { capture: metric(100), calibration: metric(10), save: metric(before ? 12 : 300), total: metric(before ? 124 : 420) },
  }
}

function response(): DiagnosticReport {
  return {
    feedback_id: target.feedbackId, filename: target.filename, camera: { status: 'ok' },
    baseline: { feedback_id: baseline.feedbackId, filename: baseline.filename, camera: { status: 'ok' } },
    timing: {
      conditions: [{ key: condition, device: 'A01', template: 'White', exposure_ms: [1, 2], count: 12, baseline_count: 12 }],
      condition_count: 1, page: 1, page_size: 50, selected_key: condition, manual: true,
      before: period(true), after: period(false), reason: null,
    },
    databases: [], logs: [],
  }
}

test('comparison URLs round-trip literal ZIP names, selected condition and station wall time only', async (t) => {
  const body = response()
  t.mock.method(globalThis, 'fetch', async (path) => {
    const url = new URL(path, 'http://localhost')
    assert.equal(url.pathname, '/api/admin/feedback/A-123/diagnostics')
    assert.deepEqual(Object.fromEntries(url.searchParams), {
      filename: target.filename, page: '1', baseline_id: baseline.feedbackId, baseline_filename: baseline.filename,
      condition, ...windows,
    })
    return Response.json(body)
  })
  assert.deepEqual(await getFeedbackDiagnostics(target, options), body)
  assert.match(conditionName(body.timing.conditions[0]), /1 → 2 ms/)
})

test('mismatched references, conditions, windows and canceled responses never masquerade as the selected evidence', async (t) => {
  const body = response()
  for (const payload of [
    '<html/>', { ...body, baseline: null }, { ...body, feedback_id: 'wrong' },
    { ...body, timing: { ...body.timing, before: null } },
    { ...body, timing: { ...body.timing, selected_key: 'wrong' } },
    { ...body, timing: { ...body.timing, conditions: [] } },
    { ...body, databases: [null] },
    { ...body, camera: { status: 'ok', from: 0 } },
    { ...body, timing: { ...body.timing, after: body.timing.before } },
  ]) {
    const fetch = t.mock.method(globalThis, 'fetch', async () => Response.json(payload))
    await assert.rejects(getFeedbackDiagnostics(target, options), /无法核对/)
    fetch.mock.restore()
  }
  const controller = new AbortController()
  t.mock.method(globalThis, 'fetch', async () => {
    controller.abort()
    return Response.json(body)
  })
  await assert.rejects(getFeedbackDiagnostics(target, options, controller.signal), { name: 'AbortError' })
})

test('time selection preserves local seconds and rejects overlap and empty endpoints', () => {
  assert.deepEqual(localWindows({ ...windows, before_start: '2026-12-15T08:00' }), windows)
  assert.equal(localWindows({ ...windows, after_start: windows.before_end }), undefined)
  assert.equal(localWindows({ ...windows, before_end: '' }), undefined)
  assert.equal(localWindows({ ...windows, after_end: windows.before_end }), undefined)
})

test('hints keep missing timing distinct from zero and do not speculate on absent values or incompatible data', () => {
  const { timing } = response()
  assert.match(timingAdvice(timing, 'median_ms'), /保存增加最多（288 ms）/)
  assert.match(timingAdvice(timing, 'p95_ms'), /至少需要 20 条/)
  assert.match(timingAdvice({ ...timing, reason: 'condition_mismatch' }, 'median_ms'), /没有相同相机/)
  timing.before!.metrics.save.median_ms = null
  assert.match(timingAdvice(timing, 'median_ms'), /无法定位/)
  timing.before!.count = 0
  assert.match(timingAdvice(timing, 'median_ms'), /没有匹配记录/)
  assert.equal(durationText(null), '—')
  assert.equal(durationText(0), '0')
  assert.equal(durationText(-1.25, true), '−1.25')
})

test('timing handoff retains sample counts, source records and station times without leaking outer attachment names', () => {
  const report = response()
  report.timing.before!.metrics.capture.count = 11
  const summary = timingSummary(report, 'median_ms')
  assert.match(summary, /A B-456 .* 12 条 .* 2026-12-15T08:00:00/)
  assert.match(summary, /B A-123 .* 12 条 .* 2026-12-16T08:00:00/)
  assert.match(summary, /取图 100（缺 1）/)
  assert.match(summary, /保存增加最多（288 ms）/)
  assert.doesNotMatch(summary, /\.zip/)
  assert.match(timingSummary(report, 'p95_ms'), /P95（ms）/)
})
