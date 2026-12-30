import { Alert, App, Button, Flex, Form, Input, Modal, Radio, Spin, Tag, Typography } from 'antd'
import { useCallback, useEffect, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getFollowup, recordRetest } from '../services/feedbackFollowup'
import { ApiRequestError } from '../services/request'
import type { FollowupDetail, RetestOutcome } from '../types/feedbackFollowup'
import { feedbackBeijingTime } from '../utils/feedback'
import { appTarget, observedState, retestStatus } from '../utils/feedbackFollowup'
import { FeedbackCopy } from './FeedbackCopy'
import { ResourceError } from './ResourceRefresh'
import './FeedbackFollowup.css'

function RetestModal({ initial, onClose, onSaved }: {
  initial: FollowupDetail
  onClose: () => void
  onSaved: () => void
}) {
  const { message, modal } = App.useApp()
  const [base, setBase] = useState(initial)
  const [result, setResult] = useState<RetestOutcome>()
  const [version, setVersion] = useState('')
  const [note, setNote] = useState('')
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)
  const saveInFlight = useRef(false)
  const [conflict, setConflict] = useState(false)
  const loadLatest = useCallback((signal: AbortSignal) => getFollowup(base.feedback_id, base.target!, signal), [base])
  const latest = useAsyncResource(conflict, loadLatest, { requestKey: JSON.stringify([base.revision, base.handling_revision]) })
  const current = latest.data
  const otherDevice = current && current.device_id !== base.device_id
  const dirty = !!(result || version || note)
  useEffect(() => {
    if (!dirty) return
    const warn = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [dirty])
  const close = () => {
    if (saveInFlight.current) return
    if (dirty) {
      modal.confirm({ title: '放弃未保存的复测结果？', okText: '放弃', cancelText: '继续填写', onOk: onClose })
    } else onClose()
  }
  async function submit() {
    if (!result || saveInFlight.current) return
    if (conflict) {
      if (current && !otherDevice && !latest.loading && !latest.error) {
        setBase(current)
        setConflict(false)
        setError('')
      }
      return
    }
    saveInFlight.current = true
    setSaving(true)
    setError('')
    try {
      await recordRetest(base, { result, tested_version: version, note })
      message.success('已登记复测结果，原反馈状态保持不变。')
      onSaved()
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '无法确认保存结果，请核对记录。')
      if (reason instanceof ApiRequestError && reason.status === 409) setConflict(true)
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }
  return (
    <Modal title="登记现场复测" open onCancel={close} cancelText="取消" maskClosable={false} confirmLoading={saving}
      okText={conflict ? '已核对，返回草稿' : '保存复测结果'} onOk={() => void submit()}
      okButtonProps={{ disabled: !result || (conflict && (!current || !!otherDevice || latest.loading || !!latest.error)) }}
      styles={{ body: { maxHeight: '67dvh', overflowY: 'auto', overflowWrap: 'anywhere' } }}>
      <Flex vertical gap={8}>
        <strong>目标主程序 {base.target}</strong>
        <Typography.Text type="secondary">反馈 {base.feedback_id} · 保存不会改变反馈状态或覆盖处理记录。</Typography.Text>
        {base.device_id
          ? <FeedbackCopy secondary text={base.device_id} label="复制原设备号">{'原设备号 ' + base.device_id}</FeedbackCopy>
          : <Alert type="warning" showIcon message="原反馈缺少设备号，请先向现场确认工位。" />}
        {error && <Alert type="warning" showIcon message={error} />}
        {conflict && <>
          <ResourceError {...latest} />
          {latest.loading && <Spin size="small" aria-label="刷新回访记录" />}
          {current && <Alert type="info" showIcon message={otherDevice
            ? '设备号已变化，请关闭并重新核对原反馈。'
            : '核对最新内容后返回草稿，仍需手动保存。'} description={<>
              <div>当前处理记录的修复版本 {current.fixed_version || '未填写'}</div>
              {base.fixed_version !== current.fixed_version && <strong>修复版本有变化，继续提交仍会登记到原目标 {base.target}。</strong>}
              {current.history[0] && <div>最近登记 {current.history[0].actor_id} · 目标 {current.history[0].target} · {retestStatus[current.history[0].result]} {current.history[0].note}</div>}
            </>} />}
        </>}
        <Form layout="vertical" disabled={saving || conflict} onFinish={() => void submit()}>
          <Form.Item label="现场结果" required>
            <Radio.Group value={result} onChange={(event) => setResult(event.target.value)}>
              <Radio value="passed">复测通过</Radio>
              <Radio value="failed">仍可复现</Radio>
              <Radio value="inconclusive">需再测</Radio>
            </Radio.Group>
          </Form.Item>
          <Form.Item label="实际复测的主程序版本" required={result !== 'inconclusive'} htmlFor="retest-version">
            <Flex align="center" gap={8}>
              <Input id="retest-version" value={version} maxLength={43} placeholder="例如 1.4.18.204"
                onChange={(event) => setVersion(event.target.value)} />
              <Button size="small" type="link" onClick={() => setVersion(base.target!)}>使用目标版</Button>
            </Flex>
          </Form.Item>
          {appTarget(version) && version.trim() !== base.target && <Alert type="info" showIcon
            message="实际版本与目标不同，将单独标明，目标版仍需核对。" style={{ marginBottom: 12 }} />}
          <Form.Item label="复测说明" htmlFor="retest-note">
            <Input.TextArea id="retest-note" value={note} rows={3} placeholder="记录工位、步骤和现场现象"
              count={{ show: true, max: 500, strategy: (value) => Array.from(value).length }}
              onChange={(event) => setNote(event.target.value)} />
          </Form.Item>
        </Form>
      </Flex>
    </Modal>
  )
}

function FollowupEvidence({ detail }: { detail: FollowupDetail }) {
  const { observation: item } = detail
  const installs = [
    ['目标版安装', item.install], ['其他版本安装', item.other_install], ['早期安装补传', item.delayed_install],
    ['安装时间异常（已排除）', item.skewed_install],
  ] as const
  return (
    <details className="followup-evidence">
      <summary>回访依据</summary>
      <div>原反馈设备号 {detail.device_id || '未提供'}</div>
      <div>观察范围 {feedbackBeijingTime(detail.created_at)} 至 {feedbackBeijingTime(detail.as_of)}</div>
      {item.downloaded_at && <div>目标版下载校验 {feedbackBeijingTime(item.downloaded_at)}（客户端时间）</div>}
      {installs.map(([label, install]) => install && <div key={label}>
        {label} {install.version} · 客户端完成 {feedbackBeijingTime(install.completed_at)}
        {install.received_at ? ' · 收到回执 ' + feedbackBeijingTime(install.received_at) : ' · 早期回执无接收时间'}
      </div>)}
      {item.target_checked_at && item.last_version !== detail.target && <div>上次目标版查版 {feedbackBeijingTime(item.target_checked_at)}</div>}
      {item.checked_at && <div>最近成功查版 {item.last_version} · {feedbackBeijingTime(item.checked_at)}</div>}
      {item.partial_window && <div>原反馈早于查版保留窗口起点 {feedbackBeijingTime(detail.checks_retained_from)}，早期记录可能不全。</div>}
      <div>仅匹配原设备号和主程序版本。同名设备、插件和查版推荐版本均不计入。切换更新源后设备号可能变化，未见记录不能证明未更新。</div>
    </details>
  )
}

export function FeedbackFollowup({ feedbackId, handlingRevision, canManage, editing, reloadHandling, onSaved }: {
  feedbackId: string
  handlingRevision: number
  canManage: boolean
  editing: boolean
  reloadHandling: () => void
  onSaved: () => void
}) {
  const [params] = useSearchParams()
  const fromRelease = params.get('followup') === '1' ? appTarget(params.get('target')) : undefined
  const [target, setTarget] = useState<string>()
  const [input, setInput] = useState('')
  const [choosing, setChoosing] = useState(false)
  const [draftBase, setDraftBase] = useState<FollowupDetail>()
  const load = useCallback((signal: AbortSignal) => getFollowup(feedbackId, target, signal), [feedbackId, target])
  const resource = useAsyncResource(true, load, { requestKey: JSON.stringify([feedbackId, target]) })
  const detail = resource.data
  const observation = detail?.observation
  const info = observation && observedState[observation.state]
  const mismatch = detail && handlingRevision !== detail.handling_revision
  const choose = (value?: string) => {
    setTarget(value)
    setChoosing(false)
    setInput('')
  }
  const override = appTarget(input)
  return (
    <section className="followup-panel" aria-label="主程序修复回访">
      <Flex align="center" justify="space-between" wrap gap={8}>
        <Flex align="center" wrap gap={8}>
          <strong>原机回访</strong>
          {detail?.target && <span>{target ? '临时目标' : '主程序'} {detail.target}</span>}
          <Button size="small" type="link" onClick={() => { setInput(target ?? ''); setChoosing(!choosing) }}>
            {choosing ? '取消' : '临时指定版本'}
          </Button>
          {target && <Button size="small" type="link" onClick={() => choose()}>恢复原目标</Button>}
        </Flex>
        <Button size="small" loading={resource.loading} onClick={resource.reload}>刷新回访</Button>
      </Flex>
      {choosing && <Flex gap={6} align="center" wrap>
        <Input aria-label="临时回访版本" value={input} maxLength={43} placeholder="主程序完整版本，如 1.4.18.204"
          style={{ maxWidth: 270 }} onChange={(event) => setInput(event.target.value)}
          onPressEnter={() => { if (override) choose(override) }} />
        <Button type="primary" disabled={!override} onClick={() => choose(override)}>查询</Button>
        <span className="feedback-secondary">仅本次查看，不修改修复版本</span>
      </Flex>}
      <ResourceError {...resource} />
      {detail && observation && info && <>
        {!target && fromRelease && detail.target !== fromRelease && <Alert type="warning" showIcon
          message={'清单版本 ' + fromRelease + ' 与当前处理记录不一致，请核对目标。'}
          action={<Button size="small" onClick={() => choose(fromRelease)}>临时查看清单版</Button>} />}
        <Flex align="center" wrap gap={6}>
          <Tag color={info.color}>{info.label}</Tag>
          {observation.last_version && <span>最近上报 {observation.last_version}</span>}
          {detail.target && <Tag color={detail.retest === 'passed' ? 'green' : detail.retest === 'failed' ? 'red' : undefined}>
            {retestStatus[detail.retest]}
          </Tag>}
          {canManage && detail.target && <Button size="small" disabled={choosing || editing || mismatch || resource.loading || !!resource.error}
            onClick={() => setDraftBase(detail)}>登记复测</Button>}
        </Flex>
        <span>{observation.state === 'running' && detail.retest !== 'none'
          ? '目标版有运行记录。复测结论以实际登记的版本和结果为准。' : info.hint}</span>
        {(editing || mismatch) && <div className="feedback-secondary">
          {editing ? '回访按已保存的处理记录查询，请先保存或放弃修改再登记复测。'
            : <>处理记录已更新。<Button size="small" type="link" onClick={reloadHandling}>刷新处理记录</Button></>}
        </div>}
        {detail.target && detail.device_id && <>
          {!detail.checks_enabled && <Typography.Text type="warning">查版采集已停用，当前运行信息可能不全。</Typography.Text>}
          {observation.clock_skew && <Typography.Text type="warning">已排除晚于服务器当前时间或回执接收时间的客户端记录。</Typography.Text>}
          {observation.partial_window && <span className="feedback-secondary">反馈早于查版保留窗口，早期记录可能不全。</span>}
          <FollowupEvidence detail={detail} />
        </>}
        {detail.history.length > 0 && <details className="followup-history">
          <summary>复测历史（最近 {detail.history.length} 次，最多保留 20 次）</summary>
          {detail.history.map((entry) => <div key={entry.revision}>
            <strong>{retestStatus[entry.result]}</strong> · 目标 {entry.target} · 实测 {entry.tested_version || '未提供'}
            {entry.device_id !== detail.device_id && <Tag color="gold">设备号已变化</Tag>}
            <div className="feedback-secondary">{entry.actor_id || entry.actor_type} · {feedbackBeijingTime(entry.recorded_at)}</div>
            {entry.note && <div style={{ whiteSpace: 'pre-wrap' }}>{entry.note}</div>}
          </div>)}
        </details>}
      </>}
      {draftBase && <RetestModal initial={draftBase} onClose={() => setDraftBase(undefined)} onSaved={() => {
        setDraftBase(undefined)
        resource.reload()
        onSaved()
      }} />}
    </section>
  )
}
