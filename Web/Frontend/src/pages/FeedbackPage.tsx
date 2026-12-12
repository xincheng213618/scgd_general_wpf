import {
  CheckCircleOutlined,
  ClockCircleOutlined,
  DownloadOutlined,
  InboxOutlined,
  WarningOutlined,
} from '@ant-design/icons'
import type { ActionType, ProColumns } from '@ant-design/pro-components'
import {
  Alert,
  App,
  Button,
  Card,
  Col,
  Descriptions,
  Drawer,
  List,
  Popover,
  Row,
  Segmented,
  Space,
  Spin,
  Statistic,
  Tag,
  Typography,
} from 'antd'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { FeedbackHandlingCard } from '../components/FeedbackHandlingCard'
import { FeedbackSubmitter } from '../components/FeedbackSubmitter'
import { CompactSearchProTable } from '../components/CompactSearchProTable'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { useTableResource } from '../hooks/useTableResource'
import {
  downloadFeedbackAttachment,
  getDeviceUpdateHistory,
  getFeedbackDetail,
  getFeedbackDrawer,
  getFeedbackInbox,
  getFeedbackSelection,
  updateFeedbackStatus,
  updateFeedbackStatuses,
} from '../services/admin'
import type {
  FeedbackDetail,
  FeedbackDrawerHandling,
  FeedbackInboxFilter,
  FeedbackInboxResponse,
  FeedbackItem,
  FeedbackStatus,
} from '../types/admin'
import type { AuthSession } from '../types/site'
import {
  feedbackAgeInfo,
  feedbackBeijingTime,
  feedbackDateRangeUtc,
  feedbackDownloadCutoff,
  feedbackStatusColors,
  feedbackStatusLabels,
  applyFeedbackStatusUpdate,
  feedbackFilterFromSearch,
  feedbackDetailPath,
  feedbackUpdateFilterFromSearch,
  feedbackUpdateHistoryPath,
} from '../utils/feedback'
import { humanSize, shortDate } from '../utils/format'
import { canLinkFeedbackAndUpdates } from '../utils/permissions'
import { createSessionSnapshotCache } from '../utils/sessionSnapshots'
import { normalizeUpdateDeviceId } from '../utils/updateDevices'
import { Link, Navigate, useLocation, useSearchParams } from 'react-router-dom'

const emptyFeedbackItems: FeedbackItem[] = []
const maxBulkFeedback = 500
const inboxSnapshots = createSessionSnapshotCache<FeedbackInboxResponse>()
type FeedbackDrawerSnapshot = FeedbackDetail & { handling?: FeedbackDrawerHandling }

function labelWithCount(label: string, count?: number) {
  return count === undefined ? label : `${label} (${count})`
}

const columnsBase = (session: AuthSession): ProColumns<FeedbackItem>[] => [
  {
    title: '状态',
    dataIndex: 'status',
    width: 110,
    search: false,
    render: (_, record) => (
      <Tag color={feedbackStatusColors[record.status]}>{feedbackStatusLabels[record.status]}</Tag>
    ),
  },
  {
    title: '接收时间与等待',
    dataIndex: 'created_at',
    width: 180,
    search: false,
    render: (_, record) => {
      const age = feedbackAgeInfo(record.status, record.created_at)
      return (
        <Space direction="vertical" size={2}>
          <Typography.Text>{feedbackBeijingTime(record.created_at)}</Typography.Text>
          <Tag color={age.color}>{age.label}</Tag>
        </Space>
      )
    },
  },
  {
    title: '提交账号',
    dataIndex: 'user_name',
    width: 180,
    search: false,
    render: (_, record) => (
      <Space direction="vertical" size={2}>
        <FeedbackSubmitter item={record} session={session} />
        {record.user_name && <Typography.Text type="secondary">客户端 · {record.user_name}</Typography.Text>}
      </Space>
    ),
  },
  {
    title: '机器',
    dataIndex: 'machine',
    width: 170,
    fieldProps: { placeholder: '机器名' },
    render: (_, record) => record.machine_name || '未知机器',
  },
  {
    title: '版本',
    dataIndex: 'app_version',
    width: 130,
    fieldProps: { placeholder: '版本号' },
    render: (_, record) => record.app_version || '-',
  },
  {
    title: '接收日期（北京时间）',
    dataIndex: 'receivedRange',
    valueType: 'dateRange',
    hideInTable: true,
  },
  {
    title: '内容',
    dataIndex: 'query',
    ellipsis: true,
    fieldProps: { placeholder: '编号、客户端用户名、版本或问题描述' },
    render: (_, record) => (
      <Space direction="vertical" size={2}>
        <Typography.Text>{record.message_preview || '仅包含诊断附件'}</Typography.Text>
        <Typography.Text type="secondary" code>{record.feedback_id}</Typography.Text>
      </Space>
    ),
  },
  {
    title: '附件',
    search: false,
    width: 130,
    render: (_, record) => (
      <Typography.Text>{record.attachment_count} 个 · {humanSize(record.attachment_bytes)}</Typography.Text>
    ),
  },
  {
    title: '完整性',
    search: false,
    width: 100,
    render: (_, record) => record.metadata_valid && record.state_valid
      ? <Tag color="green">正常</Tag>
      : <Tag color="orange" icon={<WarningOutlined />}>需检查</Tag>,
  },
]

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

export function FeedbackPage({ session, sessionScope }: { session: AuthSession | null; sessionScope: object | null }) {
  const location = useLocation()
  if (session === null) return <Spin tip="正在验证登录状态…" />
  if (!session.authenticated) return <Navigate to={`/login?${new URLSearchParams({ next: location.pathname + location.search })}`} replace />
  return <AdminFeedbackInbox session={session} sessionScope={sessionScope} />
}

function AdminFeedbackInbox({ session, sessionScope }: { session: AuthSession; sessionScope: object | null }) {
  const { message, modal } = App.useApp()
  const location = useLocation()
  const [searchParams, setSearchParams] = useSearchParams()
  const selectedFeedbackId = searchParams.get('id') || ''
  const isAdminView = location.pathname.startsWith('/admin/')
  const canReadCombinedDrawer = isAdminView && session.feedback_drawer_supported === true
    && (session.is_admin === true || (session.role === 'developer' && session.permissions?.some((permission) => (
      permission === 'feedback:read' || permission === 'feedback:manage'
    ))))
  const canLinkUpdates = isAdminView && canLinkFeedbackAndUpdates(session)
  const linkedFilter = canLinkUpdates ? feedbackUpdateFilterFromSearch(searchParams) : undefined
  const statusFilter = feedbackFilterFromSearch(location.search, !!linkedFilter)
  const handlingDirtyRef = useRef(false)
  const onHandlingDirtyChange = useCallback((dirty: boolean) => { handlingDirtyRef.current = dirty }, [])
  const actionRef = useRef<ActionType>(null)
  const mutationRef = useRef(false)
  const selectionRequest = useRef<AbortController | null>(null)
  const [updating, setUpdating] = useState('')
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [bulkPreparing, setBulkPreparing] = useState(false)
  const [downloading, setDownloading] = useState('')
  const inbox = useTableResource(getFeedbackInbox, actionRef, { owner: sessionScope, snapshots: inboxSnapshots })
  // Reopening the same record starts a new drawer and must not reuse its previous detail snapshot.
  const drawerKey = useMemo(() => Symbol(selectedFeedbackId), [selectedFeedbackId])
  const loadedDrawerKey = useRef<symbol | null>(null)
  const loadDetail = useCallback(async (signal: AbortSignal): Promise<FeedbackDrawerSnapshot> => {
    const detail = loadedDrawerKey.current !== drawerKey && canReadCombinedDrawer
      ? await getFeedbackDrawer(selectedFeedbackId, signal)
      : await getFeedbackDetail(selectedFeedbackId, signal)
    signal.throwIfAborted()
    loadedDrawerKey.current = drawerKey
    return detail
  }, [canReadCombinedDrawer, drawerKey, selectedFeedbackId])
  const detailResource = useAsyncResource(Boolean(selectedFeedbackId), loadDetail, { requestKey: drawerKey })
  const detail = detailResource.data
  const summary = inbox.data?.summary
  const canManage = inbox.data?.access.can_manage === true
  const linkedDetail = canLinkUpdates && detail?.access.scope === 'all' ? detail : null
  const linkedDeviceId = normalizeUpdateDeviceId(linkedDetail?.update_device_id)
  const cutoff = linkedDetail && linkedDeviceId ? feedbackDownloadCutoff(linkedDetail) : undefined
  const updateHistoryPath = linkedDetail ? feedbackUpdateHistoryPath(linkedDetail) : undefined
  useEffect(() => () => selectionRequest.current?.abort(), [])

  const confirmDiscard = (action: () => void) => {
    if (handlingDirtyRef.current) {
      modal.confirm({ title: '放弃未保存的处理记录？', okText: '放弃修改', cancelText: '继续编辑', onOk: action })
    } else action()
  }

  const openDetail = (feedbackId: string) => {
    if (selectedFeedbackId === feedbackId) return
    confirmDiscard(() => setSearchParams((current) => {
      const next = new URLSearchParams(current)
      next.set('id', feedbackId)
      return next
    }))
  }

  const changeStatus = async (feedbackId: string, status: FeedbackStatus) => {
    if (mutationRef.current) return
    mutationRef.current = true
    setUpdating(feedbackId)
    try {
      const result = await updateFeedbackStatus(feedbackId, status)
      if (result.feedback_id === selectedFeedbackId) {
        detailResource.updateData((current) => applyFeedbackStatusUpdate(current, result))
      }
      message.success(`反馈已标记为${feedbackStatusLabels[status]}`)
      setSelectedIds((current) => current.filter((id) => id !== feedbackId))
      inbox.reloadAfterMutation()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '更新反馈状态失败')
    } finally {
      mutationRef.current = false
      setUpdating('')
    }
  }

  const resolveSelection = async (identifiers: string[]) => {
    if (mutationRef.current) return
    mutationRef.current = true
    setUpdating('bulk')
    try {
      const result = await updateFeedbackStatuses(identifiers, 'resolved')
      const updatedDetail = result.results.find((item) => item.feedback_id === selectedFeedbackId)
      if (updatedDetail && !('error' in updatedDetail)) {
        detailResource.updateData((current) => applyFeedbackStatusUpdate(current, updatedDetail))
      }
      const failedIds = result.results.filter((item) => 'error' in item).map((item) => item.feedback_id)
      setSelectedIds(failedIds)
      if (result.failed) {
        message.warning(`已解决 ${result.changed + result.unchanged} 条，失败 ${result.failed} 条；失败项仍保留勾选，可重试`)
      } else {
        message.success(`已将 ${result.changed + result.unchanged} 条反馈标记为已解决`)
      }
      inbox.reloadAfterMutation()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '批量更新失败，请刷新核对后重试')
    } finally {
      mutationRef.current = false
      setUpdating('')
    }
  }

  const confirmResolution = (identifiers: string[]) => {
    modal.confirm({
      title: `将这 ${identifiers.length} 条反馈标记为已解决？`,
      content: '仅修改处理状态，原始反馈和附件继续保留。之后可以重新打开；新收到的反馈不会包含在本次操作中。',
      okText: '全部标记已解决',
      cancelText: '取消',
      onOk: () => resolveSelection(identifiers),
    })
  }

  const prepareResolveAll = async () => {
    if (!inbox.query || inbox.loading || selectionRequest.current) return
    const controller = new AbortController()
    selectionRequest.current = controller
    setBulkPreparing(true)
    try {
      const params = { ...inbox.query, status: 'open' as const }
      const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(15000)])
      const { feedback_ids: identifiers, total } = await getFeedbackSelection(params, signal)
      if (controller.signal.aborted) return
      if (!total) { message.info('当前筛选下没有未解决反馈'); return }
      if (total > maxBulkFeedback) {
        message.info(`请先按机器、版本或日期筛选到 ${maxBulkFeedback} 条以内`)
        return
      }
      if (identifiers.length !== total || new Set(identifiers).size !== total) {
        throw new Error('反馈列表已变化或编号重复，请刷新核对后重试')
      }
      confirmResolution(identifiers)
    } catch (error) {
      if (!controller.signal.aborted) {
        message.error(error instanceof Error && error.name !== 'TimeoutError' ? error.message : '获取待处理反馈失败，请重试')
      }
    } finally {
      selectionRequest.current = null
      setBulkPreparing(false)
    }
  }

  const columns: ProColumns<FeedbackItem>[] = [
    ...columnsBase(session),
    {
      title: '操作',
      search: false,
      width: canManage ? 190 : 90,
      fixed: 'right',
      render: (_, record) => (
        <Space size={0}>
          <Button type="link" onClick={() => void openDetail(record.feedback_id)}>详情</Button>
          {canManage && (
            <Button type="link" disabled={Boolean(updating) || bulkPreparing} loading={updating === record.feedback_id}
              onClick={() => void changeStatus(record.feedback_id, record.status === 'resolved' ? 'in_progress' : 'resolved')}>
              {record.status === 'resolved' ? '重新打开' : '标记已解决'}
            </Button>
          )}
        </Space>
      ),
    },
  ]
  const openCount = summary ? summary.status_counts.new + summary.status_counts.in_progress : undefined
  const oldestOpenAge = summary?.oldest_open_at
    ? feedbackAgeInfo('new', summary.oldest_open_at)
    : null

  return (
    <Space direction="vertical" size="middle" className="page-stack">
      <Row gutter={[16, 16]}>
        <Col xs={12} lg={6}><Card><Statistic title="未解决" value={openCount ?? '—'} prefix={<InboxOutlined />} valueStyle={{ color: openCount ? '#cf1322' : undefined }} /></Card></Col>
        <Col xs={12} lg={6}><Card><Statistic title="新反馈" value={summary?.status_counts.new ?? '—'} valueStyle={{ color: summary?.status_counts.new ? '#cf1322' : undefined }} /></Card></Col>
        <Col xs={12} lg={6}><Card><Statistic title="处理中" value={summary?.status_counts.in_progress ?? '—'} prefix={<ClockCircleOutlined />} /></Card></Col>
        <Col xs={12} lg={6}><Card><Statistic title="已解决" value={summary?.status_counts.resolved ?? '—'} prefix={<CheckCircleOutlined />} /></Card></Col>
      </Row>
      <ResourceError {...inbox} />
      {linkedFilter && (
        <Space wrap>
          <Typography.Text style={{ overflowWrap: 'anywhere' }}>
            {linkedFilter.deviceId ? `按设备标识筛选 ${linkedFilter.deviceId}` : `同名历史反馈 ${linkedFilter.legacyMachine}`}
          </Typography.Text>
          <Button size="small" onClick={() => {
            setSelectedIds([])
            setSearchParams((current) => {
              const next = new URLSearchParams(current)
              next.delete('device_id')
              next.delete('legacy_machine')
              if (next.get('status') === 'all') next.delete('status')
              return next
            })
          }}>清除关联筛选</Button>
        </Space>
      )}
      <div style={{ overflowX: 'auto' }}>
        <Segmented<FeedbackInboxFilter>
          aria-label="反馈状态"
          value={statusFilter}
          onChange={(value) => {
            setSelectedIds([])
            setSearchParams((current) => { const next = new URLSearchParams(current); next.set('status', value); return next })
          }}
          options={[
            { label: labelWithCount('未解决', openCount), value: 'open' },
            { label: labelWithCount('新反馈', summary?.status_counts.new), value: 'new' },
            { label: labelWithCount('处理中', summary?.status_counts.in_progress), value: 'in_progress' },
            { label: labelWithCount('已解决', summary?.status_counts.resolved), value: 'resolved' },
            { label: labelWithCount('全部', summary?.records), value: 'all' },
          ]}
        />
      </div>
      <CompactSearchProTable<FeedbackItem>
        actionRef={actionRef}
        rowKey="feedback_id"
        columns={columns}
        params={{ inboxStatus: statusFilter, linkedDeviceId: linkedFilter?.deviceId, linkedLegacyMachine: linkedFilter?.legacyMachine }}
        dataSource={inbox.data?.items ?? emptyFeedbackItems}
        loading={inbox.initialLoading}
        request={(params) => {
          selectionRequest.current?.abort()
          return inbox.run({
            current: params.current,
            pageSize: params.pageSize,
            status: params.inboxStatus as FeedbackInboxFilter,
            query: params.query as string | undefined,
            machine: params.machine as string | undefined,
            deviceId: params.linkedDeviceId as string | undefined,
            legacyMachine: params.linkedLegacyMachine as string | undefined,
            appVersion: params.app_version as string | undefined,
            ...feedbackDateRangeUtc(params.receivedRange),
          })
        }}
        onSubmit={() => setSelectedIds([])}
        onReset={() => setSelectedIds([])}
        rowSelection={canManage ? {
          selectedRowKeys: selectedIds,
          preserveSelectedRowKeys: true,
          onChange: (keys) => setSelectedIds(keys.map(String)),
          getCheckboxProps: () => ({ disabled: Boolean(updating) || bulkPreparing }),
        } : false}
        tableAlertOptionRender={() => <Button type="link" onClick={() => setSelectedIds([])}>清空选择</Button>}
        pagination={{ defaultPageSize: 20, showSizeChanger: true, showTotal: (total) => `共 ${total} 条` }}
        locale={{ emptyText: statusFilter === 'open' ? '暂无未解决反馈，可切换到“已解决”查看历史记录' : '没有符合条件的反馈' }}
        options={{ density: true, fullScreen: true, reload: false, setting: true }}
        cardBordered
        headerTitle={inbox.data?.access.scope === 'own' ? '我的反馈' : '反馈收件箱'}
        toolBarRender={() => [
          Boolean(openCount) && oldestOpenAge && (
            <Typography.Text key="oldest" type="secondary">最早未解决 · {oldestOpenAge.label}</Typography.Text>
          ),
          summary && (summary.invalid_metadata > 0 || summary.invalid_state > 0) && (
            <Popover key="integrity" trigger="click" title="历史记录异常" content={(
              <Space direction="vertical" size={2}>
                <span>元数据异常 {summary.invalid_metadata} 条</span>
                <span>处理状态异常 {summary.invalid_state} 条</span>
              </Space>
            )}>
              <Button type="text" size="small" icon={<WarningOutlined />}>历史记录异常</Button>
            </Popover>
          ),
          <ResourceRefresh key="refresh" {...inbox} label="刷新反馈列表" disabled={Boolean(updating)} />,
          canManage && selectedIds.length > 0 && <Button key="selected" disabled={selectedIds.length > maxBulkFeedback || Boolean(updating) || bulkPreparing}
            onClick={() => confirmResolution([...selectedIds])}>选中项标记已解决 ({selectedIds.length})</Button>,
          canManage && <Button key="resolve-all" type="primary" icon={<CheckCircleOutlined />}
            loading={bulkPreparing || updating === 'bulk'} disabled={inbox.loading || Boolean(updating) || !openCount}
            onClick={() => void prepareResolveAll()}>一键解决当前筛选</Button>,
        ]}
        scroll={{ x: 1150 }}
      />
      <Drawer
        title="反馈详情"
        width="min(640px, 100vw)"
        open={Boolean(selectedFeedbackId)}
        onClose={() => confirmDiscard(() => {
          setSearchParams((current) => { const next = new URLSearchParams(current); next.delete('id'); return next })
        })}
        loading={detailResource.initialLoading}
        extra={(
          <Space wrap>
            <ResourceRefresh {...detailResource} label="刷新反馈详情" disabled={Boolean(updating)} />
            {detail?.access.can_manage && <>
              {detail.status !== 'in_progress' && <Button disabled={Boolean(updating)} onClick={() => void changeStatus(detail.feedback_id, 'in_progress')}>
                {detail.status === 'resolved' ? '重新打开' : '开始处理'}
              </Button>}
              {detail.status !== 'resolved' && <Button type="primary" icon={<CheckCircleOutlined />}
                loading={updating === detail.feedback_id} disabled={Boolean(updating)}
                onClick={() => void changeStatus(detail.feedback_id, 'resolved')}>标记已解决</Button>}
            </>}
          </Space>
        )}
      >
        <ResourceError {...detailResource} />
        {detail && (
          <Space direction="vertical" size="large" style={{ width: '100%' }}>
            <Typography.Paragraph copyable={{
              text: new URL(feedbackDetailPath(location.pathname, detail.feedback_id, location.search), window.location.origin).href,
              tooltips: ['复制反馈详情链接', '已复制'],
            }} style={{ marginBottom: 0, overflowWrap: 'anywhere' }}>
              反馈编号：{detail.feedback_id}
            </Typography.Paragraph>
            {!detail.metadata_valid && (
              <Alert type="warning" showIcon message="历史记录缺少有效元数据" description="附件仍可下载，提交者、版本和问题描述可能为空。" />
            )}
            <Descriptions bordered size="small" column={1}>
              <Descriptions.Item label="状态"><Tag color={feedbackStatusColors[detail.status]}>{feedbackStatusLabels[detail.status]}</Tag></Descriptions.Item>
              <Descriptions.Item label="服务端接收时间（北京时间）">{feedbackBeijingTime(detail.created_at)}</Descriptions.Item>
              <Descriptions.Item label="提交账号"><FeedbackSubmitter item={detail} session={session} newTab /></Descriptions.Item>
              <Descriptions.Item label="客户端用户名">{detail.user_name || '未提供'}</Descriptions.Item>
              <Descriptions.Item label="机器">
                <Space wrap>
                  {detail.machine_name || '未知机器'}
                  {updateHistoryPath && <Link to={updateHistoryPath} target="_blank" rel="noopener noreferrer">
                    {linkedDeviceId ? '查看设备更新记录' : '按机器名查找候选设备'}
                  </Link>}
                </Space>
              </Descriptions.Item>
              <Descriptions.Item label={linkedDeviceId ? '反馈上报版本' : '应用版本'}>{detail.app_version || '未提供'}</Descriptions.Item>
              {linkedDeviceId && cutoff && (
                <Descriptions.Item label="反馈前最近主程序下载">
                  <FeedbackDownloadSnapshot deviceId={linkedDeviceId} before={cutoff} />
                </Descriptions.Item>
              )}
              <Descriptions.Item label="机器信息">{detail.machine_info || '未提供'}</Descriptions.Item>
              <Descriptions.Item label="客户端标识">{detail.client_ip || '未提供'}</Descriptions.Item>
            </Descriptions>
            <Card size="small" title="问题描述">
              <Typography.Paragraph style={{ whiteSpace: 'pre-wrap', marginBottom: 0 }}>
                {detail.message || '提交时未填写问题描述。'}
              </Typography.Paragraph>
            </Card>
            {isAdminView && (
              <FeedbackHandlingCard key={detail.feedback_id} feedbackId={detail.feedback_id}
                canManage={detail.access.can_manage} initialHandling={detail.handling} onDirtyChange={onHandlingDirtyChange} />
            )}
            <Card size="small" title={`诊断附件（${detail.attachments.length}）`}>
              <List
                dataSource={detail.attachments}
                locale={{ emptyText: '没有诊断附件' }}
                renderItem={(attachment) => (
                  <List.Item
                    actions={[
                      <Button
                        key="download"
                        type="link"
                        icon={<DownloadOutlined />}
                        loading={downloading === attachment.name}
                        onClick={async () => {
                          setDownloading(attachment.name)
                          try {
                            await downloadFeedbackAttachment(detail.feedback_id, attachment.name)
                          } catch (error) {
                            message.error(error instanceof Error ? error.message : '附件下载失败')
                          } finally {
                            setDownloading('')
                          }
                        }}
                      >
                        下载
                      </Button>,
                    ]}
                  >
                    <List.Item.Meta
                      title={attachment.name}
                      description={`${humanSize(attachment.size_bytes)} · ${shortDate(attachment.modified_at)}${attachment.sha256 ? ` · SHA-256 ${attachment.sha256.slice(0, 12)}…` : ''}`}
                    />
                  </List.Item>
                )}
              />
            </Card>
          </Space>
        )}
      </Drawer>
    </Space>
  )
}
