import {
  DownloadOutlined, FileImageOutlined, FileTextOutlined, FileZipOutlined, LinkOutlined, PaperClipOutlined,
} from '@ant-design/icons'
import { Alert, App, Button, Descriptions, Empty, Flex, Space, Tabs, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { downloadFeedbackAttachment, getDeviceUpdateHistory } from '../services/admin'
import type { FeedbackDetail, FeedbackDrawerHandling, FeedbackItem } from '../types/admin'
import type { AuthSession } from '../types/site'
import {
  feedbackBeijingTime, feedbackDetailPath, feedbackDownloadCutoff, feedbackStatusColors, feedbackStatusLabels,
  feedbackSummaryText, feedbackUpdateHistoryPath,
} from '../utils/feedback'
import { humanSize } from '../utils/format'
import { canLinkFeedbackAndUpdates } from '../utils/permissions'
import { normalizeUpdateDeviceId } from '../utils/updateDevices'
import { deviceStationLink } from '../utils/workstations'
import { FeedbackCopy } from './FeedbackCopy'
import { FeedbackHandlingCard } from './FeedbackHandlingCard'
import { FeedbackDescription } from './FeedbackMessagePreview'
import { FeedbackPreview } from './FeedbackPreview'
import { FeedbackDiagnostics } from './FeedbackDiagnostics'
import { FeedbackSubmitter } from './FeedbackSubmitter'
import { RelatedFeedback } from './RelatedFeedback'
import { RegressionSamples } from './RegressionSamples'
import { ResourceRefresh } from './ResourceRefresh'

function FeedbackDownloadSnapshot({ deviceId, before }: { deviceId: string; before: string }) {
  const load = useCallback((signal: AbortSignal) => getDeviceUpdateHistory({
    machine: deviceId, componentType: 'app', page: 1, pageSize: 1, before,
  }, signal, { redirectOnUnauthorized: false }), [before, deviceId])
  const resource = useAsyncResource(true, load, { requestKey: `${deviceId}:${before}` })
  const download = resource.data?.items[0]
  return (
    <Space direction="vertical" size={2}>
      {resource.error && (
        <Space wrap>
          <Typography.Text type="warning">{download ? '读取失败，显示上次回执' : '下载回执暂时无法读取'}</Typography.Text>
          <Button type="link" size="small" onClick={resource.reload}>重试</Button>
        </Space>
      )}
      {download ? (
        <>
          <Typography.Text>{download.fromVersion ? `${download.fromVersion} → ${download.toVersion}` : download.toVersion}</Typography.Text>
          <Typography.Text type="secondary">{feedbackBeijingTime(download.updatedAt)}</Typography.Text>
        </>
      ) : resource.hasResult && <Typography.Text type="secondary">此前暂无主程序下载回执</Typography.Text>}
      <ResourceRefresh {...resource} label="刷新下载回执" />
    </Space>
  )
}

function FeedbackAttachments({ detail, canPreview, canAnalyze, deviceId }: {
  detail: FeedbackDetail
  canPreview: boolean
  canAnalyze: boolean
  deviceId?: string
}) {
  const { message } = App.useApp()
  const [downloading, setDownloading] = useState('')
  const download = async (name: string) => {
    setDownloading(name)
    try {
      await downloadFeedbackAttachment(detail.feedback_id, name)
    } catch (error) {
      message.error(error instanceof Error ? error.message : '附件下载失败')
    } finally {
      setDownloading('')
    }
  }
  if (!detail.attachments.length) return <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="这条反馈没有附件" />
  return (
    <>
      <div className="feedback-file-summary">
        <PaperClipOutlined /> 共 {detail.attachments.length} 个附件 · {humanSize(detail.attachment_bytes)}
      </div>
      <ul className="feedback-files">
        {detail.attachments.map((file) => (
          <li key={file.name}>
            <div className="feedback-file-type">
              {/\.zip$/i.test(file.name) ? <FileZipOutlined /> : /\.(?:png|jpe?g)$/i.test(file.name)
                ? <FileImageOutlined /> : <FileTextOutlined />}
            </div>
            <div>
              <bdi>{file.name}</bdi>
              <div className="feedback-secondary">{humanSize(file.size_bytes)} · 修改于 {feedbackBeijingTime(file.modified_at)}</div>
            </div>
            <Flex align="center" wrap className="feedback-file-actions">
              {canAnalyze && /\.zip$/i.test(file.name)
                && <FeedbackDiagnostics key={JSON.stringify([detail.feedback_id, file.name, file.size_bytes, file.modified_at, deviceId])}
                  feedbackId={detail.feedback_id} filename={file.name} deviceId={deviceId} />}
              {canPreview && <FeedbackPreview feedbackId={detail.feedback_id} filename={file.name} sizeBytes={file.size_bytes} />}
              <Button type="link" icon={<DownloadOutlined />} loading={downloading === file.name}
                disabled={!!downloading} onClick={() => void download(file.name)}>下载</Button>
            </Flex>
          </li>
        ))}
      </ul>
    </>
  )
}

function FeedbackEnvironment({ detail, session, deviceId }: {
  detail: FeedbackDetail
  session: AuthSession
  deviceId?: string
}) {
  const cutoff = deviceId && feedbackDownloadCutoff(detail)
  const times = [
    ['诊断采集', detail.diagnostics_collected_at],
    ['客户端提交', detail.client_submitted_at],
    ['服务端接收', detail.created_at],
  ]
  return (
    <>
      <div className="feedback-receipt-times">
        {times.map(([label, time]) => (
          <div key={label}>
            <span>{label}</span>
            <time dateTime={time || undefined}>{time ? feedbackBeijingTime(time) : '未提供'}</time>
          </div>
        ))}
      </div>
      <Descriptions column={1} size="small" className="feedback-environment">
        <Descriptions.Item label="提交账号"><FeedbackSubmitter item={detail} session={session} newTab /></Descriptions.Item>
        <Descriptions.Item label="客户端用户名">{detail.user_name || '未提供'}</Descriptions.Item>
        <Descriptions.Item label="完整机器名">{detail.machine_name || '未提供'}</Descriptions.Item>
        <Descriptions.Item label="机器信息">{detail.machine_info || '未提供'}</Descriptions.Item>
        <Descriptions.Item label="反馈上报版本">{detail.app_version || '未提供'}</Descriptions.Item>
        {deviceId && cutoff && (
          <Descriptions.Item label="提交前最近主程序下载">
            <FeedbackDownloadSnapshot deviceId={deviceId} before={cutoff} />
          </Descriptions.Item>
        )}
        <Descriptions.Item label="客户端标识">{detail.client_ip || '未提供'}</Descriptions.Item>
        {detail.updated_at && <Descriptions.Item label="状态更新时间">{feedbackBeijingTime(detail.updated_at)}</Descriptions.Item>}
      </Descriptions>
    </>
  )
}

export function FeedbackReview({ detail, row, session, isAdminView, queue, query, onOpen, onDirtyChange, onSaved }: {
  detail: FeedbackDetail & { handling?: FeedbackDrawerHandling }
  row?: FeedbackItem
  session: AuthSession
  isAdminView: boolean
  queue: boolean
  query: string
  onOpen: (id: string) => void
  onDirtyChange: (dirty: boolean) => void
  onSaved: () => void
}) {
  const location = useLocation()
  const internal = isAdminView && detail.access.scope === 'all'
  const linkUpdates = internal && canLinkFeedbackAndUpdates(session)
  const showFollowup = linkUpdates && !!session.feedback_features?.includes('followup')
  const deviceId = linkUpdates ? normalizeUpdateDeviceId(detail.update_device_id) : undefined
  const updatePath = linkUpdates ? feedbackUpdateHistoryPath(detail) : undefined
  const machine = detail.machine_name?.trim()
  const label = machine && row?.machine_name === detail.machine_name && row.machine_display_name
  const showHistory = queue && internal && !!(deviceId || (machine && machine.length <= 255))
  const handlingMatch = row?.matched_field && ['conclusion', 'verification', 'fixed_version', 'editor'].includes(row.matched_field)
  const fromFollowup = showFollowup && new URLSearchParams(location.search).get('followup') === '1'
  const [tab, setTab] = useState((internal && handlingMatch) || fromFollowup ? 'handling' : detail.attachments.length ? 'files' : 'context')
  const matches = row?.same_description
  const showMatches = queue && internal && !!detail.message?.trim() && (!!matches || !row || tab === 'matches')
  const [dirty, setDirty] = useState(false)
  const onEdit = useCallback((value: boolean) => {
    setDirty(value)
    onDirtyChange(value)
  }, [onDirtyChange])
  const url = new URL(feedbackDetailPath(location.pathname, detail.feedback_id, location.search), window.location.origin).href
  return (
    <article className="feedback-review">
      <Flex align="center" wrap gap={8} className="feedback-review-identity">
        <Tag color={feedbackStatusColors[detail.status]}>{feedbackStatusLabels[detail.status]}</Tag>
        <strong>{label || machine || '未知机器'}</strong>
        {label && <span className="feedback-secondary">{machine}</span>}
        {detail.app_version && <span className="feedback-version">{detail.app_version}</span>}
        {updatePath && <Link to={updatePath} target="_blank" rel="noopener noreferrer">
          {deviceId ? '设备更新记录' : '查找同名设备'} <LinkOutlined />
        </Link>}
        {deviceId && <Link to={deviceStationLink(deviceId)} target="_blank" rel="noopener noreferrer">
          工位档案 <LinkOutlined />
        </Link>}
      </Flex>
      <Flex align="center" gap={10} wrap className="feedback-review-id">
        <FeedbackCopy text={detail.feedback_id} />
        <span>接收于 {feedbackBeijingTime(detail.created_at)}</span>
      </Flex>
      {!detail.metadata_valid && <Alert type="warning" showIcon message="原始元数据不完整，仍可查看现有附件。" />}
      {!detail.state_valid && <Alert type="warning" showIcon message="无法读取处理状态，请核对管理文件后再修改。" />}
      <section className="feedback-message">
        <h3>问题描述</h3>
        {detail.message ? <FeedbackDescription text={detail.message} query={query} /> : '提交时未填写问题描述。'}
      </section>
      <Flex gap={16} wrap className="feedback-copy">
        <FeedbackCopy text={url} label="复制反馈详情链接">详情链接</FeedbackCopy>
        <FeedbackCopy text={feedbackSummaryText(detail)} label="复制编号、机器、版本和描述">排查摘要</FeedbackCopy>
        {matches && <button className="feedback-text-button feedback-matches" type="button" onClick={() => setTab('matches')}>
          另有 {matches.other_count} 条相同描述，{matches.resolved_count} 条已解决
        </button>}
      </Flex>
      <Tabs activeKey={tab} onChange={setTab} items={[
        { key: 'files', label: `诊断附件 (${detail.attachment_count})`,
          children: <FeedbackAttachments detail={detail} deviceId={deviceId} canPreview={internal && !!session.feedback_features?.includes('preview')}
            canAnalyze={internal && !!session.feedback_features?.includes('diagnostics')} /> },
        ...(internal ? [{ key: 'handling', label: dirty ? '处理记录 · 未保存' : '处理记录',
          children: <FeedbackHandlingCard feedbackId={detail.feedback_id} canManage={detail.access.can_manage} showFollowup={showFollowup}
            initialHandling={detail.handling} onDirtyChange={onEdit} onSaved={onSaved} /> }] : []),
        ...(internal && session.feedback_features?.includes('samples') ? [{
          key: 'samples', label: '回归样本',
          children: <RegressionSamples feedbackId={detail.feedback_id} fixedVersion={row?.handling_summary?.fixed_version
            ?? (detail.handling && 'record' in detail.handling ? detail.handling.record.fixed_version : undefined)} />,
        }] : []),
        { key: 'context', label: '提交信息', children: <FeedbackEnvironment detail={detail} session={session} deviceId={deviceId} /> },
        ...(showHistory ? [{ key: 'related', label: deviceId ? '同设备反馈' : '同名反馈',
          children: <RelatedFeedback deviceId={deviceId} machine={machine} currentId={detail.feedback_id} onOpen={onOpen} /> }] : []),
        ...(showMatches ? [{ key: 'matches', label: '相同描述',
          children: <RelatedFeedback machine={machine} currentId={detail.feedback_id} sameDescription onOpen={onOpen} /> }] : []),
      ]} />
    </article>
  )
}
