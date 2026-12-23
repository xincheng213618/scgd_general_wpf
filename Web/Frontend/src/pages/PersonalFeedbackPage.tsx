import { DesktopOutlined, DownloadOutlined, FilterOutlined, PaperClipOutlined, RightOutlined } from '@ant-design/icons'
import {
  App, Button, Card, Descriptions, Drawer, Empty, Flex, Form, Input, Modal, Pagination, Select, Spin, Tag, Typography,
} from 'antd'
import { useCallback, useState } from 'react'
import { Link, useOutletContext, useSearchParams } from 'react-router-dom'
import { FeedbackCompose } from '../components/FeedbackCompose'
import { FeedbackCopy } from '../components/FeedbackCopy'
import { FeedbackDescription, FeedbackMessagePreview } from '../components/FeedbackMessagePreview'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { downloadFeedbackAttachment, getPersonalFeedbackDetail, getPersonalFeedbackInbox } from '../services/admin'
import { ApiRequestError } from '../services/request'
import type { FeedbackInboxFilter, FeedbackItem } from '../types/admin'
import type { AccountContext } from '../utils/accountNavigation'
import {
  feedbackBeijingTime, feedbackDateBounds, feedbackDetailPath, feedbackFilterFromSearch, feedbackMatchLabels,
  feedbackStatusColors, feedbackStatusLabels,
} from '../utils/feedback'
import { humanSize } from '../utils/format'
import './PersonalFeedbackPage.css'

type Filters = { machine?: string; appVersion?: string; start?: string; end?: string }

function FeedbackFilters({ filters, onApply }: { filters: Filters; onApply: (values: Filters) => void }) {
  const [open, setOpen] = useState(false)
  const active = Object.values(filters).some(Boolean)
  return (
    <>
      <Button icon={<FilterOutlined />} aria-haspopup="dialog" onClick={() => setOpen(true)}
        type={active ? 'primary' : 'default'} ghost={active}>筛选</Button>
      <Modal title="筛选我的反馈" open={open} width={440} footer={null} destroyOnHidden onCancel={() => setOpen(false)}>
        <Form<Filters> layout="vertical" initialValues={filters} onFinish={(values) => {
          onApply({ ...values, machine: values.machine?.trim(), appVersion: values.appVersion?.trim() })
          setOpen(false)
        }}>
          <Form.Item label="机器名称" name="machine"><Input allowClear maxLength={200} placeholder="输入全部或部分机器名" /></Form.Item>
          <Form.Item label="应用版本" name="appVersion"><Input allowClear maxLength={200} placeholder="输入版本号" /></Form.Item>
          <Flex gap={12} wrap>
            <Form.Item label="接收日期起（北京时间）" name="start" style={{ flex: '1 1 174px' }}>
              <Input type="date" />
            </Form.Item>
            <Form.Item label="接收日期止（北京时间）" name="end" style={{ flex: '1 1 174px' }} dependencies={['start']}
              rules={[({ getFieldValue }) => ({
                validator: (_, end) => end && getFieldValue('start') > end
                  ? Promise.reject(new Error('结束日期不能早于开始日期')) : Promise.resolve(),
              })]}>
              <Input type="date" />
            </Form.Item>
          </Flex>
          <Flex justify="end" gap={8}>
            {active && <Button onClick={() => { onApply({}); setOpen(false) }}>清除筛选</Button>}
            <Button type="primary" htmlType="submit">应用筛选</Button>
          </Flex>
        </Form>
      </Modal>
    </>
  )
}

function FeedbackStatusTag({ item }: { item: FeedbackItem }) {
  if (item.state_valid === false) return <Tag color="orange">状态未知</Tag>
  return <Tag color={feedbackStatusColors[item.status]}>{feedbackStatusLabels[item.status]}</Tag>
}

function FeedbackRow({ item, search, query }: { item: FeedbackItem; search: string; query: string }) {
  return (
    <li>
      <Link className="personal-feedback-row" to={feedbackDetailPath('/feedback', item.feedback_id, search)}>
        <FeedbackStatusTag item={item} />
        <span className="personal-feedback-summary">
          <FeedbackMessagePreview item={item} query={query} />
        </span>
        <span className="personal-feedback-meta">
          {item.matched_field && item.matched_field !== 'message' && <Tag color="blue">匹配{feedbackMatchLabels[item.matched_field]}</Tag>}
          <span><DesktopOutlined /> {item.machine_name || '未知机器'}</span>
          {item.app_version && <span>版本 {item.app_version}</span>}
          {item.attachment_count > 0 && <span><PaperClipOutlined /> {item.attachment_count} 个附件</span>}
          <span>接收于 {feedbackBeijingTime(item.created_at)}</span>
        </span>
        <RightOutlined className="personal-feedback-arrow" />
      </Link>
    </li>
  )
}

function PersonalFeedbackDrawer({ id, query, onClose }: { id: string; query: string; onClose: () => void }) {
  const { message } = App.useApp()
  const [downloading, setDownloading] = useState('')
  const load = useCallback(async (signal: AbortSignal) => {
    try {
      return await getPersonalFeedbackDetail(id, signal)
    } catch (error) {
      if (error instanceof ApiRequestError && error.status === 404) throw new Error('当前账号下没有这条反馈。', { cause: error })
      throw error
    }
  }, [id])
  const resource = useAsyncResource(true, load, { requestKey: id })
  const detail = resource.data
  return (
    <Drawer title="反馈详情" width="min(580px, 100vw)" open onClose={onClose} loading={resource.initialLoading}
      extra={<ResourceRefresh {...resource} label="刷新反馈详情" />}>
      <ResourceError {...resource} />
      {detail && (
        <section className="personal-feedback-detail">
          <Flex align="center" wrap gap={8}>
            <FeedbackStatusTag item={detail} />
            <Typography.Text type="secondary">接收于 {feedbackBeijingTime(detail.created_at)}</Typography.Text>
          </Flex>
          {detail.message
            ? <FeedbackDescription key={detail.feedback_id} text={detail.message} query={query} />
            : <span>{detail.attachment_count ? '仅提交诊断附件' : '未填写问题描述'}</span>}
          <Descriptions size="small" column={1}>
            <Descriptions.Item label="反馈编号">
              <FeedbackCopy text={detail.feedback_id} />
            </Descriptions.Item>
            {detail.updated_at && <Descriptions.Item label="状态更新">{feedbackBeijingTime(detail.updated_at)}</Descriptions.Item>}
            <Descriptions.Item label="机器名称">{detail.machine_name || '未知机器'}</Descriptions.Item>
            <Descriptions.Item label="应用版本">{detail.app_version || '未提供'}</Descriptions.Item>
            {detail.machine_info && <Descriptions.Item label="机器信息">{detail.machine_info}</Descriptions.Item>}
          </Descriptions>
          <h3>诊断附件（{detail.attachments.length}）</h3>
          {detail.attachments.map((file) => (
            <Flex key={file.name} justify="space-between" align="center" gap={12}>
              <div>{file.name} <Typography.Text type="secondary">{humanSize(file.size_bytes)}</Typography.Text></div>
              <Button aria-label={`下载 ${file.name}`} icon={<DownloadOutlined />} loading={downloading === file.name}
                disabled={!!downloading} onClick={async () => {
                  setDownloading(file.name)
                  try {
                    await downloadFeedbackAttachment(detail.feedback_id, file.name, 'own')
                  } catch (error) {
                    message.error(error instanceof Error ? error.message : '附件下载失败')
                  } finally {
                    setDownloading('')
                  }
                }}>下载</Button>
            </Flex>
          ))}
        </section>
      )}
    </Drawer>
  )
}

export function PersonalFeedbackPage() {
  const { session } = useOutletContext<AccountContext>()
  const fullText = session.feedback_features?.includes('queue') === true
  const [params, setParams] = useSearchParams()
  const id = params.get('id')
  const status = feedbackFilterFromSearch(params.toString(), true)
  const [searchText, setSearchText] = useState('')
  const [query, setQuery] = useState('')
  const [filters, setFilters] = useState<Filters>({})
  const [paging, setPaging] = useState({ status, page: 1 })
  const current = paging.status === status ? paging.page : 1
  const setCurrent = (page: number) => setPaging({ status, page })
  const [pageSize, setPageSize] = useState(10)
  const load = useCallback((signal: AbortSignal) => getPersonalFeedbackInbox({
    current, pageSize, status, query, fullText, machine: filters.machine, appVersion: filters.appVersion,
    ...feedbackDateBounds(filters.start, filters.end),
  }, signal), [current, pageSize, status, query, fullText, filters])
  const inbox = useAsyncResource(true, load, { requestKey: JSON.stringify([current, pageSize, status, query, fullText, filters]) })
  const page = inbox.data
  const advanced = [filters.machine, filters.appVersion, filters.start && `从 ${filters.start}`, filters.end && `至 ${filters.end}`]
    .filter(Boolean).join(' · ')
  // A submission with a lost receipt can be hidden by the previous status, query or page.
  const checkRecent = () => {
    setSearchText('')
    if (current === 1 && status === 'all' && !query && !advanced) {
      inbox.reload()
      return
    }
    setQuery('')
    setFilters({})
    setPaging({ status: 'all', page: 1 })
    setParams({ status: 'all' }, { replace: true })
  }

  return (
    <section className="personal-feedback">
      <Flex justify="space-between" align="center" wrap gap={8}>
        <h1>我的反馈</h1>
        <Flex align="center" wrap gap={12}>
          <ResourceRefresh {...inbox} label="刷新我的反馈" />
          {session.feedback_features?.includes('submit') && (
            <FeedbackCompose username={session.username} onSubmitted={inbox.reload} onCheckRecent={checkRecent} onView={(feedbackId) => {
              const next = new URLSearchParams(params)
              next.set('id', feedbackId)
              setParams(next)
            }} />
          )}
        </Flex>
      </Flex>
      <p>仅显示用当前账号提交的反馈。桌面端匿名提交的反馈不会出现在这里。</p>
      <Card>
        <div className="personal-feedback-controls">
          <Input.Search allowClear maxLength={200} aria-label="搜索反馈" value={searchText}
            onChange={(event) => setSearchText(event.target.value)}
            placeholder={fullText ? '搜索问题描述、附件名、反馈编号或版本' : '搜索问题描述、反馈编号或版本'}
            onSearch={(value) => { setCurrent(1); setQuery(value.trim()) }} />
          <Select<FeedbackInboxFilter> value={status} aria-label="反馈状态" onChange={(next) => {
            setPaging({ status: next, page: 1 })
            setParams({ status: next })
          }} options={[
            { value: 'all', label: '全部状态' },
            { value: 'open', label: '未解决' },
            ...Object.entries(feedbackStatusLabels).map(([value, label]) => ({ value, label })),
          ]} />
          <FeedbackFilters filters={filters} onApply={(values) => { setCurrent(1); setFilters(values) }} />
        </div>
        {advanced && <Flex align="center" gap={8} wrap>
          <Typography.Text type="secondary">已筛选 · {advanced}</Typography.Text>
          <Button type="link" size="small" onClick={() => { setCurrent(1); setFilters({}) }}>清除筛选</Button>
        </Flex>}
        <ResourceError {...inbox} />
        {inbox.initialLoading && <Spin aria-label="加载我的反馈" />}
        {page && (page.items.length ? (
          <ul className="personal-feedback-list">
            {page.items.map((item) => <FeedbackRow key={item.feedback_id} item={item} search={params.toString()} query={query} />)}
          </ul>
        ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={query || advanced || status !== 'all'
          ? '没有符合条件的反馈' : '此账号暂无反馈'} />)}
        {!!page?.total && (
          <Pagination current={current} pageSize={pageSize} total={page.total} showSizeChanger showLessItems responsive
            showTotal={(total) => `共 ${total} 条`}
            onChange={(next, size) => { setPageSize(size); setCurrent(size === pageSize ? next : 1) }} />
        )}
      </Card>
      {id && <PersonalFeedbackDrawer id={id} query={query} onClose={() => {
        const next = new URLSearchParams(params)
        next.delete('id')
        setParams(next, { replace: true })
      }} />}
    </section>
  )
}
