import { ArrowLeftOutlined } from '@ant-design/icons'
import { Card, Descriptions, Empty, Flex, List, Pagination, Select, Spin, Tabs, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import type { ReactNode } from 'react'
import { Link, useLocation, useParams, useSearchParams } from 'react-router-dom'
import { HistoryResults, LatestDeviceDownload, RequestResults } from '../components/DeviceUpdateResults'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getDeviceUpdateHistory, getDeviceUpdateOverview, getDeviceUpdateRequests, getFeedbackInbox } from '../services/admin'
import { ApiRequestError, AuthRequiredError } from '../services/request'
import type { DeviceUpdateHistoryQuery, FeedbackItem } from '../types/admin'
import type { AuthSession } from '../types/site'
import { deviceFeedbackPath, feedbackBeijingTime, feedbackDetailPath, feedbackStatusColors, feedbackStatusLabels } from '../utils/feedback'
import { canLinkFeedbackAndUpdates } from '../utils/permissions'
import { devicesOverviewPath, normalizeUpdateDeviceId } from '../utils/updateDevices'

const wrapText = { overflowWrap: 'anywhere' } as const
const tabs = {
  history: { label: '下载成功', empty: '该设备暂无下载回执' },
  feedback: { label: '反馈', empty: '该设备暂无反馈' },
  requests: { label: '版本请求', empty: '该设备暂无版本请求' },
}
type DeviceView = keyof typeof tabs

function describeError(error: unknown, timedOut: boolean) {
  if (timedOut) return '查询超时，请重试。'
  if (error instanceof AuthRequiredError) return error.message
  if (error instanceof ApiRequestError && error.status === 403) return '当前账号没有查看这些记录的权限。'
  return '暂时无法读取记录，请重试。'
}

function useDeviceDetails(deviceId: string, canViewFeedback: boolean) {
  const load = useCallback(async (signal: AbortSignal) => {
    const result = await getDeviceUpdateOverview({ machine: deviceId, page: 1, pageSize: 1 }, canViewFeedback, signal)
    return result.items.find((item) => item.deviceId === deviceId) ?? null
  }, [deviceId, canViewFeedback])
  return useAsyncResource(true, load, { requestKey: `${deviceId}:${canViewFeedback}`, describeError })
}

function useDeviceRecords(view: DeviceView, { machine, componentType, page, pageSize }: DeviceUpdateHistoryQuery) {
  const load = useCallback(async (signal: AbortSignal) => {
    const query = { machine, componentType, page, pageSize }
    if (view === 'history') return { view, ...await getDeviceUpdateHistory(query, signal) }
    if (view === 'requests') return { view, ...await getDeviceUpdateRequests(query, signal) }
    const { access, items, total, limit, offset } = await getFeedbackInbox({ deviceId: machine, status: 'all', current: page, pageSize }, signal)
    if (access.scope !== 'all' || items.some((item) => item.update_device_id !== machine)) {
      throw new ApiRequestError('Feedback was not scoped to this device', 403, null)
    }
    return { view, items, total, page: Math.floor(offset / limit) + 1, pageSize: limit }
  }, [view, machine, componentType, page, pageSize])
  return useAsyncResource(true, load, {
    requestKey: JSON.stringify([view, machine, componentType, page, pageSize]),
    describeError,
  })
}

function DeviceFeedbackResults({ items }: { items: FeedbackItem[] }) {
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
            {item.app_version && <Typography.Text type="secondary">上报版本 {item.app_version}</Typography.Text>}
          </Flex>
        </Flex>
      </List.Item>
    )} />
  )
}

function DeviceDetails({ deviceId, canViewFeedback }: { deviceId: string; canViewFeedback: boolean }) {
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
  const view = selected === 'feedback' && canViewFeedback ? 'feedback' : selected === 'requests' ? 'requests' : 'history'
  const component = searchParams.get('componentType')
  const componentType = component === 'app' ? 'app' : component === 'plugin' ? 'plugin' : undefined
  const scope = JSON.stringify([view, componentType])
  const [paging, setPaging] = useState({ scope, page: 1, pageSize: 20 })
  const page = paging.scope === scope ? paging.page : 1
  const details = useDeviceDetails(deviceId, canViewFeedback)
  const records = useDeviceRecords(view, { machine: deviceId, componentType: view === 'feedback' ? undefined : componentType, page, pageSize: paging.pageSize })
  const device = details.data
  const activeViews: DeviceView[] = canViewFeedback ? ['history', 'feedback', 'requests'] : ['history', 'requests']
  const feedbackCount = device?.feedbackSummary?.count ?? (records.data?.view === 'feedback' ? records.data.total : undefined)
  const feedbackMachine = device?.machineName || (records.data?.view === 'feedback' ? records.data.items[0]?.machine_name : undefined)
  const legacyPath = canViewFeedback && feedbackMachine ? deviceFeedbackPath({ legacyMachine: feedbackMachine }) : undefined
  const legacyCount = device?.feedbackSummary?.legacyCount

  let content: ReactNode = null
  if (records.initialLoading) {
    content = <div role="status"><Spin size="small" /> 正在读取记录…</div>
  } else if (records.data && !records.data.items.length) {
    content = <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={records.data.total ? '当前页暂无记录' : tabs[view].empty} />
  } else if (records.data?.view === 'history') {
    content = <HistoryResults items={records.data.items} isPhone={isPhone} />
  } else if (records.data?.view === 'requests') {
    content = <RequestResults items={records.data.items} isPhone={isPhone} />
  } else if (records.data) {
    content = <DeviceFeedbackResults items={records.data.items} />
  }

  const panel = (
    <Flex vertical gap={16}>
      <Flex align="center" gap={8} wrap>
        {view === 'feedback' && legacyPath && (
          <Link to={legacyPath} title="按机器名查看未关联设备的历史反馈">
            {typeof legacyCount === 'number' ? `同名历史 ${legacyCount} 条` : '查看同名历史反馈'}
          </Link>
        )}
        {view !== 'feedback' && (
          <Flex align="center" gap={8}>
            <Typography.Text>组件</Typography.Text>
            <Select aria-label="组件" options={[{ value: 'app', label: '主程序' }, { value: 'plugin', label: '插件' }]}
              allowClear placeholder="全部" value={componentType} style={{ minWidth: 120 }} onChange={(value) => {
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
        <div style={{ marginInlineStart: 'auto' }}><ResourceRefresh {...records} label="刷新设备记录" /></div>
      </Flex>
      <ResourceError {...records} />
      {content}
      {records.data && records.data.total > 0 && (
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
    <Flex vertical gap={16}>
      <Card>
        <Flex vertical gap={12}>
          <Flex justify="space-between" align="center" gap={8} wrap>
            <Link to={{ pathname: devicesOverviewPath, search: returnSearch.toString() }}><ArrowLeftOutlined /> 返回设备列表</Link>
            <ResourceRefresh {...details} label="刷新设备概况" />
          </Flex>
          <Flex vertical gap={2} style={wrapText}>
            <Typography.Title level={4} style={{ margin: 0 }}>{device?.machineName || '设备详情'}</Typography.Title>
            <Typography.Text type="secondary" copyable={{ text: deviceId }}>设备标识 {deviceId}</Typography.Text>
          </Flex>
          {details.initialLoading && <div role="status"><Spin size="small" /> 正在读取设备概况…</div>}
          <ResourceError {...details} />
          {details.hasResult && (
            <Descriptions size="small" column={isPhone ? 1 : 3}>
              <Descriptions.Item label="最近上报的主程序版本">{device?.lastReportedAppVersion || '—'}</Descriptions.Item>
              <Descriptions.Item label="最近主程序下载（北京时间）"><LatestDeviceDownload download={device?.latestDownload ?? null} /></Descriptions.Item>
              {canViewFeedback && typeof feedbackCount === 'number' && <Descriptions.Item label="反馈">{feedbackCount} 条</Descriptions.Item>}
            </Descriptions>
          )}
        </Flex>
      </Card>
      <Card>
        <Tabs activeKey={view} onChange={(nextView) => {
          setSearchParams((previous) => {
            const next = new URLSearchParams(previous)
            if (nextView === 'history') next.delete('view')
            else next.set('view', nextView)
            return next
          }, { state: returnState })
          setPaging((previous) => ({ ...previous, page: 1 }))
        }} items={activeViews.map((key) => ({ key, label: tabs[key].label, children: view === key ? panel : null }))} />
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
  return <DeviceDetails key={normalizedId} deviceId={normalizedId} canViewFeedback={canLinkFeedbackAndUpdates(session)} />
}
