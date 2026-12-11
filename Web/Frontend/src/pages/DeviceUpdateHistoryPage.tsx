import { Card, Empty, Flex, Pagination, Spin, Tabs, Typography } from 'antd'
import { useCallback, useState } from 'react'
import type { ReactNode } from 'react'
import { Navigate, useLocation, useSearchParams } from 'react-router-dom'
import { DeviceUpdateFilters } from '../components/DeviceUpdateFilters'
import { HistoryResults, RequestResults } from '../components/DeviceUpdateResults'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getDeviceUpdateHistory, getDeviceUpdateRequests } from '../services/admin'
import { ApiRequestError, AuthRequiredError } from '../services/request'
import type { DeviceUpdateHistoryQuery } from '../types/admin'
import { devicesOverviewPath } from '../utils/updateDevices'

type HistoryView = 'history' | 'requests'
type SearchValues = Pick<DeviceUpdateHistoryQuery, 'machine' | 'componentType'>

const historyViews: HistoryView[] = ['history', 'requests']
const tabDetails = {
  history: {
    label: '下载成功',
    description: '支持回执的客户端在下载并校验完成后自动上报，含后台预下载。直接使用本地包或缓存时跳过回执。点击完整设备标识可区分同名机器。',
    empty: '未找到下载成功记录',
  },
  requests: {
    label: '版本请求',
    description: '分段下载请求可能只显示每日来源代号，同一网络出口可共用该代号。按设备核对已完成下载，请切换到「下载成功」。',
    empty: '未找到版本请求',
  },
}

function describeError(error: unknown, timedOut: boolean) {
  if (timedOut) return '查询超时，请重试。'
  if (error instanceof AuthRequiredError) return error.message
  if (error instanceof ApiRequestError) {
    if (error.status === 403) return '当前账号缺少更新记录的查看权限（updates:history:read）。'
    if (error.status === 400) return '查询条件无效，请检查机器名、设备标识或来源代号。'
  }
  return '暂时无法读取记录，请重试。'
}

function useDeviceUpdateRecords(view: HistoryView, { machine, componentType, page, pageSize }: DeviceUpdateHistoryQuery) {
  const load = useCallback(async (signal: AbortSignal) => {
    const query = { machine, componentType, page, pageSize }
    if (view === 'history') return { view, ...await getDeviceUpdateHistory(query, signal) }
    return { view, ...await getDeviceUpdateRequests(query, signal) }
  }, [view, machine, componentType, page, pageSize])
  return useAsyncResource(true, load, {
    requestKey: JSON.stringify([view, machine, componentType, page, pageSize]),
    describeError,
  })
}

function UpdateHistoryRecords() {
  const isPhone = usePhoneLayout()
  const [searchParams, setSearchParams] = useSearchParams()
  const view = searchParams.get('view') === 'requests' ? 'requests' : 'history'
  const machine = String(searchParams.get('machine') ?? '').trim()
  const component = searchParams.get('componentType')
  const componentType = component === 'app' ? 'app' : component === 'plugin' ? 'plugin' : undefined
  const scope = JSON.stringify([view, machine, componentType])
  const [paging, setPaging] = useState({ scope, page: 1, pageSize: 50 })
  const page = paging.scope === scope ? paging.page : 1
  const resource = useDeviceUpdateRecords(view, { machine, componentType, page, pageSize: paging.pageSize })
  const { data, initialLoading, reload } = resource

  const applyFilters = (nextView: HistoryView, filters: SearchValues) => {
    const next = new URLSearchParams()
    if (nextView !== 'history') next.set('view', nextView)
    if (filters.machine) next.set('machine', filters.machine)
    if (filters.componentType) next.set('componentType', filters.componentType)
    setPaging((previous) => ({ ...previous, page: 1 }))
    if (next.toString() !== searchParams.toString()) setSearchParams(next)
    else if (page === 1) reload()
  }
  const filterDevice = (deviceId: string) => applyFilters(view, { machine: deviceId, componentType })

  let records: ReactNode = null
  if (initialLoading) {
    records = <div role="status"><Spin /> 正在查询记录…</div>
  } else if (data && !data.items.length) {
    records = <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={data.total ? '当前页暂无记录' : tabDetails[view].empty} />
  } else if (data?.view === 'history') {
    records = <HistoryResults items={data.items} onFilter={filterDevice} isPhone={isPhone} />
  } else if (data) {
    records = <RequestResults items={data.items} onFilter={filterDevice} isPhone={isPhone} />
  }

  const results = (
    <Flex vertical gap={16}>
      <Flex align="start" justify="space-between" gap={12} wrap>
        <Typography.Text type="secondary" style={{ flex: '1 1 320px' }}>{tabDetails[view].description}</Typography.Text>
        <ResourceRefresh {...resource} />
      </Flex>
      <ResourceError {...resource} />
      {records}
      {data && data.total > 0 && (
        <Flex gap={12} justify="space-between" align="center" wrap>
          <Typography.Text type="secondary">共 {data.total} 条</Typography.Text>
          <Pagination current={data.page} pageSize={data.pageSize} total={data.total}
            simple={isPhone} showSizeChanger={!isPhone} pageSizeOptions={[20, 50, 100]}
            onChange={(nextPage, pageSize) => setPaging((previous) => ({ scope, page: pageSize === previous.pageSize ? nextPage : 1, pageSize }))} />
        </Flex>
      )}
    </Flex>
  )

  return (
    <Card>
      <Tabs activeKey={view}
        tabBarExtraContent={<DeviceUpdateFilters machine={machine} componentType={componentType}
          placeholder={view === 'requests' ? '机器名、设备标识或来源代号' : 'Windows 机器名或完整设备标识'}
          onSearch={(filters) => applyFilters(view, filters)} onClear={() => applyFilters(view, { machine: '' })} />}
        onChange={(next) => {
          if (next === 'history' || next === 'requests') applyFilters(next, { machine, componentType })
        }}
        items={historyViews.map((key) => ({ key, label: tabDetails[key].label, children: view === key ? results : null }))}
      />
    </Card>
  )
}

export function DeviceUpdateHistoryPage() {
  const { search, hash } = useLocation()
  const params = new URLSearchParams(search)
  if (params.get('view') === 'devices') {
    params.delete('view')
    return <Navigate to={{ pathname: devicesOverviewPath, search: params.toString(), hash }} replace />
  }
  return <UpdateHistoryRecords />
}
