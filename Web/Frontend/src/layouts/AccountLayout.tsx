import {
  DesktopOutlined, HistoryOutlined, InboxOutlined, KeyOutlined, LaptopOutlined, SafetyCertificateOutlined, SafetyOutlined, UserOutlined,
} from '@ant-design/icons'
import type { ReactNode } from 'react'
import { Link, Navigate, Outlet, useLocation } from 'react-router-dom'
import type { AuthSession, AuthSessionUpdater } from '../types/site'
import { accountSections, resolveAccountSection, visibleAccountSections, type AccountContext } from '../utils/accountNavigation'
import { feedbackInboxPath } from '../utils/permissions'
import { userRoleLabel } from '../utils/userAccounts'
import './AccountLayout.css'

const icons = {
  security: <SafetyOutlined />,
  profile: <UserOutlined />, sessions: <LaptopOutlined />, password: <KeyOutlined />, activity: <HistoryOutlined />,
  permissions: <SafetyCertificateOutlined />, devices: <DesktopOutlined />, feedback: <InboxOutlined />,
}

export function AccountLayout({ session, onSessionChanged, inbox }: {
  session: AuthSession | null
  onSessionChanged: AuthSessionUpdater
  inbox: ReactNode
}) {
  const { pathname, search, hash } = useLocation()
  if (session === null) return <div className="route-loading" role="status">加载个人中心…</div>
  if (!session.authenticated) return <Navigate to={`/login?${new URLSearchParams({ next: pathname + search + hash })}`} replace />
  const feedback = pathname.replace(/\/+$/, '').toLowerCase() === '/feedback'
  if (feedback && session.must_change_password) return <Navigate to="/account?password_change=required" replace />
  const params = new URLSearchParams(search)
  if (feedback && (session.is_config_admin || params.get('view') === 'inbox')) {
    const destination = feedbackInboxPath(session)
    if (!destination) return <Navigate to="/feedback" replace />
    if (destination === '/admin/feedback') {
      params.delete('view')
      return <Navigate to={{ pathname: destination, search: params.toString() }} replace />
    }
    return (
      <section className="account-stack">
        <div><h1>反馈收件箱</h1><Link to="/feedback">返回我的反馈</Link></div>
        {inbox}
      </section>
    )
  }
  const section = feedback ? 'feedback' : resolveAccountSection(session, params.get('tab'), hash)
  const role = session.is_config_admin ? '配置管理员'
    : userRoleLabel(session.is_admin ? 'admin' : session.role === 'developer' ? 'developer' : 'user')
  return (
    <div className="account-layout">
      <aside className="account-sidebar">
        <div className="account-identity">
          <span aria-hidden="true">{session.username?.[0]?.toUpperCase() || <UserOutlined />}</span>
          <div>
            <strong>{session.username}</strong>
            <small>{role}</small>
          </div>
        </div>
        <nav aria-label="个人中心" className="account-navigation">
          {visibleAccountSections(session).map((key) => (
            <Link key={key} to={accountSections[key].path} aria-current={section === key ? 'page' : undefined}>
              {icons[key]}
              {key === 'password' && session.must_change_password ? '设置新密码' : accountSections[key].label}
            </Link>
          ))}
        </nav>
      </aside>
      <div className="account-panel">
        <Outlet context={{ session, onSessionChanged, section } satisfies AccountContext} />
      </div>
    </div>
  )
}
