import {
  AppstoreOutlined,
  ArrowRightOutlined,
  CloudDownloadOutlined,
  InboxOutlined,
  MobileOutlined,
  ReloadOutlined,
  ToolOutlined,
  UserOutlined,
} from '@ant-design/icons'
import { Button } from 'antd'
import { Link } from 'react-router-dom'
import { WindowsDownloadActions } from '../components/WindowsDownloadActions'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getHomeDownloads } from '../services/site'
import type { AuthSession } from '../types/site'
import { downloadPath, exactInstallerDownloadPath } from '../utils/format'
import './HomePage.css'

export function HomePage({ session }: { session?: AuthSession | null }) {
  const { data: downloads, loading, error, reload } = useAsyncResource(true, getHomeDownloads, { timeoutMs: 8000 })
  const isPhoneLayout = usePhoneLayout()

  const windows = downloads?.latest_release
  const android = isPhoneLayout ? downloads?.latest_android_release : null
  const assistant = downloads?.download_assistant
  const hasWindowsDownload = Boolean(windows?.relative_path || assistant?.relative_path)
  const latestVersion = windows?.relative_path ? windows.version : undefined
  const installerHref = exactInstallerDownloadPath(windows?.relative_path, latestVersion)
  const status = loading
    ? '正在获取下载信息…'
    : error
      ? '暂时无法获取下载信息。'
      : latestVersion
        ? `Windows 最新版 ${latestVersion}`
        : !hasWindowsDownload && !android?.relative_path ? '暂无可下载版本。' : ''

  const resources = [
    { label: '版本中心', detail: '安装包与历史版本', to: '/releases', icon: <CloudDownloadOutlined /> },
    { label: '插件市场', detail: '浏览和下载扩展', to: '/plugins', icon: <AppstoreOutlined /> },
    { label: '增量更新', detail: '获取桌面端增量包', to: '/updates', icon: <ReloadOutlined /> },
    { label: '工具下载', detail: '驱动、服务包与工具', to: '/tools', icon: <ToolOutlined /> },
    {
      label: '文件中转',
      detail: !session?.authenticated && session?.anonymous_transfer_upload_enabled
        ? '访客可上传，链接有效期 24 小时'
        : '上传、下载与分享文件',
      to: '/transfer',
      icon: <InboxOutlined />,
    },
    {
      label: '个人中心',
      detail: session?.is_config_admin ? '查看账号资料、活动与权限' : '管理登录会话，查看反馈设备',
      to: '/account',
      icon: <UserOutlined />,
    },
  ]

  return (
    <div className="home-landing">
      <section className="home-hero" aria-labelledby="home-title">
        <img className="home-hero-icon" src="/brand/colorvision-icon.png" width="64" height="64" alt="" />
        <h1 id="home-title">ColorVision</h1>
        <p className="home-hero-description">工业视觉检测平台</p>
        <div className="home-download-actions">
          {android?.relative_path && (
            <Button type="primary" size="large" shape="round" icon={<MobileOutlined />} href={downloadPath(android.relative_path)} download>
              下载 Android APK
            </Button>
          )}
          {hasWindowsDownload ? (
            <WindowsDownloadActions size="large" assistant={assistant} installer={windows ?? undefined} installerHref={installerHref} />
          ) : (
            <Link className="home-download-link" to="/releases">
              <CloudDownloadOutlined aria-hidden />
              查看下载
            </Link>
          )}
        </div>
        <div className="home-download-status">
          <span role="status">{status}</span>
          {error && <button type="button" onClick={reload}>重试</button>}
        </div>
      </section>

      <section className="home-resources" aria-labelledby="home-resources-title">
        <h2 id="home-resources-title">常用入口</h2>
        <ul className="home-resource-list">
          {resources.map(({ label, detail, to, icon }) => (
            <li key={to}>
              <Link className="home-resource" to={to}>
                <span className="home-resource-icon" aria-hidden>{icon}</span>
                <span className="home-resource-copy">
                  <strong>{label}</strong>
                  <span>{detail}</span>
                </span>
                <ArrowRightOutlined className="home-resource-arrow" aria-hidden />
              </Link>
            </li>
          ))}
        </ul>
      </section>
    </div>
  )
}
