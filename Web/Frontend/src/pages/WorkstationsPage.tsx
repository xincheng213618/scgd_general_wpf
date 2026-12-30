import { ArrowLeftOutlined, PlusOutlined } from '@ant-design/icons'
import { Alert, App, Button, Card, Empty, Flex, Input, Pagination, Segmented, Select, Spin, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { UpdateResults } from '../components/DeviceUpdateResults'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { WorkstationDrawer } from '../components/WorkstationDrawer'
import { WorkstationEditor } from '../components/WorkstationEditors'
import { WorkstationImpact } from '../components/WorkstationImpact'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getStations } from '../services/workstations'
import type { StationSummary, WorkstationSaved } from '../types/workstations'
import { devicesOverviewPath, formatDeviceUpdateTime as time, normalizeUpdateDeviceId, updateDeviceDetailPath } from '../utils/updateDevices'
import { historicalReport, impactPath, shortDeviceId, stationImpactLink, workstationPath } from '../utils/workstations'
import './WorkstationsPage.css'

function DeviceList({ canManage, stationId, deviceId }: { canManage: boolean; stationId: string; deviceId?: string }) {
  const { message } = App.useApp()
  const mobile = usePhoneLayout()
  const [params, setParams] = useSearchParams()
  const [adding, setAdding] = useState(false)
  const [page, setPage] = useState(1)
  const [archived, setArchived] = useState(false)
  const [customer, setCustomer] = useState('')
  const [project, setProject] = useState('')
  const [query, setQuery] = useState('')
  const search = new URLSearchParams({ page: String(page), archived: String(archived), customer, project, query })
  if (deviceId) search.set('deviceId', deviceId)
  const key = search.toString()
  const load = useCallback((signal: AbortSignal) => getStations(key, signal), [key])
  const resource = useAsyncResource(true, load, { requestKey: key })
  const data = resource.data
  const groups = data?.groups ?? []
  const customers = [...new Set(groups.map((g) => g.customer))]
  const projects = [...new Set(groups.filter((g) => !customer || g.customer === customer).map((g) => g.project))]

  function selectStation(id: string, replace = false) {
    const next = new URLSearchParams(params)
    if (id) next.set('id', id)
    else next.delete('id')
    setParams(next, { replace })
  }
  function refresh() {
    if (page === 1) resource.reload()
    else setPage(1)
  }
  function created(result: WorkstationSaved) {
    setAdding(false)
    message.success('已建立工位档案')
    refresh()
    selectStation(result.id)
  }

  const identity = (station: StationSummary) => (
    <Flex vertical gap={3} className="station-cell">
      <button type="button" className="station-open" onClick={() => selectStation(station.id)}>{station.name}</button>
      <Typography.Text type="secondary">{station.customer} / {station.project}</Typography.Text>
    </Flex>
  )
  const device = (station: StationSummary) => station.deviceId
    ? <Link title={station.deviceId} to={updateDeviceDetailPath(station.deviceId)}>{shortDeviceId(station.deviceId)}</Link>
    : <Typography.Text type="secondary">未绑定</Typography.Text>
  const baseline = (station: StationSummary) => station.baselineVersion ? (
    <Flex vertical gap={3}>
      <Typography.Text>{station.baselineVersion} · {station.componentCount} 个组件</Typography.Text>
      <Typography.Text type="secondary">{station.acceptedOn} 验收</Typography.Text>
    </Flex>
  ) : <Typography.Text type="secondary">{archived ? '见档案历史' : '尚未验收'}</Typography.Text>
  const report = (station: StationSummary) => station.reportedVersion ? (
    <Flex vertical gap={3}>
      <span>{station.reportedVersion} {station.reportedPeriod !== 'after'
        ? <Tag>{historicalReport(station.reportedPeriod)}</Tag>
        : station.baselineVersion && station.baselineVersion !== station.reportedVersion && <Tag color="gold">与验收版不同</Tag>}</span>
      <Typography.Text type="secondary">{time(station.reportedAt)}</Typography.Text>
    </Flex>
  ) : <Typography.Text type="secondary">暂无运行上报</Typography.Text>
  const actions = (station: StationSummary) => (
    <Flex gap={12} wrap>
      <button type="button" className="station-open" onClick={() => selectStation(station.id)}>查看档案</button>
      {!archived && station.baselineVersion && <Link to={stationImpactLink(station.id)}>预演影响</Link>}
    </Flex>
  )

  return (
    <Card size={mobile ? 'small' : 'default'} title={`${archived ? '归档' : '在用'}工位${data ? ' · ' + data.total : ''}`}
      extra={<ResourceRefresh {...resource} label="刷新工位列表" />}>
      <Flex vertical gap={14}>
        <Flex justify="space-between" align="center" wrap gap={10}>
          <Segmented aria-label="档案状态" value={archived ? 'archived' : 'active'}
            options={[{ label: '在用', value: 'active' }, { label: '已归档', value: 'archived' }]}
            onChange={(value) => { setArchived(value === 'archived'); setPage(1); setCustomer(''); setProject('') }} />
          {canManage && !archived && <Button type="primary" icon={<PlusOutlined />} onClick={() => setAdding(true)}>新建工位</Button>}
        </Flex>
        {deviceId && <Alert type="info" message="仅查找与以下设备号明确关联的工位"
          description={<Typography.Text copyable>{deviceId}</Typography.Text>} action={<Link to={workstationPath}>全部工位</Link>} />}
        <Flex gap={10} wrap align="center">
          <Select className="station-filter" aria-label="筛选客户" allowClear showSearch placeholder="全部客户"
            value={customer || undefined} options={customers.map((value) => ({ value }))}
            onChange={(value) => { setCustomer(value ?? ''); setProject(''); setPage(1) }} />
          <Select className="station-filter" aria-label="筛选项目" allowClear showSearch placeholder="全部项目"
            value={project || undefined} options={projects.map((value) => ({ value }))}
            onChange={(value) => { setProject(value ?? ''); setPage(1) }} />
          <Input.Search allowClear maxLength={120} className="station-query" aria-label="搜索工位" placeholder="客户、项目、工位或设备号"
            loading={resource.loading} onSearch={(value) => { setQuery(value.trim()); setPage(1) }} />
        </Flex>
        <Typography.Text type="secondary">
          {archived ? '归档已释放原设备号，验收清单保留在档案历史。' :
            `按现场验收记录比较最近一次主程序成功查版上报。${data ? '当前筛选中已有 ' + data.accepted + ' 个工位登记基线。' : ''}`}
          时间均为北京时间。{data?.moreGroups && '筛选框仅列前 300 组，其余可用关键词搜索。'}
        </Typography.Text>
        <ResourceError {...resource} />
        {resource.initialLoading && <Spin aria-label="读取工位列表" />}
        {data && (data.items.length > 0 ? <>
          <UpdateResults items={data.items} rowKey={(s) => s.id} isPhone={mobile}
            columns={[
              { title: '工位 / 客户与项目', key: 'station', width: 240, render: (_, s) => identity(s) },
              { title: archived ? '原设备号' : '更新设备号', key: 'device', render: (_, s) => device(s) },
              { title: '验收基线', key: 'baseline', render: (_, s) => baseline(s) },
              ...(archived ? [] : [{ title: '最近上报主程序', key: 'report', render: (_: unknown, s: StationSummary) => report(s) }]),
              { title: '操作', key: 'actions', render: (_, s) => actions(s) },
            ]}
            renderPhone={(s) => (
              <Flex vertical gap={8} style={{ width: '100%' }}>
                {identity(s)}{device(s)}{baseline(s)}{!archived && report(s)}{actions(s)}
              </Flex>
            )} />
          <Pagination current={page} pageSize={data.pageSize} total={data.total} hideOnSinglePage
            showSizeChanger={false} simple={mobile} onChange={setPage} />
        </> : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={deviceId
          ? '没有绑定这个设备号的工位档案' : archived ? '未找到归档工位' : '暂无符合条件的工位，档案需手动建立'} />)}
      </Flex>
      {adding && <WorkstationEditor groups={groups} deviceId={deviceId} onClose={() => setAdding(false)} onSaved={created} />}
      {stationId && <WorkstationDrawer id={stationId} key={stationId} canManage={canManage} groups={groups}
        onChange={refresh} onClose={() => selectStation('', true)} />}
    </Card>
  )
}

export function WorkstationsPage({ canManage }: { canManage: boolean }) {
  const [params] = useSearchParams()
  const impact = params.get('view') === 'impact'
  const id = params.get('id') ?? ''
  const device = normalizeUpdateDeviceId(params.get('deviceId'))
  if ((params.has('id') && !/^[a-f0-9]{32}$/.test(id)) || (params.has('deviceId') && !device)) {
    return <Alert type="error" showIcon message="工位或设备编号无效" action={<Link to={workstationPath}>返回工位列表</Link>} />
  }
  return (
    <Flex vertical gap={14} className="client-devices station-page">
      <Flex justify="space-between" gap={14} align="center" wrap>
        <Link to={devicesOverviewPath}><ArrowLeftOutlined /> 返回设备列表</Link>
        {impact ? <Link to={workstationPath}>客户与工位</Link> : <Link to={impactPath}>发布影响预演</Link>}
      </Flex>
      {impact ? <WorkstationImpact key={id} id={id} /> : <DeviceList canManage={canManage} stationId={id} deviceId={device} />}
    </Flex>
  )
}
