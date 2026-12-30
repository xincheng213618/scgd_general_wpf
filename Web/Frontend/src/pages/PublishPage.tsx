import { CloudUploadOutlined } from '@ant-design/icons'
import {
  Alert,
  App,
  Button,
  Card,
  Flex,
  Form,
  Input,
  List,
  Space,
  Spin,
  Tabs,
  Tag,
  Typography,
} from 'antd'
import type { InputRef, TabsProps } from 'antd'
import { lazy, Suspense, useEffect, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { UploadProgress } from '../components/UploadProgress'
import { usePublishUpload } from '../hooks/usePublishUpload'
import { publishPluginPackage } from '../services/site'
import type { PublishIntegrityPluginIssue, PublishIntegrityReport } from '../types/admin'
import type { AuthSession, UploadContext } from '../types/site'
import { humanSize } from '../utils/format'
import {
  pluginIntegrityIssueHref,
  pluginIntegrityIssueLabel,
  publishIntegrityPluginIssues,
} from '../utils/publishIntegrity'
import { canLinkFeedbackAndUpdates, canOpenAdminRoute, getAdminPublishCapabilities } from '../utils/permissions'
import { impactPath } from '../utils/workstations'
import { appTarget, followupSearch } from '../utils/feedbackFollowup'
import { CvwsPublishTab } from './CvwsPublishTab'
import { usePublishPageResources, type PublishResource } from './publishPageResources'

const TransferPanel = lazy(() => import('../components/TransferPanel').then((module) => ({ default: module.TransferPanel })))
const panelFallback = <div className="route-loading"><Spin aria-label="正在加载发布功能" /></div>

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
  resource: PublishResource<PublishIntegrityReport>
  onPreparePluginPublish: (issue: PublishIntegrityPluginIssue) => void
  session: AuthSession | null
}

function PublishIntegrityPanel({
  canPublishPlugins,
  resource,
  onPreparePluginPublish,
  session,
}: PublishIntegrityPanelProps) {
  const [expanded, setExpanded] = useState(false)
  const { data: report } = resource
  const followupVersion = canLinkFeedbackAndUpdates(session) && session?.feedback_features?.includes('followup')
    ? appTarget(report?.app.latestVersion) : undefined

  return (
    <Card size="small">
      <Flex gap={8} wrap align="center" justify="space-between">
        <Flex gap={8} wrap align="center">
          <Typography.Text strong>发布完整性</Typography.Text>
          {report && (
            <Space wrap size={[0, 4]} role="status" aria-label={integrityStatusText[report.status]}>
              <Tag color="green">通过 {report.okCount}</Tag>
              <Tag color={report.warningCount ? 'gold' : undefined}>提醒 {report.warningCount}</Tag>
              <Tag color={report.errorCount ? 'red' : undefined}>缺失 {report.errorCount}</Tag>
            </Space>
          )}
        </Flex>
        <Space size={4} wrap>
          <ResourceRefresh {...resource} label="刷新发布完整性" />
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
      {resource.error && <div style={{ marginTop: 12 }}><ResourceError {...resource} /></div>}
      <div id="publish-integrity-checks" hidden={!expanded}>
        {expanded && report && (
          <>
            <Space wrap size={[0, 4]} style={{ marginTop: 12 }}>
              <Tag>最新版本 {report.app.latestVersion || '—'}</Tag>
              {followupVersion && <Link to={'/admin/feedback?' + followupSearch(new URLSearchParams(), followupVersion)}>修复回访</Link>}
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
  resource: PublishResource<UploadContext>
  integrity: PublishResource<PublishIntegrityReport>
  draft: PublishIntegrityPluginIssue | null
  onClearDraft: () => void
}

function PluginPublishPanel({ resource, integrity, draft, onClearDraft }: PluginPublishPanelProps) {
  const { message } = App.useApp()
  const [form] = Form.useForm()
  const pluginIdInput = useRef<InputRef>(null)
  const { data: context } = resource
  const [file, setFile] = useState<File | null>(null)
  const [icon, setIcon] = useState<File | null>(null)
  const upload = usePublishUpload(async (body, onProgress) => {
    const result = await publishPluginPackage(body, onProgress)
    // The upload can finish after the user leaves the page.
    integrity.invalidateAfterWrite()
    return result
  })

  useEffect(() => {
    if (!draft) return
    form.setFieldsValue({
      PluginId: draft.pluginId,
      Version: draft.latestVersion,
      Name: draft.name,
    })
    const frame = window.requestAnimationFrame(() => {
      document.getElementById('plugin-publish-panel')?.scrollIntoView({ behavior: 'smooth', block: 'start' })
      pluginIdInput.current?.focus({ preventScroll: true })
    })
    return () => window.cancelAnimationFrame(frame)
  }, [draft, form])

  return (
    <Card id="plugin-publish-panel" title="插件包" extra={<ResourceRefresh {...resource} label="刷新插件包发布设置" />}>
      <Space direction="vertical" size={16} className="wide-space">
        <ResourceError {...resource} />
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
        {context && (
          <Space wrap>
            <Tag icon={<CloudUploadOutlined />}>最大上传 {humanSize(context.max_upload_size_bytes)}</Tag>
            <Tag>保留包数 {context.plugin_package_keep_count ?? '-'}</Tag>
          </Space>
        )}
        <Form
          form={form}
          layout="vertical"
          disabled={upload.active}
          onFinish={async (values) => {
            if (upload.active) return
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
            const published = await upload.submit(data)
            if (!published) return
            const { result } = published
            message.success(`已发布 ${result.pluginId} ${result.version}`)
            form.resetFields()
            setFile(null)
            setIcon(null)
            onClearDraft()
          }}
        >
          <Form.Item label="插件包" required>
            <input
              key={upload.completed}
              type="file"
              accept=".cvxp,.zip"
              disabled={upload.active}
              onChange={(event) => {
                setFile(event.target.files?.[0] || null)
                upload.clearFeedback()
              }}
            />
          </Form.Item>
          <Form.Item name="PluginId" label="插件 ID" rules={[{ required: true, message: '请输入插件 ID' }]}>
            <Input ref={pluginIdInput} placeholder="Spectrum" />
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
            <input key={upload.completed} type="file" accept="image/*" disabled={upload.active} onChange={(event) => setIcon(event.target.files?.[0] || null)} />
          </Form.Item>
          {upload.error && <Alert type="error" showIcon message={upload.error} />}
          <UploadProgress active={upload.active} file={file} percent={upload.percent} />
          <Button type="primary" htmlType="submit" loading={upload.active}>
            发布插件包
          </Button>
        </Form>
      </Space>
    </Card>
  )
}

interface PublishPageProps {
  session: AuthSession | null
  sessionScope: object | null
}

export function PublishPage({ session, sessionScope }: PublishPageProps) {
  const {
    publishPlugins,
    publishReleases,
    readIntegrity,
    transferFiles,
  } = getAdminPublishCapabilities(session)
  const [activeTab, setActiveTab] = useState(publishPlugins ? 'plugin' : publishReleases ? 'cvws' : 'transfer')
  const [cvwsOpened, setCvwsOpened] = useState(activeTab === 'cvws')
  const [pluginDraft, setPluginDraft] = useState<PublishIntegrityPluginIssue | null>(null)
  const { integrity, plugin, cvws } = usePublishPageResources(sessionScope, {
    integrity: readIntegrity,
    plugin: publishPlugins,
    cvws: publishReleases && cvwsOpened,
  })

  const preparePluginPublish = (issue: PublishIntegrityPluginIssue) => {
    setPluginDraft({ ...issue })
    setActiveTab('plugin')
  }

  const tabItems: NonNullable<TabsProps['items']> = []
  if (publishPlugins) {
    tabItems.push({
      key: 'plugin',
      label: '插件包发布',
      children: (
        <PluginPublishPanel
          resource={plugin}
          integrity={integrity}
          draft={pluginDraft}
          onClearDraft={() => setPluginDraft(null)}
        />
      ),
    })
  }
  if (publishReleases) {
    tabItems.push({
      key: 'cvws',
      label: '服务包发布',
      children: <CvwsPublishTab resource={cvws} />,
    })
  }
  if (transferFiles) {
    tabItems.push({
      key: 'transfer',
      label: '文件中转',
      children: <Suspense fallback={panelFallback}><TransferPanel /></Suspense>,
    })
  }
  const visibleActiveTab = tabItems.some((item) => item.key === activeTab)
    ? activeTab
    : tabItems[0]?.key

  return (
    <Space direction="vertical" size={12} className="page-stack">
      {canLinkFeedbackAndUpdates(session) && <Link to={impactPath}>发布影响预演</Link>}
      {readIntegrity && (
        <PublishIntegrityPanel
          canPublishPlugins={publishPlugins}
          resource={integrity}
          onPreparePluginPublish={preparePluginPublish}
          session={session}
        />
      )}
      {tabItems.length > 0 && (
        <Tabs
          activeKey={visibleActiveTab}
          onChange={(key) => {
            setActiveTab(key)
            if (key === 'cvws') setCvwsOpened(true)
          }}
          items={tabItems}
        />
      )}
    </Space>
  )
}
