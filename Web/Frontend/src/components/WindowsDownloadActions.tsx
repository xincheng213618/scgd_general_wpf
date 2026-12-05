import { CloudDownloadOutlined, DownOutlined, FileDoneOutlined } from '@ant-design/icons'
import type { ReactNode } from 'react'
import type { DownloadArtifact, DownloadAssistant } from '../types/site'
import { downloadPath, humanSize } from '../utils/format'
import { DisclosureMenu } from './DisclosureMenu'

interface WindowsDownloadActionsProps {
  assistant?: DownloadAssistant | null
  installer?: DownloadArtifact
  installerHref?: string
  className?: string
  size?: 'large' | 'middle'
}

export function WindowsDownloadActions({ assistant, installer, installerHref, className, size = 'middle' }: WindowsDownloadActionsProps) {
  const fullInstallerHref = installer?.relative_path ? installerHref ?? downloadPath(installer.relative_path) : undefined
  const assistantHref = assistant?.relative_path ? downloadPath(assistant.relative_path) : undefined
  const mainClassName = `windows-download-button windows-download-primary ${className ?? ''}`
  const mainLabel = <><CloudDownloadOutlined aria-hidden /> 下载 Windows 桌面端</>

  return (
    <div className={`windows-download-actions windows-download-${size}`}>
      {fullInstallerHref ? (
        <a
          className={mainClassName}
          href={fullInstallerHref}
          download
          title={`完整安装包${installer?.version ? ` v${installer.version}` : ''}${installer?.size ? ` · ${humanSize(installer.size)}` : ''}`}
        >
          {mainLabel}
        </a>
      ) : (
        <button type="button" className={mainClassName} title="暂无可下载版本" disabled>{mainLabel}</button>
      )}
      <DisclosureMenu
        label="选择 Windows 下载方式"
        trigger={<DownOutlined aria-hidden />}
        buttonClassName={`windows-download-button windows-download-toggle ${className ?? ''}`}
        panelClassName="windows-download-menu"
        disabled={!assistantHref && !fullInstallerHref}
      >
        <DownloadOption
          icon={<CloudDownloadOutlined aria-hidden />}
          title="下载助手"
          description={assistantHref ? '联网获取最新版 · 需要 .NET Framework 4.8' : '暂未提供，可直接下载完整安装包'}
          size={assistantHref && assistant ? humanSize(assistant.size) : undefined}
          href={assistantHref}
        />
        <DownloadOption
          icon={<FileDoneOutlined aria-hidden />}
          title="完整安装包"
          description={fullInstallerHref
            ? `${installer?.version ? `v${installer.version} · ` : ''}下载后直接运行，也可保存到 U 盘`
            : '暂无可下载版本'}
          size={installer?.size ? humanSize(installer.size) : undefined}
          href={fullInstallerHref}
        />
      </DisclosureMenu>
    </div>
  )
}

function DownloadOption({
  icon,
  title,
  description,
  size,
  href,
}: {
  icon: ReactNode
  title: string
  description: string
  size?: string
  href?: string
}) {
  const label = (
    <>
      {icon}
      <span className="windows-download-option">
        <strong>{title}{size && <small>{size}</small>}</strong>
        <span>{description}</span>
      </span>
    </>
  )
  return href ? (
    <a className="disclosure-menu-item" href={href} download>{label}</a>
  ) : (
    <span className="disclosure-menu-item" aria-disabled="true">{label}</span>
  )
}
