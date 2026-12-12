import { LaptopOutlined, LogoutOutlined } from '@ant-design/icons'
import { App, Button, Card, List, Popconfirm, Space, Spin, Tag, Typography } from 'antd'
import { useLayoutEffect, useRef, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getAccountSessions, revokeAccountSession, revokeOtherAccountSessions } from '../services/auth'
import type { LoginSession } from '../types/site'
import { sessionAddressLabel, sessionClientLabel } from '../utils/accountSessions'
import { shortDate } from '../utils/format'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'

export function AccountSessionsCard({ passwordChangeRequired }: { passwordChangeRequired: boolean }) {
  const { message } = App.useApp()
  const sessionResource = useAsyncResource(true, getAccountSessions)
  const sessions = sessionResource.data?.items
  const [sessionAction, setSessionAction] = useState('')
  const mounted = useRef(false)
  const sessionMutation = useRef(false)

  useLayoutEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  function retainSessions(include: (item: LoginSession) => boolean) {
    sessionResource.updateData((previous) => {
      if (!previous) return null
      const items = previous.items.filter(include)
      return { items, total: items.length }
    })
  }

  async function exitSessions(action: 'others' | LoginSession) {
    if (sessionMutation.current) return
    const id = action === 'others' ? 'others' : action.id
    sessionMutation.current = true
    setSessionAction(id)
    try {
      const result = action === 'others' ? await revokeOtherAccountSessions() : await revokeAccountSession(id)
      if (!mounted.current) return
      retainSessions((item) => action === 'others' ? item.is_current : item.id !== id)
      sessionResource.reload()
      message.success('revoked' in result ? `已退出 ${result.revoked} 个其他登录` : '该登录会话已退出')
    } catch (error) {
      if (mounted.current) message.error(error instanceof Error ? error.message : '登录会话退出失败')
    } finally {
      sessionMutation.current = false
      if (mounted.current) setSessionAction('')
    }
  }

  return (
    <Card
      title={sessions ? `登录会话 · ${sessions.length} 个` : '登录会话'}
      extra={(
        <Space wrap>
          <ResourceRefresh {...sessionResource} label="刷新登录会话" />
          {!passwordChangeRequired && sessions?.some((item) => !item.is_current) && (
            <Popconfirm
              title="退出其他所有登录？"
              description="其他会话将失效，当前登录会保留。"
              okText="退出其他登录"
              onConfirm={() => exitSessions('others')}
            >
              <Button danger icon={<LogoutOutlined />} disabled={sessionAction !== ''} loading={sessionAction === 'others'}>
                退出其他登录
              </Button>
            </Popconfirm>
          )}
        </Space>
      )}
    >
      <div className="account-stack">
        <Typography.Text type="secondary">同一台电脑可以有多个登录会话。退出会话只影响该次登录，设备激活状态保持不变。</Typography.Text>
        <ResourceError {...sessionResource} />
        {sessionResource.initialLoading && <div role="status"><Spin size="small" /> 正在读取登录会话…</div>}
        {sessions && (
          <List<LoginSession>
            rowKey="id"
            dataSource={sessions}
            locale={{ emptyText: '暂无有效登录会话' }}
            renderItem={(item) => (
              <List.Item
                actions={item.is_current || passwordChangeRequired ? [] : [
                  <Popconfirm
                    key="revoke"
                    title="退出这个登录？"
                    description="该会话将在下次访问时失效。"
                    okText="确认退出"
                    onConfirm={() => exitSessions(item)}
                  >
                    <Button danger size="small" disabled={sessionAction !== ''} loading={sessionAction === item.id}>退出</Button>
                  </Popconfirm>,
                ]}
              >
                <List.Item.Meta
                  avatar={<LaptopOutlined style={{ fontSize: 24, marginTop: 4 }} />}
                  title={(
                    <Space wrap>
                      <Typography.Text strong>{sessionClientLabel(item.user_agent)}</Typography.Text>
                      {item.is_current && <Tag color="processing">当前登录</Tag>}
                    </Space>
                  )}
                  description={(
                    <Space direction="vertical" size={0} style={{ width: '100%', overflowWrap: 'anywhere' }}>
                      <Typography.Text type="secondary">
                        {sessionAddressLabel(item.ip_address)} · 最近活动 {shortDate(item.last_seen_at)} · 登录于 {shortDate(item.created_at)}
                      </Typography.Text>
                      <Typography.Text type="secondary" ellipsis={{ tooltip: item.user_agent || '未记录客户端信息' }}>
                        {item.user_agent || '未记录客户端信息'}
                      </Typography.Text>
                    </Space>
                  )}
                />
              </List.Item>
            )}
          />
        )}
      </div>
    </Card>
  )
}
