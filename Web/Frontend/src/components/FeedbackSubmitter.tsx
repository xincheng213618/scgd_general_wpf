import { Link } from 'react-router-dom'
import type { FeedbackItem } from '../types/admin'
import type { AuthSession } from '../types/site'
import { canOpenAdminRoute } from '../utils/permissions'

export function FeedbackSubmitter({ item, session, newTab }: { item: FeedbackItem; session: AuthSession | null; newTab?: boolean }) {
  const id = item.owner_user_id
  if (item.ownership !== 'account' || !id || id < 1 || !Number.isSafeInteger(id)) return '未关联账号'
  const label = item.owner_username || `账号 #${id}`
  return canOpenAdminRoute(session, '/admin/users')
    ? <Link className="feedback-submitter" to={`/admin/users?userId=${id}`} title="查看提交账号"
        target={newTab ? '_blank' : undefined} rel={newTab ? 'noopener noreferrer' : undefined}>{label}</Link>
    : label
}
