import assert from 'node:assert/strict'
import test from 'node:test'
import {
  auditActionMeta,
  auditActorLabel,
  auditDetailSummary,
  auditTargetLabel,
  parseAuditDetail,
} from '../src/utils/auditLog.ts'

test('audit metadata identifies unauthorized access and preserves unknown action codes', () => {
  assert.equal(auditActionMeta('auth_unauthorized').security, true)
  assert.equal(auditActionMeta('future_action').label, 'future_action')
})

test('audit actors and targets preserve unknown contract values', () => {
  assert.equal(auditActorLabel('future_actor'), 'future_actor')
  assert.equal(auditTargetLabel('future_target'), 'future_target')
})

test('field support audit labels keep the target, revision and verification type distinct', () => {
  assert.equal(auditActionMeta('feedback_retest').label, '登记反馈现场复测')
  assert.equal(auditActionMeta('regression_result').label, '记录回归结果')
  assert.equal(auditTargetLabel('regression_sample'), '回归样本')
  assert.equal(auditTargetLabel('workstation'), '工位档案')
  for (const action of ['create', 'edit', 'accept', 'archive', 'restore']) {
    assert.equal(auditActionMeta('workstation_' + action).category, '工位')
  }
  assert.equal(auditDetailSummary('retest revision: 3'), '复测修订号 3')
  assert.equal(auditDetailSummary('baseline=demo'), '对照反馈 demo')
  assert.equal(auditDetailSummary('status=passed; duration_ms=450'), '状态 通过 · 耗时（毫秒） 450')
})

test('audit details support JSON, key-value, and legacy sentences', () => {
  assert.deepEqual(parseAuditDetail('{"hostId":"host-1","deviceCount":2}'), [
    { key: 'hostId', label: '终端 ID', value: 'host-1' },
    { key: 'deviceCount', label: '设备数量', value: '2' },
  ])
  assert.equal(auditDetailSummary('indexed=12 deleted=3 errors=0'), '已索引 12 · 已删除 3 · 错误 0')
  assert.equal(auditDetailSummary('Deleted 4 expired entries'), '已删除 4 条过期缓存')
  assert.equal(auditDetailSummary('Manual run: success'), '手工运行结果：成功')
  assert.equal(auditDetailSummary('Path: /api/admin/users'), '请求路径：/api/admin/users')
  assert.equal(auditDetailSummary('status: open -> resolved'), '状态：open → resolved')
  assert.equal(auditDetailSummary('Invalid credentials'), '凭据校验未通过')
  assert.equal(
    auditDetailSummary('failed_count=5 retry_after=900'),
    '失败次数 5 · 等待秒数 900',
  )
  assert.equal(
    auditDetailSummary('username=worker;cleared_sources=5'),
    '用户名 worker · 已清除来源 5',
  )
  assert.equal(
    auditDetailSummary('username=worker;sessions_revoked=2'),
    '用户名 worker · 已注销会话 2',
  )
  assert.equal(
    auditDetailSummary('username=worker;must_change_password=true'),
    '用户名 worker · 登录后须改密 是',
  )
  assert.equal(
    auditDetailSummary('username=worker;request_count=2;recovery_requests_resolved=1'),
    '用户名 worker · 申请次数 2 · 已处理找回申请 1',
  )
  assert.equal(
    auditDetailSummary('added_permissions=jobs:read;removed_permissions=cache:read;affected_active_members=3;revision=abc'),
    '新增权限 jobs:read · 移除权限 cache:read · 影响启用账号 3',
  )
  assert.equal(
    auditDetailSummary('ip_address=198.51.100.90;cleared=true;pending_count=0'),
    '来源地址 198.51.100.90 · 已清除 是 · 处理中请求 0',
  )
  assert.equal(auditDetailSummary('role=admin source=config'), '角色 管理员 · 来源 服务配置')
})
