import { DesktopOutlined } from '@ant-design/icons'
import { Card, Descriptions, Empty, Flex, Pagination, Segmented, Spin, Tag, Tooltip, Typography } from 'antd'
import type { TableColumnsType } from 'antd'
import { lazy, Suspense, useCallback, useState } from 'react'
import type { ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { DeviceDisplayNameEditor } from '../components/DeviceDisplayNameEditor'
import { DeviceUpdateFilters } from '../components/DeviceUpdateFilters'
import { LatestDeviceDownload, UpdateResults } from '../components/DeviceUpdateResults'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getDeviceUpdateOverview, getLegacyFeedbackMachines } from '../services/admin'
import { ApiRequestError, AuthRequiredError } from '../services/request'
import type { DeviceUpdateHistoryQuery, DeviceUpdateOverviewItem, LegacyFeedbackMachine, UpdateHistoryComponentType } from '../types/admin'
import type { AuthSession } from '../types/site'
import { deviceFeedbackPath, feedbackUpdateHistoryPath } from '../utils/feedback'
import { canLinkFeedbackAndUpdates, hasPermission } from '../utils/permissions'
import { impactPath, workstationPath } from '../utils/workstations'
import { deviceAppVersion, formatDeviceUpdateTime, normalizeUpdateDeviceId, pendingHistoryPath, updateDeviceDetailPath, updateDeviceIdentity } from '../utils/updateDevices'

type SearchValues = Pick<DeviceUpdateHistoryQuery, 'machine' | 'componentType'>
type OverviewContext = { overviewSearch: string; componentType?: UpdateHistoryComponentType; reloadAfterEdit?: () => void }

const wrapText = { overflowWrap: 'anywhere' } as const
const appVersionLabel = (
  <Tooltip title="按接收时间显示客户端最近上报或安装的主程序版本。点击版本号查看查版与安装记录。">
    <span>主程序版本</span>
  </Tooltip>
)
const updateSourceLabel = (
  <Tooltip title="优先显示最近一次安装回执、版本变化或首次上报的来源 IP。该次未记录 IP 时，标明最近一次有 IP 的主程序查版及其时间。经过代理时可能显示代理出口。">
    <span>来源 IP</span>
  </Tooltip>
)
const sourceLabels = { installed: '安装回执', observed: '版本变化', baseline: '首次上报' }

function deviceDetailLocation(device: DeviceUpdateOverviewItem, componentType?: UpdateHistoryComponentType, view?: 'feedback' | 'legacy' | 'requests' | 'versions') {
  const search = new URLSearchParams()
  if (componentType) search.set('componentType', componentType)
  if (view) search.set('view', view)
  if (device.grouped) search.set('groupBy', 'machineIp')
  return { pathname: updateDeviceDetailPath(device.deviceId), search: search.toString() }
}

function DeviceIdentity({ device, context }: { device: DeviceUpdateOverviewItem; context: OverviewContext }) {
  const deviceId = normalizeUpdateDeviceId(device.deviceId)
  const { title, secondaryMachine, shortId, usesIdAsTitle } = updateDeviceIdentity(device)
  const state = { overviewSearch: context.overviewSearch }
  return (
    <Flex gap={10} align="start" style={{ maxWidth: 270, ...wrapText }}>
      <DesktopOutlined style={{ color: 'var(--cv-primary)', marginTop: 4, fontSize: 17 }} />
      <Flex vertical gap={2} style={{ minWidth: 0 }}>
        <Flex align="baseline" gap={4}>
          <Typography.Text style={{ minWidth: 0 }} title={usesIdAsTitle ? device.deviceId : '查看设备详情'}
            copyable={usesIdAsTitle && { text: device.deviceId }}>
            {deviceId ? <Link to={deviceDetailLocation(device, context.componentType, device.feedbackOnly ? 'feedback' : undefined)} state={state}>{title}</Link> : title}
          </Typography.Text>
          {deviceId && context.reloadAfterEdit && <DeviceDisplayNameEditor key={device.machineName} device={device} reload={context.reloadAfterEdit} />}
        </Flex>
        {secondaryMachine && <Typography.Text type="secondary">{secondaryMachine}</Typography.Text>}
        {device.feedbackOnly && <span><Tag>仅有反馈</Tag></span>}
        {!usesIdAsTitle && <Typography.Text type="secondary" title={device.deviceId} copyable={{ text: device.deviceId }}>{shortId}</Typography.Text>}
      </Flex>
    </Flex>
  )
}

function DeviceVersionLink({ device, context }: { device: DeviceUpdateOverviewItem; context: OverviewContext }) {
  const version = deviceAppVersion(device)
  if (!version) return <Typography.Text type="secondary">暂无上报</Typography.Text>
  const id = normalizeUpdateDeviceId(device.deviceId)
  if (!id) return version
  return (
    <Link to={deviceDetailLocation(device, undefined, 'versions')} state={{ overviewSearch: context.overviewSearch }}
      title="查看版本与 IP 记录" style={wrapText}>{version}</Link>
  )
}

function DeviceUpdateSource({ device }: { device: DeviceUpdateOverviewItem }) {
  const { latestUpdateSource: source, fallbackCheckSource: check } = device
  if (!source) return <Typography.Text type="secondary">暂无上报</Typography.Text>
  const { reportIp, reportLocation } = check ?? source
  const time = check?.requestedAt ?? source.updatedAt
  return (
    <Flex vertical gap={2} style={{ maxWidth: 250, ...wrapText }}>
      {reportIp ? <Typography.Text copyable={{ text: reportIp }}>{reportIp}</Typography.Text>
        : <Typography.Text type="secondary">未记录</Typography.Text>}
      {reportIp && reportLocation && <Typography.Text type="secondary">{reportLocation}</Typography.Text>}
      <Typography.Text type="secondary" style={{ fontSize: 12 }}>
        {check ? '最近查版' : sourceLabels[source.kind]} · <time dateTime={time}>{formatDeviceUpdateTime(time)}</time>
      </Typography.Text>
    </Flex>
  )
}

function DeviceRequests({ device, context }: { device: DeviceUpdateOverviewItem; context: OverviewContext }) {
  const id = normalizeUpdateDeviceId(device.deviceId)
  if (!id || !device.requestCount) return '—'
  return (
    <Flex vertical gap={2}>
      <Link to={deviceDetailLocation(device, context.componentType, 'requests')} state={{ overviewSearch: context.overviewSearch }}>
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
  const history = !!device.machineName && (summary.legacyCount ?? 0) > 0
  const pending = pendingHistoryPath(device)
  const state = { overviewSearch: context.overviewSearch }
  return (
    <Flex vertical gap={2}>
      {(summary.count > 0 || !history) && (
        <Link to={deviceDetailLocation(device, context.componentType, 'feedback')} state={state}>
          {history ? '设备号反馈' : '反馈'} {summary.count} 条
        </Link>
      )}
      {pending ? <Link to={pending}>同名待核对</Link> : history && (
        <Link to={deviceDetailLocation(device, context.componentType, 'legacy')} state={state}>
          同名历史 {summary.legacyCount} 条
        </Link>
      )}
      {device.lastFeedbackAt && <Typography.Text type="secondary">{formatDeviceUpdateTime(device.lastFeedbackAt)}</Typography.Text>}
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
    { title: canViewFeedback ? '显示名 / 机器名' : '机器名 / 设备号', key: 'device', width: 275, render: (_, device) => <DeviceIdentity device={device} context={context} /> },
    { title: appVersionLabel, key: 'appVersion', width: 120, render: (_, device) => <DeviceVersionLink device={device} context={context} /> },
    { title: updateSourceLabel, key: 'source', width: 245, render: (_, device) => <DeviceUpdateSource device={device} /> },
    { title: '最近请求', key: 'requests', width: 180, render: (_, device) => <DeviceRequests device={device} context={context} /> },
    { title: latestDownloadLabel, key: 'download', render: (_, device) => <LatestDeviceDownload download={device.latestDownload} emptyLabel={emptyLabel} /> },
  ]
  if (canViewFeedback) columns.push({ title: '反馈 / 最近接收', key: 'feedback', width: 180, render: (_, device) => <DeviceFeedbackLinks device={device} context={context} /> })
  return (
    <UpdateResults items={items} columns={columns} rowKey={(device) => device.deviceId} isPhone={isPhone} renderPhone={(device) => (
      <Flex vertical gap={8} style={{ width: '100%', ...wrapText }}>
        <DeviceIdentity device={device} context={context} />
        <Descriptions size="small" column={1}>
          <Descriptions.Item label={appVersionLabel}><DeviceVersionLink device={device} context={context} /></Descriptions.Item>
          <Descriptions.Item label={updateSourceLabel}><DeviceUpdateSource device={device} /></Descriptions.Item>
          <Descriptions.Item label="最近请求"><DeviceRequests device={device} context={context} /></Descriptions.Item>
          <Descriptions.Item label={latestDownloadLabel}><LatestDeviceDownload download={device.latestDownload} emptyLabel={emptyLabel} /></Descriptions.Item>
          {canViewFeedback && <Descriptions.Item label="反馈"><DeviceFeedbackLinks device={device} context={context} /></Descriptions.Item>}
        </Descriptions>
      </Flex>
    )} />
  )
}

function LegacyMachineResults({ items, isPhone }: { items: LegacyFeedbackMachine[]; isPhone: boolean }) {
  const identity = (item: LegacyFeedbackMachine) => {
    const target = deviceFeedbackPath({ legacyMachine: item.machineName })
    const title = item.machineDisplayName || item.machineName
    return <Flex vertical style={wrapText}>
      {target ? <Link to={target}>{title}</Link> : title}
      {item.machineDisplayName && <Typography.Text type="secondary">{item.machineName}</Typography.Text>}
    </Flex>
  }
  const candidates = (item: LegacyFeedbackMachine) => {
    const path = feedbackUpdateHistoryPath({ machine_name: item.machineName })
    return path && item.candidateCount
      ? <Link to={path}>核对 {item.candidateCount} 个同名候选</Link>
      : <Typography.Text type="secondary">暂无同名设备</Typography.Text>
  }
  return <UpdateResults items={items} rowKey={(item) => item.machineName} isPhone={isPhone}
    columns={[
      { title: '显示名 / 机器名', key: 'identity', render: (_, item) => identity(item) },
      { title: '关联情况', key: 'candidates', render: (_, item) => candidates(item) },
      { title: '历史反馈', key: 'count', render: (_, item) => `${item.count} 条` },
      { title: '最近接收', key: 'lastFeedbackAt', render: (_, item) => formatDeviceUpdateTime(item.lastFeedbackAt) },
    ]}
    renderPhone={(item) => <Flex vertical gap={4}>
      {identity(item)}
      {candidates(item)}
      <Typography.Text type="secondary">{item.count} 条反馈 · {formatDeviceUpdateTime(item.lastFeedbackAt)}</Typography.Text>
    </Flex>} />
}

function describeError(error: unknown, timedOut: boolean) {
  if (timedOut) return '查询超时，请重试。'
  if (error instanceof AuthRequiredError) return error.message
  if (error instanceof ApiRequestError && error.status === 403) return '当前账号缺少设备查看权限（updates:history:read）。'
  return '暂时无法读取设备，请重试。'
}

function useDeviceList({ machine, machineMatch, componentType, page, pageSize }: DeviceUpdateHistoryQuery, includeFeedback: boolean, legacy: boolean) {
  const load = useCallback(async (signal: AbortSignal) => {
    if (legacy) return { legacy: true as const, ...await getLegacyFeedbackMachines({ machine, page, pageSize }, signal) }
    return { legacy: false as const, ...await getDeviceUpdateOverview(
      { machine, machineMatch, componentType, page, pageSize, includeUpdateSource: true, groupBy: 'machineIp' }, includeFeedback, signal) }
  }, [machine, machineMatch, componentType, page, pageSize, includeFeedback, legacy])
  return useAsyncResource(true, load, {
    requestKey: JSON.stringify([machine, machineMatch, componentType, page, pageSize, includeFeedback, legacy]),
    describeError,
  })
}

const WorkstationsPage = lazy(() => import('./WorkstationsPage').then((m) => ({ default: m.WorkstationsPage })))

export function DeviceListPage({ session }: { session: AuthSession | null }) {
  const [params] = useSearchParams()
  const view = params.get('view')
  if (canLinkFeedbackAndUpdates(session) && (view === 'workstations' || view === 'impact')) {
    return <Suspense fallback={<Spin aria-label="读取工位模块" />}>
      <WorkstationsPage canManage={hasPermission(session, 'feedback:manage')} />
    </Suspense>
  }
  return <DeviceIndex session={session} />
}

function DeviceIndex({ session }: { session: AuthSession | null }) {
  const isPhone = usePhoneLayout()
  const [searchParams, setSearchParams] = useSearchParams()
  const canViewFeedback = canLinkFeedbackAndUpdates(session)
  const legacy = canViewFeedback && searchParams.get('view') === 'legacy'
  const machine = String(searchParams.get('machine') ?? '').trim()
  const exactMachine = !legacy && !!machine && searchParams.get('machineMatch') === 'exact'
  const component = legacy ? null : searchParams.get('componentType')
  const componentType = component === 'app' ? 'app' : component === 'plugin' ? 'plugin' : undefined
  const scope = JSON.stringify([machine, exactMachine, componentType, legacy])
  const [paging, setPaging] = useState({ scope, page: 1, pageSize: 50 })
  const page = paging.scope === scope ? paging.page : 1
  const resource = useDeviceList({
    machine, componentType, page, pageSize: paging.pageSize, machineMatch: exactMachine ? 'exact' : undefined,
  }, canViewFeedback, legacy)
  const { data, initialLoading, reload } = resource
  const title = legacy ? '待关联历史反馈' : '设备列表'

  const applyFilters = (filters: SearchValues) => {
    const next = new URLSearchParams()
    if (legacy) next.set('view', 'legacy')
    if (filters.machine) next.set('machine', filters.machine)
    if (filters.componentType) next.set('componentType', filters.componentType)
    if (exactMachine && machine === filters.machine) next.set('machineMatch', 'exact')
    setPaging((previous) => ({ ...previous, page: 1 }))
    if (next.toString() !== searchParams.toString()) setSearchParams(next)
    else if (page === 1) reload()
  }

  let records: ReactNode = null
  if (initialLoading) {
    records = <div role="status"><Spin size="small" /> 正在查询{title}…</div>
  } else if (data?.legacy) {
    records = data.items.length ? <LegacyMachineResults items={data.items} isPhone={isPhone} />
      : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={machine ? '未找到符合条件的待关联反馈' : '暂无待关联的历史反馈'} />
  } else if (data) {
    records = data.items.length ? (
      <DeviceListResults items={data.items} isPhone={isPhone}
        context={{ overviewSearch: searchParams.toString(), componentType,
          reloadAfterEdit: canViewFeedback && hasPermission(session, 'feedback:manage') ? reload : undefined }}
        canViewFeedback={canViewFeedback && data.items.some((device) => device.feedbackSummary != null)} />
    ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={data.total ? '当前页暂无设备' : '未找到符合条件的设备'} />
  }

  return (
    <Card
      className="client-devices"
      size={isPhone ? 'small' : 'default'}
      title={data ? `${title} · ${data.total} ${legacy ? '个机器名' : '台'}` : title}
      extra={<ResourceRefresh {...resource} label={legacy ? '刷新历史反馈' : '刷新客户端设备'} />}
    >
      <Flex vertical gap={16}>
        {canViewFeedback && <Flex gap={14} align="center" wrap>
          <Segmented aria-label="记录范围" value={legacy ? 'legacy' : 'devices'}
            options={[{ label: '客户端设备', value: 'devices' }, { label: '待关联历史反馈', value: 'legacy' }]}
            onChange={(value) => {
              const next = new URLSearchParams()
              if (value === 'legacy') next.set('view', 'legacy')
              if (machine) next.set('machine', machine)
              setSearchParams(next)
            }} />
          <Link to={workstationPath}>客户与工位</Link>
          <Link to={impactPath}>发布影响预演</Link>
        </Flex>}
        <DeviceUpdateFilters key={String(legacy)} machine={machine} componentType={componentType} hideComponent={legacy}
          placeholder={legacy ? '显示名或 Windows 机器名' : canViewFeedback ? '显示名、Windows 机器名或完整设备标识' : 'Windows 机器名或完整设备标识'}
          onSearch={applyFilters} onClear={() => applyFilters({ machine: '' })} />
        <Typography.Text type="secondary">
          {legacy ? '仅列出找不到同名设备或有多个候选的旧反馈。完整机器名只匹配一行时，旧反馈自动显示在「客户端设备」的「同名历史」中。'
            : <>{exactMachine && '按完整机器名查找候选设备 · '}{canViewFeedback && (componentType
              ? '仅显示有该组件更新记录的设备。' : '包含仅提交过反馈的设备。')}下载回执仅代表下载完成。</>}时间均为北京时间。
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
