import { Alert, App, Button, Card, Collapse, Descriptions, Flex, Form, Input, Modal, Radio, Space, Spin, Typography } from 'antd'
import { type ChangeEvent, useCallback, useEffect, useRef, useState } from 'react'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'
import { FeedbackFollowup } from './FeedbackFollowup'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getFeedbackHandling, saveFeedbackHandling } from '../services/admin'
import { ApiRequestError } from '../services/request'
import type { FeedbackDrawerHandling, FeedbackHandling, FeedbackHandlingValues } from '../types/admin'
import { feedbackBeijingTime } from '../utils/feedback'
import {
  checkHandlingRecord, handlingChanged, handlingCharacterCount, handlingFields, handlingValues, reviewHandling, type HandlingChoices,
} from '../utils/feedbackHandling'

function HandlingDetails({ values }: { values: FeedbackHandlingValues }) {
  return (
    <Descriptions column={1} size="small">
      {handlingFields.map(({ name, label }) => (
        <Descriptions.Item key={name} label={label}>
          <span style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{values[name] || '未填写'}</span>
        </Descriptions.Item>
      ))}
    </Descriptions>
  )
}

function HandlingReview({ base, draft, onCancel, onApply }: {
  base: FeedbackHandling
  draft: FeedbackHandlingValues
  onCancel: () => void
  onApply: (latest: FeedbackHandling, values: FeedbackHandlingValues) => void
}) {
  const [choices, setChoices] = useState<HandlingChoices>({})
  const heading = useRef<HTMLSpanElement>(null)
  const load = useCallback(async (signal: AbortSignal) => {
    const latest = checkHandlingRecord(await getFeedbackHandling(base.feedback_id, signal), base.feedback_id)
    if (latest.revision <= base.revision) {
      throw new Error('无法确认处理记录的最新版本，原草稿仍保留。')
    }
    return latest
  }, [base.feedback_id, base.revision])
  const resource = useAsyncResource(true, load)
  const latest = resource.data
  const review = latest && reviewHandling(base, draft, latest, choices)
  return (
    <Modal open centered width={820} title={<span ref={heading} tabIndex={-1}>核对处理记录的更新</span>}
      cancelText="保留原草稿" onCancel={onCancel}
      styles={{ body: { maxHeight: '65dvh', overflow: 'auto', overflowWrap: 'anywhere' } }}
      okText="确认并返回表单" okButtonProps={{ disabled: !review?.values }}
      onOk={() => { if (latest && review?.values) onApply(latest, review.values) }}>
      <ResourceError {...resource} reload={() => {
        // The retry button unmounts on reload. Keep keyboard focus inside the dialog.
        heading.current?.focus()
        resource.reload()
      }} />
      {resource.loading && <div role="status"><Spin size="small" /> 正在读取最新记录…</div>}
      {latest && review && (
        <Flex vertical gap={14}>
          <span>第 {latest.revision} 次修改 · {latest.actor_id || latest.actor_type} · {feedbackBeijingTime(latest.updated_at || '')}</span>
          {review.differences.length ? (
            <Alert type="info" showIcon message="单方改动已预选，双方都改过的字段请逐项选择。确认只更新表单，仍需手动保存。" />
          ) : <Alert type="success" showIcon message="你的草稿与最新内容完全一致。确认后同步版本，无需再保存。" />}
          {review.differences.map(({ name, label, suggested, choice }) => (
            <section key={name} role="radiogroup" aria-label={label}>
              <Typography.Text strong>{label}</Typography.Text>
              <Typography.Text type={suggested ? 'secondary' : 'warning'}>
                {suggested === 'draft' ? ' · 仅我修改' : suggested === 'latest' ? ' · 仅服务器有更新' : ' · 双方都已修改'}
              </Typography.Text>
              <Radio.Group value={choice} onChange={(event) => {
                setChoices({ ...choices, [name]: event.target.value })
              }} style={{ display: 'grid', gap: 10, marginTop: 6, gridTemplateColumns: 'repeat(auto-fit,minmax(min(240px,100%),1fr))' }}>
                {(['draft', 'latest'] as const).map((side) => {
                  const value = side === 'draft' ? draft[name] : latest[name]
                  return (
                    <div key={side}>
                      <Radio value={side}>{side === 'draft' ? '我的草稿' : '最新记录'}</Radio>
                      <Typography.Text type={value ? undefined : 'secondary'} style={{
                        display: 'block', whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', overflow: 'auto', maxHeight: 160,
                        marginTop: 4, padding: 10, borderRadius: 6, background: choice === side ? 'var(--cv-primary-soft)' : 'var(--cv-muted)',
                      }}>
                        {value || '（空值）'}
                      </Typography.Text>
                    </div>
                  )
                })}
              </Radio.Group>
            </section>
          ))}
        </Flex>
      )}
    </Modal>
  )
}

export function FeedbackHandlingCard({ feedbackId, canManage, showFollowup, initialHandling, onDirtyChange, onSaved }: {
  feedbackId: string
  canManage: boolean
  showFollowup?: boolean
  initialHandling?: FeedbackDrawerHandling
  onDirtyChange: (dirty: boolean) => void
  onSaved: () => void
}) {
  const { message, modal } = App.useApp()
  const [draft, setDraft] = useState<FeedbackHandlingValues | null>(null)
  const [conflict, setConflict] = useState<'review' | 'pending' | null>(null)
  const [saveError, setSaveError] = useState('')
  const saveInFlight = useRef(false)
  const handlingSeed = useRef(initialHandling)
  const [saving, setSaving] = useState(false)
  const load = useCallback(async (signal: AbortSignal) => {
    const initial = handlingSeed.current
    handlingSeed.current = undefined
    if (initial && 'error' in initial) throw new Error(initial.error)
    const result = checkHandlingRecord(initial ? initial.record : await getFeedbackHandling(feedbackId, signal), feedbackId)
    signal.throwIfAborted()
    setDraft(null)
    setConflict(null)
    setSaveError('')
    return result
  }, [feedbackId])
  const resource = useAsyncResource(true, load, { requestKey: feedbackId })
  const record = resource.data
  const values = draft ?? record
  const dirty = !!draft
  const tooLong = !!values && handlingFields.some(({ name, max }) => handlingCharacterCount(values[name]) > max)

  useEffect(() => {
    onDirtyChange(dirty)
    if (!dirty) return
    const beforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', beforeUnload)
    return () => { onDirtyChange(false); window.removeEventListener('beforeunload', beforeUnload) }
  }, [dirty, onDirtyChange])

  const reloadRecord = () => {
    if (saving || resource.loading) return
    if (dirty) {
      modal.confirm({
        title: '放弃未保存的处理记录并刷新？',
        okText: '刷新',
        cancelText: '继续编辑',
        onOk: resource.reload,
      })
    } else resource.reload()
  }

  const applyReview = (latest: FeedbackHandling, selected: FeedbackHandlingValues) => {
    const changed = handlingChanged(latest, selected)
    resource.updateData(() => latest)
    setDraft(changed ? selected : null)
    setConflict(null)
    message.info(changed ? '已更新本地表单，核对后请保存。' : '已同步最新记录。')
  }

  const save = async () => {
    if (!canManage || !record || tooLong || resource.loading || saveInFlight.current) return
    if (conflict) {
      setConflict('review')
      return
    }
    if (!draft) return
    saveInFlight.current = true
    setSaving(true)
    setSaveError('')
    try {
      const result = checkHandlingRecord(await saveFeedbackHandling(feedbackId, draft, record.revision), feedbackId)
      resource.updateData(() => result)
      setDraft(null)
      if (result.changed) onSaved()
      message.success(result.changed ? '处理记录已保存' : '处理记录没有变化')
    } catch (reason) {
      if (reason instanceof ApiRequestError && reason.status === 409) setConflict('review')
      else setSaveError(reason instanceof Error ? reason.message : '保存失败，请刷新核对后重试')
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  return (
    <Card size="small" title="内部处理记录" loading={resource.initialLoading}
      extra={<ResourceRefresh {...resource} reload={reloadRecord} label="刷新处理记录" disabled={saving} />}>
      <Space direction="vertical" size="middle" className="wide-space">
        <ResourceError {...resource} reload={reloadRecord} />
        {saveError && <Alert type="error" showIcon message={saveError} description="未保存的内容仍保留在表单中。" />}
        {record && values && <>
          {showFollowup && <FeedbackFollowup key={record.revision} feedbackId={feedbackId}
            handlingRevision={record.revision} canManage={canManage} editing={dirty || saving || resource.loading || !!resource.error}
            reloadHandling={reloadRecord} onSaved={onSaved} />}
          {canManage && conflict === 'review' && (
            <HandlingReview base={record} draft={values} onCancel={() => setConflict('pending')} onApply={applyReview} />
          )}
          {canManage && conflict === 'pending' && (
            <Alert type="warning" showIcon message="服务器上的处理记录已更新。你的草稿已保留，请先核对最新记录。" />
          )}
          {canManage ? (
            <Form layout="vertical" onFinish={() => void save()} disabled={saving || resource.refreshing || conflict === 'review'}>
              {handlingFields.map(({ name, label, max, placeholder }) => {
                const overLimit = handlingCharacterCount(values[name]) > max
                const props = {
                  id: name, value: values[name], placeholder,
                  count: { max, strategy: handlingCharacterCount, show: name !== 'fixed_version' },
                  onChange: (event: ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => {
                    const next = { ...handlingValues(values), [name]: event.target.value }
                    setDraft(handlingChanged(next, record) ? next : null)
                    setSaveError('')
                  },
                }
                return (
                  <Form.Item key={name} label={label} htmlFor={name} validateStatus={overLimit ? 'error' : undefined}
                    help={overLimit ? `${label}最多 ${max} 个字符` : undefined}>
                    {name === 'fixed_version' ? <Input {...props} /> : <Input.TextArea {...props} rows={3} />}
                  </Form.Item>
                )
              })}
              <Space wrap>
                <Button type="primary" htmlType="submit" loading={saving} disabled={(!dirty && !conflict) || tooLong || resource.refreshing}>
                  {conflict ? '核对最新记录' : '保存处理记录'}
                </Button>
                <Typography.Text type="secondary">{dirty ? '有未保存的修改' : '保存记录后可单独更新反馈状态'}</Typography.Text>
              </Space>
            </Form>
          ) : <HandlingDetails values={record} />}
          <Typography.Text type="secondary">
            {record.updated_at ? `最近修改：${record.actor_id || record.actor_type} · ${feedbackBeijingTime(record.updated_at)}` : '尚无处理记录'}
          </Typography.Text>
          {record.history.length > 0 && <Collapse size="small" items={[{
            key: 'history', label: `修改历史（最近 ${record.history.length} 次，最多保留 20 次）`,
            children: <Space direction="vertical" size="middle" className="wide-space">
              {record.history.map((entry) => <Card key={entry.revision} size="small" title={`第 ${entry.revision} 次修改`}>
                <Typography.Paragraph type="secondary">{entry.actor_id || entry.actor_type} · {feedbackBeijingTime(entry.updated_at || '')}</Typography.Paragraph>
                <HandlingDetails values={entry} />
              </Card>)}
            </Space>,
          }]} />}
        </>}
      </Space>
    </Card>
  )
}
