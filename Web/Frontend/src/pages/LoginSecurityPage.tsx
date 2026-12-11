import { LockOutlined, UnlockOutlined } from '@ant-design/icons'
import {
  type ActionType,
  type ProColumns,
} from '@ant-design/pro-components'
import { Alert, App, Button, Popconfirm, Space, Tabs, Tag, Tooltip, Typography } from 'antd'
import { useMemo, useRef, useState } from 'react'
import { CompactSearchProTable } from '../components/CompactSearchProTable'
import { RegistrationSecurityCard } from '../components/RegistrationSecurityCard'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { SecurityCountdown, SecurityCountdownClock } from '../components/SecurityCountdown'
import { earliestSecurityExpiry, useSecurityExpiryRefresh } from '../hooks/useSecurityExpiryRefresh'
import { useTableResource } from '../hooks/useTableResource'
import { listLoginSecurity, unlockLoginSecurity } from '../services/admin'
import type {
  LoginSecurityEntry,
  LoginSecurityStatus,
} from '../types/admin'
import { shortDate } from '../utils/format'
import { loginSecurityAccountTypeLabel } from '../utils/loginSecurity'

const accountTypeColors = {
  registered: 'blue',
  config_admin: 'red',
  unknown: 'default',
} as const

function LoginSecurityCard({ active }: { active: boolean }) {
  const { message } = App.useApp()
  const actionRef = useRef<ActionType>(null)
  const mutationInProgress = useRef(false)
  const [working, setWorking] = useState(false)
  const resource = useTableResource(listLoginSecurity, actionRef)
  const { data, updatedAt } = resource
  const summary = data?.summary
  const nextUnlockAt = useMemo(() => earliestSecurityExpiry(
    data?.items.map((item) => item.locked ? item.locked_until : null) ?? [],
    updatedAt,
  ), [data, updatedAt])
  const refresh = useSecurityExpiryRefresh(resource, nextUnlockAt, active && !working)

  const columns: ProColumns<LoginSecurityEntry>[] = [
    {
      title: '账号关键词',
      dataIndex: 'q',
      hideInTable: true,
      order: 2,
      fieldProps: { allowClear: true, placeholder: '用户名、昵称或邮箱' },
    },
    {
      title: '账号',
      dataIndex: 'username',
      search: false,
      width: 240,
      render: (_, record) => (
        <Space direction="vertical" size={2}>
          <Space size={6} wrap>
            <Typography.Text copyable>{record.username}</Typography.Text>
            <Tag color={accountTypeColors[record.account_type]}>
              {loginSecurityAccountTypeLabel(record.account_type)}
            </Tag>
            {record.is_active === false && <Tag>已停用</Tag>}
          </Space>
          {record.display_name && (
            <Typography.Text type="secondary">{record.display_name}</Typography.Text>
          )}
        </Space>
      ),
    },
    {
      title: '状态',
      dataIndex: 'status',
      valueType: 'select',
      width: 190,
      valueEnum: {
        locked: { text: '已锁定' },
        tracking: { text: '失败计数中' },
      },
      render: (_, record) => {
        if (!record.locked) {
          return (
            <Space direction="vertical" size={2}>
              <Tag color="gold">失败计数中</Tag>
              <Typography.Text type="secondary">
                还可失败 {record.attempts_remaining} 次
              </Typography.Text>
            </Space>
          )
        }
        return (
          <Space direction="vertical" size={2}>
            <Tag color="red" icon={<LockOutlined aria-hidden="true" />}>已锁定</Tag>
            <SecurityCountdown until={record.locked_until} />
          </Space>
        )
      },
    },
    {
      title: '失败次数',
      dataIndex: 'failed_count',
      search: false,
      width: 100,
      render: (_, record) => (
        <Tag color={record.locked ? 'red' : 'gold'}>{record.failed_count} 次</Tag>
      ),
    },
    {
      title: '失败来源',
      dataIndex: 'source_count',
      search: false,
      width: 125,
      render: (_, record) => (
        <Tooltip
          placement="topLeft"
          title={(
            <Space direction="vertical" size={4}>
              {record.sources.map((source) => (
                <span key={source.ip_address}>
                  {source.ip_address} · {source.failed_count} 次 · {shortDate(source.last_failed_at)}
                </span>
              ))}
            </Space>
          )}
        >
          <Tag>{record.source_count} 个地址</Tag>
        </Tooltip>
      ),
    },
    {
      title: '最近失败',
      dataIndex: 'last_failed_at',
      valueType: 'dateTime',
      search: false,
      width: 180,
    },
    {
      title: '操作',
      valueType: 'option',
      width: 130,
      fixed: 'right',
      render: (_, record) => (
        <Popconfirm
          title={record.locked ? `解除 ${record.username} 的登录锁定？` : `清除 ${record.username} 的失败计数？`}
          description={`将清除来自 ${record.source_count} 个地址的失败记录。`}
          disabled={working}
          onConfirm={async () => {
            if (mutationInProgress.current) return
            mutationInProgress.current = true
            setWorking(true)
            try {
              const result = await unlockLoginSecurity(record.username)
              message.success(`已清除 ${result.cleared_sources} 个来源的登录限制`)
              refresh()
            } catch (error) {
              message.error(error instanceof Error ? error.message : '解除登录限制失败')
            } finally {
              mutationInProgress.current = false
              setWorking(false)
            }
          }}
        >
          <Button size="small" icon={<UnlockOutlined aria-hidden="true" />} disabled={working}>
            {record.locked ? '解除锁定' : '清除计数'}
          </Button>
        </Popconfirm>
      ),
    },
  ]

  return (
    <Space direction="vertical" size={16} style={{ width: '100%' }}>
      <Alert
        type="info"
        showIcon
        message="登录保护策略：15 分钟内失败 5 次，临时锁定 15 分钟"
        description="失败次数按账号跨来源地址累计。成功登录、观察窗口到期或管理员手工清除后，记录会从这里消失；所有手工操作都会写入审计日志。"
      />
      <ResourceError {...resource} loading={resource.loading || working} reload={refresh} />
      <SecurityCountdownClock active={active && nextUnlockAt !== null}>
        <CompactSearchProTable<LoginSecurityEntry>
          actionRef={actionRef}
          rowKey="username"
          columns={columns}
          dataSource={data?.items ?? []}
          loading={resource.initialLoading}
          request={(params) => resource.run({
            current: params.current,
            pageSize: params.pageSize,
            query: (params.q as string | undefined)?.trim() || undefined,
            status: params.status as LoginSecurityStatus | undefined,
          })}
          search={{ labelWidth: 'auto' }}
          pagination={{
            defaultPageSize: 20,
            showSizeChanger: true,
            showTotal: (total) => `当前共 ${total} 个账号存在失败计数`,
          }}
          options={{ density: true, fullScreen: true, reload: false, setting: true }}
          cardBordered
          scroll={{ x: 1080 }}
          locale={{ emptyText: '当前没有活跃的登录失败计数或锁定账号' }}
          headerTitle={(
            <Space size="middle" wrap>
              <span>登录保护</span>
              <Typography.Text type="secondary">查看失败来源并解除账号登录限制</Typography.Text>
              {summary && (
                <Space size={4} wrap>
                  <Tag>涉及账号 {summary.total}</Tag>
                  <Tag color="red">已锁定 {summary.locked}</Tag>
                  <Tag color="gold">计数中 {summary.tracking}</Tag>
                  <Tag>来源地址 {summary.sources}</Tag>
                </Space>
              )}
            </Space>
          )}
          toolBarRender={() => [<ResourceRefresh key="refresh" {...resource} reload={refresh} label="刷新登录保护" disabled={working} />]}
        />
      </SecurityCountdownClock>
    </Space>
  )
}

export function LoginSecurityPage() {
  const [activeTab, setActiveTab] = useState('login')
  return (
    <Tabs
      className="page-stack"
      activeKey={activeTab}
      onChange={setActiveTab}
      items={[
        {
          key: 'login',
          label: '登录保护',
          children: <LoginSecurityCard active={activeTab === 'login'} />,
        },
        {
          key: 'registration',
          label: '注册保护',
          children: <RegistrationSecurityCard active={activeTab === 'registration'} />,
        },
      ]}
    />
  )
}
