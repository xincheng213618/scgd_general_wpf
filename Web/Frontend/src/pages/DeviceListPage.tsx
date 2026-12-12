import { DesktopOutlined } from '@ant-design/icons'
import { Card, Descriptions, Empty, Flex, Pagination, Spin, Tooltip, Typography } from 'antd'
import type { TableColumnsType } from 'antd'
import { useCallback, useState } from 'react'
import type { ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { DeviceUpdateFilters } from '../components/DeviceUpdateFilters'
import { LatestDeviceDownload, UpdateResults } from '../components/DeviceUpdateResults'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getDeviceUpdateOverview } from '../services/admin'
import { ApiRequestError, AuthRequiredError } from '../services/request'
import type { DeviceUpdateHistoryQuery, DeviceUpdateOverviewItem, UpdateHistoryComponentType } from '../types/admin'
import type { AuthSession } from '../types/site'
import { deviceFeedbackPath } from '../utils/feedback'
import { canLinkFeedbackAndUpdates } from '../utils/permissions'
import { formatDeviceUpdateTime, normalizeUpdateDeviceId, updateDeviceDetailPath } from '../utils/updateDevices'

type SearchValues = Pick<DeviceUpdateHistoryQuery, 'machine' | 'componentType'>
type OverviewContext = { overviewSearch: string; componentType?: UpdateHistoryComponentType }

const wrapText = { overflowWrap: 'anywhere' } as const
const reportedVersionLabel = <Tooltip title="客户端最近一次上报的主程序版本"><span>运行版本</span></Tooltip>

function deviceDetailLocation(deviceId: string, componentType?: UpdateHistoryComponentType, view?: 'feedback' | 'requests') {
  const search = new URLSearchParams()
  if (componentType) search.set('componentType', componentType)
  if (view) search.set('view', view)
  return { pathname: updateDeviceDetailPath(deviceId), search: search.toString() }
}

function DeviceIdentity({ device, context }: { device: DeviceUpdateOverviewItem; context: OverviewContext }) {
  const deviceId = normalizeUpdateDeviceId(device.deviceId)
  const shortId = `${device.deviceId.slice(0, 8)}…${device.deviceId.slice(-6)}`
  const name = device.machineName || '未上报机器名'
  const state = { overviewSearch: context.overviewSearch }
  return (
    <Flex gap={10} align="start" style={{ maxWidth: 270, ...wrapText }}>
      <DesktopOutlined style={{ color: 'var(--cv-primary)', marginTop: 4, fontSize: 17 }} />
      <Flex vertical gap={2} style={{ minWidth: 0 }}>
        {deviceId ? <Link to={deviceDetailLocation(deviceId, context.componentType)} state={state} title="查看设备详情">{name}</Link>
          : <Typography.Text>{name}</Typography.Text>}
        <Typography.Text type="secondary" title={device.deviceId} copyable={{ text: device.deviceId }}>{shortId}</Typography.Text>
      </Flex>
    </Flex>
  )
}

function DeviceRequests({ device, context }: { device: DeviceUpdateOverviewItem; context: OverviewContext }) {
  const id = normalizeUpdateDeviceId(device.deviceId)
  if (!id || !device.requestCount) return '—'
  return (
    <Flex vertical gap={2}>
      <Link to={deviceDetailLocation(id, context.componentType, 'requests')} state={{ overviewSearch: context.overviewSearch }}>
        版本请求 {device.requestCount} 次
      </Link>
      <Typography.Text type="secondary">{formatDeviceUpdateTime(device.lastRequestAt)}</Typography.Text>
    </Flex>
  )
}

function DeviceFeedbackLinks({ device, context }: { device: DeviceUpdateOverviewItem; context: OverviewContext }) {
  const deviceId = normalizeUpdateDeviceId(device.deviceId)
  const summary = device.feedbackSummary
  if (!deviceId || !summary) return '—'
  const legacyPath = device.machineName ? deviceFeedbackPath({ legacyMachine: device.machineName }) : undefined
  return (
    <Flex vertical gap={2}>
      <Link to={deviceDetailLocation(deviceId, context.componentType, 'feedback')} state={{ overviewSearch: context.overviewSearch }}>
        反馈 {summary.count} 条
      </Link>
      {legacyPath && (summary.legacyCount ?? 0) > 0 && <Link to={legacyPath}>同名历史 {summary.legacyCount} 条</Link>}
    </Flex>
  )
}

function DeviceListResults({ items, isPhone, canViewFeedback, context }: {
  items: DeviceUpdateOverviewItem[]
  isPhone: boolean
  canViewFeedback: boolean
  context: OverviewContext
}) {
  const emptyLabel = context.componentType === 'plugin' ? '暂无插件下载回执' : '暂无主程序下载回执'
  const latestDownloadLabel = (
    <Tooltip title="下载并校验完成的回执，安装结果请在设备详情中查看。">
      <span>{context.componentType === 'plugin' ? '最近插件下载' : '最近主程序下载'}</span>
    </Tooltip>
  )
  const columns: TableColumnsType<DeviceUpdateOverviewItem> = [
    { title: '机器名 / 更新设备标识', key: 'device', width: 275, render: (_, device) => <DeviceIdentity device={device} context={context} /> },
    { title: reportedVersionLabel, dataIndex: 'lastReportedAppVersion', width: 115, render: (version: string | null) => version || '—' },
    { title: '最近请求', key: 'requests', width: 180, render: (_, device) => <DeviceRequests device={device} context={context} /> },
    { title: latestDownloadLabel, key: 'download', render: (_, device) => <LatestDeviceDownload download={device.latestDownload} emptyLabel={emptyLabel} /> },
  ]
  if (canViewFeedback) columns.push({ title: '反馈', key: 'feedback', width: 140, render: (_, device) => <DeviceFeedbackLinks device={device} context={context} /> })
  return (
    <UpdateResults items={items} columns={columns} rowKey={(device) => device.deviceId} isPhone={isPhone} renderPhone={(device) => (
      <Flex vertical gap={8} style={{ width: '100%', ...wrapText }}>
        <DeviceIdentity device={device} context={context} />
        <Descriptions size="small" column={1}>
          <Descriptions.Item label={reportedVersionLabel}>{device.lastReportedAppVersion || '—'}</Descriptions.Item>
          <Descriptions.Item label="最近请求"><DeviceRequests device={device} context={context} /></Descriptions.Item>
          <Descriptions.Item label={latestDownloadLabel}><LatestDeviceDownload download={device.latestDownload} emptyLabel={emptyLabel} /></Descriptions.Item>
          {canViewFeedback && <Descriptions.Item label="反馈"><DeviceFeedbackLinks device={device} context={context} /></Descriptions.Item>}
        </Descriptions>
      </Flex>
    )} />
  )
}

function describeError(error: unknown, timedOut: boolean) {
  if (timedOut) return '查询超时，请重试。'
  if (error instanceof AuthRequiredError) return error.message
  if (error instanceof ApiRequestError && error.status === 403) return '当前账号缺少设备查看权限（updates:history:read）。'
  return '暂时无法读取设备，请重试。'
}

function useDeviceList({ machine, machineMatch, componentType, page, pageSize }: DeviceUpdateHistoryQuery, includeFeedback: boolean) {
  const load = useCallback((signal: AbortSignal) => getDeviceUpdateOverview({ machine, machineMatch, componentType, page, pageSize }, includeFeedback, signal),
    [machine, machineMatch, componentType, page, pageSize, includeFeedback])
  return useAsyncResource(true, load, {
    requestKey: JSON.stringify([machine, machineMatch, componentType, page, pageSize, includeFeedback]),
    describeError,
  })
}

export function DeviceListPage({ session }: { session: AuthSession | null }) {
  const isPhone = usePhoneLayout()
  const [searchParams, setSearchParams] = useSearchParams()
  const canViewFeedback = canLinkFeedbackAndUpdates(session)
  const machine = String(searchParams.get('machine') ?? '').trim()
  const exactMachine = !!machine && searchParams.get('machineMatch') === 'exact'
  const component = searchParams.get('componentType')
  const componentType = component === 'app' ? 'app' : component === 'plugin' ? 'plugin' : undefined
  const scope = JSON.stringify([machine, exactMachine, componentType])
  const [paging, setPaging] = useState({ scope, page: 1, pageSize: 50 })
  const page = paging.scope === scope ? paging.page : 1
  const resource = useDeviceList({
    machine, componentType, page, pageSize: paging.pageSize, machineMatch: exactMachine ? 'exact' : undefined,
  }, canViewFeedback)
  const { data, initialLoading, reload } = resource

  const applyFilters = (filters: SearchValues) => {
    const next = new URLSearchParams()
    if (filters.machine) next.set('machine', filters.machine)
    if (filters.componentType) next.set('componentType', filters.componentType)
    if (exactMachine && machine === filters.machine) next.set('machineMatch', 'exact')
    setPaging((previous) => ({ ...previous, page: 1 }))
    if (next.toString() !== searchParams.toString()) setSearchParams(next)
    else if (page === 1) reload()
  }

  let records: ReactNode = null
  if (initialLoading) {
    records = <div role="status"><Spin size="small" /> 正在查询设备…</div>
  } else if (data) {
    records = data.items.length ? (
      <DeviceListResults items={data.items} isPhone={isPhone}
        context={{ overviewSearch: searchParams.toString(), componentType }}
        canViewFeedback={canViewFeedback && data.items.some((device) => device.feedbackSummary != null)} />
    ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={data.total ? '当前页暂无设备' : '未找到符合条件的设备'} />
  }

  return (
    <Card
      className="client-devices"
      size={isPhone ? 'small' : 'default'}
      title={data ? `设备列表 · ${data.total} 台` : '设备列表'}
      extra={<ResourceRefresh {...resource} label="刷新客户端设备" />}
    >
      <Flex vertical gap={16}>
        <DeviceUpdateFilters machine={machine} componentType={componentType} placeholder="Windows 机器名或完整设备标识"
          onSearch={applyFilters} onClear={() => applyFilters({ machine: '' })} />
        <Typography.Text type="secondary">
          {exactMachine && '按完整机器名查找候选设备 · '}时间均为北京时间，下载回执仅代表下载完成。
        </Typography.Text>
        <ResourceError {...resource} />
        {records}
        {data && data.total > 0 && (
          <Flex justify="end">
            <Pagination current={data.page} pageSize={data.pageSize} total={data.total}
              simple={isPhone} showSizeChanger={!isPhone} pageSizeOptions={[20, 50, 100]}
              onChange={(nextPage, pageSize) => setPaging((previous) => ({ scope, page: pageSize === previous.pageSize ? nextPage : 1, pageSize }))} />
          </Flex>
        )}
      </Flex>
    </Card>
  )
}
