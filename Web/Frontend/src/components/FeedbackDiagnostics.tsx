import { BarChartOutlined, ReloadOutlined } from '@ant-design/icons'
import { Alert, Button, Flex, Modal, Pagination, Select, Spin, Tag } from 'antd'
import { useCallback, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getFeedbackDetail, getFeedbackInbox } from '../services/admin'
import {
  getFeedbackDiagnostics, type CameraSummary, type DiagnosticOptions, type DiagnosticReport,
  type DiagnosticSource, type ExportStatus, type Statistic,
} from '../services/feedbackDiagnostics'
import { feedbackBeijingTime } from '../utils/feedback'
import { conditionName, exportLabels, timingAdvice } from '../utils/feedbackDiagnostics'
import { FeedbackTiming } from './FeedbackTiming'
import './FeedbackDiagnostics.css'

type Target = DiagnosticSource & { deviceId?: string }

export function FeedbackDiagnostics({ feedbackId, filename, deviceId }: Target) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <Button type="link" icon={<BarChartOutlined />} aria-haspopup="dialog" onClick={() => setOpen(true)}>分析</Button>
      <Modal open={open} onCancel={() => setOpen(false)} destroyOnHidden width={980} centered footer={null}
        title={<div className="diagnostic-title">诊断分析 <bdi title={filename}>{filename}</bdi></div>}
        className="diagnostic-modal">
        {open && <Analysis feedbackId={feedbackId} filename={filename} deviceId={deviceId} />}
      </Modal>
    </>
  )
}

function BaselinePicker({ deviceId, feedbackId, choose }: {
  deviceId: string
  feedbackId: string
  choose: (value: DiagnosticSource) => void
}) {
  const [page, setPage] = useState(1)
  const [selected, setSelected] = useState<string>()
  const load = useCallback(async (signal: AbortSignal) => {
    const result = await getFeedbackInbox({ queue: true, deviceId, focus: 'has_files', current: page, pageSize: 20 }, signal)
    if (result.items.some((item) => item.update_device_id !== deviceId)) throw new Error('未能核对设备号，请刷新后重试。')
    return result
  }, [deviceId, page])
  const list = useAsyncResource(true, load, { requestKey: deviceId + ':' + page })
  const loadFiles = useCallback(async (signal: AbortSignal) => {
    const detail = await getFeedbackDetail(selected!, signal)
    if (detail.feedback_id !== selected || detail.update_device_id !== deviceId || detail.access.scope !== 'all') {
      throw new Error('无法确认同一设备的反馈，请重新选择。')
    }
    return detail.attachments.filter((file) => /\.zip$/i.test(file.name))
  }, [deviceId, selected])
  const files = useAsyncResource(!!selected, loadFiles, { requestKey: selected })
  return (
    <div className="diagnostic-picker">
      <Flex wrap gap={8} align="center">
        <Select placeholder="选择同一设备的其他反馈" aria-label="选择对照反馈" loading={list.loading}
          value={selected} onChange={setSelected} showSearch optionFilterProp="label" className="diagnostic-select"
          notFoundContent={list.loading ? <Spin size="small" /> : '本页无其他含附件的反馈'}
          options={list.data?.items.filter((item) => item.feedback_id !== feedbackId).map((item) => ({
            value: item.feedback_id, label: [feedbackBeijingTime(item.created_at), item.app_version || '版本未知',
              item.message_preview || item.feedback_id].join(' · '),
          }))} />
        <Pagination size="small" simple hideOnSinglePage total={list.data?.total} current={page}
          pageSize={20} onChange={(next) => { setSelected(undefined); setPage(next) }} showSizeChanger={false} />
      </Flex>
      {(list.error || files.error) && <Alert type="warning" showIcon message={list.error || files.error}
        action={<Button size="small" onClick={list.error ? list.reload : files.reload}>重试</Button>} />}
      {files.loading && <Spin size="small" aria-label="读取对照附件清单" />}
      {files.data?.length === 0 && <span>这条反馈没有 ZIP，请选择其他反馈。</span>}
      {selected && files.data?.map((item) => <Button key={item.name} type="link" className="diagnostic-file"
        onClick={() => choose({ feedbackId: selected, filename: item.name })}>用作对照 · {item.name}</Button>)}
    </div>
  )
}

function Analysis({ feedbackId, filename, deviceId }: Target) {
  const [options, setOptions] = useState<DiagnosticOptions>({ page: 1 })
  const [choosing, setChoosing] = useState(false)
  const [stat, setStat] = useState<Statistic>('median_ms')
  const load = useCallback((signal: AbortSignal) => (
    getFeedbackDiagnostics({ feedbackId, filename }, options, signal)
  ), [feedbackId, filename, options])
  const requestKey = JSON.stringify([feedbackId, filename, options])
  const { data, loading, error, reload } = useAsyncResource(true, load, { requestKey })
  const { baseline } = options
  const timing = data?.timing
  const chooseBaseline = (reference?: DiagnosticSource) => {
    setOptions({ page: 1, baseline: reference })
    setChoosing(false)
  }
  return (
    <div className="diagnostic-body">
      <Flex wrap gap={10} align="center" justify="space-between">
        <span className="diagnostic-source">
          {baseline ? <>对照包 <bdi>{baseline.filename}</bdi> · {baseline.feedbackId}</> : '本包前后时段对比'}
        </span>
        <Flex wrap gap={8}>
          {baseline && <Button size="small" onClick={() => chooseBaseline()}>仅看本包</Button>}
          {deviceId && <Button size="small" type={choosing ? 'primary' : 'default'} aria-expanded={choosing}
            onClick={() => setChoosing(!choosing)}>{choosing ? '收起选择' : baseline ? '更换对照包' : '对比同设备反馈'}</Button>}
          <Button size="small" type="text" icon={<ReloadOutlined />} disabled={loading} onClick={reload}
            aria-label="重新读取诊断包" title="重新读取诊断包" />
        </Flex>
      </Flex>
      {deviceId && choosing && <BaselinePicker feedbackId={feedbackId} deviceId={deviceId} choose={chooseBaseline} />}
      {loading ? <div className="diagnostic-wait" role="status"><Spin size="small" /> 正在读取诊断摘要…</div>
        : error || !data ? <Alert type="warning" showIcon message={error || '未收到诊断摘要'}
          action={<Flex gap={6} wrap><Button onClick={reload} size="small">重试</Button>
            {(options.condition || baseline || options.page !== 1)
              && <Button size="small" onClick={() => chooseBaseline()}>重置</Button>}</Flex>} />
          : <>
            <div>
              <h3>相机取图与校正耗时</h3>
              <CameraInfo label={baseline ? '本次' : '本包'} summary={data.camera} />
              {data.baseline && <CameraInfo label="对照" summary={data.baseline.camera} />}
            </div>
            {timing?.selected_key && <>
              <div className="diagnostic-conditions">
                <Select aria-label="相机、模板和曝光序列" className="diagnostic-select"
                  value={timing.selected_key} showSearch optionFilterProp="label"
                  options={timing.conditions.map((option) => ({ label: conditionName(option), value: option.key }))}
                  onChange={(condition) => setOptions({ baseline, page: timing.page, condition })} />
                <Pagination hideOnSinglePage simple size="small" total={timing.condition_count} current={timing.page}
                  pageSize={timing.page_size} showSizeChanger={false} onChange={(page) => setOptions({ baseline, page })} />
              </div>
              <FeedbackTiming key={requestKey} data={data} stat={stat} onStatChange={setStat}
                onWindows={(windows) => setOptions({ baseline, page: timing.page, condition: timing.selected_key ?? undefined, windows })} />
            </>}
            {data.camera.status === 'ok' && timing?.reason === 'no_conditions'
              && <div className="diagnostic-caution">{timingAdvice(timing, stat)}</div>}
            <CollectionSummary data={data} />
          </>}
    </div>
  )
}

function CameraInfo({ label, summary }: { label: string, summary: CameraSummary }) {
  const { status, count, invalid_condition, invalid_time, no_timing, total_only } = summary
  const range = summary.from && summary.to
    && <span>采集范围 {summary.from.slice(0, 19).replace('T', ' ')} 至 {summary.to.slice(0, 19).replace('T', ' ')}</span>
  if (status !== 'ok') {
    const hint = status === 'empty' ? '查询成功。取不到帧时请另查相机日志或流程事件。'
      : status === 'error' ? '请核对数据库连接和采集范围。'
        : status === 'missing' ? '请确认提交时勾选了相机取图与校正耗时。'
          : '请下载原附件核对。'
    return <div className="diagnostic-meta">
      <span className="diagnostic-caution">{label} · {status === 'missing' ? '未附相机耗时' : exportLabels[status]}。{hint}</span>
      {range}
    </div>
  }
  return <div className="diagnostic-meta">
    <span>{label} · 共 {count} 条{summary.zone && ' · ' + summary.zone}</span>
    {range}
    {!!invalid_time && <span className="diagnostic-caution">排除时间无效 {invalid_time} 条</span>}
    {!!invalid_condition && <span className="diagnostic-caution">排除条件不全或无效 {invalid_condition} 条</span>}
    {!!no_timing && <span className="diagnostic-caution">没有有效计时 {no_timing} 条</span>}
    {!!total_only && <span>仅有总耗时 {total_only} 条</span>}
  </div>
}

const sourceLabels: Record<string, string> = {
  'FlowNodeRecords.db': '流程和节点', 'MsgRecords.db': 'MQTT 通信', 'SocketMessages.db': 'Socket 通信',
  'ProjectARVRPro.db': 'ARVRPro 测试', AppLogs: '应用', WindowsEvents: 'Windows 事件',
  ServiceLogs: '服务', UpdateLogs: '更新', MvsLogs: '相机',
}

function statusColor(status: ExportStatus) {
  if (status === 'ok') return 'green'
  if (status === 'missing') return 'default'
  return status === 'error' ? 'red' : 'gold'
}

function CollectionSummary({ data }: { data: DiagnosticReport }) {
  const { databases, logs } = data
  const reports = databases.filter((item) => item.status !== 'missing')
  const sampled = logs.reduce((sum, log) => sum + log.sampled, 0)
  const errors = logs.reduce((sum, log) => sum + log.errors, 0)
  const warnings = logs.reduce((sum, log) => sum + log.warnings, 0)
  const incomplete = reports.some((item) => !item.attached || item.status !== 'ok')
  return (
    <details className="diagnostic-collection" open={!data.timing.selected_key || incomplete}>
      <summary>本包采集情况 · {reports.length} 份数据库报告
        {incomplete && <span className="diagnostic-caution"> · 请核对缺失项</span>}
        {sampled ? <span> · 日志采样 {errors} 行错误 / {warnings} 行告警</span> : ' · 无可用日志采样'}
      </summary>
      <h4>数据库导出</h4>
      <p>只读取导出清单，未打开数据库。没有报告时无法区分未勾选、未启用或旧版未采集。</p>
      {databases.map((item) => (
        <div key={item.name} className="diagnostic-db">
          <b title={item.name}>{sourceLabels[item.name] || item.name}</b>
          <Tag color={statusColor(item.status)}>{exportLabels[item.status]}</Tag>
          <span>{item.attached ? '已附数据库' : '未见可用数据库文件'}</span>
          {Object.keys(item.tables).length > 0 && <div>{Object.entries(item.tables).map(([key, value]) => (
            <span key={key} className={value === null ? 'diagnostic-caution' : ''}>{key} {value === null ? '缺表' : value + ' 条'}</span>
          ))}</div>}
        </div>
      ))}
      <h4>日志采样</h4>
      <p>按目录轮流抽取，最多 16 个日志，每个只统计开头 128 KiB 的完整行。按首个级别词识别，计数仅供定位，请用附件预览查原文。</p>
      {!logs.length && <span>未发现支持的日志。</span>}
      {logs.map((log) => (
        <div key={log.source} className="diagnostic-log">
          <b>{sourceLabels[log.source] || log.source}</b>
          <span>采样 {log.sampled} / {log.files} 个{log.partial ? ' · ' + log.partial + ' 个节选' : ''}</span>
          {log.sampled > 0 && <>
            <span className={log.errors ? 'diagnostic-caution' : ''}>错误 {log.errors} 行</span>
            <span>告警 {log.warnings} 行</span>
          </>}
        </div>
      ))}
    </details>
  )
}
