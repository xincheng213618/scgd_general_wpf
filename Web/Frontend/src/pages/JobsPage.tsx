import { HistoryOutlined, PlayCircleOutlined } from '@ant-design/icons'
import { ProTable, type ActionType, type ProColumns } from '@ant-design/pro-components'
import { Alert, App, Button, Card, Col, Drawer, Popconfirm, Radio, Row, Space, Statistic, Tag, Typography } from 'antd'
import { useCallback, useImperativeHandle, useRef, useState, type RefObject } from 'react'
import { useSearchParams } from 'react-router-dom'
import { CompactSearchProTable } from '../components/CompactSearchProTable'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { useTableResource } from '../hooks/useTableResource'
import { getJobRuns, listJobs, runJob, setJobEnabled } from '../services/admin'
import type { JobRun, ScheduledJob } from '../types/admin'
import type { AuthSession } from '../types/site'
import { shortDate } from '../utils/format'
import { filterJobs, formatJobDuration, formatJobInterval, jobHistoryPath, jobNeedsAttention, jobStatusMeta, jobTypeLabels, jobViewFromSearch, summarizeJobs, type JobView } from '../utils/jobOperations'
import { getAdminOperationsCapabilities, sessionAuthorizationKey } from '../utils/permissions'

function statusTag(status?: string) {
  if (!status) return <Tag>暂无</Tag>
  const display = jobStatusMeta[status] ?? { color: 'default', label: status }
  return <Tag color={display.color}>{display.label}</Tag>
}

const historyColumns: ProColumns<JobRun>[] = [
  {
    title: '开始时间',
    dataIndex: 'started_at',
    width: 165,
    search: false,
    renderText: shortDate,
  },
  {
    title: '状态',
    dataIndex: 'status',
    width: 110,
    valueType: 'select',
    valueEnum: {
      success: { text: '成功' },
      error: { text: '失败' },
      running: { text: '运行中' },
      interrupted: { text: '已中断' },
    },
    render: (_, record) => statusTag(record.status),
  },
  {
    title: '耗时',
    dataIndex: 'duration_ms',
    width: 110,
    align: 'right',
    search: false,
    renderText: formatJobDuration,
  },
  {
    title: '结果',
    key: 'result',
    search: false,
    render: (_, record) => (
      <Typography.Text
        type={record.error ? 'danger' : 'secondary'}
        ellipsis={{ tooltip: record.error || record.summary || '-' }}
      >
        {record.error || record.summary || '-'}
      </Typography.Text>
    ),
  },
  {
    title: '结束时间',
    dataIndex: 'finished_at',
    width: 165,
    search: false,
    renderText: shortDate,
  },
]

interface JobsPageProps {
  session: AuthSession | null
}

interface JobHistoryRefresh {
  jobId: string
  reload: () => void
}

function JobHistory({ job, refreshRef }: { job: ScheduledJob; refreshRef: RefObject<JobHistoryRefresh | null> }) {
  const actionRef = useRef<ActionType>(null)
  const load = useCallback((query: Parameters<typeof getJobRuns>[1], signal: AbortSignal) => (
    getJobRuns(job.id, query, signal)
  ), [job.id])
  const history = useTableResource(load, actionRef)
  useImperativeHandle(refreshRef, () => ({ jobId: job.id, reload: history.reload }), [job.id, history.reload])

  return (
    <Space direction="vertical" size={16} className="page-stack">
      <Typography.Title level={4}>{job.name}</Typography.Title>
      <Typography.Text code copyable={{ text: `${window.location.origin}${jobHistoryPath(job.id)}` }}>复制任务详情链接</Typography.Text>
      {(job.run_counts.error > 0 || job.run_counts.interrupted > 0) && (
        <Alert
          type="warning"
          showIcon
          message={`历史失败 ${job.run_counts.error.toLocaleString()} 次 · 中断 ${job.run_counts.interrupted.toLocaleString()} 次`}
          description="中断记录由服务启动时的恢复流程标记，可结合开始时间和结果核对执行情况。"
        />
      )}
      <ResourceError {...history} />
      <CompactSearchProTable<JobRun>
        actionRef={actionRef}
        rowKey="id"
        columns={historyColumns}
        dataSource={history.data?.items ?? []}
        loading={history.initialLoading}
        request={(params) => history.run({
          current: params.current,
          pageSize: params.pageSize,
          status: params.status as string | undefined,
        })}
        search={{ labelWidth: 'auto' }}
        pagination={{ pageSize: 20, showSizeChanger: true }}
        options={{ density: true, reload: false, setting: true }}
        cardBordered
        headerTitle={`${job.run_counts.total.toLocaleString()} 条记录`}
        toolBarRender={() => [<ResourceRefresh key="history-refresh" {...history} label="刷新运行历史" />]}
        scroll={{ x: 760 }}
      />
    </Space>
  )
}

export function JobsPage({ session }: JobsPageProps) {
  return <JobsContent key={sessionAuthorizationKey(session)} session={session} />
}

function JobsContent({ session }: JobsPageProps) {
  const { message } = App.useApp()
  const historyRefresh = useRef<JobHistoryRefresh>(null)
  const [searchParams, setSearchParams] = useSearchParams()
  const { readJobs, writeJobs } = getAdminOperationsCapabilities(session)
  const resource = useAsyncResource(readJobs, listJobs)
  const jobs = resource.data ?? []
  const view = jobViewFromSearch(searchParams.toString())
  const selectedJobId = searchParams.get('job') || ''
  const selectedJob = jobs.find((job) => job.id === selectedJobId)
  const [runningJobIds, setRunningJobIds] = useState<ReadonlySet<string>>(new Set())
  const [changingJobIds, setChangingJobIds] = useState<ReadonlySet<string>>(new Set())
  const summary = summarizeJobs(jobs)
  const attentionCount = jobs.filter(jobNeedsAttention).length
  const updateSearch = (name: 'job' | 'view', value: string) => {
    setSearchParams((previous) => {
      const next = new URLSearchParams(previous)
      if (value) next.set(name, value)
      else next.delete(name)
      return next
    })
  }

  const runSelectedJob = async (job: ScheduledJob) => {
    if (!writeJobs || runningJobIds.has(job.id)) return
    setRunningJobIds((previous) => new Set(previous).add(job.id))
    try {
      const result = await runJob(job.id)
      if (result.status === 'error') message.error(result.error || result.summary || '任务执行失败')
      else if (result.status === 'success') message.success(result.summary || '任务执行完成')
      else message.warning(result.summary || '任务尚未确认成功，请查看运行历史')
    } catch (error) {
      message.error(error instanceof Error ? error.message : '任务执行失败')
    } finally {
      setRunningJobIds((previous) => new Set([...previous].filter((jobId) => jobId !== job.id)))
      resource.reload()
      if (historyRefresh.current?.jobId === job.id) historyRefresh.current.reload()
    }
  }

  const changeJobEnabled = async (job: ScheduledJob) => {
    if (!writeJobs || changingJobIds.has(job.id)) return
    setChangingJobIds((previous) => new Set(previous).add(job.id))
    const nextEnabled = !job.enabled
    try {
      await setJobEnabled(job.id, nextEnabled)
      message.success(`已${nextEnabled ? '启用' : '禁用'} ${job.name}`)
      resource.reload()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '任务状态更新失败')
    } finally {
      setChangingJobIds((previous) => new Set([...previous].filter((jobId) => jobId !== job.id)))
    }
  }

  const columns: ProColumns<ScheduledJob>[] = [
    {
      title: '任务',
      dataIndex: 'name',
      width: 250,
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Typography.Text strong>{record.name}</Typography.Text>
          <Typography.Text type="secondary" code copyable={{ text: record.id }}>
            {record.id}
          </Typography.Text>
        </Space>
      ),
    },
    {
      title: '类型',
      dataIndex: 'job_type',
      width: 140,
      renderText: (value: string) => jobTypeLabels[value] || value,
    },
    {
      title: '计划',
      dataIndex: 'interval_seconds',
      width: 130,
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Typography.Text>{formatJobInterval(record.interval_seconds)}</Typography.Text>
          <Typography.Text type="secondary">
            {record.interval_seconds > 0 ? shortDate(record.next_run_at) : '随服务启动'}
          </Typography.Text>
        </Space>
      ),
    },
    {
      title: '最近执行',
      key: 'latest_run',
      width: 190,
      render: (_, record) => (
        <Space direction="vertical" size={0}>
          <Space size={4}>
            {statusTag(record.latest_run?.status)}
            <Typography.Text type="secondary">
              {record.latest_run ? formatJobDuration(record.latest_run.duration_ms) : '-'}
            </Typography.Text>
          </Space>
          <Typography.Text type="secondary">
            {shortDate(record.latest_run?.started_at)}
          </Typography.Text>
        </Space>
      ),
    },
    {
      title: '最近结果',
      key: 'latest_result',
      width: 250,
      render: (_, record) => (
        <Typography.Text
          type={record.latest_run?.error ? 'danger' : 'secondary'}
          ellipsis={{ tooltip: record.latest_run?.error || record.latest_run?.summary || '-' }}
        >
          {record.latest_run?.error || record.latest_run?.summary || '-'}
        </Typography.Text>
      ),
    },
    {
      title: '运行历史',
      key: 'history_health',
      width: 230,
      render: (_, record) => (
        <Space size={[0, 4]} wrap>
          <Tag>总计 {record.run_counts.total.toLocaleString()}</Tag>
          <Tag color="green">成功 {record.run_counts.success.toLocaleString()}</Tag>
          {record.run_counts.error > 0 && <Tag color="red">失败 {record.run_counts.error.toLocaleString()}</Tag>}
          {record.run_counts.interrupted > 0 && <Tag color="gold">中断 {record.run_counts.interrupted.toLocaleString()}</Tag>}
          {record.run_counts.running > 0 && <Tag color="blue">运行中 {record.run_counts.running}</Tag>}
        </Space>
      ),
    },
    {
      title: '状态',
      dataIndex: 'enabled',
      width: 90,
      render: (_, record) => (
        <Tag color={record.enabled ? 'green' : 'default'}>{record.enabled ? '启用' : '禁用'}</Tag>
      ),
    },
    {
      title: '操作',
      valueType: 'option',
      width: writeJobs ? 270 : 100,
      fixed: 'right',
      render: (_, record) => (
        <Space>
          {writeJobs && (
            <Button
              size="small"
              icon={<PlayCircleOutlined />}
              loading={runningJobIds.has(record.id)}
              disabled={record.latest_run?.status === 'running'}
              onClick={() => runSelectedJob(record)}
            >
              运行
            </Button>
          )}
          <Button
            size="small"
            icon={<HistoryOutlined />}
            onClick={() => updateSearch('job', record.id)}
          >
            历史
          </Button>
          {writeJobs && (
            <Popconfirm
              title={`确认${record.enabled ? '禁用' : '启用'}该任务？`}
              description={record.enabled ? '禁用后不会再按计划自动执行，仍可手工运行。' : '启用后将按当前计划恢复自动执行。'}
              onConfirm={() => changeJobEnabled(record)}
            >
              <Button size="small" loading={changingJobIds.has(record.id)}>
                {record.enabled ? '禁用' : '启用'}
              </Button>
            </Popconfirm>
          )}
        </Space>
      ),
    },
  ]

  return (
    <Space direction="vertical" size={16} className="page-stack">
      {!writeJobs && (
        <Alert
          type="info"
          showIcon
          message="当前为任务只读模式"
          description="你可以查看任务状态和运行历史，但当前角色不能运行、启用或禁用任务。"
        />
      )}
      <ResourceError {...resource} />
      {selectedJobId && resource.hasResult && !selectedJob && !resource.error && !resource.loading && <Alert type="warning" showIcon message="未找到链接指定的任务" description={selectedJobId} action={<Button onClick={() => updateSearch('job', '')}>返回列表</Button>} />}
      {attentionCount > 0 && (
        <Alert
          type="warning"
          showIcon
          message={`${attentionCount} 项任务最近执行异常`}
          description="按各任务最近一次执行结果统计。历史失败后已恢复成功的任务不计入当前异常；进入运行历史可查看原因。"
          action={<Button onClick={() => updateSearch('view', 'attention')}>查看异常</Button>}
        />
      )}

      <Row gutter={[16, 16]}>
        <Col xs={12} lg={6}><Card><Statistic title="任务数量" value={resource.hasResult ? summary.total : '—'} /></Card></Col>
        <Col xs={12} lg={6}><Card><Statistic title="已启用" value={resource.hasResult ? summary.enabled : '—'} /></Card></Col>
        <Col xs={12} lg={6}><Card><Statistic title="正在运行" value={resource.hasResult ? summary.running : '—'} valueStyle={{ color: summary.running ? '#1677ff' : undefined }} /></Card></Col>
        <Col xs={12} lg={6}><Card><Statistic title="最近执行异常" value={resource.hasResult ? attentionCount : '—'} valueStyle={{ color: attentionCount ? '#d46b08' : undefined }} /></Card></Col>
      </Row>

      <Radio.Group value={view} onChange={(event) => updateSearch('view', event.target.value as JobView)} optionType="button" options={[
        { label: '全部任务', value: 'all' }, { label: '最近异常', value: 'attention' },
        { label: '运行中', value: 'running' }, { label: '已停用', value: 'disabled' },
      ]} />

      <ProTable<ScheduledJob>
        rowKey="id"
        columns={columns}
        search={false}
        dataSource={filterJobs(jobs, view)}
        loading={resource.initialLoading}
        pagination={false}
        options={{ density: true, fullScreen: true, reload: false, setting: true }}
        cardBordered
        headerTitle="任务列表"
        toolBarRender={() => [<ResourceRefresh key="jobs-refresh" {...resource} label="刷新任务列表" />]}
        scroll={{ x: 1550 }}
      />

      <Drawer
        title="运行历史"
        open={Boolean(selectedJob)}
        onClose={() => updateSearch('job', '')}
        width="min(920px, 100vw)"
        destroyOnHidden
      >
        {selectedJob && <JobHistory key={selectedJob.id} job={selectedJob} refreshRef={historyRefresh} />}
      </Drawer>
    </Space>
  )
}
