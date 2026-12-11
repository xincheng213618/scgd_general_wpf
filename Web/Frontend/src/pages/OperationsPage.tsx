import {
  DesktopOutlined,
  InfoCircleOutlined,
  KeyOutlined,
  MessageOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
} from '@ant-design/icons'
import type { ColumnsType } from 'antd/es/table'
import {
  Button,
  Card,
  Col,
  Descriptions,
  Flex,
  Input,
  Row,
  Space,
  Statistic,
  Table,
  Tag,
  Tooltip,
  Typography,
} from 'antd'
import { useCallback, useEffect } from 'react'
import { useSearchParams } from 'react-router-dom'
import { AdminLinkButton } from '../components/AdminLinkButton'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getOperationsOverview } from '../services/admin'
import type {
  OperationsHost,
  OperationsRelayDevice,
  OperationsSupportSession,
  OperationsTask,
} from '../types/admin'
import { shortDate } from '../utils/format'
import {
  formatOperationsUptime,
  operationsCapabilityLabel,
  operationsHostStatus,
  operationsScopeLabel,
  operationsSupportStatus,
  operationsTaskSource,
  operationsTaskStatus,
} from '../utils/operations'

const POLL_INTERVAL_MS = 20_000

function hostDetails(host: OperationsHost) {
  const snapshot = host.snapshot
  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      <Descriptions size="small" column={{ xs: 1, md: 2, xl: 4 }}>
        <Descriptions.Item label="应用状态">
          <Tag color={snapshot.isRunning ? 'green' : 'default'}>
            {snapshot.isRunning ? '运行中' : '未运行'}
          </Tag>
        </Descriptions.Item>
        <Descriptions.Item label="连续运行">
          {formatOperationsUptime(snapshot.uptimeSeconds)}
        </Descriptions.Item>
        <Descriptions.Item label="工作集">
          {snapshot.process.memoryMb > 0 ? `${snapshot.process.memoryMb.toFixed(1)} MB` : '-'}
        </Descriptions.Item>
        <Descriptions.Item label="主窗口">
          {snapshot.mainWindow.exists
            ? `${snapshot.mainWindow.state} · ${snapshot.mainWindow.isVisible ? '可见' : '隐藏'}`
            : '未检测到'}
        </Descriptions.Item>
        <Descriptions.Item label="安全运维通道">
          <Tag color={snapshot.secureOperations.isRunning ? 'green' : 'default'}>
            {snapshot.secureOperations.isRunning ? '运行中' : '未运行'}
          </Tag>
        </Descriptions.Item>
        <Descriptions.Item label="签名 Relay 身份">
          <Tag color={host.signedRelayReady ? 'blue' : 'default'}>
            {host.signedRelayReady ? '已建立' : '未建立'}
          </Tag>
        </Descriptions.Item>
        <Descriptions.Item label="已配对设备">
          {snapshot.secureOperations.pairedDeviceCount}
        </Descriptions.Item>
        <Descriptions.Item label="Relay 配置">
          {snapshot.secureOperations.relayConfigured ? '已配置' : '未配置'}
        </Descriptions.Item>
        <Descriptions.Item label="快照时间">
          {shortDate(snapshot.capturedAt)}
        </Descriptions.Item>
      </Descriptions>
      <Space wrap size={[4, 4]}>
        <Typography.Text type="secondary">能力目录：</Typography.Text>
        {host.capabilities.map((capability) => (
          <Tag key={capability}>{operationsCapabilityLabel(capability)}</Tag>
        ))}
        {host.capabilities.length === 0 && <Tag>未上报</Tag>}
      </Space>
    </Space>
  )
}

const hostColumns: ColumnsType<OperationsHost> = [
  {
    title: '终端',
    key: 'host',
    render: (_, host) => (
      <Space direction="vertical" size={0}>
        <Typography.Text strong>{host.displayName}</Typography.Text>
        <Typography.Text type="secondary" copyable={{ text: host.hostId }}>
          {host.hostId}
        </Typography.Text>
      </Space>
    ),
  },
  {
    title: '连接',
    key: 'status',
    width: 110,
    render: (_, host) => {
      const status = operationsHostStatus(host.online, host.reportedStatus)
      return <Tag color={status.color}>{status.label}</Tag>
    },
  },
  { title: '版本', dataIndex: 'appVersion', width: 120, render: (value) => value || '-' },
  {
    title: '安全通道',
    key: 'secure',
    width: 120,
    render: (_, host) => (
      <Tag color={host.snapshot.secureOperations.isRunning ? 'green' : 'default'}>
        {host.snapshot.secureOperations.isRunning ? '运行中' : '未运行'}
      </Tag>
    ),
  },
  { title: '能力', key: 'capabilities', width: 90, align: 'right', render: (_, host) => host.capabilities.length },
  { title: '最后心跳', dataIndex: 'lastSeenAt', width: 170, render: (value) => shortDate(value) },
  { title: '详情', key: 'detail', width: 100, render: (_, host) => <AdminLinkButton type="link" to={`/admin/operations/hosts?host=${encodeURIComponent(host.hostId)}`}>查看终端</AdminLinkButton> },
]

const taskColumns: ColumnsType<OperationsTask> = [
  { title: '创建时间', dataIndex: 'createdAt', width: 170, render: (value) => shortDate(value) },
  { title: '终端', dataIndex: 'hostName', width: 160 },
  {
    title: '来源',
    key: 'source',
    width: 150,
    render: (_, task) => (
      <Space direction="vertical" size={0}>
        <Tag color={task.sourceType === 'device' ? 'purple' : 'default'}>
          {operationsTaskSource(task.sourceType)}
        </Tag>
        {task.deviceName && <Typography.Text type="secondary">{task.deviceName}</Typography.Text>}
      </Space>
    ),
  },
  {
    title: '能力',
    dataIndex: 'capabilityId',
    render: (value) => (
      <Typography.Text title={value}>{operationsCapabilityLabel(value)}</Typography.Text>
    ),
  },
  {
    title: '状态',
    key: 'status',
    width: 120,
    render: (_, task) => {
      const status = operationsTaskStatus(task.status, task.expired)
      return <Tag color={status.color}>{status.label}</Tag>
    },
  },
  {
    title: '回执',
    key: 'receipt',
    width: 150,
    render: (_, task) => task.receiptCount > 0
      ? `${task.receiptCount} 条 · ${task.lastReceiptStatus ? operationsTaskStatus(task.lastReceiptStatus).label : '已记录'}`
      : '尚无回执',
  },
  {
    title: '任务 ID',
    dataIndex: 'taskId',
    width: 150,
    render: (value) => <Typography.Text code copyable={{ text: value }}>{value.slice(0, 10)}</Typography.Text>,
  },
]

const relayDeviceColumns: ColumnsType<OperationsRelayDevice> = [
  {
    title: '配对设备',
    key: 'device',
    width: 160,
    render: (_, device) => (
      <Space direction="vertical" size={0}>
        <Typography.Text strong>{device.displayName}</Typography.Text>
        <Typography.Text type="secondary" copyable={{ text: device.deviceId }}>
          {device.deviceId}
        </Typography.Text>
      </Space>
    ),
  },
  { title: '所属终端', dataIndex: 'hostName', width: 140 },
  {
    title: '状态',
    key: 'status',
    width: 85,
    render: (_, device) => <Tag color={device.active ? 'green' : 'default'}>{device.active ? '有效' : '已撤销'}</Tag>,
  },
  {
    title: '权限范围',
    key: 'scopes',
    width: 235,
    render: (_, device) => (
      <Space wrap size={[4, 4]}>
        {device.scopes.slice(0, 4).map((scope) => <Tag key={scope} title={scope}>{operationsScopeLabel(scope)}</Tag>)}
        {device.scopes.length > 4 && <Tag>+{device.scopes.length - 4}</Tag>}
        {device.scopes.length === 0 && <Tag>无</Tag>}
      </Space>
    ),
  },
  { title: '批准时间', dataIndex: 'approvedAt', width: 140, render: (value) => shortDate(value) },
  { title: '最后同步', dataIndex: 'updatedAt', width: 140, render: (value) => shortDate(value) },
]

const supportColumns: ColumnsType<OperationsSupportSession> = [
  { title: '最后活动', dataIndex: 'lastEventAt', width: 170, render: (value) => shortDate(value) },
  { title: '终端', dataIndex: 'hostName', width: 160 },
  {
    title: '状态',
    dataIndex: 'state',
    width: 140,
    render: (value) => {
      const status = operationsSupportStatus(value)
      return <Tag color={status.color}>{status.label}</Tag>
    },
  },
  { title: '事件', dataIndex: 'eventCount', width: 80, align: 'right' },
  { title: '消息', dataIndex: 'messageCount', width: 80, align: 'right' },
  {
    title: '会话 ID',
    dataIndex: 'sessionId',
    render: (value) => <Typography.Text code copyable={{ text: value }}>{value.slice(0, 12)}</Typography.Text>,
  },
]

export function OperationsPage() {
  const [searchParams, setSearchParams] = useSearchParams()
  const hostId = searchParams.get('host') || ''
  const load = useCallback(async (signal: AbortSignal) => {
    const overview = await getOperationsOverview(signal, { hostId })
    if (overview.hostId !== (hostId || null)) throw new Error('终端状态与当前筛选不一致，请重试')
    return overview
  }, [hostId])
  const resource = useAsyncResource(true, load, { requestKey: hostId })
  const { data, error, initialLoading, loading, reload } = resource

  useEffect(() => {
    if (loading) return
    function refreshIfVisible() {
      if (document.visibilityState === 'visible') reload()
    }
    const timer = document.visibilityState === 'visible' ? window.setTimeout(refreshIfVisible, POLL_INTERVAL_MS) : undefined
    function onVisibilityChange() {
      window.clearTimeout(timer)
      refreshIfVisible()
    }
    document.addEventListener('visibilitychange', onVisibilityChange)
    return () => {
      window.clearTimeout(timer)
      document.removeEventListener('visibilitychange', onVisibilityChange)
    }
  }, [loading, reload])

  const summary = data?.summary
  const chooseHost = (value: string) => {
    const nextHost = value.trim()
    if (nextHost === hostId) return
    const next = new URLSearchParams(searchParams)
    if (nextHost) next.set('host', nextHost)
    else next.delete('host')
    setSearchParams(next)
  }
  return (
    <Space direction="vertical" size={12} className="page-stack">
      <ResourceError {...resource} error={error && `${error}${data ? `。快照生成于 ${shortDate(data.generatedAt)}，当前连接状态尚未确认。` : ''}`} />
      <Row gutter={[12, 12]}>
        <Col xs={12} xl={6}>
          <Card size="small"><Statistic loading={initialLoading} title="已登记终端" value={summary?.totalHosts ?? '—'} prefix={<DesktopOutlined />} /></Card>
        </Col>
        <Col xs={12} xl={6}>
          <Card size="small"><Statistic loading={initialLoading} title="在线终端" value={summary?.onlineHosts ?? '—'} valueStyle={{ color: summary?.onlineHosts && !error ? '#389e0d' : undefined }} /></Card>
        </Col>
        <Col xs={12} xl={6}>
          <Card size="small"><Statistic loading={initialLoading} title="待处理任务" value={summary?.pendingTasks ?? '—'} prefix={<ReloadOutlined />} /></Card>
        </Col>
        <Col xs={12} xl={6}>
          <Card size="small"><Statistic loading={initialLoading} title="活动支持会话" value={summary?.activeSupportSessions ?? '—'} prefix={<MessageOutlined />} /></Card>
        </Col>
      </Row>

      <Card
        size="small"
        title={(
          <Flex align="center" justify="space-between" gap={8} wrap style={{ paddingBlock: 6 }}>
            <Flex align="center" gap={4}>
              <span>Relay 终端</span>
              <Tooltip
                title={data ? `${data.onlineThresholdSeconds} 秒未收到心跳即视为未连接。可用完整终端 ID 查找最近 100 台以外的终端。` : '请输入完整终端 ID 查询。'}
                trigger={['hover', 'focus', 'click']}
              >
                <Button type="text" size="small" icon={<InfoCircleOutlined />} aria-label="终端连接与查询说明" />
              </Tooltip>
            </Flex>
            <Flex align="center" gap={8} wrap style={{ flex: '1 1 280px', justifyContent: 'flex-end', minWidth: 0 }}>
              <Input.Search
                key={hostId}
                defaultValue={hostId}
                placeholder="输入完整终端 ID"
                aria-label="终端 ID"
                allowClear
                enterButton="查看"
                onSearch={chooseHost}
                style={{ width: '100%', maxWidth: 320, minWidth: 0 }}
              />
              <ResourceRefresh {...resource} label="刷新运维概览" />
            </Flex>
          </Flex>
        )}
      >
        {(hostId || data) && (
          <Flex align="center" gap={8} wrap style={{ marginBottom: 8, overflowWrap: 'anywhere' }}>
            {hostId && (
              <>
                <Button type="link" size="small" onClick={() => chooseHost('')}>查看全部终端</Button>
                <Typography.Text strong>{data?.hosts[0]?.displayName || hostId}</Typography.Text>
                <Typography.Text copyable={{ text: window.location.href }}>复制终端详情链接</Typography.Text>
              </>
            )}
            {data && <Typography.Text type="secondary">快照生成于 {shortDate(data.generatedAt)}</Typography.Text>}
            {(summary?.staleHosts ?? 0) > 0 && <Tag color="gold">{summary?.staleHosts} 台心跳未更新</Tag>}
          </Flex>
        )}
        <Table
          rowKey="hostId"
          size="small"
          columns={hostColumns}
          loading={initialLoading}
          dataSource={data?.hosts ?? []}
          pagination={false}
          locale={{ emptyText: hostId ? '未找到该终端' : '尚无终端连接 Web Relay' }}
          expandable={{ expandedRowRender: hostDetails, ...(hostId ? { expandedRowKeys: [hostId] } : {}) }}
          scroll={{ x: 900 }}
        />
      </Card>

      <Card
        size="small"
        loading={initialLoading}
        title={(
          <Flex align="center" justify="space-between" gap={6} wrap style={{ paddingBlock: 4 }}>
            <span>签名设备 Relay</span>
            <Space wrap size={[4, 4]}>
              <Tag icon={<SafetyCertificateOutlined />} color={summary ? 'blue' : 'default'}>{summary?.signedRelayHosts ?? '—'} 台终端已建立身份</Tag>
              <Tag icon={<KeyOutlined />} color={summary ? 'green' : 'default'}>{summary?.activeRelayDevices ?? '—'} 台有效设备</Tag>
              {(summary?.revokedRelayDevices ?? 0) > 0 && <Tag>{summary?.revokedRelayDevices} 台已撤销</Tag>}
            </Space>
          </Flex>
        )}
      >
        <Table
          rowKey={(device) => `${device.hostId}:${device.deviceId}`}
          size="small"
          columns={relayDeviceColumns}
          dataSource={data?.relayDevices ?? []}
          pagination={{ pageSize: 10, hideOnSinglePage: true }}
          locale={{ emptyText: '尚无签名 Relay 配对设备' }}
          scroll={{ x: 900 }}
        />
      </Card>

      <Card
        size="small"
        loading={initialLoading}
        title={(
          <Flex align="center" justify="space-between" gap={6} wrap style={{ paddingBlock: 4 }}>
            <span>最近任务</span>
            <Space wrap size={[4, 4]}>
              <Tag>历史失败或拒绝 {summary?.failedTasks ?? '—'} 次</Tag>
              <Tag color="purple">{summary?.deviceTasks ?? '—'} 个来自配对设备</Tag>
            </Space>
          </Flex>
        )}
      >
        <Table
          rowKey="taskId"
          size="small"
          columns={taskColumns}
          dataSource={data?.recentTasks ?? []}
          pagination={{ pageSize: 10, hideOnSinglePage: true }}
          locale={{ emptyText: '尚无 Relay 任务' }}
          scroll={{ x: 1130 }}
        />
      </Card>

      <Card size="small" title="支持会话" loading={initialLoading}>
        <Table
          rowKey={(session) => `${session.hostId}:${session.sessionId}`}
          size="small"
          columns={supportColumns}
          dataSource={data?.supportSessions ?? []}
          pagination={{ pageSize: 10, hideOnSinglePage: true }}
          locale={{ emptyText: '尚无支持会话' }}
          scroll={{ x: 820 }}
        />
      </Card>
    </Space>
  )
}
