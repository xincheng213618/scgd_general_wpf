import { DatabaseOutlined, ReloadOutlined } from '@ant-design/icons'
import { ProTable, type ProColumns } from '@ant-design/pro-components'
import {
  Alert,
  App,
  Button,
  Card,
  Col,
  Empty,
  Flex,
  List,
  Popconfirm,
  Row,
  Space,
  Skeleton,
  Statistic,
  Tag,
  Typography,
} from 'antd'
import { useEffect, useRef, useState } from 'react'
import { useLocation } from 'react-router-dom'
import { AdminLinkButton } from '../components/AdminLinkButton'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import {
  backupDatabase,
  cleanupCache,
  getCacheStatus,
  getIndexStatus,
  listDatabaseBackups,
  refreshAllIndexes,
  refreshIndex,
} from '../services/admin'
import type {
  IndexRefreshResult,
  IndexScope,
  IndexStatusRow,
} from '../types/admin'
import type { AuthSession } from '../types/site'
import { humanSize, shortDate } from '../utils/format'
import { buildIndexStatusRows, indexPanelHealth } from '../utils/indexMaintenance'
import { getAdminOperationsCapabilities, sessionAuthorizationKey } from '../utils/permissions'

const indexStatusMeta: Record<string, { label: string; color: string }> = {
  ready: { label: '就绪', color: 'green' },
  refreshing: { label: '刷新中', color: 'processing' },
  error: { label: '异常', color: 'red' },
  not_initialized: { label: '未初始化', color: 'gold' },
}

function refreshErrorCount(result: Record<string, IndexRefreshResult>) {
  return Object.values(result).reduce((total, item) => total + (item.errors?.length || 0), 0)
}

async function readCacheStatus(signal: AbortSignal) {
  const status = await getCacheStatus(signal)
  if ('error' in status && typeof status.error === 'string' && status.error) throw new Error(status.error)
  return status
}

async function readIndexRows(signal: AbortSignal) {
  const status = await getIndexStatus(signal)
  if (status.error) throw new Error(status.error)
  return buildIndexStatusRows(status)
}

interface CachePageProps {
  session: AuthSession | null
}

export function CachePage({ session }: CachePageProps) {
  return <CachePageContent key={sessionAuthorizationKey(session)} session={session} />
}

function CachePageContent({ session }: CachePageProps) {
  const { message, modal } = App.useApp()
  const { hash } = useLocation()
  const [refreshing, setRefreshing] = useState<IndexScope | 'all' | null>(null)
  const [cleaning, setCleaning] = useState(false)
  const [backingUp, setBackingUp] = useState(false)
  const { manageBackups, readCache, readJobs, refreshCache } = getAdminOperationsCapabilities(session)
  const cacheResource = useAsyncResource(readCache, readCacheStatus)
  const indexResource = useAsyncResource(readCache, readIndexRows)
  const backupsResource = useAsyncResource(manageBackups, listDatabaseBackups)
  const cache = cacheResource.data
  const rows = indexResource.data ?? []
  const backups = backupsResource.data
  const backupAnchor = useRef<HTMLDivElement>(null)
  const jumpedToBackups = useRef(false)
  const waitingForLayout = cacheResource.initialLoading || indexResource.initialLoading || backupsResource.initialLoading

  useEffect(() => {
    if (hash !== '#database-backups') {
      jumpedToBackups.current = false
    } else if (!waitingForLayout && !jumpedToBackups.current && backupAnchor.current) {
      backupAnchor.current.scrollIntoView({ block: 'start' })
      jumpedToBackups.current = true
    }
  }, [hash, waitingForLayout])

  const runRefresh = async (scope?: IndexScope) => {
    const target = scope || 'all'
    setRefreshing(target)
    try {
      if (scope) {
        const result = await refreshIndex(scope)
        const errors = result.errors?.length || 0
        const name = rows.find((row) => row.scope === scope)?.name || scope
        if (errors) message.warning(`${name}索引刷新完成，但有 ${errors} 个错误`)
        else message.success(`${name}索引刷新已完成`)
      } else {
        const result = await refreshAllIndexes()
        const errors = refreshErrorCount(result)
        if (errors) message.warning(`全部索引刷新完成，但有 ${errors} 个错误`)
        else message.success('全部索引刷新已完成')
      }
      indexResource.reload()
      if (scope !== 'updates') cacheResource.reload()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '索引刷新失败')
    } finally {
      setRefreshing(null)
    }
  }

  const cleanExpiredCache = async () => {
    setCleaning(true)
    try {
      const result = await cleanupCache()
      message.success(`已清理 ${result.deleted_count} 条过期缓存`)
      cacheResource.reload()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '缓存清理失败')
    } finally {
      setCleaning(false)
    }
  }

  const createBackup = async () => {
    setBackingUp(true)
    try {
      const result = await backupDatabase()
      modal.success({
        title: '数据库备份已创建',
        content: (
          <Space direction="vertical" size={4}>
            <Typography.Text code>{result.backup_name}</Typography.Text>
            <Typography.Text type="secondary">
              {humanSize(result.backup_size_bytes)} · 当前保留 {result.backup_retention.afterCount} 个
              {result.backup_retention.removedCount > 0
                ? ` · 已轮换 ${result.backup_retention.removedCount} 个旧备份`
                : ''}
            </Typography.Text>
            <Typography.Text type="success">
              已完成账号登录态脱敏
              {result.security_rows_deleted > 0
                ? `，从受管备份中移除 ${result.security_rows_deleted} 条临时安全记录`
                : ''}
            </Typography.Text>
          </Space>
        ),
      })
      backupsResource.reload()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '数据库备份失败')
    } finally {
      setBackingUp(false)
    }
  }

  const columns: ProColumns<IndexStatusRow>[] = [
    {
      title: '索引',
      dataIndex: 'name',
      width: 140,
    },
    {
      title: '状态',
      dataIndex: 'status',
      width: 110,
      render: (_, record) => {
        const meta = indexStatusMeta[record.status] || { label: record.status, color: 'default' }
        return <Tag color={meta.color}>{meta.label}</Tag>
      },
    },
    {
      title: '有效条目',
      dataIndex: 'indexed_count',
      width: 110,
      align: 'right',
      render: (_, record) => record.indexed_count.toLocaleString(),
    },
    {
      title: '最近完成',
      dataIndex: 'last_finished_at',
      width: 175,
      render: (_, record) => record.last_finished_at ? shortDate(record.last_finished_at) : '从未完成',
    },
    {
      title: '耗时',
      dataIndex: 'duration_ms',
      width: 100,
      align: 'right',
      render: (_, record) => record.duration_ms ? `${record.duration_ms.toLocaleString()} ms` : '-',
    },
    {
      title: '最近错误',
      dataIndex: 'last_error',
      ellipsis: true,
      render: (_, record) => record.last_error
        ? <Typography.Text type="danger">{record.last_error}</Typography.Text>
        : <Typography.Text type="secondary">无</Typography.Text>,
    },
    ...(refreshCache ? [{
      title: '操作',
      valueType: 'option' as const,
      width: 100,
      render: (_: unknown, record: IndexStatusRow) => (
        <Button
          size="small"
          icon={<ReloadOutlined />}
          aria-label={`重建${record.name}索引`}
          loading={refreshing === record.scope}
          disabled={refreshing !== null && refreshing !== record.scope}
          onClick={() => runRefresh(record.scope)}
        >
          刷新
        </Button>
      ),
    }] : []),
  ]

  const health = indexPanelHealth(rows)
  const problemRows = rows.filter((row) => row.status !== 'ready' || row.last_error)
  const refreshAll = (
    <Button
      key="refresh-all"
      type="primary"
      icon={<ReloadOutlined />}
      loading={refreshing === 'all'}
      disabled={refreshing !== null && refreshing !== 'all'}
      onClick={() => runRefresh()}
    >
      刷新全部索引
    </Button>
  )
  const cleanup = (
    <Popconfirm title="确认清理过期缓存？" onConfirm={cleanExpiredCache}>
      <Button danger loading={cleaning}>清理过期缓存</Button>
    </Popconfirm>
  )

  return (
    <Space direction="vertical" size={16} className="page-stack">
      {readCache && !refreshCache && (
        <Alert
          type="info"
          showIcon
          message="当前为索引与缓存只读模式"
          description="你可以查看运行状态，但当前角色不能刷新索引或清理缓存。"
        />
      )}
      {!readCache && (
        <Alert
          type="info"
          showIcon
          message="当前角色不能查看缓存与索引状态"
          description="页面仅显示当前角色获准执行的缓存操作或数据库备份功能。"
        />
      )}
      {!readCache && refreshCache && (
        <Card title="索引与缓存操作">
          <Space wrap>
            {refreshAll}
            {cleanup}
          </Space>
        </Card>
      )}

      {readCache && (
        <>
          <Card title="缓存统计" extra={<ResourceRefresh {...cacheResource} label="刷新缓存统计" />}>
            <Space direction="vertical" size={12} className="page-stack">
              <ResourceError {...cacheResource} />
              <Row gutter={[24, 12]}>
                <Col xs={12} md={8}><Statistic title="缓存条目" value={cache?.cache_entry_count ?? '—'} /></Col>
                <Col xs={12} md={8}>
                  <Statistic title="过期缓存" value={cache?.expired_cache_entry_count ?? '—'}
                    valueStyle={{ color: cache?.expired_cache_entry_count ? '#d46b08' : undefined }} />
                </Col>
                <Col xs={12} md={8}><Statistic title="插件包索引" value={cache?.package_index_count ?? '—'} /></Col>
              </Row>
              {refreshCache && cleanup}
            </Space>
          </Card>
          <ResourceError {...indexResource} />
          {health !== 'ok' && rows.length > 0 && (
            <Alert
              type={health === 'error' ? 'error' : 'warning'}
              showIcon
              message={health === 'error' ? '存在索引异常' : '存在未就绪索引'}
              description={problemRows.map((row) => `${row.name} · ${row.last_error || indexStatusMeta[row.status]?.label || row.status}`).join('、')}
            />
          )}
          <ProTable<IndexStatusRow>
            className="cache-index-table"
            rowKey="scope"
            columns={columns}
            search={false}
            pagination={false}
            dataSource={rows}
            loading={indexResource.initialLoading}
            toolBarRender={() => [
              <ResourceRefresh key="read" {...indexResource} label="刷新索引状态" />,
              ...(refreshCache ? [refreshAll] : []),
            ]}
            options={{ density: true, fullScreen: true, reload: false, setting: true }}
            cardBordered
            headerTitle="索引运行状态"
            scroll={{ x: 1050 }}
          />
        </>
      )}

      {manageBackups && (
        <Card
          ref={backupAnchor}
          id="database-backups"
          style={{ scrollMarginTop: 80 }}
          title="数据库备份"
          extra={<ResourceRefresh {...backupsResource} label="刷新备份清单" />}
        >
          <Space direction="vertical" size={12} className="page-stack">
            <Flex justify="space-between" align="center" gap={8} wrap>
              <Space wrap>
                {backups && <Typography.Text type="secondary">现有 {backups.count} 个 · 配置保留 {backups.keep_count} 个</Typography.Text>}
                {readJobs && <AdminLinkButton size="small" type="link" to="/admin/jobs">查看自动备份任务</AdminLinkButton>}
              </Space>
              <Popconfirm
                title="确认创建数据库备份？"
                description={backups
                  ? `系统会创建一致性快照、执行隐私清理并按当前策略保留最新 ${backups.keep_count} 个备份。`
                  : '系统会创建一致性快照、执行隐私清理，并按当前保留策略轮换旧备份。'}
                onConfirm={createBackup}
              >
                <Button icon={<DatabaseOutlined />} loading={backingUp}>立即备份数据库</Button>
              </Popconfirm>
            </Flex>
            <ResourceError {...backupsResource} />
            {backupsResource.initialLoading && <Skeleton active paragraph={{ rows: 2 }} />}
            {backups && (backups.backups.length ? (
              <List
                dataSource={backups.backups}
                renderItem={(backup) => (
                  <List.Item extra={<Typography.Text type="secondary">{humanSize(backup.size_bytes)}</Typography.Text>}>
                    <List.Item.Meta
                      title={<Typography.Text code>{backup.name}</Typography.Text>}
                      description={shortDate(backup.created_at)}
                    />
                  </List.Item>
                )}
              />
            ) : (
              <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="尚无数据库备份。可检查自动备份任务或立即备份。" />
            ))}
          </Space>
        </Card>
      )}
    </Space>
  )
}
