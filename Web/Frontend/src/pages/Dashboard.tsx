import { Button, Card, Descriptions, Space, Spin, Tag, Typography } from 'antd'
import { AdminLinkButton } from '../components/AdminLinkButton'
import { ResourceRefresh } from '../components/ResourceRefresh'
import { useDashboardResources } from '../hooks/useDashboardResources'
import type { AuthSession } from '../types/site'
import {
  summarizeDashboardDeployment,
  summarizeDashboardAccountTasks,
  summarizeDashboardIndexes,
  summarizeDashboardTraffic,
  summarizeDashboardJobs,
  summarizeDashboardBackup,
  summarizeRestoreDrill,
  type DashboardHealthLevel,
} from '../utils/dashboardOverview'
import { shortDate } from '../utils/format'
import { feedbackAgeInfo } from '../utils/feedback'
import { followupSearch } from '../utils/feedbackFollowup'
import { jobHistoryPath, jobNeedsAttention } from '../utils/jobOperations'
import { canOpenAdminRoute, sessionAuthorizationKey } from '../utils/permissions'

const { Text } = Typography

const healthColors: Record<DashboardHealthLevel, string> = {
  ok: 'green',
  warning: 'gold',
  error: 'red',
  unknown: 'default',
}

interface DashboardProps { session: AuthSession | null }

export function Dashboard({ session }: DashboardProps) {
  // Permission/account changes must synchronously discard the previous user's data.
  return <DashboardContent key={sessionAuthorizationKey(session)} session={session} />
}

function DashboardContent({ session }: DashboardProps) {
  const { permissions, resources, stats, traffic, docs, indexes, deployments, userSummary, feedbackSummary, followup, jobs, backups, hosts } = useDashboardResources(session)
  const { readCache, readDeployments, readStats, readUsers, readFeedback, readJobs, readBackups, readOperations } = permissions
  const loading = resources.some((item) => item.loading)
  const initialLoading = resources.some((item) => item.initialLoading)
  const loadErrors = resources.filter((item) => item.error)
  const updatedAt = Math.max(0, ...resources.map((item) => item.updatedAt ?? 0)) || null
  const indexSummary = summarizeDashboardIndexes(indexes)
  const trafficSummary = summarizeDashboardTraffic(traffic)
  const deployment = deployments?.entries[0]
  const deploymentSummary = summarizeDashboardDeployment(deployment)
  const accountTasks = summarizeDashboardAccountTasks(userSummary)
  const jobSummary = summarizeDashboardJobs(jobs)
  const backupSummary = summarizeDashboardBackup(backups, jobs)
  const drill = summarizeRestoreDrill(backups)
  const backupJob = jobs?.find((job) => job.job_type === 'database_backup')
  const latestBackup = backups?.backups[0]
  const problemJobs = jobs?.filter((job) => jobNeedsAttention(job) && !(readBackups && backups && job === backupJob)) ?? []
  const openFeedback = feedbackSummary ? feedbackSummary.status_counts.new + feedbackSummary.status_counts.in_progress : 0
  const docsHealth = docs?.healthStatus ?? (docs?.built ? 'ok' : 'warning')
  const canOpenPublish = canOpenAdminRoute(session, '/admin/publish')
  const canOpenDevices = canOpenAdminRoute(session, '/admin/devices')
  const tasks = [
    {
      show: deploymentSummary.level === 'error' || deploymentSummary.level === 'warning',
      title: deploymentSummary.level === 'error' ? '最近部署失败' : '最近部署待确认',
      detail: deployment?.timestamp ? shortDate(deployment.timestamp) : undefined,
      level: deploymentSummary.level,
      to: '/admin/deployments', action: '查看部署',
    },
    {
      show: Boolean(readBackups && backups && (!latestBackup || backupSummary.level === 'error')),
      title: backupSummary.label,
      detail: latestBackup ? `最近备份 ${shortDate(latestBackup.created_at)}` : undefined,
      level: backupSummary.level,
      to: backupSummary.level === 'error' && backupJob ? jobHistoryPath(backupJob.id) : '/admin/cache#database-backups',
      action: '查看备份',
    },
    {
      show: readBackups && drill.level === 'error',
      title: drill.label, detail: drill.detail, level: drill.level,
      to: '/admin/cache#database-backups', action: '查看演练',
    },
    {
      show: problemJobs.length > 0,
      title: `${problemJobs.length} 项任务执行异常`,
      detail: problemJobs.slice(0, 2).map((job) => job.name).join('、'),
      level: problemJobs.some((job) => job.latest_run?.status === 'error') ? 'error' : 'warning',
      to: problemJobs.length === 1 ? jobHistoryPath(problemJobs[0].id) : '/admin/jobs?view=attention',
      action: '查看任务',
    },
    {
      show: indexSummary.level === 'error',
      title: '索引异常', detail: indexSummary.problemScopes.join('、'),
      level: indexSummary.level,
      to: '/admin/cache', action: '查看索引',
    },
    {
      show: trafficSummary.level === 'error',
      title: trafficSummary.label, detail: trafficSummary.detail,
      level: trafficSummary.level,
      to: '/admin/traffic', action: '查看访问统计',
    },
    {
      show: accountTasks.passwordRecoveries > 0,
      title: `${accountTasks.passwordRecoveries} 个密码找回申请`,
      level: accountTasks.level,
      to: '/admin/users?recovery_state=pending', action: '处理申请',
    },
    ...(followup?.target && followup.older_again > 0 ? [{
      show: true,
      title: `${followup.older_again} 条反馈的原设备再次上报旧版`,
      detail: `此前上报过修复版 ${followup.target}，请核对当前版本`,
      level: 'warning',
      to: '/admin/feedback?' + followupSearch(new URLSearchParams(), followup.target, 'all', 1, 'older_again'),
      action: '核对版本',
    }] : []),
    ...(followup?.target && followup.ready > 0 ? [{
      show: true,
      title: `${followup.ready} 条反馈可回访`,
      detail: `原设备已上报修复版 ${followup.target}，待现场复测`,
      level: 'ok',
      to: '/admin/feedback?' + followupSearch(new URLSearchParams(), followup.target, 'ready'),
      action: '修复回访',
    }] : []),
    {
      show: openFeedback > 0,
      title: `${openFeedback} 条反馈未解决`,
      detail: feedbackSummary && [
        `新反馈 ${feedbackSummary.status_counts.new}`,
        `处理中 ${feedbackSummary.status_counts.in_progress}`,
        feedbackSummary.oldest_open_at && `最早一条 · ${feedbackAgeInfo('new', feedbackSummary.oldest_open_at).label}`,
      ].filter(Boolean).join(' · '),
      level: 'warning',
      to: '/admin/feedback?status=open', action: '查看反馈',
    },
    {
      show: Boolean(docs && docsHealth !== 'ok'),
      title: docs?.healthMessage || '文档站待检查',
      level: docsHealth,
      to: '/admin/cache', action: '查看文档索引',
    },
  ].filter((item) => item.show)

  return (
    <Space direction="vertical" size={16} className="page-stack">
      {resources.length > 0 && (
        <Card
          size="small"
          title={<>待处理{tasks.length > 0 && <Text type="secondary"> · {tasks.length} 项</Text>}</>}
          extra={<ResourceRefresh loading={loading} updatedAt={updatedAt} reload={() => resources.forEach((item) => item.reload())} />}
        >
          {tasks.length > 0 ? (
            <ul className="dashboard-task-list">
              {tasks.map((item) => (
                <li key={item.action}>
                  <Space size={8} wrap>
                    {item.level === 'error' && <Tag color="red">异常</Tag>}
                    <Text strong>{item.title}</Text>
                  </Space>
                  <Text type="secondary">{item.detail}</Text>
                  <AdminLinkButton type="link" size="small" to={item.to}>{item.action}</AdminLinkButton>
                </li>
              ))}
            </ul>
          ) : initialLoading ? <Space role="status"><Spin size="small" />正在读取待处理事项</Space>
            : <Text type="secondary">{loadErrors.length || !updatedAt ? '已读取的数据暂无待处理事项' : '暂无待处理事项'}</Text>}
          {loadErrors.length > 0 && (
            <details className="dashboard-resource-state">
              <summary><Text type="danger">{loadErrors.length} 个模块读取失败</Text></summary>
              <Space direction="vertical" size={4}>
                {loadErrors.map((item) => (
                  <Space key={item.label} wrap>
                    <Text>{item.label} · {item.error}{item.hasResult && ' · 显示上次结果'}</Text>
                    <Button size="small" onClick={item.reload} aria-label={`重试${item.label}`}>重试</Button>
                  </Space>
                ))}
              </Space>
            </details>
          )}
        </Card>
      )}

      {(canOpenPublish || canOpenDevices || readUsers || readFeedback) && (
        <Space wrap>
          {readUsers && <AdminLinkButton to="/admin/users">用户账号</AdminLinkButton>}
          {canOpenDevices && <AdminLinkButton to="/admin/devices">客户端设备</AdminLinkButton>}
          {readFeedback && <AdminLinkButton to="/admin/feedback">反馈收件箱</AdminLinkButton>}
          {canOpenPublish && <AdminLinkButton to="/admin/publish">发布中心</AdminLinkButton>}
        </Space>
      )}

      {resources.length > 0 && (
        <Card size="small" title="运行状态">
          <Descriptions column={{ xs: 1, md: 2, xl: 3 }} size="small" className="dashboard-status">
            {readStats && (
              <>
                <Descriptions.Item label="最新版本">{stats?.latestReleaseVersion || '—'}</Descriptions.Item>
                <Descriptions.Item label="今日下载">{stats?.downloadsToday ?? '—'}</Descriptions.Item>
                <Descriptions.Item label="插件 / 包索引">{stats ? `${stats.pluginCount} / ${stats.packageCount}` : '—'}</Descriptions.Item>
                <Descriptions.Item label="访问">
                  <Space size={8} wrap>
                    <Tag color={healthColors[trafficSummary.level]}>{trafficSummary.label}</Tag>
                    <AdminLinkButton type="link" size="small" to="/admin/traffic">查看</AdminLinkButton>
                  </Space>
                </Descriptions.Item>
              </>
            )}
            {readBackups && (
              <Descriptions.Item label="数据库备份">
                <Space size={8} wrap>
                  <Text>{latestBackup ? `最近 ${shortDate(latestBackup.created_at)} · 保留 ${backups?.count ?? 0} 份` : backupSummary.label}</Text>
                  {latestBackup && backupSummary.level === 'warning' && <Tag color="gold">{backupSummary.label}</Tag>}
                  <AdminLinkButton type="link" size="small" to="/admin/cache#database-backups">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readBackups && backups?.latest_drill && (
              <Descriptions.Item label="恢复演练">
                <Space size={8} wrap>
                  <Tag color={healthColors[drill.level]}>{drill.label}</Tag>
                  <AdminLinkButton type="link" size="small" to="/admin/cache#database-backups">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readOperations && (
              <Descriptions.Item label="运维终端">
                <Space size={8} wrap>
                  <Text>{hosts ? `${hosts.onlineHosts} / ${hosts.totalHosts} 台在线` : '—'}</Text>
                  <AdminLinkButton type="link" size="small" to="/admin/operations/hosts">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readJobs && (
              <Descriptions.Item label="任务调度">
                <Space size={8} wrap>
                  <Tag color={healthColors[jobSummary.level]}>{jobSummary.label}</Tag>
                  <AdminLinkButton type="link" size="small" to="/admin/jobs">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readCache && (
              <Descriptions.Item label="索引">
                <Space size={8} wrap>
                  <Text>{indexes ? `${indexSummary.ready} / ${indexSummary.total} 已就绪` : '—'}</Text>
                  <AdminLinkButton type="link" size="small" to="/admin/cache">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readDeployments && (
              <Descriptions.Item label="最近部署">
                <Space size={8} wrap>
                  <Tag color={healthColors[deploymentSummary.level]}>{deploymentSummary.label}</Tag>
                  {deployment?.timestamp && <Text>{shortDate(deployment.timestamp)}</Text>}
                  <AdminLinkButton type="link" size="small" to="/admin/deployments">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readFeedback && (
              <Descriptions.Item label="反馈">
                <Space size={8} wrap>
                  <Text>{feedbackSummary ? `${openFeedback} 条未解决` : '—'}</Text>
                  <AdminLinkButton type="link" size="small" to="/admin/feedback">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
            {readUsers && (
              <Descriptions.Item label="账号">
                <Space size={8} wrap>
                  <Text>{userSummary ? `${userSummary.active} 个启用` : '—'}</Text>
                  {accountTasks.passwordChanges > 0 && (
                    <AdminLinkButton type="link" size="small" to="/admin/users?password_state=pending">{accountTasks.passwordChanges} 个待改密</AdminLinkButton>
                  )}
                  <AdminLinkButton type="link" size="small" to="/admin/users">查看</AdminLinkButton>
                </Space>
              </Descriptions.Item>
            )}
          </Descriptions>
          <details className="dashboard-resource-state">
            <summary>数据更新时间</summary>
            <Space direction="vertical" size={2}>{resources.map((item) => (
              <Text key={item.label} type="secondary">
                {item.label} · {item.updatedAt ? shortDate(new Date(item.updatedAt).toISOString()) : '尚未读取'}{item.refreshing ? ' · 刷新中' : item.initialLoading ? ' · 读取中' : item.error ? ' · 读取失败' : ''}
              </Text>
            ))}</Space>
          </details>
        </Card>
      )}
      {resources.length === 0 && <Text type="secondary">当前角色没有总览数据权限</Text>}
    </Space>
  )
}
