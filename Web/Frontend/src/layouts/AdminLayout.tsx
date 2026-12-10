import {
  ApiOutlined,
  AppstoreOutlined,
  AuditOutlined,
  BarChartOutlined,
  CloudUploadOutlined,
  CloudServerOutlined,
  DashboardOutlined,
  DatabaseOutlined,
  DesktopOutlined,
  FolderOpenOutlined,
  HistoryOutlined,
  HddOutlined,
  InboxOutlined,
  LogoutOutlined,
  LockOutlined,
  ReloadOutlined,
  SafetyCertificateOutlined,
  SettingOutlined,
  TeamOutlined,
  UserOutlined,
} from '@ant-design/icons'
import type { ProSettings } from '@ant-design/pro-components'
import { PageContainer, ProLayout } from '@ant-design/pro-components'
import { App, Button, Dropdown, Spin } from 'antd'
import { useMemo, useState, type ReactNode } from 'react'
import { Navigate, NavLink, useLocation, useNavigate } from 'react-router-dom'
import { logout } from '../services/auth'
import type { AuthSession, AuthSessionUpdater } from '../types/site'
import { canOpenAdminRoute } from '../utils/permissions'
import { devicesOverviewPath, isUpdateDeviceDetailPath } from '../utils/updateDevices'

const routeTitles: Record<string, string> = {
  '/admin': '管理控制台',
  '/admin/publish': '发布中心',
  '/admin/files': '文件管理',
  '/admin/cache': '缓存与索引',
  '/admin/jobs': '任务调度',
  '/admin/deployments': '部署历史',
  '/admin/update-history': '更新记录',
  [devicesOverviewPath]: '设备',
  '/admin/operations/hosts': '终端运维',
  '/admin/benchmarks': '性能排行',
  '/admin/feedback': '反馈收件箱',
  '/admin/activation': '许可证激活',
  '/admin/users': '账号管理',
  '/admin/login-security': '账号安全',
  '/admin/permissions': '权限管理',
  '/admin/api-keys': 'API Key',
  '/admin/audit': '审计日志',
  '/admin/traffic': '访问统计',
  '/admin/settings': '系统设置',
}

const route = {
  path: '/admin',
  routes: [
    {
      path: '/admin',
      name: '管理控制台',
      icon: <DashboardOutlined />,
    },
    {
      path: '/admin/release-management',
      name: '发布管理',
      icon: <CloudUploadOutlined />,
      routes: [
        {
          path: '/admin/publish',
          name: '发布中心',
          icon: <CloudUploadOutlined />,
        },
        {
          path: '/admin/files',
          name: '文件管理',
          icon: <FolderOpenOutlined />,
        },
      ],
    },
    {
      path: '/admin/operations',
      name: '系统运维',
      icon: <DatabaseOutlined />,
      routes: [
        {
          path: '/admin/operations/hosts',
          name: '终端运维',
          icon: <DesktopOutlined />,
        },
        {
          path: '/admin/update-history',
          name: '更新记录',
          icon: <HistoryOutlined />,
        },
        {
          path: '/admin/benchmarks',
          name: '性能排行',
          icon: <DashboardOutlined />,
        },
        {
          path: '/admin/cache',
          name: '缓存与索引',
          icon: <DatabaseOutlined />,
        },
        {
          path: '/admin/jobs',
          name: '任务调度',
          icon: <ReloadOutlined />,
        },
        {
          path: '/admin/deployments',
          name: '部署历史',
          icon: <CloudServerOutlined />,
        },
        {
          path: '/admin/feedback',
          name: '反馈收件箱',
          icon: <InboxOutlined />,
        },
        {
          path: '/admin/api-keys',
          name: 'API Key',
          icon: <ApiOutlined />,
        },
        {
          path: '/admin/audit',
          name: '审计日志',
          icon: <AuditOutlined />,
        },
        {
          path: '/admin/traffic',
          name: '访问统计',
          icon: <BarChartOutlined />,
        },
      ],
    },
    {
      path: devicesOverviewPath,
      name: '设备',
      icon: <HddOutlined />,
    },
    {
      path: '/admin/access-control',
      name: '用户与权限',
      icon: <TeamOutlined />,
      routes: [
        {
          path: '/admin/users',
          name: '账号管理',
          icon: <TeamOutlined />,
        },
        {
          path: '/admin/activation',
          name: '许可证激活',
          icon: <SafetyCertificateOutlined />,
        },
        {
          path: '/admin/login-security',
          name: '账号安全',
          icon: <LockOutlined />,
        },
        {
          path: '/admin/permissions',
          name: '权限管理',
          icon: <SafetyCertificateOutlined />,
        },
      ],
    },
    {
      path: '/admin/settings',
      name: '系统设置',
      icon: <SettingOutlined />,
    },
  ],
}

const proSettings: Partial<ProSettings> = {
  layout: 'mix',
  navTheme: 'light',
  contentWidth: 'Fluid',
  fixedHeader: true,
  fixSiderbar: true,
  splitMenus: false,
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
  const [loggingOut, setLoggingOut] = useState(false)
  const isDeviceDetail = isUpdateDeviceDetailPath(location.pathname)
  const title = isDeviceDetail ? '设备详情' : routeTitles[location.pathname] ?? '管理控制台'
  const visibleRoute = useMemo(() => ({
    ...route,
    routes: route.routes
      .map((item) => {
        if (!('routes' in item) || !item.routes) return item
        const routes = item.routes.filter((child) => canOpenAdminRoute(session, child.path))
        return { ...item, routes }
      })
      .filter((item) => {
        if ('routes' in item && item.routes) return item.routes.length > 0
        return canOpenAdminRoute(session, item.path)
      }),
  }), [session])

  if (session === null) return <Spin tip="正在验证登录状态…" />
  if (!session.authenticated) {
    return <Navigate to={`/login?next=${encodeURIComponent(location.pathname + location.search + location.hash)}`} replace />
  }
  if (!session.can_access_admin || !canOpenAdminRoute(session, location.pathname)) {
    return <Navigate to="/account?access=updated" replace />
  }

  return (
    <ProLayout
      title="ColorVision"
      logo={<div className="pro-brand-mark">CV</div>}
      route={visibleRoute}
      location={{ pathname: isDeviceDetail ? devicesOverviewPath : location.pathname }}
      token={{
        header: {
          colorBgHeader: '#ffffff',
        },
        sider: {
          colorMenuBackground: '#ffffff',
        },
      }}
      menuItemRender={(item, dom) => {
        if (!item.path || item.children) return dom
        return <NavLink to={item.path}>{dom}</NavLink>
      }}
      onMenuHeaderClick={() => navigate('/admin')}
      actionsRender={() => [
        <Dropdown
          key="user"
          menu={{
            items: [
              { key: 'front', label: <a href="/">前台发布站</a>, icon: <AppstoreOutlined /> },
              { key: 'account', label: '个人中心', icon: <UserOutlined /> },
              { type: 'divider' },
              { key: 'logout', label: '退出登录', icon: <LogoutOutlined />, disabled: loggingOut },
            ],
            onClick: async ({ key }) => {
              if (key === 'account') {
                navigate('/account')
                return
              }
              if (key !== 'logout') return
              setLoggingOut(true)
              try {
                const nextSession = await logout()
                await onSessionChanged(nextSession)
                navigate('/', { replace: true })
              } catch (error) {
                message.error(error instanceof Error ? error.message : '退出失败')
              } finally {
                setLoggingOut(false)
              }
            },
          }}
        >
          <Button type="text" icon={<SafetyCertificateOutlined />} loading={loggingOut}>
            {session?.username || '管理员'}
          </Button>
        </Dropdown>,
      ]}
      {...proSettings}
    >
      <PageContainer title={title} className="page-container">
        {children}
      </PageContainer>
    </ProLayout>
  )
}
