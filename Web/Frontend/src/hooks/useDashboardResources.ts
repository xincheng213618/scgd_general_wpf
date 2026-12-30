import {
  getAdminStats,
  getDeploymentHistory,
  getDocsStatus,
  getFeedbackSummary,
  getIndexStatus,
  getOperationsHostSummary,
  getTrafficHealth,
  listDatabaseBackups,
  listJobOverview,
  listUsers,
} from '../services/admin'
import { getFollowupSummary } from '../services/feedbackFollowup'
import type { AuthSession } from '../types/site'
import { canLinkFeedbackAndUpdates, getAdminDashboardCapabilities } from '../utils/permissions'
import { useAsyncResource } from './useAsyncResource'

const loadDeployment = (signal: AbortSignal) => getDeploymentHistory({ current: 1, pageSize: 1 }, signal)
const loadUsers = (signal: AbortSignal) => listUsers({ current: 1, pageSize: 1 }, signal).then((value) => value.summary)

export function useDashboardResources(session: AuthSession | null) {
  const permissions = getAdminDashboardCapabilities(session)
  const { readStats, readCache, readDeployments, readUsers, readFeedback, readJobs, readBackups, readOperations } = permissions
  const stats = useAsyncResource(readStats, getAdminStats)
  const traffic = useAsyncResource(readStats, getTrafficHealth)
  const docs = useAsyncResource(readCache, getDocsStatus)
  const indexes = useAsyncResource(readCache, getIndexStatus)
  const deployments = useAsyncResource(readDeployments, loadDeployment)
  const users = useAsyncResource(readUsers, loadUsers)
  const feedback = useAsyncResource(readFeedback, getFeedbackSummary)
  const readFollowup = canLinkFeedbackAndUpdates(session) && session?.feedback_features?.includes('followup') === true
  const followup = useAsyncResource(readFollowup, getFollowupSummary)
  const jobs = useAsyncResource(readJobs, listJobOverview)
  const backups = useAsyncResource(readBackups, listDatabaseBackups)
  const hosts = useAsyncResource(readOperations, getOperationsHostSummary)
  const resources = [
    { label: '发布统计', enabled: readStats, ...stats },
    { label: '访问健康', enabled: readStats, ...traffic },
    { label: '文档状态', enabled: readCache, ...docs },
    { label: '索引状态', enabled: readCache, ...indexes },
    { label: '部署历史', enabled: readDeployments, ...deployments },
    { label: '账号安全', enabled: readUsers, ...users },
    { label: '反馈待办', enabled: readFeedback, ...feedback },
    { label: '修复回访', enabled: readFollowup, ...followup },
    { label: '任务状态', enabled: readJobs, ...jobs },
    { label: '备份状态', enabled: readBackups, ...backups },
    { label: '终端状态', enabled: readOperations, ...hosts },
  ].filter((item) => item.enabled)

  return {
    permissions,
    resources,
    stats: stats.data,
    traffic: traffic.data,
    docs: docs.data,
    indexes: indexes.data,
    deployments: deployments.data,
    userSummary: users.data,
    feedbackSummary: feedback.data,
    followup: followup.data,
    jobs: jobs.data,
    backups: backups.data,
    hosts: hosts.data,
  }
}
