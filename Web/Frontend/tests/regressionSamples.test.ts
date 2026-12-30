import assert from 'node:assert/strict'
import test from 'node:test'
import { getSamples, type SampleItem } from '../src/services/regressionSamples.ts'
import { sampleChecklist } from '../src/utils/regressionSamples.ts'

test('the selected algorithm, tested version and feedback scope all survive a page change', async (t) => {
  const filter = { algorithm: 'ROI + 亮区', query: '%_&', archived: true, outcome: 'pending' as const, target: 'plugin 2.1' }
  const controller = new AbortController()
  t.mock.method(globalThis, 'fetch', async (url: string, request: RequestInit) => {
    const endpoint = new URL(url, 'http://localhost')
    assert.equal(endpoint.pathname, '/api/admin/regression-samples')
    assert.deepEqual(Object.fromEntries(endpoint.searchParams), {
      ...filter, archived: 'true', feedbackId: '站点 A', limit: '10', offset: '10',
    })
    assert.equal(request.signal, controller.signal)
    return Response.json({ items: [], total: 10 })
  })
  const result = await getSamples(filter, 2, '站点 A', controller.signal)
  assert.equal(result.total, 10)
})

test('a copied checklist distinguishes the fix, requested retest, and observed outcome without naming staff', () => {
  const sample: SampleItem = {
    id: 'local', revision: 3, definitionRevision: 1, archived: false, updatedAt: '2026-01-03', feedbackId: 'demo',
    algorithm: '发光区', sampleRef: 'WH-051', expected: '仅保留白场\n排除反光', fixedVersion: '1.2',
    testedVersion: null, testedAt: null, testedBy: null, outcome: 'pending', observed: null,
  }
  const list = sampleChecklist([sample, {
    ...sample, sampleRef: 'WH-052', testedVersion: '1.5', testedBy: 'internal-username', outcome: 'fail', observed: '误检',
  }], '1.5')
  assert.match(list, /实测版本 1\.5 · 本页 2 条/)
  assert.match(list, /WH-051 · 反馈 demo\n预期 · 仅保留白场\n排除反光\n修复版本 · 1\.2\n待验证/)
  assert.match(list, /未通过 · 1\.5 · 误检/)
  assert.doesNotMatch(list, /internal-username/)
})
