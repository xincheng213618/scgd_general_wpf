import assert from 'node:assert/strict'
import test from 'node:test'
import type { DeploymentHistoryEntry } from '../src/types/admin.ts'
import {
  deploymentCheckDisplay,
  deploymentNotice,
  deploymentRecoveryDisplay,
  deploymentStatusDisplay,
} from '../src/utils/deploymentHistory.ts'

function entry(values: Partial<DeploymentHistoryEntry>): DeploymentHistoryEntry {
  return { sequence: 1, status: 'success', recovery: [], ...values }
}

test('deployment labels preserve unknown status and recovery codes', () => {
  assert.equal(deploymentStatusDisplay('future_status').text, 'future_status')
  assert.equal(deploymentRecoveryDisplay('future_recovery'), 'future_recovery')
})

test('deployment notice distinguishes verified, incomplete, and failed runs', () => {
  assert.equal(deploymentNotice(entry({ ready: true, health: 'ok' })).tone, 'success')
  assert.equal(deploymentNotice(entry({ ready: null, health: 'ok' })).tone, 'warning')
  assert.equal(deploymentNotice(entry({ status: 'failed', failure_reason: 'tests' })).tone, 'error')
  assert.match(deploymentNotice(entry({ status: 'failed', recovery: ['removed_staged_frontend'] })).description, /1 项恢复动作/)
})

test('deployment check display does not treat missing evidence as success', () => {
  assert.deepEqual(deploymentCheckDisplay('passed', ['passed']), { color: 'green', text: '通过' })
  assert.equal(deploymentCheckDisplay(undefined, ['passed']).text, '未记录')
  assert.equal(deploymentCheckDisplay(false, [true]).color, 'red')
  assert.equal(deploymentCheckDisplay('skipped', ['passed']).color, 'gold')
})
