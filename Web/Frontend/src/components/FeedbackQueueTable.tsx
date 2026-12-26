import { PaperClipOutlined, WarningOutlined } from '@ant-design/icons'
import { ProTable, type ProColumns, type ProTableProps } from '@ant-design/pro-components'
import { Button, Flex, Tag } from 'antd'
import type { FeedbackItem, FeedbackStatus } from '../types/admin'
import type { AuthSession } from '../types/site'
import { feedbackAgeInfo, feedbackBeijingTime, feedbackMatchLabels, feedbackStatusColors, feedbackStatusLabels, type FeedbackFilters } from '../utils/feedback'
import { humanSize } from '../utils/format'
import { FeedbackCopy } from './FeedbackCopy'
import { FeedbackMessagePreview } from './FeedbackMessagePreview'
import { FeedbackSubmitter } from './FeedbackSubmitter'

interface TableProps {
  session: AuthSession
  compact: boolean
  phone: boolean
  queue: boolean
  query: string
  canManage: boolean
  busy: boolean
  updating: string
  onOpen: (feedbackId: string) => void
  onStatus: (feedbackId: string, status: FeedbackStatus) => void
  onFilter: (filters: FeedbackFilters) => void
}

function ItemStatus({ item }: { item: FeedbackItem }) {
  const age = feedbackAgeInfo(item.status, item.created_at)
  return (
    <div className="feedback-item-status">
      <Tag color={feedbackStatusColors[item.status]}>{feedbackStatusLabels[item.status]}</Tag>
      {item.status !== 'resolved' && <span className="feedback-age" data-age={age.color}>{age.label}</span>}
    </div>
  )
}

function Files({ item }: { item: FeedbackItem }) {
  if (!item.attachment_count) return <span className="feedback-secondary">无附件</span>
  return (
    <div className="feedback-file-count">
      <span><PaperClipOutlined /> {item.attachment_count} 个</span>
      <span className="feedback-secondary">{humanSize(item.attachment_bytes)}</span>
    </div>
  )
}

function Machine({ item, queue, onFilter }: Pick<TableProps, 'queue' | 'onFilter'> & { item: FeedbackItem }) {
  const machine = item.machine_name?.trim()
  const version = item.app_version?.trim()
  const title = item.machine_display_name || machine || '未知机器'
  return (
    <div className="feedback-machine">
      {queue && machine && machine.length <= 255 ? (
        <button type="button" className="feedback-text-button" title={`筛选机器名 ${machine}`}
          onClick={() => onFilter({ machine, exactMachine: true })}>{title}</button>
      ) : <span title={title}>{title}</span>}
      {item.machine_display_name && <span className="feedback-secondary" title={machine}>{machine}</span>}
      {version && (queue && version.length <= 200
        ? <button type="button" className="feedback-text-button feedback-version" title={`筛选上报版本 ${version}`}
            onClick={() => onFilter({ appVersion: version, exactVersion: true })}>{version}</button>
        : <span className="feedback-version" title={version}>{version}</span>)}
    </div>
  )
}

function Issue({ item, query, onOpen }: Pick<TableProps, 'query' | 'onOpen'> & { item: FeedbackItem }) {
  const handling = item.handling_summary
  return (
    <div className="feedback-issue">
      <button className="feedback-text-button feedback-issue-title" type="button"
        onClick={() => onOpen(item.feedback_id)} title={item.message_preview || item.feedback_id}>
        <FeedbackMessagePreview item={item} query={query} />
      </button>
      <Flex gap={5} wrap align="center">
        {(!item.metadata_valid || !item.state_valid) && <Tag color="orange" icon={<WarningOutlined />}>记录异常</Tag>}
        {item.handling_invalid && item.state_valid && <Tag color="orange">处理记录异常</Tag>}
        {item.matched_field && item.matched_field !== 'message' && <Tag color="blue">匹配{feedbackMatchLabels[item.matched_field]}</Tag>}
        {item.same_description && <span className="feedback-secondary"
          title={`其他反馈中 ${item.same_description.resolved_count} 条已解决，打开详情可核对处理记录`}>
          另有 {item.same_description.other_count} 条相同描述
        </span>}
        {handling?.recorded && (
          <span className="feedback-handling-note" title={handling.editor ? `记录修改人 · ${handling.editor}` : undefined}>
            {handling.fixed_version ? `修复版本 ${handling.fixed_version}` : '已填处理记录'}
          </span>
        )}
        {handling && item.status === 'resolved' && !handling.verification_recorded && <span className="feedback-age" data-age="orange">未填验证</span>}
      </Flex>
      <FeedbackCopy className="feedback-row-id" text={item.feedback_id} />
    </div>
  )
}

function Submitter({ item, session }: { item: FeedbackItem; session: AuthSession }) {
  const time = feedbackBeijingTime(item.created_at)
  return (
    <div className="feedback-submission">
      <time dateTime={item.created_at || undefined} title={time}>{item.created_at ? time.slice(0, 16) : '时间未知'}</time>
      <span className="feedback-secondary">
        <FeedbackSubmitter item={item} session={session} />
        {item.user_name && <span title={`客户端用户名 · ${item.user_name}`}> · {item.user_name}</span>}
      </span>
    </div>
  )
}

function Actions({ item, canManage, busy, updating, onOpen, onStatus }: TableProps & { item: FeedbackItem }) {
  return (
    <Flex gap={2} wrap className="feedback-item-actions">
      <Button type="link" size="small" onClick={() => onOpen(item.feedback_id)}>详情</Button>
      {canManage && <Button type="link" size="small" disabled={busy || !item.state_valid}
        loading={updating === item.feedback_id}
        onClick={() => onStatus(item.feedback_id, item.status === 'resolved' ? 'in_progress' : 'resolved')}>
        {item.status === 'resolved' ? '重新打开' : '解决'}
      </Button>}
    </Flex>
  )
}

function feedbackQueueColumns(props: TableProps): ProColumns<FeedbackItem>[] {
  const { session, compact, phone, canManage, queue, onOpen, onFilter } = props
  if (phone) {
    return [{
      title: '问题与来源（北京时间）', key: 'summary',
      render: (_, item) => (
        <div className="feedback-phone-row">
          <Flex align="center" justify="space-between" gap={4} wrap>
            <ItemStatus item={item} />
            <Files item={item} />
          </Flex>
          <Issue item={item} query={props.query} onOpen={onOpen} />
          <Machine item={item} queue={queue} onFilter={onFilter} />
          <Flex align="center" justify="space-between" gap={4} wrap>
            <Submitter item={item} session={session} />
            <Actions item={item} {...props} />
          </Flex>
        </div>
      ),
    }]
  }
  return [
    { title: '状态', dataIndex: 'status', width: 96, render: (_, item) => <ItemStatus item={item} /> },
    { title: '问题描述 / 反馈编号', dataIndex: 'message_preview',
      render: (_, item) => <Issue item={item} query={props.query} onOpen={onOpen} /> },
    { title: '机器 / 版本', dataIndex: 'machine_name', width: compact ? 152 : 182,
      render: (_, item) => <Machine item={item} queue={queue} onFilter={onFilter} /> },
    { title: '附件', dataIndex: 'attachment_count', width: 94, hideInTable: compact, render: (_, item) => <Files item={item} /> },
    { title: '接收（北京） / 提交人', dataIndex: 'created_at', width: compact ? 148 : 176,
      render: (_, item) => (
        <>
          <Submitter item={item} session={session} />
          {compact && <Files item={item} />}
        </>
      ) },
    { title: '操作', key: 'actions', width: canManage ? (compact ? 92 : 118) : 72,
      render: (_, item) => <Actions item={item} {...props} /> },
  ]
}

export function FeedbackQueueTable({ display, ...props }: ProTableProps<FeedbackItem, Record<string, unknown>> & { display: TableProps }) {
  return (
    <ProTable<FeedbackItem>
      {...props} rowKey="feedback_id" className="feedback-table" columns={feedbackQueueColumns(display)}
      search={false} tableLayout="fixed" cardBordered
      options={display.phone ? false : { density: true, fullScreen: true, reload: false, setting: true }}
    />
  )
}
