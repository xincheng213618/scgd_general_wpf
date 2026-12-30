import { Alert, App, Button, Descriptions, Drawer, Empty, Flex, Pagination, Popconfirm, Spin, Tabs, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { Link } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getStation, updateStation } from '../services/workstations'
import type {
  AcceptanceBaseline, ProjectGroup, WorkstationDetail, WorkstationRevision, WorkstationSaved,
} from '../types/workstations'
import { deviceFeedbackPath } from '../utils/feedback'
import { formatDeviceUpdateTime as time, updateDeviceDetailPath } from '../utils/updateDevices'
import { historicalReport, stationFields, stationImpactLink, stationTitle } from '../utils/workstations'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'
import { AcceptanceEditor, WorkstationEditor } from './WorkstationEditors'

const actions = { create: '建立档案', accept: '登记验收', edit: '修改档案', archive: '归档工位', restore: '恢复工位' }

function DeviceLinks({ deviceId }: { deviceId: string | null }) {
  const feedback = deviceId && deviceFeedbackPath({ deviceId })
  return deviceId ? (
    <Flex vertical gap={4}>
      <Typography.Text copyable>{deviceId}</Typography.Text>
      <Flex gap={12} wrap>
        <Link to={updateDeviceDetailPath(deviceId)}>设备更新历史</Link>
        {feedback && <Link to={feedback}>同设备反馈</Link>}
      </Flex>
    </Flex>
  ) : <Typography.Text type="secondary">暂未绑定</Typography.Text>
}

function Baseline({ value }: { value: AcceptanceBaseline }) {
  return (
    <Descriptions column={1} size="small" bordered>
      <Descriptions.Item label="验收日期">{value.acceptedOn}</Descriptions.Item>
      <Descriptions.Item label="主程序">{value.appVersion}</Descriptions.Item>
      <Descriptions.Item label="组件清单">
        {value.components.length
          ? <Flex vertical gap={5}>{value.components.map((c) => <span key={c.id}>
            <Tag color={c.kind === 'project' ? 'blue' : undefined}>{c.kind === 'project' ? '项目包' : '插件'}</Tag>
            {c.id} · {c.version}
          </span>)}</Flex> : '未登记组件'}
      </Descriptions.Item>
      <Descriptions.Item label="模板标识">{value.templates.join('、') || '未登记'}</Descriptions.Item>
      {value.notes && <Descriptions.Item label="验收记录"><span className="station-note">{value.notes}</span></Descriptions.Item>}
    </Descriptions>
  )
}

function Revision({ entry }: { entry: WorkstationRevision }) {
  return (
    <details className="station-history-entry">
      <summary>#{entry.revision} · {actions[entry.action]} · {entry.actor} · {time(entry.recordedAt)}</summary>
      <Flex vertical gap={8}>
        <Typography.Text strong>{stationTitle(entry.profile)}</Typography.Text>
        <DeviceLinks deviceId={entry.profile.deviceId} />
        {entry.profile.notes && <span className="station-note">{entry.profile.notes}</span>}
        {entry.baseline && <Baseline value={entry.baseline} />}
      </Flex>
    </details>
  )
}

function Reports({ station }: { station: WorkstationDetail }) {
  const { reportedAt, reportedMachine, reportedVersion, installs, baseline } = station
  const changed = station.reportedPeriod === 'after' && baseline && reportedVersion && baseline.appVersion !== reportedVersion
  return (
    <Flex vertical gap={14}>
      <Typography.Text type="secondary">
        本次绑定 {time(station.boundAt)}{baseline && ' · 验收登记 ' + time(baseline.recordedAt)}。
        早于绑定或验收登记的记录仅供追溯。运行上报和安装回执不能确认设备此刻的全部版本。
      </Typography.Text>
      <div>
        <Typography.Text strong>最近成功查版上报</Typography.Text>
        <div>{reportedVersion ? <>
          {station.reportedPeriod !== 'after' && <Tag>{historicalReport(station.reportedPeriod)}</Tag>}
          {reportedMachine || '机器名未知'} · {reportedVersion} · {time(reportedAt)}
        </> : '暂无主程序运行上报'}</div>
      </div>
      {changed && <Alert type="warning" showIcon message={`验收版 ${baseline.appVersion}，最近上报 ${reportedVersion}，请核对使用的版本和时间。`} />}
      <Typography.Text strong>各组件最近一次安装回执</Typography.Text>
      {!installs.length && <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无安装回执" />}
      {installs.map((item) => {
        const earlier = item.kind === 'app' ? baseline?.appVersion
          : baseline?.components.find((c) => c.id.toLowerCase() === item.componentId.toLowerCase())?.version
        return (
          <Flex key={item.kind + item.componentId} vertical gap={2} className="station-line">
            <span>{item.kind === 'app' ? '主程序' : item.componentId} · {item.version} {item.period !== 'after'
              ? <Tag>{historicalReport(item.period)}</Tag>
              : earlier ? earlier !== item.version && <Tag color="gold">验收版 {earlier}</Tag>
                : <Tag>无验收记录</Tag>}</span>
            <Typography.Text type="secondary">安装完成 {time(item.completedAt)} · 回执接收 {time(item.receivedAt)}</Typography.Text>
          </Flex>
        )
      })}
      {station.moreInstalls && <Typography.Text type="secondary">仅显示最近 65 项，可在设备更新历史查看完整记录。</Typography.Text>}
    </Flex>
  )
}

export function WorkstationDrawer({ id, groups, canManage, onChange, onClose }: {
  id: string; groups: ProjectGroup[]; canManage: boolean; onChange: () => void; onClose: () => void
}) {
  const { message } = App.useApp()
  const [page, setPage] = useState(1)
  const [tab, setTab] = useState('baseline')
  const [editing, setEditing] = useState<{ kind: 'profile' | 'baseline'; station: WorkstationDetail } | null>(null)
  const [archiving, setArchiving] = useState(false)
  const load = useCallback((signal: AbortSignal) => getStation(id, page, signal), [id, page])
  const resource = useAsyncResource(true, load, { requestKey: `${id}:${page}` })
  const station = resource.data

  function saved(result: WorkstationSaved) {
    setEditing(null)
    if (result.action === 'unchanged') return
    message.success(actions[result.action] + '成功')
    setTab('baseline')
    onChange()
    if (page !== 1) setPage(1)
    else resource.reload()
  }

  async function archive(item: WorkstationDetail) {
    setArchiving(true)
    try {
      saved(await updateStation(item.id, item.revision, { ...stationFields(item), archived: true }))
    } catch (e) {
      message.error(e instanceof Error ? e.message : '归档失败，请刷新')
      resource.reload()
    } finally {
      setArchiving(false)
    }
  }

  return (
    <Drawer open title="工位档案" onClose={onClose} width="min(750px, 100vw)" className="station-drawer"
      maskClosable={!editing && !archiving} keyboard={!editing && !archiving} closable={!archiving}>
      <Flex vertical gap={12}>
        <ResourceRefresh {...resource} label="刷新工位档案" disabled={!!editing || archiving} />
        <ResourceError {...resource} />
        {resource.initialLoading && <Spin aria-label="读取工位档案" />}
        {station && <>
          <Typography.Title level={4} style={{ margin: 0 }}>{stationTitle(station)}</Typography.Title>
          <Flex gap={10} wrap align="center">
            {station.archived && <Tag>已归档</Tag>}
            {canManage && <>
              <Button disabled={archiving} onClick={() => setEditing({ kind: 'profile', station })}>{station.archived ? '恢复工位' : '编辑档案'}</Button>
              {!station.archived && <>
                <Button type="primary" disabled={archiving} onClick={() => setEditing({ kind: 'baseline', station })}>登记验收基线</Button>
                <Popconfirm title="归档工位？" description="归档后释放设备号，保留全部历史。恢复时须重新核对验收基线。"
                  okText="归档" cancelText="取消" onConfirm={() => archive(station)}>
                  <Button loading={archiving}>归档</Button>
                </Popconfirm>
              </>}
            </>}
            {!station.archived && station.baseline && <Link to={stationImpactLink(id)}>预演发布影响</Link>}
          </Flex>
          <Descriptions column={1} size="small">
            <Descriptions.Item label={station.archived ? '原设备号' : '更新设备号'}><DeviceLinks deviceId={station.deviceId} /></Descriptions.Item>
            {station.notes && <Descriptions.Item label="工位备注"><span className="station-note">{station.notes}</span></Descriptions.Item>}
          </Descriptions>
          <Tabs activeKey={station.archived ? 'history' : !station.deviceId && tab === 'reports' ? 'baseline' : tab} onChange={setTab} items={[
            ...(!station.archived ? [{
              key: 'baseline', label: '验收基线', children: station.baseline ? (
                <Flex vertical gap={10}>
                  <Typography.Text type="secondary">#{station.baseline.revision} · {station.baseline.actor} 登记于 {time(station.baseline.recordedAt)}</Typography.Text>
                  <Baseline value={station.baseline} />
                </Flex>
              ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无当前验收基线，请按现场核对结果登记" />,
            }] : []),
            ...(!station.archived && station.deviceId ? [
              { key: 'reports', label: '设备上报与差异', children: <Reports station={station} /> },
            ] : []),
            { key: 'history', label: `档案历史（${station.revision}）`, children: (
              <Flex vertical gap={10}>
                {station.history.map((entry) => <Revision key={entry.revision} entry={entry} />)}
                <Pagination current={page} pageSize={station.pageSize} total={station.revision}
                  showSizeChanger={false} onChange={setPage} hideOnSinglePage />
              </Flex>
            ) },
          ]} />
        </>}
      </Flex>
      {editing?.kind === 'profile' && <WorkstationEditor current={editing.station} groups={groups} onClose={() => setEditing(null)} onSaved={saved} />}
      {editing?.kind === 'baseline' && <AcceptanceEditor station={editing.station} onClose={() => setEditing(null)} onSaved={saved} />}
    </Drawer>
  )
}
