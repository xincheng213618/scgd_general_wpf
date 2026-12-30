import { Alert, Button, Collapse, Drawer, Empty, Flex, List, Modal, Spin, Tag, Typography } from 'antd'
import { useRef, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getRestoreDrills, runRestoreDrill } from '../services/admin'
import type { DatabaseBackupInventory, DatabaseBackupItem, RestoreDrill } from '../types/admin'
import { summarizeRestoreDrill } from '../utils/dashboardOverview'
import { humanSize, shortDate } from '../utils/format'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'

const stages = {
  copy: '隔离复制', integrity: '数据完整性', schema: '版本与结构',
  privacy: '登录态清理', read_write: '读写验证', cleanup: '副本清理',
}
const outcomes = { passed: '通过', failed: '未通过', skipped: '跳过' }
const colors = { passed: 'green', failed: 'red', skipped: 'default' }

function DrillResult({ report }: { report: RestoreDrill }) {
  return (
    <Flex vertical gap={10} style={{ overflowWrap: 'anywhere' }}>
      <div><Tag color={colors[report.status]}>{outcomes[report.status]}</Tag><Typography.Text code>{report.backup_name}</Typography.Text></div>
      <Typography.Text type="secondary">
        {shortDate(report.checked_at)} · {report.actor_id} · {report.duration_ms} ms
      </Typography.Text>
      <List size="small" dataSource={report.checks} rowKey="stage" renderItem={check => (
        <List.Item style={{ paddingInline: 0 }}>
          <Flex vertical gap={3}>
            <div><Tag color={colors[check.status]}>{outcomes[check.status]}</Tag><b>{stages[check.stage]}</b></div>
            <span>{check.detail}</span>
          </Flex>
        </List.Item>
      )} />
      <Typography.Text type="secondary">仅覆盖此时的数据库副本。未演练反馈目录、制品、服务配置和独立的两步验证密钥。</Typography.Text>
    </Flex>
  )
}

function DrillHistory({ onClose }: { onClose: () => void }) {
  const resource = useAsyncResource(true, getRestoreDrills)
  const items = resource.data?.items
  return (
    <Drawer title="最近 20 次恢复演练" open width="min(580px, 100vw)" onClose={onClose}>
      <Flex vertical gap={16}>
        <ResourceRefresh {...resource} label="刷新演练历史" />
        <ResourceError {...resource} />
        {resource.initialLoading && <Spin />}
        {items && (items.length ? <Collapse key={items[0].id} accordion defaultActiveKey={String(items[0].id)}
          items={items.map(report => ({
            key: String(report.id),
            label: <Flex wrap gap={4} align="center">
              <Tag color={colors[report.status]}>{outcomes[report.status]}</Tag>
              {shortDate(report.checked_at)}
              <Typography.Text style={{ overflowWrap: 'anywhere' }}>{report.backup_name}</Typography.Text>
            </Flex>,
            children: <DrillResult report={report} />,
          }))} /> : <Empty description="尚无恢复演练记录" />)}
      </Flex>
    </Drawer>
  )
}

export function DatabaseRestoreDrills({ inventory, disabled, reload }: {
  inventory: DatabaseBackupInventory; disabled: boolean; reload: () => void
}) {
  const [selected, setSelected] = useState<DatabaseBackupItem>()
  const [historyOpen, setHistoryOpen] = useState(false)
  const [result, setResult] = useState<RestoreDrill>()
  const [error, setError] = useState('')
  const [running, setRunning] = useState(false)
  const locked = useRef(false)
  const summary = summarizeRestoreDrill(inventory)
  const latest = inventory.latest_drill
  const close = () => {
    if (!locked.current) { setSelected(undefined); setResult(undefined); setError('') }
  }
  const run = async () => {
    if (!selected || locked.current) return
    locked.current = true
    setRunning(true)
    try {
      setResult(await runRestoreDrill(selected))
    } catch (e) {
      setError(e instanceof Error ? e.message : '未能获取演练结果，请查看演练历史。')
    } finally {
      setRunning(false)
      locked.current = false
      reload()
    }
  }
  return (
    <Flex vertical gap={12} style={{ overflowWrap: 'anywhere' }}>
      {latest !== undefined && (
        <Flex vertical gap={5}>
          <Flex wrap gap={8} align="center" justify="space-between">
            <Flex wrap gap={6} align="center">
              <Typography.Text strong>数据库恢复演练</Typography.Text>
              <Tag color={{ ok: 'green', error: 'red', warning: 'gold', unknown: 'default' }[summary.level]}>{summary.label}</Tag>
              {latest && <Typography.Text type="secondary">{shortDate(latest.checked_at)}</Typography.Text>}
            </Flex>
            <Button size="small" onClick={() => setHistoryOpen(true)}>演练历史</Button>
          </Flex>
          <Typography.Text type="secondary">
            只在临时副本上验证数据库。反馈目录、制品、配置和独立密钥需另行备份与验证。
          </Typography.Text>
          {summary.level === 'error' && <Alert type="error" showIcon message={summary.detail} />}
        </Flex>
      )}
      {inventory.backups.length ? (
        <List dataSource={inventory.backups} rowKey="name" pagination={inventory.count > 10 ? { pageSize: 10, showSizeChanger: false } : false}
          renderItem={backup => (
            <List.Item>
              <Flex justify="space-between" align="center" wrap gap={8} style={{ width: '100%' }}>
                <Flex vertical>
                  <Typography.Text code>{backup.name}</Typography.Text>
                  <Typography.Text type="secondary">{shortDate(backup.created_at)} · {humanSize(backup.size_bytes)}</Typography.Text>
                  {backup.drill_blocked && <Typography.Text type="warning">{backup.drill_blocked}</Typography.Text>}
                </Flex>
                {backup.stamp && <Button size="small" aria-label={'恢复演练 ' + backup.name} disabled={disabled || running || !!backup.drill_blocked}
                  onClick={() => setSelected(backup)}>恢复演练</Button>}
              </Flex>
            </List.Item>
          )} />
      ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="尚无数据库备份。可检查自动备份任务或立即备份。" />}
      {selected && <Modal open title={result ? '恢复演练结果' : '数据库恢复演练'} onCancel={close}
        keyboard={!running} closable={!running} maskClosable={!running} confirmLoading={running}
        cancelButtonProps={{ disabled: running, style: result || error ? { display: 'none' } : undefined }}
        okText={result || error ? '关闭' : '开始演练'} onOk={result || error ? close : run}
        styles={{ body: { maxHeight: '68dvh', overflow: 'auto', overflowWrap: 'anywhere' } }}>
        {result ? <DrillResult report={result} /> : error ? <Alert type="error" showIcon message={error}
          description="请刷新备份清单和演练历史，确认上次执行结果后再重试。" /> : (
          <Flex vertical gap={10}>
            <Typography.Text code>{selected.name}</Typography.Text>
            <span>在数据盘创建 {humanSize(selected.size_bytes)} 的临时副本，检查完整性、升级兼容性和临时登录状态，确认读写后清理副本。</span>
            <Typography.Text strong>不会替换在线数据库或原始备份。结果和审计记录将保存在当前后台。</Typography.Text>
            {running && <Flex align="center" gap={8} role="status"><Spin size="small" />演练中，离开页面后可查看演练历史。</Flex>}
          </Flex>
        )}
      </Modal>}
      {historyOpen && <DrillHistory onClose={() => setHistoryOpen(false)} />}
    </Flex>
  )
}
