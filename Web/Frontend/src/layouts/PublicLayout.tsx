import {
  AppstoreOutlined,
  CloudDownloadOutlined,
  DashboardOutlined,
  DesktopOutlined,
  EllipsisOutlined,
  FolderOpenOutlined,
  HomeOutlined,
  InboxOutlined,
  LoginOutlined,
  LaptopOutlined,
  LogoutOutlined,
  SafetyCertificateOutlined,
  ToolOutlined,
  UserOutlined,
} from '@ant-design/icons'
import { useState, type ReactNode } from 'react'
import { Link, useLocation, useNavigate } from 'react-router-dom'
import { DisclosureMenu } from '../components/DisclosureMenu'
import { logout } from '../services/auth'
import type { AuthSession, AuthSessionUpdater } from '../types/site'
import { accountSections } from '../utils/accountNavigation'
import { feedbackInboxPath, hasPermission } from '../utils/permissions'
import { publicAuthEntryLabel } from '../utils/registrationPolicy'

const menuItems: Array<{ key: string; icon: ReactNode; label: string }> = [
  { key: '/', icon: <HomeOutlined aria-hidden />, label: '首页' },
  { key: '/plugins', icon: <AppstoreOutlined aria-hidden />, label: '插件市场' },
  { key: '/releases', icon: <CloudDownloadOutlined aria-hidden />, label: '版本中心' },
  { key: '/tools', icon: <ToolOutlined aria-hidden />, label: '工具下载' },
  { key: '/benchmarks', icon: <DashboardOutlined aria-hidden />, label: '基准测试' },
  { key: '/transfer', icon: <InboxOutlined aria-hidden />, label: '文件中转' },
  { key: '/browse', icon: <FolderOpenOutlined aria-hidden />, label: '文件浏览' },
]

function selectedKey(pathname: string) {
  const match = [...menuItems].reverse().find((item) => item.key !== '/' && pathname.startsWith(item.key))
  return match?.key ?? (pathname === '/' ? '/' : undefined)
}

export function PublicLayout({
  children,
  session,
  onSessionChanged,
}: {
  children: ReactNode
  session: AuthSession | null
  onSessionChanged: AuthSessionUpdater
}) {
  const location = useLocation()
  const navigate = useNavigate()
  const isHome = location.pathname === '/'
  const [loggingOut, setLoggingOut] = useState(false)
  const [logoutError, setLogoutError] = useState('')
  const authEntryLabel = publicAuthEntryLabel(session?.public_registration_enabled === true)
  const accountLabel = session?.username || (session?.is_admin ? '管理员' : '用户')
  const activeMenuKey = selectedKey(location.pathname)
  const personal = !session?.is_config_admin && !session?.must_change_password
  const inbox = feedbackInboxPath(session)
  const canUseTransfer = hasPermission(session, 'file:transfer')
  const workspaceTarget = session?.must_change_password
    ? '/account?password_change=required'
    : session?.can_access_admin ? '/admin' : canUseTransfer ? '/transfer' : '/account'
  const showWorkspace = Boolean(
    session?.must_change_password || session?.can_access_admin || canUseTransfer,
  )

  async function signOut() {
    if (loggingOut) return
    setLogoutError('')
    setLoggingOut(true)
    try {
      const nextSession = await logout()
      await onSessionChanged(nextSession)
      navigate('/', { replace: true })
    } catch (error) {
      setLogoutError(error instanceof Error ? error.message : '退出失败')
    } finally {
      setLoggingOut(false)
    }
  }

  return (
    <div className="site-shell">
      <header className="site-header">
        <div className="site-header-inner">
          <Link to="/" className="site-brand" aria-label="ColorVision 首页" title="ColorVision">
            <span className="pro-brand-mark">
              <img src="/brand/colorvision-icon.png" alt="" />
            </span>
          </Link>
          <nav aria-label="主导航" className="site-menu">
            {menuItems.map(({ key, icon, label }, index) => (
              <Link
                key={key}
                to={key}
                className={index < 4 ? 'site-menu-link' : 'site-menu-link site-menu-secondary'}
                aria-current={activeMenuKey === key ? 'page' : undefined}
              >
                {icon}<span className="site-menu-label">{label}</span>
              </Link>
            ))}
            <DisclosureMenu
              label="更多导航"
              trigger={<EllipsisOutlined aria-hidden />}
              className="site-more-menu"
              buttonClassName="site-menu-link"
            >
              {menuItems.slice(4).map(({ key, icon, label }) => (
                <Link
                  key={key}
                  to={key}
                  className="disclosure-menu-item"
                  aria-current={activeMenuKey === key ? 'page' : undefined}
                >
                  {icon}{label}
                </Link>
              ))}
            </DisclosureMenu>
          </nav>
          <div className="site-actions">
            {session?.can_access_admin && !session.must_change_password && (
              <Link to="/admin" className="site-account-button site-admin-link">
                <DashboardOutlined aria-hidden /> 管理后台
              </Link>
            )}
            {session?.authenticated ? (
              <DisclosureMenu
                label={`账户菜单：${accountLabel}`}
                trigger={<><UserOutlined aria-hidden /> <span className="site-account-label">{accountLabel}</span></>}
                buttonClassName="site-account-button site-account-menu-trigger"
              >
                <Link to="/account" className="disclosure-menu-item">
                  <UserOutlined aria-hidden /> 个人中心
                </Link>
                {personal && <>
                  <Link to={accountSections.sessions.path} className="disclosure-menu-item">
                    <LaptopOutlined aria-hidden /> 登录会话
                  </Link>
                  <Link to={accountSections.devices.path} className="disclosure-menu-item">
                    <DesktopOutlined aria-hidden /> 反馈设备
                  </Link>
                  <Link to="/feedback" className="disclosure-menu-item">
                    <InboxOutlined aria-hidden /> 我的反馈
                  </Link>
                </>}
                {inbox && (
                  <Link to={inbox} className="disclosure-menu-item">
                    <InboxOutlined aria-hidden /> 反馈收件箱
                  </Link>
                )}
                {showWorkspace && (
                  <Link to={workspaceTarget} className={session.can_access_admin ? 'disclosure-menu-item site-admin-menu-item' : 'disclosure-menu-item'}>
                    {session.must_change_password ? <SafetyCertificateOutlined aria-hidden />
                      : session.can_access_admin ? <DashboardOutlined aria-hidden /> : <InboxOutlined aria-hidden />}
                    {session.must_change_password ? '完成密码修改'
                      : session.can_access_admin ? '管理后台' : '文件中转'}
                  </Link>
                )}
                <hr className="site-menu-divider" />
                <button type="button" className="disclosure-menu-item" aria-disabled={loggingOut} onClick={signOut}>
                  <LogoutOutlined aria-hidden /> {loggingOut ? '正在退出…' : '退出登录'}
                </button>
              </DisclosureMenu>
            ) : (
              <Link to="/login?next=/account" className="site-account-button" aria-label={authEntryLabel}>
                <LoginOutlined aria-hidden />
                <span className="site-account-label">{authEntryLabel}</span>
              </Link>
            )}
            {session?.authenticated && logoutError && <div className="site-action-error" role="alert">{logoutError}</div>}
          </div>
        </div>
      </header>
      <main className={isHome ? 'site-content home-site-content' : 'site-content'}>{children}</main>
    </div>
  )
}
