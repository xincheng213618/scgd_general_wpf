import { EyeOutlined, PlusOutlined } from '@ant-design/icons'
import {
  Alert, App, Button, ConfigProvider, DatePicker, Descriptions, Drawer, Empty, Form,
  Input, List, Modal, Popconfirm, Select, Space, Spin, Tag, Typography,
} from 'antd'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import {
  createApiKey,
  getApiKeyScopeCatalog,
  getApiKeyUsage,
  listApiKeys,
  revokeApiKey,
  rotateApiKey,
} from '../services/admin'
import type {
  ApiKeyAuditActivityItem,
  ApiKeyFormValues,
  ApiKeyItem,
  ApiKeyScopeDefinition,
  CreateApiKeyResult,
} from '../types/admin'
import { effectiveApiKeyStatus, toUtcExpiry } from '../utils/apiKeyStatus'
import { apiKeyAuditTarget, groupApiKeyScopeOptions } from '../utils/apiKeyScopes'
import { shortDate } from '../utils/format'
import { ConfigurableTable, type ConfigurableColumn } from './ConfigurableTable'

const statusMeta = {
  active: { label: '有效', color: 'green' },
  expired: { label: '已过期', color: 'gold' },
  revoked: { label: '已撤销', color: 'default' },
  invalid_expiry: { label: '时间异常', color: 'red' },
} as const

const keyCreationTime = new Intl.DateTimeFormat('sv-SE', { dateStyle: 'short', timeStyle: 'medium' })

function renderCreationTime(value?: string) {
  const time = value ? Date.parse(value) : NaN
  return Number.isFinite(time) ? <time dateTime={value}>{keyCreationTime.format(time)}</time> : '-'
}

function statusTag(key: ApiKeyItem) {
  const meta = statusMeta[effectiveApiKeyStatus(key)]
  return <Tag color={meta.color}>{meta.label}</Tag>
}

function renderActivity(item: ApiKeyAuditActivityItem) {
  return (
    <List.Item>
      <List.Item.Meta
        title={(
          <Space wrap>
            <Tag color="blue">{item.action}</Tag>
            <Typography.Text>{apiKeyAuditTarget(item)}</Typography.Text>
            <Typography.Text type="secondary">{shortDate(item.created_at)}</Typography.Text>
          </Space>
        )}
        description={item.detail || '无补充详情'}
      />
    </List.Item>
  )
}

export function ApiKeysPage() {
  const { message } = App.useApp()
  const keys = useAsyncResource(true, listApiKeys)
  const scopes = useAsyncResource(true, getApiKeyScopeCatalog)
  const [nameFilter, setNameFilter] = useState('')
  const [prefixFilter, setPrefixFilter] = useState('')
  const [pagination, setPagination] = useState({ current: 1, pageSize: 20 })
  const [createOpen, setCreateOpen] = useState(false)
  const [createForm] = Form.useForm<ApiKeyFormValues>()
  const [selectedKey, setSelectedKey] = useState<ApiKeyItem | null>(null)
  const [revealedKey, setRevealedKey] = useState<{ title: string; value: string } | null>(null)
  const [mutating, setMutating] = useState(false)
  const mounted = useRef(false)
  const mutationInFlight = useRef(false)
  const scopeCatalog = scopes.data
  const scopeOptions = useMemo(
    () => groupApiKeyScopeOptions(scopeCatalog?.items ?? []),
    [scopeCatalog],
  )
  const scopeDefinitions = useMemo(
    () => new Map((scopeCatalog?.items ?? []).map((item) => [item.value, item])),
    [scopeCatalog],
  )

  useEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  const runMutation = async (operation: () => Promise<void>) => {
    if (mutationInFlight.current) return false
    mutationInFlight.current = true
    setMutating(true)
    try {
      await operation()
      return true
    } catch (error) {
      if (mounted.current) message.error(error instanceof Error ? error.message : 'API Key 操作失败')
      return false
    } finally {
      mutationInFlight.current = false
      if (mounted.current) {
        setMutating(false)
        keys.reload()
      }
    }
  }

  const markRevoked = (id: number) => {
    keys.updateData((previous) => previous?.map((key) => (
      key.id === id ? { ...key, is_active: false, status: 'revoked' } : key
    )) ?? null)
  }

  const reveal = ({ key, ...metadata }: CreateApiKeyResult, title: string) => {
    keys.updateData((previous) => [
      { ...metadata, is_active: true },
      ...(previous?.filter((item) => item.id !== metadata.id) ?? []),
    ])
    setRevealedKey({ title, value: key })
  }

  const visibleKeys = useMemo(() => {
    const name = nameFilter.trim().toLowerCase()
    const prefix = prefixFilter.trim().toLowerCase()
    return (keys.data ?? []).filter((key) => (
      key.name.toLowerCase().includes(name) && key.key_prefix.toLowerCase().includes(prefix)
    ))
  }, [keys.data, nameFilter, prefixFilter])
  const drawerKey = keys.data?.find((key) => key.id === selectedKey?.id) ?? selectedKey

  const submitCreate = async (values: ApiKeyFormValues) => {
    await runMutation(async () => {
      const result = await createApiKey({
        name: values.name,
        description: values.description,
        scopes: values.scopes.join(','),
        expires_at: toUtcExpiry(values.expires_at),
      })
      if (mounted.current) {
        setCreateOpen(false)
        reveal(result, '请立即保存 API Key')
      }
    })
  }

  const columns: ConfigurableColumn<ApiKeyItem>[] = [
    {
      key: 'name',
      title: '名称',
      dataIndex: 'name',
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Typography.Text strong copyable>{record.name}</Typography.Text>
          {record.description && (
            <Typography.Text type="secondary" ellipsis={{ tooltip: record.description }}>
              {record.description}
            </Typography.Text>
          )}
        </Space>
      ),
    },
    {
      key: 'key_prefix',
      title: '前缀',
      dataIndex: 'key_prefix',
      width: 120,
      render: (_, record) => <Typography.Text code>{record.key_prefix}</Typography.Text>,
    },
    {
      key: 'scopes',
      title: '权限范围',
      dataIndex: 'scopes',
      render: (_, record) => (
        <Space wrap size={[4, 4]}>
          {(record.scopes || '').split(',').filter(Boolean).map((scope) => (
            <Tag color={scope === 'admin:*' ? 'red' : 'blue'} key={scope}>
              {scope}
            </Tag>
          ))}
        </Space>
      ),
    },
    {
      key: 'status',
      title: '状态',
      dataIndex: 'status',
      width: 110,
      render: (_, record) => statusTag(record),
    },
    {
      key: 'expires_at',
      title: '到期时间',
      dataIndex: 'expires_at',
      width: 170,
      render: (_, record) => (
        <Typography.Text type={effectiveApiKeyStatus(record) === 'active' ? 'secondary' : 'danger'}>
          {record.expires_at ? shortDate(record.expires_at) : '永不过期'}
        </Typography.Text>
      ),
    },
    {
      key: 'last_used_at',
      title: '最后使用',
      dataIndex: 'last_used_at',
      width: 170,
      render: (_, record) => record.last_used_at ? shortDate(record.last_used_at) : '从未使用',
    },
    {
      key: 'created_at',
      title: '创建时间',
      dataIndex: 'created_at',
      width: 180,
      render: (_, record) => renderCreationTime(record.created_at),
    },
    {
      key: 'actions',
      title: '操作',
      width: 270,
      render: (_, record) => (
        <Space>
          <Button
            size="small"
            icon={<EyeOutlined />}
            onClick={() => setSelectedKey(record)}
          >
            详情
          </Button>
          <Popconfirm
            title="确认轮换该 API Key？旧 Key 会被撤销。"
            onConfirm={() => runMutation(async () => {
              const result = await rotateApiKey(record.id)
              if (mounted.current) {
                markRevoked(record.id)
                reveal(result, '新 API Key')
              }
            })}
          >
            <Button size="small" disabled={mutating || effectiveApiKeyStatus(record) !== 'active'}>轮换</Button>
          </Popconfirm>
          <Popconfirm
            title="确认撤销该 API Key？"
            onConfirm={() => runMutation(async () => {
              await revokeApiKey(record.id)
              if (mounted.current) {
                markRevoked(record.id)
                message.success('API Key 已撤销')
              }
            })}
          >
            <Button size="small" danger disabled={mutating || effectiveApiKeyStatus(record) === 'revoked'}>
              撤销
            </Button>
          </Popconfirm>
        </Space>
      ),
    },
  ]

  return (
    <Space direction="vertical" size={16} className="page-stack">
      <Alert
        type="info"
        showIcon
        message="API Key 只在创建或轮换后显示一次"
        description="到期时间由服务端按 UTC 校验；已过期或时间异常的 Key 会立即拒绝认证。最后使用时间最多每分钟更新一次。"
      />
      <ResourceError {...keys} />
      <ResourceError {...scopes} error={scopes.error ? `权限目录 · ${scopes.error}` : ''} />
      <ConfigProvider renderEmpty={() => keys.hasResult ? '暂无符合条件的 API Key' : '—'}>
        <ConfigurableTable<ApiKeyItem>
          title="API Key"
          rowKey="id"
          columns={columns}
          dataSource={visibleKeys}
          loading={keys.initialLoading}
          pagination={{
            ...pagination,
            showSizeChanger: true,
            showTotal: (total, [start, end]) => `第 ${start}-${end} 条/总共 ${total} 条`,
            onChange: (current, pageSize) => setPagination((previous) => ({
              current: previous.pageSize === pageSize ? current : 1,
              pageSize,
            })),
          }}
          scroll={{ x: 1280 }}
          actions={<>
            <Input
              aria-label="按名称筛选"
              placeholder="按名称筛选"
              style={{ width: 150 }}
              allowClear
              value={nameFilter}
              onChange={(event) => {
                setNameFilter(event.target.value)
                setPagination((previous) => ({ ...previous, current: 1 }))
              }}
            />
            <Input
              aria-label="按前缀筛选"
              placeholder="按前缀筛选"
              style={{ width: 150 }}
              allowClear
              value={prefixFilter}
              onChange={(event) => {
                setPrefixFilter(event.target.value)
                setPagination((previous) => ({ ...previous, current: 1 }))
              }}
            />
            <ResourceRefresh {...keys} label="刷新 API Key 列表" />
            <Button type="primary" icon={<PlusOutlined />} disabled={mutating || !scopeCatalog} onClick={() => setCreateOpen(true)}>新建</Button>
          </>}
        >
          <Modal
            title="创建 API Key"
            open={createOpen}
            destroyOnHidden
            getContainer={false}
            okText="确认"
            confirmLoading={mutating}
            onOk={() => createForm.submit()}
            onCancel={() => setCreateOpen(false)}
          >
            <Form<ApiKeyFormValues>
              form={createForm}
              layout="vertical"
              clearOnDestroy
              initialValues={{ scopes: scopeCatalog?.default_scopes }}
              onFinish={submitCreate}
            >
              <Form.Item name="name" label="名称" rules={[{ required: true, message: '请输入名称' }]}>
                <Input />
              </Form.Item>
              <Form.Item name="description" label="说明">
                <Input.TextArea />
              </Form.Item>
              <ResourceError {...scopes} />
              <ResourceRefresh {...scopes} label="刷新权限目录" />
              <Form.Item
                name="scopes"
                label="权限范围"
                extra="权限由服务端统一维护。优先授予完成任务所需的最小范围。"
                rules={[{ required: true, message: '请选择权限范围' }]}
              >
                <Select mode="multiple" optionFilterProp="label" options={scopeOptions} loading={scopes.loading} />
              </Form.Item>
              <Form.Item name="expires_at" label="过期时间" tooltip="留空时由服务端设置为 90 天后">
                <DatePicker showTime showNow disabledDate={(current) => current.endOf('day').valueOf() < Date.now()} />
              </Form.Item>
            </Form>
          </Modal>
          {drawerKey && (
            <ApiKeyDetails key={drawerKey.id} record={drawerKey} scopeDefinitions={scopeDefinitions}
              close={() => setSelectedKey(null)} />
          )}
          <Modal title={revealedKey?.title} open={revealedKey !== null} destroyOnHidden getContainer={false} cancelButtonProps={{ hidden: true }}
            onCancel={() => setRevealedKey(null)} onOk={() => setRevealedKey(null)}>
            {revealedKey && <Typography.Text copyable code style={{ overflowWrap: 'anywhere' }}>{revealedKey.value}</Typography.Text>}
          </Modal>
        </ConfigurableTable>
      </ConfigProvider>
    </Space>
  )
}

function ApiKeyDetails({ record, scopeDefinitions, close }: {
  record: ApiKeyItem
  scopeDefinitions: ReadonlyMap<string, ApiKeyScopeDefinition>
  close: () => void
}) {
  const loadUsage = useCallback((signal: AbortSignal) => getApiKeyUsage(record.id, signal), [record.id])
  const usageResource = useAsyncResource(true, loadUsage)
  const usage = usageResource.data
  const detail = usage ?? record
  const statusRecord = effectiveApiKeyStatus(record) === 'revoked' ? record : detail

  return (
    <Drawer title={`API Key 详情 · ${detail.name}`} open onClose={close} width="min(680px, 100vw)"
      getContainer={false} rootStyle={{ position: 'fixed' }}>
      <Spin spinning={usageResource.initialLoading}>
        <Space direction="vertical" size={16} style={{ width: '100%' }}>
          <ResourceError {...usageResource} />
          <ResourceRefresh {...usageResource} label="刷新 API Key 使用记录" />
          <Descriptions
            bordered
            size="small"
            column={1}
            items={[
              { key: 'status', label: '状态', children: statusTag(statusRecord) },
              { key: 'name', label: '名称', children: detail.name },
              { key: 'description', label: '说明', children: detail.description || '-' },
              { key: 'prefix', label: '前缀', children: <Typography.Text code copyable>{detail.key_prefix}</Typography.Text> },
              {
                key: 'scopes',
                label: '权限范围',
                children: (
                  <Space wrap size={[4, 4]}>
                    {(detail.scopes || '').split(',').filter(Boolean).map((scope) => {
                      const definition = scopeDefinitions.get(scope)
                      return (
                        <Tag color={scope === 'admin:*' ? 'red' : 'blue'} key={scope} title={definition?.description}>
                          {scope}{definition ? ` · ${definition.label}` : ''}
                        </Tag>
                      )
                    })}
                  </Space>
                ),
              },
              { key: 'created', label: '创建时间', children: shortDate(detail.created_at) },
              { key: 'expires', label: '到期时间', children: detail.expires_at ? shortDate(detail.expires_at) : '永不过期' },
              { key: 'last-used', label: '最后使用', children: detail.last_used_at ? shortDate(detail.last_used_at) : '从未使用' },
            ]}
          />
          <Alert
            type="info"
            showIcon
            message="使用时间与审计操作含义不同"
            description="最后使用时间表示凭据最近一次通过认证，最多每分钟更新一次；下方只列出有审计记录的管理写操作，不代表完整请求次数。"
          />
          <Space align="baseline">
            <Typography.Title level={5} style={{ margin: 0 }}>最近审计操作</Typography.Title>
            <Typography.Text type="secondary">
              {usage ? `共 ${usage.audit_activity.total} 条` : '—'}
            </Typography.Text>
          </Space>
          {usage && usage.audit_activity.items.length > 0 ? (
            <List dataSource={usage.audit_activity.items} renderItem={renderActivity} />
          ) : usage && (
            <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无审计操作" />
          )}
        </Space>
      </Spin>
    </Drawer>
  )
}
