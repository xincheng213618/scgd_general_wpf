import assert from 'node:assert/strict'
import test from 'node:test'
import { sessionAddressLabel, sessionClientLabel } from '../src/utils/accountSessions.ts'
import { resolveAccountSection, visibleAccountSections } from '../src/utils/accountNavigation.ts'

test('account navigation keeps sessions, feedback devices and personal feedback separate', () => {
  const user = { authenticated: true }
  assert.equal(resolveAccountSection(user, 'sessions', ''), 'sessions')
  assert.equal(resolveAccountSection(user, 'devices', ''), 'devices')
  assert.equal(resolveAccountSection(user, 'feedback', ''), 'profile')
  assert.equal(resolveAccountSection(user, 'unknown', ''), 'profile')
  assert.equal(resolveAccountSection(user, null, '#change-password'), 'password')
  assert.equal(resolveAccountSection(user, null, '#edit-profile'), 'profile')
  assert.ok(visibleAccountSections({ ...user, is_admin: true }).includes('feedback'))
})

test('configuration admins and temporary passwords only get supported sections', () => {
  const admin = { authenticated: true, is_config_admin: true, is_admin: true }
  const temporary = { authenticated: true, must_change_password: true }
  assert.deepEqual(visibleAccountSections(admin), ['profile', 'security', 'activity', 'permissions'])
  assert.equal(resolveAccountSection(admin, 'security', ''), 'security')
  assert.equal(resolveAccountSection({ authenticated: true }, 'security', ''), 'security')
  assert.equal(resolveAccountSection(temporary, 'security', ''), 'password')
  assert.equal(resolveAccountSection(admin, 'devices', ''), 'profile')
  assert.equal(resolveAccountSection(temporary, 'devices', ''), 'password')
  assert.equal(resolveAccountSection(temporary, 'sessions', ''), 'sessions')
  assert.equal(resolveAccountSection(temporary, null, '#edit-profile'), 'password')
  assert.ok(!visibleAccountSections(temporary).includes('feedback'))
})

test('session client labels recognize common browsers and platforms', () => {
  assert.equal(
    sessionClientLabel('Mozilla/5.0 (Windows NT 10.0) Chrome/140.0 Safari/537.36 Edg/140.0'),
    'Microsoft Edge · Windows',
  )
  assert.equal(
    sessionClientLabel('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0) AppleWebKit/605.1 Safari/604.1'),
    'Safari · iOS/iPadOS',
  )
})

test('session labels keep safe fallbacks for unavailable metadata', () => {
  assert.equal(sessionClientLabel('custom-agent'), '未知客户端')
  assert.equal(sessionAddressLabel(''), '未知地址')
  assert.equal(sessionAddressLabel('  10.0.0.8  '), '10.0.0.8')
})
