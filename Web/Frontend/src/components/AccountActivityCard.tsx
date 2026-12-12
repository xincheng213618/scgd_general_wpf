import { HistoryOutlined, SafetyCertificateOutlined } from '@ant-design/icons'
import { Alert, Card, List, Pagination, Space, Spin, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getAccountActivity } from '../services/auth'
import type { AccountActivityEntry } from '../types/site'
import { accountActivitySourceLabel } from '../utils/accountActivity'
import { sessionAddressLabel, sessionClientLabel } from '../utils/accountSessions'
import { auditActionMeta, auditDetailSummary } from '../utils/auditLog'
import { shortDate } from '../utils/format'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'

const PAGE_SIZE = 8

function ActivityItem({ item }: { item: AccountActivityEntry }) {
  const meta = auditActionMeta(item.action)
  return (
    <List.Item>
      <List.Item.Meta
        avatar={<SafetyCertificateOutlined style={{ color: item.security ? '#cf1322' : '#1677ff', fontSize: 22 }} />}
        title={(
          <Space size={[6, 6]} wrap>
            <Tag color={meta.color}>{meta.label}</Tag>
            <Tag color={item.source === 'anonymous' ? 'volcano' : 'default'}>
              {accountActivitySourceLabel(item.source)}
            </Tag>
            <Typography.Text type="secondary">{shortDate(item.created_at)}</Typography.Text>
          </Space>
        )}
        description={(
          <Space direction="vertical" size={2} style={{ width: '100%' }}>
            <Typography.Text>{auditDetailSummary(item.detail)}</Typography.Text>
            <Typography.Text type="secondary">
              {sessionAddressLabel(item.ip)} · {sessionClientLabel(item.user_agent)}
            </Typography.Text>
          </Space>
        )}
      />
    </List.Item>
  )
}

export function AccountActivityCard() {
  const [pagination, setPagination] = useState({ page: 1, total: 0 })
  const { page } = pagination
  const load = useCallback((signal: AbortSignal) => getAccountActivity({ current: page, pageSize: PAGE_SIZE }, signal), [page])
  const resource = useAsyncResource(true, load, { requestKey: String(page) })
  const result = resource.data
  const total = result?.total ?? pagination.total

  return (
    <Card
      title={<Space><HistoryOutlined />账号活动</Space>}
      extra={(
        <Space wrap>
          {result && result.summary.security_events > 0 && (
            <Tag color="red">安全事件 {result.summary.security_events}</Tag>
          )}
          <ResourceRefresh {...resource} label="刷新账号活动" />
        </Space>
      )}
    >
      <Space direction="vertical" size={16} style={{ width: '100%' }}>
        <ResourceError {...resource} />
        {resource.initialLoading && <Spin tip="加载账号活动…" />}
        {result && (result.summary.failed_logins > 0 || result.summary.throttled_logins > 0) && (
          <Alert
            type="warning"
            showIcon
            message={result.summary.throttled_logins > 0
              ? `活动记录中有 ${result.summary.failed_logins} 次失败登录，触发 ${result.summary.throttled_logins} 次临时锁定`
              : `活动记录中有 ${result.summary.failed_logins} 次失败登录`}
            description="如非本人操作，建议立即修改密码，并在「登录会话」中退出其他登录。"
          />
        )}
        {result && (
          <List<AccountActivityEntry>
            dataSource={result.entries}
            locale={{ emptyText: '暂无账号活动' }}
            renderItem={(item) => <ActivityItem item={item} />}
          />
        )}
        {total > PAGE_SIZE && (
          <Pagination
            current={page}
            pageSize={PAGE_SIZE}
            total={total}
            showSizeChanger={false}
            showTotal={(total) => `共 ${total} 条活动`}
            onChange={(page) => setPagination({ page, total })}
          />
        )}
      </Space>
    </Card>
  )
}
