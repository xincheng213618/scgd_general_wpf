import { CloudUploadOutlined, ReloadOutlined } from '@ant-design/icons'
import {
  Alert,
  App,
  Button,
  Card,
  Checkbox,
  Flex,
  Form,
  Input,
  List,
  Space,
  Table,
  Tabs,
  Tag,
  Typography,
} from 'antd'
import type { TabsProps } from 'antd'
import type { ColumnsType } from 'antd/es/table'
import { useCallback, useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { TransferPanel } from '../components/TransferPanel'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getPublishIntegrity } from '../services/admin'
import {
  getCvwsContext,
  getUploadContext,
  publishCvwsPackage,
  publishPluginPackage,
} from '../services/site'
import type { PublishIntegrityPluginIssue } from '../types/admin'
import type { AuthSession, CvwsContext, UploadContext } from '../types/site'
import { humanSize, shortDate } from '../utils/format'
import {
  pluginIntegrityIssueHref,
  pluginIntegrityIssueLabel,
  publishIntegrityPluginIssues,
} from '../utils/publishIntegrity'
import { UploadProgress } from '../components/UploadProgress'
import { canOpenAdminRoute, getAdminPublishCapabilities } from '../utils/permissions'
import { publishRequestError } from '../utils/publishRequestError'

const integrityStatusText = {
  ok: '发布资料齐全',
  warning: '存在提醒项',
  error: '存在缺失项',
}

const integrityStatusColor = {
  ok: 'green',
  warning: 'gold',
  error: 'red',
} as const

interface PublishIntegrityPanelProps {
  canPublishPlugins: boolean
  refreshToken: number
  onPreparePluginPublish: (issue: PublishIntegrityPluginIssue) => void
  session: AuthSession | null
}

function PublishIntegrityPanel({
  canPublishPlugins,
  refreshToken,
  onPreparePluginPublish,
  session,
}: PublishIntegrityPanelProps) {
  const [expanded, setExpanded] = useState(false)
  const { data: report, loading, error, reload } = useAsyncResource(true, getPublishIntegrity, { requestKey: String(refreshToken) })

  return (
    <Card size="small">
      <Flex gap={8} wrap align="center" justify="space-between">
        <Flex gap={8} wrap align="center">
          <Typography.Text strong>发布完整性</Typography.Text>
          {error ? (
            <Typography.Text type="danger" role="alert" style={{ overflowWrap: 'anywhere' }}>{error}</Typography.Text>
          ) : report ? (
            <Space wrap size={[0, 4]} role="status" aria-label={integrityStatusText[report.status]}>
              <Tag color="green">通过 {report.okCount}</Tag>
              <Tag color={report.warningCount ? 'gold' : undefined}>提醒 {report.warningCount}</Tag>
              <Tag color={report.errorCount ? 'red' : undefined}>缺失 {report.errorCount}</Tag>
            </Space>
          ) : (
            <Typography.Text type="secondary" role="status">检查中</Typography.Text>
          )}
        </Flex>
        <Space size={4}>
          <Button size="small" icon={<ReloadOutlined />} loading={loading} onClick={reload}>重新检查</Button>
          <Button
            size="small"
            type="link"
            disabled={!report}
            aria-expanded={expanded}
            aria-controls="publish-integrity-checks"
            onClick={() => setExpanded((value) => !value)}
          >{expanded ? '收起明细' : '查看明细'}</Button>
        </Space>
      </Flex>
      <div id="publish-integrity-checks" hidden={!expanded}>
        {expanded && report && (
          <>
            <Space wrap size={[0, 4]} style={{ marginTop: 12 }}>
              {error && <Tag color={integrityStatusColor[report.status]}>上次检查</Tag>}
              <Tag>最新版本 {report.app.latestVersion || '—'}</Tag>
              <Tag>插件 {report.plugins.total}</Tag>
              <Tag>文档 {report.docs.indexedDocumentCount}</Tag>
            </Space>
            <List
              size="small"
              dataSource={report.checks}
              renderItem={(item) => {
                const pluginIssues = publishIntegrityPluginIssues(report, item.key)
                const canOpenAction = !item.actionHref?.startsWith('/admin')
                  || (item.actionHref === '/admin/publish'
                    ? canPublishPlugins
                    : canOpenAdminRoute(session, item.actionHref))
                const actions = item.status !== 'ok' && item.actionHref && pluginIssues.length === 0 && canOpenAction
                  ? [<Link to={item.actionHref} key="fix">处理</Link>]
                  : undefined
                return (
                  <List.Item actions={actions}>
                    <List.Item.Meta
                      title={(
                        <Space wrap size={[0, 4]}>
                          <Tag color={integrityStatusColor[item.status]}>{item.title}</Tag>
                          <Typography.Text>{item.detail}</Typography.Text>
                        </Space>
                      )}
                      description={pluginIssues.length > 0 ? (
                        <Space direction="vertical" size={4} style={{ marginTop: 8 }}>
                          {pluginIssues.map((issue) => (
                            <Space key={issue.pluginId || issue.name} wrap size={4}>
                              <Link to={pluginIntegrityIssueHref(issue)}>
                                <Tag color="gold">{pluginIntegrityIssueLabel(issue)}</Tag>
                              </Link>
                              {canPublishPlugins && (
                                <Button type="link" size="small" onClick={() => {
                                  setExpanded(false)
                                  onPreparePluginPublish(issue)
                                }}>
                                  补充发布资料
                                </Button>
                              )}
                            </Space>
                          ))}
                        </Space>
                      ) : undefined}
                    />
                  </List.Item>
                )
              }}
            />
          </>
        )}
      </div>
    </Card>
  )
}

interface PluginPublishPanelProps {
  draft: PublishIntegrityPluginIssue | null
  onClearDraft: () => void
  onPublished: () => void
}

function PluginPublishPanel({ draft, onClearDraft, onPublished }: PluginPublishPanelProps) {
  const { message } = App.useApp()
  const [form] = Form.useForm()
  const [context, setContext] = useState<UploadContext | null>(null)
  const [file, setFile] = useState<File | null>(null)
  const [icon, setIcon] = useState<File | null>(null)
  const [submitting, setSubmitting] = useState(false)
  const [uploadProgress, setUploadProgress] = useState(0)
  const [publishError, setPublishError] = useState('')

  useEffect(() => {
    getUploadContext().then(setContext).catch(() => undefined)
  }, [])

  useEffect(() => {
    if (!draft) return
    form.setFieldsValue({
      PluginId: draft.pluginId,
      Version: draft.latestVersion,
      Name: draft.name,
    })
  }, [draft, form])

  return (
    <Card id="plugin-publish-panel">
      <Space direction="vertical" size={16} className="wide-space">
        {draft && (
          <Alert
            type="warning"
            showIcon
            closable
            onClose={() => {
              form.resetFields()
              onClearDraft()
            }}
            message={`正在补充 ${pluginIntegrityIssueLabel(draft)} 的发布资料`}
          />
        )}
        <Space wrap>
          <Tag icon={<CloudUploadOutlined />}>最大上传 {humanSize(context?.max_upload_size_bytes)}</Tag>
          <Tag>保留包数 {context?.plugin_package_keep_count ?? '-'}</Tag>
        </Space>
        <Form
          form={form}
          layout="vertical"
          disabled={submitting}
          onFinish={async (values) => {
            if (submitting) return
            if (!file) {
              message.error('请选择插件包')
              return
            }
            const data = new FormData()
            data.append('package', file)
            if (icon) data.append('icon', icon)
            Object.entries(values).forEach(([key, value]) => {
              if (value !== undefined && value !== null && String(value).trim() !== '') {
                data.append(key, String(value))
              }
            })
            setSubmitting(true)
            setUploadProgress(0)
            setPublishError('')
            try {
              const result = await publishPluginPackage(data, setUploadProgress)
              message.success(`已发布 ${result.pluginId} ${result.version}`)
              form.resetFields()
              setFile(null)
              setIcon(null)
              onClearDraft()
              onPublished()
            } catch (error) {
              setUploadProgress(0)
              setPublishError(publishRequestError(error))
            } finally {
              setSubmitting(false)
            }
          }}
        >
          <Form.Item label="插件包" required>
            <input
              type="file"
              accept=".cvxp,.zip"
              disabled={submitting}
              onChange={(event) => {
                setFile(event.target.files?.[0] || null)
                setUploadProgress(0)
              }}
            />
          </Form.Item>
          <Form.Item name="PluginId" label="插件 ID" rules={[{ required: true, message: '请输入插件 ID' }]}>
            <Input placeholder="Spectrum" />
          </Form.Item>
          <Form.Item name="Version" label="版本号" rules={[{ required: true, message: '请输入版本号' }]}>
            <Input placeholder="1.0.0.1" />
          </Form.Item>
          <Form.Item name="Name" label="名称">
            <Input />
          </Form.Item>
          <Form.Item name="Description" label="描述">
            <Input.TextArea rows={3} />
          </Form.Item>
          <Form.Item name="Author" label="作者">
            <Input />
          </Form.Item>
          <Form.Item name="Category" label="分类">
            <Input />
          </Form.Item>
          <Form.Item name="RequiresVersion" label="最低 ColorVision 版本">
            <Input />
          </Form.Item>
          <Form.Item name="ChangeLog" label="更新说明">
            <Input.TextArea rows={4} />
          </Form.Item>
          <Form.Item label="图标">
            <input type="file" accept="image/*" disabled={submitting} onChange={(event) => setIcon(event.target.files?.[0] || null)} />
          </Form.Item>
          {publishError && <Alert type="error" showIcon message={publishError} />}
          <UploadProgress active={submitting} file={file} percent={uploadProgress} />
          <Button type="primary" htmlType="submit" loading={submitting}>
            发布插件包
          </Button>
        </Form>
      </Space>
    </Card>
  )
}

function CvwsPublishPanel() {
  const { message } = App.useApp()
  const [context, setContext] = useState<CvwsContext | null>(null)
  const [file, setFile] = useState<File | null>(null)
  const [version, setVersion] = useState('')
  const [setLatest, setSetLatest] = useState(true)
  const [submitting, setSubmitting] = useState(false)
  const [uploadProgress, setUploadProgress] = useState(0)
  const [publishError, setPublishError] = useState('')

  const load = useCallback(() => getCvwsContext().then(setContext).catch(() => undefined), [])

  useEffect(() => {
    load()
  }, [load])

  const columns: ColumnsType<CvwsContext['packages'][number]> = [
    { title: '文件名', dataIndex: 'fileName' },
    { title: '版本', dataIndex: 'version', width: 140 },
    { title: '大小', dataIndex: 'size', width: 120, render: (value) => humanSize(value) },
    { title: '修改时间', dataIndex: 'modifiedDisplay', width: 180, render: (value, record) => shortDate(record.modified || value) },
    { title: '操作', width: 100, render: (_, record) => <Button href={record.downloadUrl}>下载</Button> },
  ]

  return (
    <Space direction="vertical" size={16} className="wide-space">
      <Card>
        <Space direction="vertical" className="wide-space">
          <Space wrap>
            <Tag>当前版本 {context?.latest_version || '未设置'}</Tag>
            <Tag>服务包 {context?.package_count ?? 0}</Tag>
            <Typography.Text type="secondary">{context?.tool_dir_display}</Typography.Text>
          </Space>
          <input
            type="file"
            accept=".zip"
            disabled={submitting}
            onChange={(event) => {
              setFile(event.target.files?.[0] || null)
              setUploadProgress(0)
            }}
          />
          <Input placeholder="版本号，可留空从文件名推断" value={version} disabled={submitting} onChange={(event) => setVersion(event.target.value)} />
          <Checkbox checked={setLatest} disabled={submitting} onChange={(event) => setSetLatest(event.target.checked)}>设为最新版本</Checkbox>
          {publishError && <Alert type="error" showIcon message={publishError} />}
          <Button
            type="primary"
            loading={submitting}
            onClick={async () => {
              if (submitting) return
              if (!file) {
                message.error('请选择服务包')
                return
              }
              const data = new FormData()
              data.append('package', file)
              data.append('version', version)
              data.append('set_latest', String(setLatest))
              setSubmitting(true)
              setUploadProgress(0)
              setPublishError('')
              try {
                await publishCvwsPackage(data, setUploadProgress)
                message.success('服务包已发布')
                setFile(null)
                setVersion('')
                await load()
              } catch (error) {
                setUploadProgress(0)
                setPublishError(publishRequestError(error))
              } finally {
                setSubmitting(false)
              }
            }}
          >
            发布服务包
          </Button>
          <UploadProgress active={submitting} file={file} percent={uploadProgress} />
        </Space>
      </Card>
      <Card title="现有服务包">
        <Table rowKey="fileName" columns={columns} dataSource={context?.packages || []} />
      </Card>
    </Space>
  )
}

interface PublishPageProps {
  session: AuthSession | null
}

export function PublishPage({ session }: PublishPageProps) {
  const [activeTab, setActiveTab] = useState('plugin')
  const [pluginDraft, setPluginDraft] = useState<PublishIntegrityPluginIssue | null>(null)
  const [integrityRefreshToken, setIntegrityRefreshToken] = useState(0)
  const {
    publishPlugins,
    publishReleases,
    readIntegrity,
    transferFiles,
  } = getAdminPublishCapabilities(session)

  const preparePluginPublish = (issue: PublishIntegrityPluginIssue) => {
    setPluginDraft({ ...issue })
    setActiveTab('plugin')
    window.requestAnimationFrame(() => {
      document.getElementById('plugin-publish-panel')?.scrollIntoView({ behavior: 'smooth', block: 'start' })
    })
  }

  const tabItems: NonNullable<TabsProps['items']> = []
  if (publishPlugins) {
    tabItems.push({
      key: 'plugin',
      label: '插件包发布',
      children: (
        <PluginPublishPanel
          draft={pluginDraft}
          onClearDraft={() => setPluginDraft(null)}
          onPublished={() => setIntegrityRefreshToken((value) => value + 1)}
        />
      ),
    })
  }
  if (publishReleases) {
    tabItems.push({ key: 'cvws', label: '服务包发布', children: <CvwsPublishPanel /> })
  }
  if (transferFiles) {
    tabItems.push({ key: 'transfer', label: '文件中转', children: <TransferPanel /> })
  }
  const visibleActiveTab = tabItems.some((item) => item.key === activeTab)
    ? activeTab
    : tabItems[0]?.key

  return (
    <Space direction="vertical" size={12} className="page-stack">
      {readIntegrity && (
        <PublishIntegrityPanel
          canPublishPlugins={publishPlugins}
          refreshToken={integrityRefreshToken}
          onPreparePluginPublish={preparePluginPublish}
          session={session}
        />
      )}
      {tabItems.length > 0 && (
        <Tabs
          activeKey={visibleActiveTab}
          onChange={setActiveTab}
          items={tabItems}
        />
      )}
    </Space>
  )
}
