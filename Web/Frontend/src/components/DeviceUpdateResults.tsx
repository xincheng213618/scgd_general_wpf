import { Button, Descriptions, Flex, List, Table, Tag, Typography } from 'antd'
import type { TableColumnsType } from 'antd'
import type { ReactNode } from 'react'
import type { DeviceUpdateHistoryItem, DeviceUpdateOverviewItem, DeviceUpdateRequestItem, DeviceVersionRecord, UpdateHistoryComponentType } from '../types/admin'
import { formatDeviceUpdateTime as dateTime } from '../utils/updateDevices'

type DeviceFilter = (value: string) => void

const componentLabels: Record<UpdateHistoryComponentType, string> = { app: '主程序', plugin: '插件' }
const requestLabels: Record<DeviceUpdateRequestItem['requestKind'], string> = {
  check: '检查版本',
  full: '完整包下载',
  incremental: '增量包下载',
  package: '插件包下载',
}
const wrapText = { overflowWrap: 'anywhere' } as const
const emptyValue = '—'

function DeviceIdentity({ item, onFilter }: { item: DeviceUpdateHistoryItem | DeviceUpdateRequestItem; onFilter: DeviceFilter }) {
  const { machineName, deviceId } = item
  const source = 'sourceHint' in item ? item.sourceHint : null
  return (
    <Flex vertical gap={2} style={wrapText}>
      {machineName && <Typography.Text strong>{machineName}</Typography.Text>}
      {deviceId && (
        <Typography.Text copyable={{ text: deviceId }}>
          <Button type="link" onClick={() => onFilter(deviceId)} title="按完整设备标识查询"
            style={{ ...wrapText, display: 'inline', padding: 0, height: 'auto', whiteSpace: 'normal', textAlign: 'left' }}>
            {deviceId}
          </Button>
        </Typography.Text>
      )}
      {source && <Typography.Text type="secondary" copyable={{ text: source }}>来源代号 {source}</Typography.Text>}
      {!machineName && !deviceId && !source && emptyValue}
    </Flex>
  )
}

function UpdateComponent({ item }: { item: DeviceUpdateHistoryItem | DeviceUpdateRequestItem }) {
  return (
    <Flex align="baseline" gap={4} style={wrapText}>
      <Tag color={item.componentType === 'app' ? 'blue' : 'default'}>{componentLabels[item.componentType]}</Tag>
      <Typography.Text>{item.componentId || emptyValue}</Typography.Text>
    </Flex>
  )
}

function requestStage(item: DeviceUpdateRequestItem) {
  return item.componentType === 'plugin' && item.requestKind === 'check' && !item.componentId
    ? '插件批量检查'
    : requestLabels[item.requestKind]
}

function httpStatus(status: number) {
  if (status >= 400) return <Tag color={status >= 500 ? 'red' : 'orange'}>{status}</Tag>
  return <Tag>{status}</Tag>
}

function historyKey(item: DeviceUpdateHistoryItem) {
  return `${item.deviceId}:${item.eventId}`
}

export function UpdateResults<T extends object>({ items, columns, rowKey, renderPhone, isPhone }: {
  items: T[]
  columns: TableColumnsType<T>
  rowKey: (item: T) => string | number
  renderPhone: (item: T) => ReactNode
  isPhone: boolean
}) {
  return isPhone ? (
    <List<T> rowKey={rowKey} dataSource={items} renderItem={(item) => <List.Item>{renderPhone(item)}</List.Item>} />
  ) : (
    <Table<T> size="small" rowKey={rowKey} columns={columns} dataSource={items} pagination={false} scroll={{ x: 'max-content' }} />
  )
}

export function HistoryResults({ items, onFilter, isPhone }: { items: DeviceUpdateHistoryItem[]; onFilter?: DeviceFilter; isPhone: boolean }) {
  const columns: TableColumnsType<DeviceUpdateHistoryItem> = [
    { title: '下载完成时间（北京时间）', dataIndex: 'updatedAt', width: 205, render: dateTime },
    { title: '组件', key: 'component', width: 210, render: (_, item) => <UpdateComponent item={item} /> },
    { title: '下载前版本', dataIndex: 'fromVersion', width: 120, render: (version: string | null) => version || emptyValue },
    { title: '已下载版本', dataIndex: 'toVersion', width: 120, render: (version: string) => version || emptyValue },
  ]
  if (onFilter) columns.splice(1, 0, { title: '设备', key: 'device', width: 320, render: (_, item) => <DeviceIdentity item={item} onFilter={onFilter} /> })
  return (
    <UpdateResults items={items} columns={columns} rowKey={historyKey} isPhone={isPhone} renderPhone={(item) => (
      <Descriptions size="small" column={1} style={{ width: '100%', ...wrapText }}>
        <Descriptions.Item label="下载完成时间（北京时间）">{dateTime(item.updatedAt)}</Descriptions.Item>
        {onFilter && <Descriptions.Item label="设备"><DeviceIdentity item={item} onFilter={onFilter} /></Descriptions.Item>}
        <Descriptions.Item label="组件"><UpdateComponent item={item} /></Descriptions.Item>
        <Descriptions.Item label="下载前版本">{item.fromVersion || emptyValue}</Descriptions.Item>
        <Descriptions.Item label="已下载版本">{item.toVersion || emptyValue}</Descriptions.Item>
      </Descriptions>
    )} />
  )
}

export function RequestResults({ items, onFilter, isPhone }: { items: DeviceUpdateRequestItem[]; onFilter?: DeviceFilter; isPhone: boolean }) {
  const columns: TableColumnsType<DeviceUpdateRequestItem> = [
    { title: '请求时间（北京时间）', dataIndex: 'requestedAt', width: 185, render: dateTime },
    { title: '组件', key: 'component', width: 185, render: (_, item) => <UpdateComponent item={item} /> },
    { title: '请求阶段', key: 'stage', width: 125, render: (_, item) => requestStage(item) },
    { title: '客户端版本', dataIndex: 'fromVersion', width: 135, render: (version: string | null) => version || emptyValue },
    { title: '请求 / 返回版本', dataIndex: 'targetVersion', width: 135, render: (version: string | null) => version || emptyValue },
    { title: 'HTTP 状态', dataIndex: 'status', width: 100, render: httpStatus },
  ]
  if (onFilter) columns.splice(1, 0, { title: '设备 / 来源', key: 'device', width: 310, render: (_, item) => <DeviceIdentity item={item} onFilter={onFilter} /> })
  return (
    <UpdateResults items={items} columns={columns} rowKey={(item) => item.id} isPhone={isPhone} renderPhone={(item) => (
      <Descriptions size="small" column={1} style={{ width: '100%', ...wrapText }}>
        <Descriptions.Item label="请求时间（北京时间）">{dateTime(item.requestedAt)}</Descriptions.Item>
        {onFilter && <Descriptions.Item label="设备 / 来源"><DeviceIdentity item={item} onFilter={onFilter} /></Descriptions.Item>}
        <Descriptions.Item label="组件"><UpdateComponent item={item} /></Descriptions.Item>
        <Descriptions.Item label="请求阶段">{requestStage(item)}</Descriptions.Item>
        <Descriptions.Item label="客户端版本">{item.fromVersion || emptyValue}</Descriptions.Item>
        <Descriptions.Item label="请求 / 返回版本">{item.targetVersion || emptyValue}</Descriptions.Item>
        <Descriptions.Item label="HTTP 状态">{httpStatus(item.status)}</Descriptions.Item>
      </Descriptions>
    )} />
  )
}

function recordTime(item: DeviceVersionRecord) {
  return (
    <Flex gap={6} align="baseline" wrap>
      <time dateTime={item.recordedAt}>{dateTime(item.recordedAt)}</time>
      {item.timeSource === 'completed' && <Tag>安装完成时间</Tag>}
    </Flex>
  )
}

function recordSource(item: DeviceVersionRecord) {
  return item.kind === 'installed' ? <Tag color="green">安装回执</Tag> : <Tag color="blue">查版请求</Tag>
}

function recordIp(item: DeviceVersionRecord) {
  return item.reportIp ? <Typography.Text copyable style={wrapText}>{item.reportIp}</Typography.Text>
    : <Typography.Text type="secondary">未记录</Typography.Text>
}

export function VersionResults({ items, isPhone }: { items: DeviceVersionRecord[]; isPhone: boolean }) {
  const columns: TableColumnsType<DeviceVersionRecord> = [
    { title: '时间（北京时间）', key: 'time', width: 280, render: (_, item) => recordTime(item) },
    { title: '来源', key: 'source', width: 110, render: (_, item) => recordSource(item) },
    { title: '主程序版本', key: 'version', width: 135, render: (_, item) => item.version || '未上报' },
    { title: 'IP', key: 'ip', width: 200, render: (_, item) => recordIp(item) },
    { title: '归属地', key: 'location', render: (_, item) => item.reportLocation || emptyValue },
  ]
  return (
    <UpdateResults items={items} columns={columns} rowKey={(item) => `${item.kind}-${item.id}`} isPhone={isPhone}
      renderPhone={(item) => (
        <Flex vertical gap={6} style={{ width: '100%', ...wrapText }}>
          <Flex gap={4} align="baseline">{recordSource(item)}<Typography.Text strong>{item.version || '未上报'}</Typography.Text></Flex>
          {recordTime(item)}
          <Flex gap={8} align="baseline" wrap>IP {recordIp(item)}</Flex>
          <Typography.Text type="secondary">归属地 {item.reportLocation || emptyValue}</Typography.Text>
        </Flex>
      )} />
  )
}

export function LatestDeviceDownload({ download, emptyLabel = '暂无主程序下载回执' }: {
  download: DeviceUpdateOverviewItem['latestDownload']
  emptyLabel?: string
}) {
  if (!download) return <Typography.Text type="secondary">{emptyLabel}</Typography.Text>
  return (
    <Flex vertical gap={2} style={wrapText}>
      {download.componentType === 'plugin' && <Typography.Text type="secondary">{download.componentId}</Typography.Text>}
      <Typography.Text>{download.fromVersion ? `${download.fromVersion} → ${download.toVersion}` : download.toVersion}</Typography.Text>
      <Typography.Text type="secondary">{dateTime(download.updatedAt)}</Typography.Text>
    </Flex>
  )
}
