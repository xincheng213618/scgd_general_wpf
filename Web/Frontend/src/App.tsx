import { App as AntApp, ConfigProvider } from 'antd'
import zhCN from 'antd/locale/zh_CN'
import { Component, lazy, Suspense, useEffect, useState } from 'react'
import type { ErrorInfo, ReactNode } from 'react'
import { BrowserRouter, Navigate, Outlet, Route, Routes, useLocation, useParams } from 'react-router-dom'
import { PublicLayout } from './layouts/PublicLayout'
import { getSession } from './services/auth'
import { AUTHORIZATION_STATE_STALE_EVENT } from './services/request'
import { startWebVitals, trackPageView } from './services/webExperience'
import type { UiDensity } from './types/admin'
import type { AuthSession, AuthSessionUpdater } from './types/site'
import { sessionAuthorizationKey } from './utils/permissions'
import { devicesOverviewPath, isUpdateDeviceDetailPath, updateDeviceDetailPath } from './utils/updateDevices'

const densityStorageKey = 'colorvision-web-density'

const configTheme = {
  token: {
    colorPrimary: '#2563eb',
    colorInfo: '#2563eb',
    colorBgLayout: '#eef3f8',
    borderRadius: 8,
    motion: false,
    fontFamily: '"Segoe UI", "Microsoft YaHei UI", "PingFang SC", system-ui, sans-serif',
  },
}

const documentTitles: Record<string, string> = {
  '/': 'ColorVision - 下载与插件中心',
  '/plugins': '插件市场 - ColorVision',
  '/releases': '版本中心 - ColorVision',
  '/changelog': '更新说明 - ColorVision',
  '/updates': '增量更新 - ColorVision',
  '/tools': '工具下载 - ColorVision',
  '/benchmarks': '基准测试对比 - ColorVision',
  '/transfer': '文件中转 - ColorVision',
  '/login': '登录 / 注册 - ColorVision',
  '/account': '个人中心 - ColorVision',
  '/feedback': '我的反馈 - ColorVision',
  '/admin': '管理控制台 - ColorVision',
  '/admin/publish': '发布中心 - ColorVision',
  '/admin/files': '文件管理 - ColorVision',
  '/admin/cache': '缓存与索引 - ColorVision',
  '/admin/jobs': '任务调度 - ColorVision',
  '/admin/deployments': '部署历史 - ColorVision',
  '/admin/update-history': '更新记录 - ColorVision',
  [devicesOverviewPath]: '设备 - ColorVision',
  '/admin/operations/hosts': '终端运维 - ColorVision',
  '/admin/benchmarks': '性能排行 - ColorVision',
  '/admin/feedback': '反馈收件箱 - ColorVision',
  '/admin/activation': '许可证激活 - ColorVision',
  '/admin/users': '账号管理 - ColorVision',
  '/admin/login-security': '账号安全 - ColorVision',
  '/admin/permissions': '权限管理 - ColorVision',
  '/admin/api-keys': 'API Key - ColorVision',
  '/admin/audit': '审计日志 - ColorVision',
  '/admin/traffic': '访问统计 - ColorVision',
  '/admin/settings': '系统设置 - ColorVision',
}

function documentTitle(pathname: string) {
  const exactTitle = documentTitles[pathname]
  if (exactTitle) return exactTitle
  if (pathname.startsWith('/plugins/')) return '插件详情 - ColorVision'
  if (pathname.startsWith('/transfer/share/')) return '文件分享 - ColorVision'
  if (pathname.startsWith('/browse')) return '文件浏览 - ColorVision'
  if (isUpdateDeviceDetailPath(pathname)) return '设备详情 - ColorVision'
  if (pathname.startsWith('/admin')) return '管理控制台 - ColorVision'
  return 'ColorVision'
}

function RouteDocumentTitle() {
  const { pathname } = useLocation()

  useEffect(() => {
    document.title = documentTitle(pathname)
  }, [pathname])

  return null
}

function WebExperienceTracker() {
  const { pathname } = useLocation()

  useEffect(() => {
    trackPageView(pathname)
  }, [pathname])

  useEffect(() => {
    startWebVitals()
  }, [])

  return null
}

const AdminLayout = lazy(() => import('./layouts/AdminLayout').then((module) => ({ default: module.AdminLayout })))
const AccountPage = lazy(() => import('./pages/AccountPage').then((module) => ({ default: module.AccountPage })))
const ActivationPage = lazy(() => import('./pages/ActivationPage').then((module) => ({ default: module.ActivationPage })))
const ApiKeysPage = lazy(() => import('./pages/ApiKeysPage').then((module) => ({ default: module.ApiKeysPage })))
const AuditPage = lazy(() => import('./pages/AuditPage').then((module) => ({ default: module.AuditPage })))
const BenchmarksPage = lazy(() => import('./pages/BenchmarksPage').then((module) => ({ default: module.BenchmarksPage })))
const BrowsePage = lazy(() => import('./pages/BrowsePage').then((module) => ({ default: module.BrowsePage })))
const CachePage = lazy(() => import('./pages/CachePage').then((module) => ({ default: module.CachePage })))
const ChangelogPage = lazy(() => import('./pages/ChangelogPage').then((module) => ({ default: module.ChangelogPage })))
const Dashboard = lazy(() => import('./pages/Dashboard').then((module) => ({ default: module.Dashboard })))
const DeploymentHistoryPage = lazy(() => import('./pages/DeploymentHistoryPage').then((module) => ({ default: module.DeploymentHistoryPage })))
const DeviceListPage = lazy(() => import('./pages/DeviceListPage').then((module) => ({ default: module.DeviceListPage })))
const DeviceUpdateDetailPage = lazy(() => import('./pages/DeviceUpdateDetailPage').then((module) => ({ default: module.DeviceUpdateDetailPage })))
const DeviceUpdateHistoryPage = lazy(() => import('./pages/DeviceUpdateHistoryPage').then((module) => ({ default: module.DeviceUpdateHistoryPage })))
const FilesPage = lazy(() => import('./pages/FilesPage').then((module) => ({ default: module.FilesPage })))
const FeedbackPage = lazy(() => import('./pages/FeedbackPage').then((module) => ({ default: module.FeedbackPage })))
const HomePage = lazy(() => import('./pages/HomePage').then((module) => ({ default: module.HomePage })))
const JobsPage = lazy(() => import('./pages/JobsPage').then((module) => ({ default: module.JobsPage })))
const LoginSecurityPage = lazy(() => import('./pages/LoginSecurityPage').then((module) => ({ default: module.LoginSecurityPage })))
const OperationsPage = lazy(() => import('./pages/OperationsPage').then((module) => ({ default: module.OperationsPage })))
const PermissionsPage = lazy(() => import('./pages/PermissionsPage').then((module) => ({ default: module.PermissionsPage })))
const UsersPage = lazy(() => import('./pages/UsersPage').then((module) => ({ default: module.UsersPage })))
const LoginPage = lazy(() => import('./pages/LoginPage').then((module) => ({ default: module.LoginPage })))
const PluginDetailPage = lazy(() => import('./pages/PluginDetailPage').then((module) => ({ default: module.PluginDetailPage })))
const PluginsPage = lazy(() => import('./pages/PluginsPage').then((module) => ({ default: module.PluginsPage })))
const PublicBenchmarksPage = lazy(() => import('./pages/PublicBenchmarksPage').then((module) => ({ default: module.PublicBenchmarksPage })))
const PublishPage = lazy(() => import('./pages/PublishPage').then((module) => ({ default: module.PublishPage })))
const ReleasesPage = lazy(() => import('./pages/ReleasesPage').then((module) => ({ default: module.ReleasesPage })))
const SettingsPage = lazy(() => import('./pages/SettingsPage').then((module) => ({ default: module.SettingsPage })))
const ToolsPage = lazy(() => import('./pages/ToolsPage').then((module) => ({ default: module.ToolsPage })))
const TrafficPage = lazy(() => import('./pages/TrafficPage').then((module) => ({ default: module.TrafficPage })))
const TransferPage = lazy(() => import('./pages/TransferPage').then((module) => ({ default: module.TransferPage })))
const TransferSharePage = lazy(() => import('./pages/TransferSharePage').then((module) => ({ default: module.TransferSharePage })))
const UpdatesPage = lazy(() => import('./pages/UpdatesPage').then((module) => ({ default: module.UpdatesPage })))

function RouteFallback() {
  return <div className="route-loading" role="status">页面加载中…</div>
}

function LegacyDeviceUpdateDetailRoute() {
  const { deviceId } = useParams()
  const { search, hash, state } = useLocation()
  return <Navigate to={{ pathname: deviceId ? updateDeviceDetailPath(deviceId) : devicesOverviewPath, search, hash }} state={state} replace />
}

class RouteErrorBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false }

  static getDerivedStateFromError() {
    return { failed: true }
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    console.error('Route chunk failed to load', error, info)
  }

  render() {
    if (this.state.failed) {
      return (
        <section className="route-error" role="alert">
          <h1>页面资源加载失败</h1>
          <p>请重新载入页面。</p>
          <button type="button" onClick={() => window.location.reload()}>重新载入</button>
        </section>
      )
    }
    return this.props.children
  }
}

function AdminRouteOutlet() {
  const { pathname } = useLocation()
  return (
    <RouteErrorBoundary key={pathname}>
      <Suspense fallback={<RouteFallback />}>
        <Outlet />
      </Suspense>
    </RouteErrorBoundary>
  )
}

function useUiDensity() {
  const [density, setDensityState] = useState<UiDensity>(() => {
    const saved = localStorage.getItem(densityStorageKey)
    return saved === 'small' || saved === 'middle' ? saved : 'middle'
  })

  const setDensity = (next: UiDensity) => {
    localStorage.setItem(densityStorageKey, next)
    setDensityState(next)
  }

  return [density, setDensity] as const
}

function App() {
  const [density, setDensity] = useUiDensity()
  const [session, setSession] = useState<AuthSession | null>(null)

  useEffect(() => {
    document.documentElement.dataset.density = density
  }, [density])

  const refreshSession: AuthSessionUpdater = async (nextSession) => {
    if (nextSession) {
      setSession(nextSession)
      return true
    }
    try {
      setSession(await getSession())
      return true
    } catch {
      // A refresh failure is not proof that the authenticated server session ended.
      return false
    }
  }

  useEffect(() => {
    let mounted = true
    let requestInFlight = false
    let refreshQueued = false

    const synchronizeSession = async (fallbackToAnonymous: boolean): Promise<void> => {
      if (requestInFlight) {
        refreshQueued = true
        return
      }
      requestInFlight = true
      try {
        const nextSession = await getSession()
        if (mounted) setSession(nextSession)
      } catch {
        if (mounted && fallbackToAnonymous) setSession({ authenticated: false })
      } finally {
        requestInFlight = false
        if (mounted && refreshQueued) {
          refreshQueued = false
          void synchronizeSession(false)
        }
      }
    }
    const handleAuthorizationStateStale = () => {
      void synchronizeSession(false)
    }
    const handleVisibilityChange = () => {
      if (document.visibilityState === 'visible') {
        void synchronizeSession(false)
      }
    }

    window.addEventListener(AUTHORIZATION_STATE_STALE_EVENT, handleAuthorizationStateStale)
    document.addEventListener('visibilitychange', handleVisibilityChange)
    void synchronizeSession(true)
    return () => {
      mounted = false
      window.removeEventListener(AUTHORIZATION_STATE_STALE_EVENT, handleAuthorizationStateStale)
      document.removeEventListener('visibilitychange', handleVisibilityChange)
    }
  }, [])

  const publicLayout = (
    <PublicLayout session={session} onSessionChanged={refreshSession}>
      <Suspense fallback={<RouteFallback />}>
        <Outlet />
      </Suspense>
    </PublicLayout>
  )

  const adminLayout = (
    <Suspense fallback={<RouteFallback />}>
      <AdminLayout session={session} onSessionChanged={refreshSession}>
        <AdminRouteOutlet />
      </AdminLayout>
    </Suspense>
  )

  return (
    <ConfigProvider componentSize={density} locale={zhCN} theme={configTheme}>
      <AntApp>
        <BrowserRouter>
          <RouteDocumentTitle />
          <WebExperienceTracker />
          <RouteErrorBoundary>
            <Routes>
            <Route element={publicLayout}>
              <Route index element={<HomePage session={session} />} />
              <Route path="plugins" element={<PluginsPage />} />
              <Route path="plugins/:pluginId" element={<PluginDetailPage />} />
              <Route path="releases" element={<ReleasesPage />} />
              <Route path="changelog" element={<ChangelogPage />} />
              <Route path="updates" element={<UpdatesPage />} />
              <Route path="tools" element={<ToolsPage />} />
              <Route path="benchmarks" element={<PublicBenchmarksPage />} />
              <Route path="browse/*" element={<BrowsePage />} />
              <Route path="transfer" element={<TransferPage session={session} />} />
              <Route path="account" element={<AccountPage session={session} onSessionChanged={refreshSession} />} />
              <Route path="feedback" element={<FeedbackPage session={session} />} />
              <Route path="transfer/share/:token" element={<TransferSharePage />} />
            </Route>
            <Route
              path="/login"
              element={
                <Suspense fallback={<RouteFallback />}>
                  <LoginPage session={session} onLoggedIn={refreshSession} />
                </Suspense>
              }
            />
            <Route path="/admin" element={adminLayout}>
              <Route index element={<Dashboard session={session} />} />
              <Route path="publish" element={<PublishPage session={session} />} />
              <Route path="files" element={<FilesPage />} />
              <Route path="cache" element={<CachePage session={session} />} />
              <Route path="jobs" element={<JobsPage session={session} />} />
              <Route path="deployments" element={<DeploymentHistoryPage key={sessionAuthorizationKey(session)} />} />
              <Route path="update-history" element={<DeviceUpdateHistoryPage />} />
              <Route path="update-history/devices/:deviceId" element={<LegacyDeviceUpdateDetailRoute />} />
              <Route path="devices" element={<DeviceListPage session={session} />} />
              <Route path="devices/:deviceId" element={<DeviceUpdateDetailPage session={session} />} />
              <Route path="operations/hosts" element={<OperationsPage />} />
              <Route path="benchmarks" element={<BenchmarksPage />} />
              <Route path="feedback" element={<FeedbackPage session={session} />} />
              <Route path="activation" element={<ActivationPage />} />
              <Route path="users" element={<UsersPage key={sessionAuthorizationKey(session)} />} />
              <Route path="login-security" element={<LoginSecurityPage key={sessionAuthorizationKey(session)} />} />
              <Route path="permissions" element={<PermissionsPage key={sessionAuthorizationKey(session)} onPermissionsChanged={refreshSession} />} />
              <Route path="api-keys" element={<ApiKeysPage key={sessionAuthorizationKey(session)} />} />
              <Route path="audit" element={<AuditPage key={sessionAuthorizationKey(session)} />} />
              <Route path="traffic" element={<TrafficPage />} />
              <Route path="settings" element={<SettingsPage key={sessionAuthorizationKey(session)} density={density} setDensity={setDensity} />} />
            </Route>
            <Route path="*" element={<Navigate to="/" replace />} />
            </Routes>
          </RouteErrorBoundary>
        </BrowserRouter>
      </AntApp>
    </ConfigProvider>
  )
}

export default App
