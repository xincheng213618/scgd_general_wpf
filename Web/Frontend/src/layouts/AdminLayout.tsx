import {
  ApiOutlined,
  AppstoreOutlined,
  AuditOutlined,
  BarChartOutlined,
  CloudServerOutlined,
  CloudUploadOutlined,
  DashboardOutlined,
  DatabaseOutlined,
  DesktopOutlined,
  DownOutlined,
  FolderOpenOutlined,
  HddOutlined,
  HistoryOutlined,
  InboxOutlined,
  LockOutlined,
  LogoutOutlined,
  MenuFoldOutlined,
  MenuOutlined,
  MenuUnfoldOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
  SettingOutlined,
  TeamOutlined,
  UserOutlined,
} from '@ant-design/icons'
import { App, Button, Drawer, Dropdown, Spin } from 'antd'
import { useId, useMemo, useState, type ReactNode } from 'react'
import { Link, Navigate, useLocation, useNavigate } from 'react-router-dom'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { logout } from '../services/auth'
import type { AuthSession, AuthSessionUpdater } from '../types/site'
import { canOpenAdminRoute } from '../utils/permissions'
import { devicesOverviewPath, isUpdateDeviceDetailPath } from '../utils/updateDevices'
import './AdminLayout.css'

interface AdminPage {
  path: string
  label: string
  icon: ReactNode
}

interface AdminGroup {
  label: string
  icon: ReactNode
  pages: AdminPage[]
}

type AdminDestination = AdminPage | AdminGroup

const destinations: AdminDestination[] = [
  { path: '/admin', label: '管理控制台', icon: <DashboardOutlined /> },
  {
    label: '发布管理',
    icon: <CloudUploadOutlined />,
    pages: [
      { path: '/admin/publish', label: '发布中心', icon: <CloudUploadOutlined /> },
      { path: '/admin/files', label: '文件管理', icon: <FolderOpenOutlined /> },
    ],
  },
  {
    label: '系统运维',
    icon: <DatabaseOutlined />,
    pages: [
      { path: '/admin/operations/hosts', label: '终端运维', icon: <DesktopOutlined /> },
      { path: '/admin/update-history', label: '更新记录', icon: <HistoryOutlined /> },
      { path: '/admin/benchmarks', label: '性能排行', icon: <DashboardOutlined /> },
      { path: '/admin/cache', label: '缓存与索引', icon: <DatabaseOutlined /> },
      { path: '/admin/jobs', label: '任务调度', icon: <ReloadOutlined /> },
      { path: '/admin/deployments', label: '部署历史', icon: <CloudServerOutlined /> },
      { path: '/admin/feedback', label: '反馈收件箱', icon: <InboxOutlined /> },
      { path: '/admin/api-keys', label: 'API Key', icon: <ApiOutlined /> },
      { path: '/admin/audit', label: '审计日志', icon: <AuditOutlined /> },
      { path: '/admin/traffic', label: '访问统计', icon: <BarChartOutlined /> },
    ],
  },
  { path: devicesOverviewPath, label: '设备', icon: <HddOutlined /> },
  {
    label: '用户与权限',
    icon: <TeamOutlined />,
    pages: [
      { path: '/admin/users', label: '账号管理', icon: <TeamOutlined /> },
      { path: '/admin/activation', label: '许可证激活', icon: <SafetyCertificateOutlined /> },
      { path: '/admin/login-security', label: '账号安全', icon: <LockOutlined /> },
      { path: '/admin/permissions', label: '权限管理', icon: <SafetyCertificateOutlined /> },
    ],
  },
  { path: '/admin/settings', label: '系统设置', icon: <SettingOutlined /> },
]

const pageTitles = new Map(destinations.flatMap((destination) => (
  'pages' in destination ? destination.pages : [destination]
)).map((page) => [page.path, page.label]))

function visibleDestinations(session: AuthSession | null): AdminDestination[] {
  return destinations.flatMap<AdminDestination>((destination) => {
    if ('pages' in destination) {
      const pages = destination.pages.filter((page) => canOpenAdminRoute(session, page.path))
      return pages.length > 0 ? [{ ...destination, pages }] : []
    }
    return canOpenAdminRoute(session, destination.path) ? [destination] : []
  })
}

function AdminNavigation({ entries, activePath, onNavigate }: {
  entries: AdminDestination[]
  activePath: string
  onNavigate?: () => void
}) {
  const id = useId()
  const [groupPreferences, setGroupPreferences] = useState<Record<string, { path: string; expanded: boolean }>>({})

  function pageLink(page: AdminPage) {
    return (
      <li key={page.path}>
        <Link
          className="admin-nav-item"
          to={page.path}
          aria-current={activePath === page.path ? 'page' : undefined}
          onClick={onNavigate}
        >
          {page.icon}
          <span>{page.label}</span>
        </Link>
      </li>
    )
  }

  return (
    <nav aria-label="后台导航" className="admin-navigation">
      <ul>
        {entries.map((entry, index) => {
          if (!('pages' in entry)) return pageLink(entry)
          const current = entry.pages.some((page) => page.path === activePath)
          const preference = groupPreferences[entry.label]
          const expanded = current && preference?.path !== activePath ? true : preference?.expanded ?? false
          const groupId = `${id}-${index}`
          return (
            <li key={entry.label}>
              <button
                type="button"
                className="admin-nav-item admin-nav-group"
                aria-expanded={expanded}
                aria-controls={groupId}
                data-current={current || undefined}
                onClick={() => setGroupPreferences((previous) => ({
                  ...previous,
                  [entry.label]: { path: activePath, expanded: !expanded },
                }))}
              >
                {entry.icon}
                <span>{entry.label}</span>
                <DownOutlined className="admin-nav-chevron" />
              </button>
              <ul id={groupId} className="admin-nav-subgroup" hidden={!expanded}>
                {entry.pages.map(pageLink)}
              </ul>
            </li>
          )
        })}
      </ul>
    </nav>
  )
}

export function AdminLayout({
  children,
  session,
  onSessionChanged,
}: {
  children: ReactNode
  session: AuthSession | null
  onSessionChanged: AuthSessionUpdater
}) {
  const { message } = App.useApp()
  const location = useLocation()
  const navigate = useNavigate()
  const mobile = usePhoneLayout()
  const sidebarId = useId()
  const [sidebarCollapsed, setSidebarCollapsed] = useState(false)
  const [mobileMenuLocation, setMobileMenuLocation] = useState<typeof location | null>(null)
  const [signOutState, setSignOutState] = useState<'idle' | 'pending' | 'complete'>('idle')
  const pathname = location.pathname.toLowerCase().replace(/\/+$/, '')
  const isDeviceDetail = isUpdateDeviceDetailPath(pathname)
  const activePath = isDeviceDetail ? devicesOverviewPath : pathname
  const title = isDeviceDetail ? '设备详情' : pageTitles.get(activePath) ?? '管理控制台'
  const navigation = useMemo(() => visibleDestinations(session), [session])

  if (signOutState === 'complete') return <Navigate to="/" replace />
  if (session === null) return <div className="route-loading"><Spin aria-label="正在验证登录状态" /></div>
  if (!session.authenticated) {
    return <Navigate to={`/login?next=${encodeURIComponent(location.pathname + location.search + location.hash)}`} replace />
  }
  if (!session.can_access_admin || !canOpenAdminRoute(session, location.pathname)) {
    return <Navigate to="/account?access=updated" replace />
  }

  const desktopSidebar = !mobile && !sidebarCollapsed
  const mobileMenuOpen = mobile && mobileMenuLocation === location
  const closeMobileMenu = () => setMobileMenuLocation(null)
  const loggingOut = signOutState === 'pending'

  async function signOut() {
    setSignOutState('pending')
    try {
      const nextSession = await logout()
      setSignOutState('complete')
      await onSessionChanged(nextSession)
    } catch (error) {
      message.error(error instanceof Error ? error.message : '退出失败')
      setSignOutState('idle')
    }
  }

  return (
    <div className="admin-shell">
      <header className="admin-topbar">
        <Button
          size="middle"
          type="text"
          className="admin-nav-toggle"
          icon={mobile ? <MenuOutlined /> : sidebarCollapsed ? <MenuUnfoldOutlined /> : <MenuFoldOutlined />}
          aria-label={mobile ? '打开后台导航' : sidebarCollapsed ? '展开后台导航' : '收起后台导航'}
          aria-expanded={mobile ? mobileMenuOpen : desktopSidebar}
          aria-controls={mobile ? undefined : sidebarId}
          aria-haspopup={mobile ? 'dialog' : undefined}
          onClick={() => {
            if (mobile) setMobileMenuLocation(location)
            else setSidebarCollapsed((previous) => !previous)
          }}
        />
        <Link className="admin-brand" to="/admin">
          <span className="pro-brand-mark" aria-hidden="true">CV</span>
          <span>ColorVision</span>
        </Link>
        <Dropdown
          autoFocus
          trigger={['click']}
          menu={{
            items: [
              { key: 'front', label: '前台发布站', icon: <AppstoreOutlined /> },
              { key: 'account', label: '个人中心', icon: <UserOutlined /> },
              { type: 'divider' },
              { key: 'logout', label: '退出登录', icon: <LogoutOutlined />, disabled: loggingOut },
            ],
            onClick: ({ key }) => {
              if (key === 'front') navigate('/')
              else if (key === 'account') navigate('/account')
              else if (key === 'logout') void signOut()
            },
          }}
        >
          <Button
            type="text"
            size="middle"
            icon={<SafetyCertificateOutlined />}
            loading={loggingOut}
            className="admin-account-button"
            aria-haspopup="menu"
          >
            <span className="admin-account-name">{session.username || '管理员'}</span>
            <DownOutlined className="admin-nav-chevron" />
          </Button>
        </Dropdown>
      </header>

      {mobile && (
        <Drawer
          title="后台导航"
          placement="left"
          width="min(320px, 90vw)"
          open={mobileMenuOpen}
          onClose={closeMobileMenu}
          destroyOnHidden
          className="admin-nav-drawer"
        >
          <AdminNavigation entries={navigation} activePath={activePath} onNavigate={closeMobileMenu} />
        </Drawer>
      )}

      <div className={desktopSidebar ? 'admin-workspace admin-workspace-with-sidebar' : 'admin-workspace'}>
        {!mobile && (
          <aside className="admin-sidebar" id={sidebarId} hidden={!desktopSidebar}>
            <AdminNavigation entries={navigation} activePath={activePath} />
          </aside>
        )}
        <main className="admin-content">
          <h1 className="admin-page-title">{title}</h1>
          {children}
        </main>
      </div>
    </div>
  )
}
