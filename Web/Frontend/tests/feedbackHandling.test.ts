import assert from 'node:assert/strict'
import test from 'node:test'
import type { FeedbackHandling } from '../src/types/admin.ts'
import {
  checkHandlingRecord, handlingChanged, handlingCharacterCount, handlingValues, reviewHandling,
} from '../src/utils/feedbackHandling.ts'

const base: FeedbackHandling = Object.freeze({
  feedback_id: 'sample', revision: 1, history: [], actor_type: 'user', actor_id: 'qa', updated_at: null,
  conclusion: '连线松动', fixed_version: '', verification: '待复核',
})

test('independent edits retain both changes without sending server metadata in a draft', () => {
  const draft = { ...handlingValues(base), verification: '复测通过' }
  const latest = { ...base, revision: 2, fixed_version: '1.4.18.201' }
  const review = reviewHandling(base, draft, latest, {})
  assert.deepEqual(review.values, { conclusion: '连线松动', fixed_version: '1.4.18.201', verification: '复测通过' })
  assert.deepEqual(review.differences.map((field) => [field.name, field.choice]),
    [['fixed_version', 'latest'], ['verification', 'draft']])
  assert.equal(handlingChanged(draft, base), true)
  assert.equal(latest.verification, '待复核')
  assert.equal(draft.fixed_version, '')
})

test('overlapping edits need individual choices, including deliberate removal of a value', () => {
  const draft = { ...base, conclusion: '', verification: '我的结果' }
  const latest = { ...base, revision: 2, conclusion: '接头破损', verification: '现场结果' }
  assert.equal(reviewHandling(base, draft, latest, {}).values, undefined)
  assert.equal(reviewHandling(base, draft, latest, { conclusion: 'draft' }).values, undefined)
  assert.deepEqual(reviewHandling(base, draft, latest, { conclusion: 'draft', verification: 'latest' }).values,
    { conclusion: '', fixed_version: '', verification: '现场结果' })
  assert.equal(handlingChanged(latest, reviewHandling(base, draft, latest, {
    conclusion: 'latest', verification: 'latest',
  }).values!), false)
})

test('identical edits need no write and a later conflicting edit requires a fresh review', () => {
  const mine = { ...base, verification: '已复核' }
  const matching = { ...mine, revision: 2, actor_id: 'other' }
  const same = reviewHandling(base, mine, matching, {})
  assert.deepEqual(same.differences, [])
  assert.equal(handlingChanged(same.values!, matching), false)
  const next = { ...matching, revision: 3, verification: '待进一步测试' }
  const edited = { ...same.values!, verification: '仍可复现' }
  assert.equal(reviewHandling(matching, edited, next, {}).values, undefined)
})

test('a mismatched record or incomplete response cannot advance the draft revision', () => {
  assert.equal(checkHandlingRecord(base, base.feedback_id).revision, 1)
  assert.throws(() => checkHandlingRecord(base, 'another'))
  assert.throws(() => checkHandlingRecord({ ...base, revision: -1 }, base.feedback_id))
  assert.throws(() => checkHandlingRecord({ ...base, verification: undefined } as unknown as FeedbackHandling, base.feedback_id))
  for (const invalid of [null, { ...base, actor_id: {} }, { ...base, verification: [] }]) {
    const damaged = { ...base, history: [invalid] } as unknown as FeedbackHandling
    assert.throws(() => checkHandlingRecord(damaged, base.feedback_id))
  }
})

test('handling counts Unicode code points, including line breaks and surrounding spaces', () => {
  assert.equal(handlingCharacterCount('🙂'.repeat(100)), 100)
  assert.equal(handlingCharacterCount('𠀀\n'.repeat(2000)), 4000)
  assert.equal(handlingCharacterCount('𠀀\n'.repeat(2000) + ' '), 4001)
})
