import { DesktopOutlined } from '@ant-design/icons'
import { Card, Empty, Flex, List, Pagination, Spin, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { Link } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getUserFeedbackDevices } from '../services/admin'
import { getAccountFeedbackDevices } from '../services/auth'
import type { AccountFeedbackDevices as DevicePage, FeedbackDevice } from '../types/site'
import { feedbackBeijingTime, feedbackDetailPath } from '../utils/feedback'
import { normalizeUpdateDeviceId, updateDeviceDetailPath } from '../utils/updateDevices'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'

const pageSize = 10

export function AccountFeedbackDevices({ targetUserId }: { targetUserId?: number }) {
  const [page, setPage] = useState(1)
  const personal = targetUserId === undefined
  const load = useCallback((signal: AbortSignal): Promise<DevicePage<FeedbackDevice & { update_device_id?: string }>> => (
    targetUserId === undefined ? getAccountFeedbackDevices(page, pageSize, signal)
      : getUserFeedbackDevices(targetUserId, page, pageSize, signal)
  ), [page, targetUserId])
  const resource = useAsyncResource(true, load, { requestKey: `${targetUserId}:${page}` })
  const data = resource.data
  return (
    <Card size={personal ? 'default' : 'small'} className="feedback-devices"
      title={data ? `反馈设备 · ${data.total} 台` : '反馈设备'} extra={<ResourceRefresh {...resource} label="刷新反馈设备" />}>
      <Flex vertical gap={16}>
        <Typography.Text type="secondary">
          {personal
            ? '按设备标识汇总你提交的反馈。机器名和版本取自最近一次反馈。'
            : '仅列出该账号提交反馈时使用的设备。多人可共用同一设备，提交记录无法证明设备归属。'}
        </Typography.Text>
        <ResourceError {...resource} />
        {resource.initialLoading && <div role="status"><Spin size="small" /> 正在读取反馈设备…</div>}
        {data && <>
          {data.items.length > 0 ? (
            <List dataSource={data.items} rowKey="latest_feedback_id" renderItem={(item) => {
              const id = personal ? undefined : normalizeUpdateDeviceId(item.update_device_id)
              const name = item.machine_name || '未提供机器名'
              return (
                <List.Item>
                  <Flex gap={12} align="center" wrap style={{ width: '100%' }}>
                    <DesktopOutlined style={{ color: 'var(--cv-primary)', fontSize: 22 }} />
                    <Flex vertical gap={4} style={{ flex: '1 1 220px', minWidth: 0 }}>
                      <Typography.Text strong>
                        {id ? <Link to={updateDeviceDetailPath(id)} title="查看客户端设备">{name}</Link> : name}
                      </Typography.Text>
                      {id && <Typography.Text type="secondary" copyable={{ text: id }} title={id}>{id.slice(0, 8)}…{id.slice(-6)}</Typography.Text>}
                      <Typography.Text type="secondary">
                        {item.app_version ? `版本 ${item.app_version} · ` : ''}
                        最近反馈 {item.latest_at ? feedbackBeijingTime(item.latest_at) : '时间未知'}
                      </Typography.Text>
                    </Flex>
                    <span>{item.feedback_count} 条反馈</span>
                    <Link to={feedbackDetailPath(personal ? '/feedback' : '/admin/feedback', item.latest_feedback_id, 'status=all')}>查看最近反馈</Link>
                  </Flex>
                </List.Item>
              )
            }} />
          ) : (
            <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={page > 1 ? '当前页暂无记录' : '暂无可识别的反馈设备'}>
              <Typography.Paragraph type="secondary">桌面端匿名提交的反馈不会自动关联到此账号。</Typography.Paragraph>
              {personal && <Link to="/feedback?status=all">查看我的反馈</Link>}
            </Empty>
          )}
          {data.unidentified_count > 0 && (
            <Typography.Text type="secondary">另有 {data.unidentified_count} 条反馈缺少有效设备标识，未计入设备列表。</Typography.Text>
          )}
          {(data.total > pageSize || page > 1) && (
            <Pagination current={page} pageSize={pageSize} total={data.total} showSizeChanger={false} onChange={setPage} />
          )}
        </>}
      </Flex>
    </Card>
  )
}
