import { Button, Empty, Flex, Pagination, Segmented, Spin, Tag } from 'antd'
import { useCallback, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getFeedbackHandling, getFeedbackInbox } from '../services/admin'
import type { FeedbackItem } from '../types/admin'
import { feedbackBeijingTime, feedbackStatusColors, feedbackStatusLabels } from '../utils/feedback'
import { checkHandlingRecord } from '../utils/feedbackHandling'
import { FeedbackCopy } from './FeedbackCopy'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'

function ReferenceHandling({ item, onOpen }: { item: FeedbackItem; onOpen: (id: string) => void }) {
  const id = item.feedback_id
  const load = useCallback(async (signal: AbortSignal) => {
    return checkHandlingRecord(await getFeedbackHandling(id, signal), id)
  }, [id])
  const resource = useAsyncResource(true, load, { requestKey: id })
  const record = resource.data
  return (
    <section className="feedback-reference" aria-label="历史处理参考">
      <ResourceError {...resource} />
      {resource.initialLoading && <Spin aria-label="读取处理记录" />}
      {record && <>
        <b>处理结论</b><p>{record.conclusion || '未填写'}</p>
        <b>修复版本</b><p>{record.fixed_version || '未填写'}</p>
        <b>验证结果</b><p>{record.verification || '未填写'}</p>
      </>}
      <Flex justify="space-between" align="center" wrap gap={8}>
        <FeedbackCopy className="feedback-secondary" text={id} />
        <Button size="small" onClick={() => onOpen(id)}>打开原反馈</Button>
      </Flex>
    </section>
  )
}

export function RelatedFeedback({ deviceId, machine, currentId, onOpen, sameDescription }: {
  deviceId?: string
  machine: string
  currentId: string
  onOpen: (id: string) => void
  sameDescription?: boolean
}) {
  const [page, setPage] = useState(1)
  const [status, setStatus] = useState<'all' | 'resolved'>('all')
  const [expanded, setExpanded] = useState('')
  const pageSize = 8
  const load = useCallback(async (signal: AbortSignal) => {
    const filter = sameDescription ? { sameDescription: currentId } : deviceId ? { deviceId } : { machine, exactMachine: true }
    const result = await getFeedbackInbox({
      queue: true, status, current: page, pageSize, ...filter,
    }, signal)
    if (sameDescription && result.items.some((item) => !item.same_description || item.feedback_id === currentId)) {
      throw new Error('无法确认相同描述的筛选结果，请刷新后重试')
    }
    if (!sameDescription && deviceId && result.items.some((item) => item.update_device_id !== deviceId)) {
      throw new Error('设备号不匹配，请刷新后重试')
    }
    return result
  }, [currentId, deviceId, machine, page, sameDescription, status])
  const resource = useAsyncResource(true, load, { requestKey: JSON.stringify([currentId, deviceId, machine, page, status]) })
  const summary = resource.data?.summary
  return (
    <div className="feedback-related">
      <Flex wrap justify="space-between" align="center" gap={6}>
        <span className="feedback-secondary">{sameDescription ? '按完整描述匹配，忽略多余空白。处理结果仅供参考。'
          : deviceId ? '按相同设备号匹配，包含改名前的反馈。' : '仅按完整机器名匹配，可能包含不同设备。'}</span>
        <ResourceRefresh {...resource} label="刷新关联反馈" />
      </Flex>
      {sameDescription && <Segmented<'all' | 'resolved'> value={status} aria-label="历史反馈状态"
        onChange={(value) => { setPage(1); setExpanded(''); setStatus(value) }}
        options={[
          { value: 'all', label: `全部 ${summary?.records ?? '—'}` },
          { value: 'resolved', label: `已解决 ${summary?.status_counts.resolved ?? '—'}` },
        ]} />}
      <ResourceError {...resource} />
      {resource.initialLoading && <Spin aria-label="正在加载关联反馈" />}
      {resource.data && <>
        <ul className="feedback-related-items">
          {resource.data.items.map((item) => (
            <li key={item.feedback_id}>
              <button type="button" disabled={currentId === item.feedback_id}
                aria-expanded={sameDescription ? expanded === item.feedback_id : undefined}
                onClick={() => sameDescription
                  ? setExpanded(expanded === item.feedback_id ? '' : item.feedback_id)
                  : onOpen(item.feedback_id)}>
                <Tag color={feedbackStatusColors[item.status]}>{feedbackStatusLabels[item.status]}</Tag>
                <div>
                  <div className="feedback-two-lines">{sameDescription
                    ? item.machine_display_name || item.machine_name || '未知机器'
                    : item.message_preview || '未填写问题描述'}</div>
                  <div className="feedback-secondary">
                    {feedbackBeijingTime(item.created_at)} · {item.app_version || '未知版本'}
                    {(!sameDescription || item.machine_display_name) && ` · ${item.machine_name || '未知机器'}`}
                  </div>
                  {item.handling_summary?.fixed_version && <div>修复版本 {item.handling_summary.fixed_version}</div>}
                </div>
                <span>{currentId === item.feedback_id ? '当前' : !sameDescription ? '查看'
                  : expanded === item.feedback_id ? '收起' : item.handling_summary?.recorded ? '看处理记录' : '展开'}</span>
              </button>
              {expanded === item.feedback_id && <ReferenceHandling item={item} onOpen={onOpen} />}
            </li>
          ))}
        </ul>
        {!resource.data.total && <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={status === 'resolved' ? '相同描述的其他反馈中还没有已解决记录' : '没有找到其他反馈'} />}
        <Pagination simple hideOnSinglePage current={page} total={resource.data.total} pageSize={pageSize}
          onChange={(value) => { setPage(value); setExpanded('') }}
          showSizeChanger={false} showTotal={(total) => `共 ${total} 条`} />
      </>}
    </div>
  )
}
