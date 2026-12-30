import { CheckCircleOutlined, LeftOutlined, RightOutlined } from '@ant-design/icons'
import type { ActionType } from '@ant-design/pro-components'
import { App, Button, Drawer, Empty, Flex, Grid, Spin } from 'antd'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Navigate, useLocation, useSearchParams } from 'react-router-dom'
import { FeedbackQueueControls } from '../components/FeedbackQueueControls'
import { FeedbackQueueTable } from '../components/FeedbackQueueTable'
import { FeedbackFollowupList } from '../components/FeedbackFollowupList'
import { RegressionSamples } from '../components/RegressionSamples'
import { FeedbackReview } from '../components/FeedbackReview'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { useTableResource } from '../hooks/useTableResource'
import {
  getFeedbackDetail, getFeedbackDrawer, getFeedbackInbox, getFeedbackSelection, updateFeedbackStatus,
  updateFeedbackStatuses, type FeedbackInboxParams,
} from '../services/admin'
import type {
  FeedbackDetail, FeedbackDrawerHandling, FeedbackInboxResponse, FeedbackItem, FeedbackStatus,
} from '../types/admin'
import type { AuthSession } from '../types/site'
import {
  applyFeedbackFilters, applyFeedbackStatusUpdate, feedbackAgeInfo, feedbackDateBounds, feedbackFilterFromSearch,
  feedbackFiltersFromSearch, feedbackFocusLabels, feedbackQueueLabels, feedbackStatusLabels, feedbackUpdateFilterFromSearch,
  statusForFeedbackFocus, type FeedbackFilters,
} from '../utils/feedback'
import { canLinkFeedbackAndUpdates } from '../utils/permissions'
import { followupSearch } from '../utils/feedbackFollowup'
import { createSessionSnapshotCache } from '../utils/sessionSnapshots'
import './FeedbackPage.css'

const emptyFeedbackItems: FeedbackItem[] = []
const maxBulkFeedback = 500
const inboxSnapshots = createSessionSnapshotCache<FeedbackInboxResponse>()
type FeedbackDrawerSnapshot = FeedbackDetail & { handling?: FeedbackDrawerHandling }

function useFeedbackDetail(selectedFeedbackId: string, canReadCombinedDrawer: boolean) {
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
  return useAsyncResource(Boolean(selectedFeedbackId), loadDetail, { requestKey: drawerKey })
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
  const fullAccess = session.is_admin === true || (session.role === 'developer' && session.permissions?.some((permission) => (
    permission === 'feedback:read' || permission === 'feedback:manage'
  ))) === true
  const canReadCombinedDrawer = isAdminView && fullAccess && session.feedback_drawer_supported === true
  const samplesEnabled = isAdminView && fullAccess && session.feedback_features?.includes('samples')
  const [samplesOpen, setSamplesOpen] = useState(false)
  const canLinkUpdates = isAdminView && canLinkFeedbackAndUpdates(session)
  const canFollowup = canLinkUpdates && session.feedback_features?.includes('followup')
  const following = canFollowup && searchParams.get('followup') === '1'
  const [followupRevision, setFollowupRevision] = useState(0)
  const linkedFilter = canLinkUpdates ? feedbackUpdateFilterFromSearch(searchParams) : undefined
  const fullText = !!session.feedback_features?.includes('queue')
  const queue = isAdminView && fullAccess && fullText
  const statusFilter = feedbackFilterFromSearch(location.search, !!linkedFilter)
  const filters = feedbackFiltersFromSearch(searchParams, queue)
  const screens = Grid.useBreakpoint()
  const phone = screens.lg === false
  const [query, setQuery] = useState('')
  const [draft, setDraft] = useState('')
  const criteria: FeedbackInboxParams = {
    queue, fullText, status: statusFilter, query,
    machine: filters.machine, appVersion: filters.appVersion, exactMachine: filters.exactMachine, exactVersion: filters.exactVersion,
    deviceId: linkedFilter?.deviceId, legacyMachine: linkedFilter?.legacyMachine,
    ...feedbackDateBounds(filters.start, filters.end), focus: filters.focus, sort: filters.sort,
  }
  const filterKey = JSON.stringify(criteria)
  const [selection, setSelection] = useState<{ key: string; ids: string[] }>({ key: filterKey, ids: [] })
  const selectedIds = selection.key === filterKey ? selection.ids : []
  const [reviewPage, setReviewPage] = useState<string[]>([])
  const handlingDirtyRef = useRef(false)
  const onHandlingDirtyChange = useCallback((dirty: boolean) => { handlingDirtyRef.current = dirty }, [])
  const actionRef = useRef<ActionType>(null)
  const mutationRef = useRef(false)
  const selectionRequest = useRef<AbortController | null>(null)
  const [updating, setUpdating] = useState('')
  const [bulkPreparing, setBulkPreparing] = useState(false)
  const inbox = useTableResource(getFeedbackInbox, actionRef, { owner: sessionScope, snapshots: inboxSnapshots })
  const busy = !!updating || bulkPreparing
  const currentPage = inbox.data?.items ?? emptyFeedbackItems
  const detailResource = useFeedbackDetail(selectedFeedbackId, canReadCombinedDrawer)
  const detail = detailResource.data
  const summary = inbox.data?.summary
  const canManage = inbox.data?.access.can_manage === true
  const pendingCount = summary && (statusFilter === 'new' || statusFilter === 'in_progress'
    ? summary.status_counts[statusFilter]
    : summary.status_counts.new + summary.status_counts.in_progress)
  const isCurrent = inbox.query && Object.entries(criteria).every(([name, value]) => inbox.query?.[name as keyof FeedbackInboxParams] === value)
  const canBulkUpdate = isCurrent && canManage && draft.trim() === query && !busy && !inbox.loading && !inbox.error
  const canResolveFilter = canBulkUpdate && statusFilter !== 'resolved'
    && !!pendingCount && !!inbox.data?.total
  useEffect(() => () => selectionRequest.current?.abort(), [filterKey])

  const confirmDiscard = (action: () => void) => {
    if (handlingDirtyRef.current) {
      modal.confirm({ title: '放弃未保存的处理记录？', okText: '放弃修改', cancelText: '继续编辑', onOk: action })
    } else action()
  }

  const resetSelection = () => {
    selectionRequest.current?.abort()
    setSelection({ key: filterKey, ids: [] })
  }

  const updateFilters = (values: FeedbackFilters) => {
    resetSelection()
    setSearchParams((current) => {
      const next = applyFeedbackFilters(current, values)
      const target = statusForFeedbackFocus(statusFilter, values.focus)
      if (target !== statusFilter) next.set('status', target)
      return next
    })
  }

  const clearFilters = (all: boolean) => {
    resetSelection()
    if (all) { setQuery(''); setDraft('') }
    setSearchParams((current) => {
      const next = all ? applyFeedbackFilters(current, {}) : new URLSearchParams(current)
      next.delete('device_id')
      next.delete('legacy_machine')
      if (linkedFilter && next.get('status') === 'all') next.delete('status')
      return next
    })
  }

  const openDetail = (feedbackId: string, fromIds?: string[], target?: string) => {
    if (selectedFeedbackId === feedbackId) return
    confirmDiscard(() => {
      // Preserve the page order while the reviewer resolves records that leave the filter.
      if (!selectedFeedbackId) setReviewPage(fromIds ?? currentPage.map((row) => row.feedback_id))
      setSearchParams((current) => {
        const next = new URLSearchParams(current)
        if (target) next.set('target', target)
        next.set('id', feedbackId)
        return next
      }, { replace: !!selectedFeedbackId })
    })
  }
  const reviewIds = reviewPage.includes(selectedFeedbackId) ? reviewPage : following ? [] : currentPage.map((item) => item.feedback_id)
  const reviewIndex = reviewIds.indexOf(selectedFeedbackId)
  const closeDetail = () => confirmDiscard(() => {
    setReviewPage([])
    setSearchParams((current) => { const next = new URLSearchParams(current); next.delete('id'); return next }, { replace: true })
  })

  const refreshFeedback = () => {
    inbox.reloadAfterMutation()
    if (following) setFollowupRevision((value) => value + 1)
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
      setSelection((previous) => ({ ...previous, ids: previous.ids.filter((id) => id !== feedbackId) }))
      refreshFeedback()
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
      setSelection({ key: filterKey, ids: failedIds })
      if (result.failed) {
        message.warning(`已解决 ${result.changed + result.unchanged} 条，失败 ${result.failed} 条；失败项仍保留勾选，可重试`)
      } else {
        message.success(`已将 ${result.changed + result.unchanged} 条反馈标记为已解决`)
      }
      refreshFeedback()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '批量更新失败，请刷新核对后重试')
    } finally {
      mutationRef.current = false
      setUpdating('')
    }
  }

  const confirmResolution = (identifiers: string[], byFilter = false) => {
    const scope = [
      statusFilter === 'all' ? '未解决' : feedbackQueueLabels[statusFilter],
      filters.focus && feedbackFocusLabels[filters.focus], query && `搜索「${query}」`,
      filters.machine, filters.appVersion, filters.start && `从 ${filters.start}`, filters.end && `至 ${filters.end}`,
      linkedFilter?.legacyMachine, linkedFilter?.deviceId,
    ].filter(Boolean).join(' · ')
    modal.confirm({
      title: `将${byFilter ? '筛选内的' : '已勾选的'} ${identifiers.length} 条反馈标记为已解决？`,
      content: <div className="feedback-confirm">
        {byFilter && <p>{scope}</p>}
        <p>仅更新以下编号的状态，保留原始反馈、附件与处理记录。之后收到的新反馈不会受影响。</p>
        <details><summary>核对反馈编号（{identifiers.length}）</summary>
          <ul>{identifiers.map((id) => <li key={id}>{id}</li>)}</ul>
        </details>
      </div>,
      okText: '标记已解决', cancelText: '取消', onOk: () => resolveSelection(identifiers),
    })
  }

  const prepareResolveAll = async () => {
    if (!inbox.query || !canResolveFilter || selectionRequest.current) return
    const controller = new AbortController()
    selectionRequest.current = controller
    setBulkPreparing(true)
    try {
      const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(15000)])
      const { feedback_ids: identifiers, total } = await getFeedbackSelection(inbox.query, signal)
      if (controller.signal.aborted) return
      if (!total) { message.info('当前筛选下没有未解决反馈'); return }
      if (total > maxBulkFeedback) {
        message.info(`请先按机器、版本或日期筛选到 ${maxBulkFeedback} 条以内`)
        return
      }
      if (identifiers.length !== total || new Set(identifiers).size !== total) {
        throw new Error('反馈列表已变化或编号重复，请刷新核对后重试')
      }
      confirmResolution(identifiers, true)
    } catch (error) {
      if (!controller.signal.aborted) {
        message.error(error instanceof Error && error.name !== 'TimeoutError' ? error.message : '获取待处理反馈失败，请重试')
      }
    } finally {
      if (selectionRequest.current === controller) {
        selectionRequest.current = null
        setBulkPreparing(false)
      }
    }
  }

  const oldest = summary?.oldest_open_at && statusFilter === 'open' ? feedbackAgeInfo('new', summary.oldest_open_at) : undefined
  const limitSelection = selectedIds.length > maxBulkFeedback

  return (
    <div className="feedback-inbox">
      {following ? <FeedbackFollowupList revision={followupRevision} onOpen={openDetail} />
        : <FeedbackQueueControls page={inbox.data} queue={queue} fullText={fullText} showNames={canLinkUpdates}
        filters={filters} status={statusFilter} linked={linkedFilter} query={query} draft={draft}
        onDraft={(value) => { selectionRequest.current?.abort(); setDraft(value) }}
        onChange={updateFilters} onQuery={(value) => { resetSelection(); setQuery(value); setDraft(value) }}
        onClearLinked={() => clearFilters(false)} onReset={() => clearFilters(true)}
        onStatus={(status) => {
          resetSelection()
          setSearchParams((current) => {
            const next = new URLSearchParams(current)
            if (statusForFeedbackFocus(status, filters.focus) !== status) next.delete('focus')
            next.set('status', status)
            return next
          })
        }} />}
      {!following && <ResourceError {...inbox} />}
      {!following && <FeedbackQueueTable
        display={{
          session, compact: !screens.xl, phone, queue, query: inbox.query?.query ?? '', canManage, busy, updating,
          onOpen: openDetail, onStatus: changeStatus, onFilter: (patch) => updateFilters({ ...filters, ...patch }),
        }}
        actionRef={actionRef} params={{ ...criteria }}
        dataSource={currentPage} loading={inbox.initialLoading}
        request={(params) => {
          selectionRequest.current?.abort()
          return inbox.run({ ...criteria, current: params.current, pageSize: params.pageSize })
        }}
        rowSelection={canManage ? {
          selectedRowKeys: selectedIds,
          preserveSelectedRowKeys: true,
          onChange: (keys) => setSelection({ key: filterKey, ids: keys.map(String) }),
          getCheckboxProps: (item) => ({
            disabled: busy || item.status === 'resolved' || !item.state_valid,
            'aria-label': `选择反馈 ${item.feedback_id}`,
          }),
        } : false}
        tableAlertRender={() => (
          <Flex wrap gap={8} align="center">
            <span>已选 {selectedIds.length} 条{limitSelection && `，每次最多 ${maxBulkFeedback} 条`}</span>
            <Button size="small" type="link" onClick={resetSelection}>清空选择</Button>
            <Button size="small" disabled={limitSelection || !canBulkUpdate || !selectedIds.length}
              onClick={() => confirmResolution([...selectedIds])}>选中项标记已解决</Button>
          </Flex>
        )}
        tableAlertOptionRender={false}
        pagination={{ defaultPageSize: 20, showSizeChanger: true, responsive: true, showLessItems: true,
          showTotal: (total) => `共 ${total} 条` }}
        locale={{ emptyText: inbox.error && !inbox.hasResult ? '暂时无法读取反馈' : (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={statusFilter === 'open' && !query && !filters.focus
            ? '当前范围内没有未解决反馈' : '没有符合条件的反馈'} />
        ) }}
        headerTitle={(
          <Flex align="center" gap={10} wrap>
            <span role="status">{inbox.data ? `${inbox.data.total} 条反馈` : inbox.loading ? '读取中' : '反馈列表'}</span>
            {oldest && <span className="feedback-secondary">最早未解决 · {oldest.label}</span>}
          </Flex>
        )}
        toolBarRender={() => [
          <ResourceRefresh key="refresh" {...inbox} label="刷新反馈列表" disabled={busy} />,
          canFollowup && <Button key="followup" size="small" disabled={busy}
            onClick={() => { resetSelection(); setSearchParams(followupSearch(searchParams)) }}>修复回访</Button>,
          samplesEnabled && <Button key="samples" size="small" onClick={() => setSamplesOpen(true)}>回归样本库</Button>,
          canManage && statusFilter !== 'resolved' && <Button key="resolve-filter" size="small" icon={<CheckCircleOutlined />}
            loading={bulkPreparing || updating === 'bulk'} disabled={!canResolveFilter}
            onClick={() => void prepareResolveAll()}>按筛选批量解决</Button>,
        ]}
      />}
      {samplesEnabled && <Drawer title="回归样本库" width="min(900px, 100vw)" open={samplesOpen} destroyOnHidden
        onClose={() => setSamplesOpen(false)}>
        <RegressionSamples />
      </Drawer>}
      <Drawer title="反馈详情" width="min(736px, 100vw)" className="feedback-drawer"
        open={!!selectedFeedbackId} onClose={closeDetail} destroyOnHidden loading={detailResource.initialLoading}
        extra={reviewIndex >= 0 && reviewIds.length > 1 && (
          <Flex align="center" gap={8}>
            <Button size="small" aria-label="上一条反馈" title="上一条反馈" icon={<LeftOutlined />}
              disabled={reviewIndex <= 0 || busy} onClick={() => openDetail(reviewIds[reviewIndex - 1])} />
            <span className="feedback-secondary">本页 {reviewIndex + 1} / {reviewIds.length}</span>
            <Button size="small" aria-label="下一条反馈" title="下一条反馈" icon={<RightOutlined />}
              disabled={reviewIndex >= reviewIds.length - 1 || busy} onClick={() => openDetail(reviewIds[reviewIndex + 1])} />
          </Flex>
        )}
        footer={(
          <Flex gap={8} wrap align="center" justify="space-between">
            <ResourceRefresh {...detailResource} label="刷新反馈详情" disabled={busy} />
            {detail?.access.can_manage && <Flex gap={8} wrap>
              {detail.status !== 'in_progress' && <Button disabled={busy || !detail.state_valid}
                onClick={() => void changeStatus(detail.feedback_id, 'in_progress')}>
                {detail.status === 'resolved' ? '重新打开' : '开始处理'}
              </Button>}
              {detail.status !== 'resolved' && <Button type="primary" icon={<CheckCircleOutlined />}
                loading={updating === detail.feedback_id} disabled={busy || !detail.state_valid}
                onClick={() => void changeStatus(detail.feedback_id, 'resolved')}>标记已解决</Button>}
            </Flex>}
          </Flex>
        )}
      >
        <ResourceError {...detailResource} />
        {detail && <FeedbackReview key={detail.feedback_id} detail={detail} session={session} query={following ? '' : query}
          row={following ? undefined : currentPage.find((item) => item.feedback_id === detail.feedback_id)} isAdminView={isAdminView} queue={queue}
          onOpen={openDetail} onDirtyChange={onHandlingDirtyChange} onSaved={refreshFeedback} />}
      </Drawer>
    </div>
  )
}
