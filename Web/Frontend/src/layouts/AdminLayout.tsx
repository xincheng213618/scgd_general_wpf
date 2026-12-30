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
import { canLinkFeedbackAndUpdates, canOpenAdminRoute } from '../utils/permissions'
import { devicesOverviewPath, isUpdateDeviceDetailPath } from '../utils/updateDevices'
import './AdminLayout.css'

interface AdminPage {
  path: string
  label: string
  icon: ReactNode
  description?: string
}

interface AdminGroup {
  label: string
  icon: ReactNode
  pages: AdminPage[]
  defaultOpen?: boolean
}

type AdminDestination = AdminPage | AdminGroup

const destinations: AdminDestination[] = [
  { path: '/admin', label: '管理控制台', icon: <DashboardOutlined /> },
  {
    label: '用户与权限',
    icon: <TeamOutlined />,
    defaultOpen: true,
    pages: [
      { path: '/admin/users', label: '用户账号', icon: <UserOutlined />, description: '按用户名、昵称或邮箱查找账号，管理角色、密码和登录会话。' },
      { path: '/admin/login-security', label: '登录安全', icon: <LockOutlined />, description: '查看登录失败、锁定和注册限制，排查账号访问问题。' },
      { path: '/admin/permissions', label: '角色权限', icon: <SafetyCertificateOutlined />, description: '按角色分配功能权限。修改会影响该角色下的所有账号。' },
      { path: '/admin/api-keys', label: 'API Key', icon: <ApiOutlined /> },
    ],
  },
  {
    label: '设备管理',
    icon: <DesktopOutlined />,
    defaultOpen: true,
    pages: [
      { path: devicesOverviewPath, label: '客户端设备', icon: <HddOutlined />, description: '按更新设备标识汇总客户端记录。同名电脑可能对应多条记录。' },
      { path: '/admin/update-history', label: '更新记录', icon: <HistoryOutlined />, description: '逐条查看客户端的下载回执和版本请求。' },
      { path: '/admin/operations/hosts', label: '运维终端', icon: <DesktopOutlined />, description: '按终端 ID 查看接入运维服务的主机、连接状态和任务回执。' },
      { path: '/admin/activation', label: '许可证激活', icon: <SafetyCertificateOutlined />, description: '按许可证核对设备名额。每条激活记录使用独立的设备密钥标识。' },
      { path: '/admin/benchmarks', label: '性能排行', icon: <BarChartOutlined /> },
    ],
  },
  { path: '/admin/feedback', label: '反馈收件箱', icon: <InboxOutlined /> },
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
      { path: '/admin/cache', label: '缓存与索引', icon: <DatabaseOutlined /> },
      { path: '/admin/jobs', label: '任务调度', icon: <ReloadOutlined /> },
      { path: '/admin/deployments', label: '部署历史', icon: <CloudServerOutlined /> },
      { path: '/admin/audit', label: '审计日志', icon: <AuditOutlined /> },
      { path: '/admin/traffic', label: '访问统计', icon: <BarChartOutlined /> },
    ],
  },
  { path: '/admin/settings', label: '系统设置', icon: <SettingOutlined /> },
]

const pagesByPath = new Map(destinations.flatMap((destination) => (
  'pages' in destination ? destination.pages : [destination]
)).map((page) => [page.path, page]))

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
          const expanded = current && preference?.path !== activePath ? true : preference?.expanded ?? entry.defaultOpen ?? false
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
  const activePage = pagesByPath.get(activePath)
  const deviceView = pathname === devicesOverviewPath && canLinkFeedbackAndUpdates(session)
    ? new URLSearchParams(location.search).get('view') : null
  const workstationTitle = deviceView === 'workstations' ? '客户与工位' : deviceView === 'impact' ? '发布影响预演' : null
  const title = isDeviceDetail ? '客户端设备详情' : workstationTitle ?? activePage?.label ?? '管理控制台'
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
          <span className="pro-brand-mark"><img src="/brand/colorvision-icon.png" alt="" /></span>
          <span>ColorVision</span>
          <span className="admin-brand-context">管理后台</span>
        </Link>
        <Link className="admin-front-link" to="/" aria-label="返回前台"><AppstoreOutlined /> <span>返回前台</span></Link>
        <Dropdown
          autoFocus
          trigger={['click']}
          menu={{
            items: [
              { key: 'account', label: '个人中心', icon: <UserOutlined /> },
              { type: 'divider' },
              { key: 'logout', label: '退出登录', icon: <LogoutOutlined />, disabled: loggingOut },
            ],
            onClick: ({ key }) => {
              if (key === 'account') navigate('/account')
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
          <header className="admin-page-heading">
            <h1 className="admin-page-title">{title}</h1>
            {!isDeviceDetail && !workstationTitle && activePage?.description && <p>{activePage.description}</p>}
          </header>
          {children}
        </main>
      </div>
    </div>
  )
}
