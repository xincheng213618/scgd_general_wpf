import type { ActionType, ProColumns } from '@ant-design/pro-components'
import { Alert, Space, Tag, Typography } from 'antd'
import { useCallback, useImperativeHandle, useRef, type RefObject } from 'react'
import { CompactSearchProTable } from '../components/CompactSearchProTable'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useTableResource } from '../hooks/useTableResource'
import { getJobRuns } from '../services/admin'
import type { JobRun, ScheduledJob } from '../types/admin'
import { shortDate } from '../utils/format'
import { formatJobDuration, jobHistoryPath, jobStatusMeta } from '../utils/jobOperations'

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
    render: (_, { status }) => {
      if (!status) return <Tag>暂无</Tag>
      const display = jobStatusMeta[status] ?? { color: 'default', label: status }
      return <Tag color={display.color}>{display.label}</Tag>
    },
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

export interface JobHistoryRefresh {
  jobId: string
  reload: () => void
}

export default function JobHistory({ job, refreshRef }: { job: ScheduledJob; refreshRef: RefObject<JobHistoryRefresh | null> }) {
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
