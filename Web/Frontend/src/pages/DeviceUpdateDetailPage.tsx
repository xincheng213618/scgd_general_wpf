import { ArrowLeftOutlined } from '@ant-design/icons'
import { Card, Empty, Flex, List, Pagination, Segmented, Select, Spin, Tabs, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import type { ReactNode } from 'react'
import { Link, useLocation, useParams, useSearchParams } from 'react-router-dom'
import { DeviceDisplayNameEditor } from '../components/DeviceDisplayNameEditor'
import { HistoryResults, RequestResults, VersionResults } from '../components/DeviceUpdateResults'
import { DeviceUpdateTimeline } from '../components/DeviceUpdateTimeline'
import { FeedbackSubmitter } from '../components/FeedbackSubmitter'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getDeviceUpdateTimeline, getDeviceUpdateHistory, getDeviceUpdateOverview, getDeviceUpdateRequests, getDeviceVersionRecords, getFeedbackInbox, getGroupedDeviceFeedback } from '../services/admin'
import { ApiRequestError, AuthRequiredError } from '../services/request'
import type { DeviceUpdateHistoryQuery, FeedbackItem } from '../types/admin'
import type { AuthSession } from '../types/site'
import { deviceFeedbackPath, feedbackBeijingTime, feedbackDetailPath, feedbackStatusColors, feedbackStatusLabels } from '../utils/feedback'
import { canLinkFeedbackAndUpdates, hasPermission } from '../utils/permissions'
import { deviceStationLink } from '../utils/workstations'
import { deviceAppVersion, devicesOverviewPath, formatDeviceUpdateTime, normalizeUpdateDeviceId, pendingHistoryPath, updateDeviceIdentity } from '../utils/updateDevices'

const wrapText = { overflowWrap: 'anywhere' } as const
const tabs = {
  updates: { label: '更新历史', empty: '该设备暂无更新或运行版本记录' },
  versions: { label: '版本与 IP', empty: '该设备暂无主程序查版或安装记录' },
  history: { label: '下载回执', empty: '该设备暂无下载回执' },
  feedback: { label: '反馈', empty: '该设备暂无反馈' },
  legacy: { label: '同名历史', empty: '当前机器名暂无历史反馈' },
  requests: { label: '版本请求', empty: '该设备暂无版本请求' },
}
type DeviceView = keyof typeof tabs

function describeError(error: unknown, timedOut: boolean) {
  if (timedOut) return '查询超时，请重试。'
  if (error instanceof AuthRequiredError) return error.message
  if (error instanceof ApiRequestError && error.status === 403) return '当前账号没有查看这些记录的权限。'
  return '暂时无法读取记录，请重试。'
}

function useDeviceDetails(deviceId: string, canViewFeedback: boolean, groupBy: DeviceUpdateHistoryQuery['groupBy']) {
  const load = useCallback(async (signal: AbortSignal) => {
    const result = await getDeviceUpdateOverview({ machine: deviceId, groupBy, page: 1, pageSize: 1, includeUpdateSource: true }, canViewFeedback, signal)
    return result.items.find((item) => item.deviceId === deviceId || (groupBy && item.grouped)) ?? null
  }, [deviceId, canViewFeedback, groupBy])
  return useAsyncResource(true, load, { requestKey: `${deviceId}:${canViewFeedback}:${groupBy}`, describeError })
}

function useDeviceRecords(view: DeviceView, { machine, componentType, groupBy, page, pageSize }: DeviceUpdateHistoryQuery) {
  const load = useCallback(async (signal: AbortSignal) => {
    const query = { machine, componentType, groupBy, page, pageSize }
    if (view === 'updates') return { view, ...await getDeviceUpdateTimeline(query, signal) }
    if (view === 'versions') return { view, ...await getDeviceVersionRecords(query, signal) }
    if (view === 'history') return { view, ...await getDeviceUpdateHistory(query, signal) }
    if (view === 'requests') return { view, ...await getDeviceUpdateRequests(query, signal) }
    if (view === 'feedback' && groupBy) return { view, ...await getGroupedDeviceFeedback(query, signal) }
    const filter = view === 'legacy' ? { legacyMachine: machine } : { deviceId: machine }
    const { access, items, total, limit, offset } = await getFeedbackInbox({ ...filter, status: 'all', current: page, pageSize }, signal)
    const wrongScope = items.some((item) => view === 'legacy' ? !!item.update_device_id : item.update_device_id !== machine)
    if (access.scope !== 'all' || wrongScope) {
      throw new ApiRequestError('Feedback was not scoped to this device', 403, null)
    }
    return { view, items, total, page: Math.floor(offset / limit) + 1, pageSize: limit }
  }, [view, machine, componentType, groupBy, page, pageSize])
  return useAsyncResource(!!machine, load, {
    requestKey: JSON.stringify([view, machine, componentType, groupBy, page, pageSize]),
    describeError,
  })
}

function DeviceFeedbackResults({ items, session }: { items: FeedbackItem[]; session: AuthSession | null }) {
  return (
    <List<FeedbackItem> dataSource={items} rowKey="feedback_id" renderItem={(item) => (
      <List.Item>
        <Flex vertical gap={4} style={{ width: '100%', ...wrapText }}>
          <Link to={feedbackDetailPath('/admin/feedback', item.feedback_id)}>
            {item.message_preview || item.feedback_id}
          </Link>
          <Flex gap={8} align="center" wrap>
            <Tag color={feedbackStatusColors[item.status]}>{feedbackStatusLabels[item.status]}</Tag>
            <Typography.Text type="secondary">{feedbackBeijingTime(item.created_at)}</Typography.Text>
            <span>提交账号 · <FeedbackSubmitter item={item} session={session} /></span>
            {item.app_version && <Typography.Text type="secondary">上报版本 {item.app_version}</Typography.Text>}
          </Flex>
        </Flex>
      </List.Item>
    )} />
  )
}

function DeviceDetails({ deviceId, session }: { deviceId: string; session: AuthSession | null }) {
  const canViewFeedback = canLinkFeedbackAndUpdates(session)
  const isPhone = usePhoneLayout()
  const [searchParams, setSearchParams] = useSearchParams()
  const location = useLocation()
  const rawOverviewSearch: unknown = location.state?.overviewSearch
  const overviewSearch = new URLSearchParams(typeof rawOverviewSearch === 'string' ? rawOverviewSearch : '')
  const returnSearch = new URLSearchParams()
  for (const key of ['machine', 'componentType', 'machineMatch']) {
    const value = overviewSearch.get(key)
    if (value) returnSearch.set(key, value)
  }
  const returnState = { overviewSearch: returnSearch.toString() }
  const selected = searchParams.get('view')
  const groupBy = searchParams.get('groupBy') === 'machineIp' ? 'machineIp' : undefined
  const details = useDeviceDetails(deviceId, canViewFeedback, groupBy)
  const device = details.data
  const pending = device && pendingHistoryPath(device)
  const legacyCount = pending ? 0 : device?.feedbackSummary?.legacyCount ?? 0
  const feedbackMachine = canViewFeedback && !pending ? device?.machineName?.trim() : undefined
  const legacyPath = feedbackMachine ? deviceFeedbackPath({ legacyMachine: feedbackMachine }) : undefined
  const inFeedback = canViewFeedback && (selected === 'feedback' || selected === 'legacy')
  const onlyHistory = legacyCount > 0 && device?.feedbackSummary?.count === 0
  const showHistory = (selected === 'legacy' && !pending) || onlyHistory
  const view = inFeedback ? (showHistory ? 'legacy' : 'feedback')
    : selected === 'requests' || selected === 'history' || selected === 'versions' ? selected : 'updates'
  const inDiagnostics = view === 'history' || view === 'requests'
  const component = searchParams.get('componentType')
  const componentType = inDiagnostics && (component === 'app' || component === 'plugin') ? component : undefined
  // Resolve history-only devices before querying either feedback source.
  const resolvingFeedback = inFeedback && details.initialLoading
  const machine = resolvingFeedback ? '' : view === 'legacy' ? feedbackMachine ?? '' : deviceId
  const scope = JSON.stringify([view, machine, componentType, groupBy])
  const [paging, setPaging] = useState({ scope, page: 1, pageSize: 20 })
  const page = paging.scope === scope ? paging.page : 1
  const records = useDeviceRecords(view, { machine, componentType, groupBy, page, pageSize: paging.pageSize })
  const version = device && deviceAppVersion(device)
  const check = device?.fallbackCheckSource
  const identity = device && updateDeviceIdentity(device)
  const feedbackCount = device?.feedbackSummary?.count ?? (records.data?.view === 'feedback' ? records.data.total : undefined)
  const totalFeedback = (feedbackCount ?? 0) + legacyCount

  function selectView(nextView: DeviceView) {
    setSearchParams((previous) => {
      const next = new URLSearchParams(previous)
      if (nextView === 'updates') next.delete('view')
      else next.set('view', nextView)
      return next
    }, { state: returnState })
    setPaging((previous) => ({ ...previous, page: 1 }))
  }

  let content: ReactNode = null
  if (records.initialLoading || resolvingFeedback) {
    content = <div role="status"><Spin size="small" /> 正在读取记录…</div>
  } else if (view === 'legacy' && !machine) {
    content = <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="无法获取机器名，暂时无法查看同名历史" />
  } else if (records.data && !records.data.items.length) {
    content = <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={records.data.total ? '当前页暂无记录' : tabs[view].empty} />
  } else if (records.data?.view === 'updates') {
    content = <DeviceUpdateTimeline key={records.data.page} items={records.data.items} />
  } else if (records.data?.view === 'versions') {
    content = <VersionResults items={records.data.items} isPhone={isPhone} />
  } else if (records.data?.view === 'history') {
    content = <HistoryResults items={records.data.items} isPhone={isPhone} />
  } else if (records.data?.view === 'requests') {
    content = <RequestResults items={records.data.items} isPhone={isPhone} />
  } else if (records.data) {
    content = <DeviceFeedbackResults items={records.data.items} session={session} />
  }

  const panel = (
    <Flex vertical gap={16}>
      {view === 'versions' && (
        <Typography.Text type="secondary">
          每次主程序查版和安装各记一条，按接收时间倒序显示。旧回执缺少接收时间时显示安装完成时间。时间均为北京时间。
        </Typography.Text>
      )}
      {inFeedback && !resolvingFeedback && (
        <Flex align="baseline" gap={10} wrap>
          {!onlyHistory && (legacyCount > 0 || view === 'legacy') && (
            <Segmented aria-label="反馈来源" value={view} onChange={selectView} options={[
              { value: 'feedback', label: `按设备号 ${feedbackCount ?? 0}` },
              { value: 'legacy', label: `同名历史 ${legacyCount}` },
            ]} />
          )}
          {view === 'legacy' ? <>
            <Typography.Text type="secondary">这些反馈缺少设备号，仅按完整机器名匹配，可能来自同名电脑。</Typography.Text>
            {legacyPath && <Link to={legacyPath}>在收件箱查看</Link>}
          </> : pending ? (
            <Link to={pending}>有 {device?.legacyCandidateCount} 个同名候选，查看待关联历史反馈</Link>
          ) : (
            <Typography.Text type="secondary">{groupBy ? '按机器名和来源 IP 汇总。' : '以下反馈按设备标识匹配。'}提交账号仅代表当次反馈的提交人。</Typography.Text>
          )}
        </Flex>
      )}
      {inDiagnostics && (
        <Flex align="center" gap={12} wrap>
          <Segmented aria-label="诊断记录类型" value={view} onChange={selectView}
            options={[{ label: tabs.history.label, value: 'history' }, { label: tabs.requests.label, value: 'requests' }]} />
          <Select aria-label="组件" options={[{ value: 'app', label: '主程序' }, { value: 'plugin', label: '插件' }]}
            allowClear placeholder="全部组件" value={componentType} style={{ minWidth: 120 }} onChange={(value) => {
              setSearchParams((previous) => {
                const next = new URLSearchParams(previous)
                if (value) next.set('componentType', value)
                else next.delete('componentType')
                return next
              }, { state: returnState })
              setPaging((previous) => ({ ...previous, page: 1 }))
            }} />
        </Flex>
      )}
      <ResourceError {...records} />
      {content}
      {records.data && records.data.total > records.data.pageSize && (
        <Flex justify="space-between" align="center" gap={8} wrap>
          <Typography.Text type="secondary">共 {records.data.total} 条</Typography.Text>
          <Pagination current={records.data.page} pageSize={records.data.pageSize} total={records.data.total}
            simple={isPhone} showSizeChanger={!isPhone} pageSizeOptions={[20, 50, 100]}
            onChange={(current, pageSize) => setPaging((previous) => ({ scope, page: pageSize === previous.pageSize ? current : 1, pageSize }))} />
        </Flex>
      )}
    </Flex>
  )

  return (
    <Flex vertical gap={16} className="client-devices">
      <Card>
        <Flex vertical gap={12}>
          <Flex justify="space-between" align="center" gap={8} wrap>
            <Link to={{ pathname: devicesOverviewPath, search: returnSearch.toString() }}><ArrowLeftOutlined /> 返回设备列表</Link>
            <ResourceRefresh loading={details.loading || records.loading} updatedAt={records.updatedAt}
              reload={() => { details.reload(); records.reload() }} label="刷新设备详情" />
          </Flex>
          <Flex vertical gap={2} style={wrapText}>
            <Flex align="baseline" gap={12} wrap>
              <Typography.Title level={4} style={{ margin: 0 }}>{identity?.title || '设备详情'}</Typography.Title>
              {device && canViewFeedback && hasPermission(session, 'feedback:manage') && (
                <DeviceDisplayNameEditor key={device.machineName} device={device} reload={details.reload} />
              )}
              {version && <Tag color="blue">主程序版本 {version}</Tag>}
              {device?.feedbackOnly && <Tag>仅有反馈 · 运行版本暂无上报</Tag>}
            </Flex>
            {identity?.secondaryMachine && <Typography.Text type="secondary">机器名 {identity.secondaryMachine}</Typography.Text>}
            {check && (
              <Typography.Text type="secondary" copyable={{ text: check.reportIp }}>
                最近查版 IP {check.reportIp}{check.reportLocation && ` · ${check.reportLocation}`} · {formatDeviceUpdateTime(check.requestedAt)}（北京时间）
              </Typography.Text>
            )}
            <Typography.Text type="secondary" copyable={{ text: device?.deviceId ?? deviceId }}>更新设备标识 {device?.deviceId ?? deviceId}</Typography.Text>
            {device && canViewFeedback && <Link to={deviceStationLink(device.deviceId)}>
              {device.grouped ? '仅查看此设备号对应的工位' : '查看对应工位'}
            </Link>}
          </Flex>
          {details.initialLoading && <div role="status"><Spin size="small" /> 正在读取设备概况…</div>}
          <ResourceError {...details} />
        </Flex>
      </Card>
      <Card>
        <Tabs activeKey={inDiagnostics ? 'diagnostics' : inFeedback ? 'feedback' : view} onChange={(nextView) => {
          selectView(nextView === 'diagnostics' ? 'history' : nextView === 'feedback' ? 'feedback' : 'updates')
        }} items={[
          { key: 'updates', label: tabs.updates.label, children: view === 'updates' ? panel : null },
          { key: 'versions', label: tabs.versions.label, children: view === 'versions' ? panel : null },
          ...(canViewFeedback ? [{ key: 'feedback', label: totalFeedback ? `反馈 (${totalFeedback})` : '反馈', children: inFeedback ? panel : null }] : []),
          { key: 'diagnostics', label: '诊断记录', children: inDiagnostics ? panel : null },
        ]} />
      </Card>
    </Flex>
  )
}

export function DeviceUpdateDetailPage({ session }: { session: AuthSession | null }) {
  const { deviceId } = useParams()
  const normalizedId = normalizeUpdateDeviceId(deviceId)
  if (!normalizedId) return (
    <Card>
      <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="设备标识无效">
        <Link to={devicesOverviewPath}>返回设备列表</Link>
      </Empty>
    </Card>
  )
  return <DeviceDetails key={normalizedId} deviceId={normalizedId} session={session} />
}
