import {
  BookOutlined,
  DownloadOutlined,
  FileOutlined,
  FolderOpenOutlined,
  SearchOutlined,
  ToolOutlined,
} from '@ant-design/icons'
import { Button, Space, Tag } from 'antd'
import { useMemo, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { PublicResourceStatus } from '../components/PublicResourceStatus'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getTools } from '../services/site'
import { browsePath, downloadPath, humanSize, shortDate } from '../utils/format'
import { publicResourceError } from '../utils/publicResourceError'
import './ToolsPage.css'

const itemFilters = [
  { label: '全部', value: 'all' },
  { label: '目录', value: 'directory' },
  { label: '文件', value: 'file' },
] as const
type ItemFilter = typeof itemFilters[number]['value']
const pageSizes = [10, 15, 20, 50, 100]

export function ToolsPage() {
  const { data, loading, error, reload } = useAsyncResource(true, getTools, { describeError: publicResourceError })
  const [query, setQuery] = useState('')
  const [itemFilter, setItemFilter] = useState<ItemFilter>('all')
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(15)
  const searchInput = useRef<HTMLInputElement>(null)

  const changeQuery = (value: string) => {
    setQuery(value)
    setPage(1)
  }

  const filteredItems = useMemo(() => {
    if (!data) return []
    const keyword = query.trim().toLowerCase()
    return data.items.filter((item) => {
      const typeMatched =
        itemFilter === 'all' || (itemFilter === 'directory' && item.is_dir) || (itemFilter === 'file' && !item.is_dir)
      const keywordMatched = !keyword || `${item.name} ${item.relative_path}`.toLowerCase().includes(keyword)
      return typeMatched && keywordMatched
    })
  }, [data, itemFilter, query])

  const pageCount = Math.max(1, Math.ceil(filteredItems.length / pageSize))
  const currentPage = Math.min(page, pageCount)
  const pageStart = (currentPage - 1) * pageSize
  const visibleItems = filteredItems.slice(pageStart, pageStart + pageSize)
  const directoryCount = data?.summary.directory_count ?? data?.items.filter((item) => item.is_dir).length
  const fileCount = data?.summary.file_count ?? data?.items.filter((item) => !item.is_dir).length
  const spectrum = data?.spectrum
  const spectrumRelease = spectrum?.latest

  return (
    <Space direction="vertical" size={16} className="page-stack">
      <section className="compact-page-hero tools-hero">
        <div>
          <span className="hero-kicker light">
            <ToolOutlined />
            Tool
          </span>
          <h2>工具 / 软件</h2>
          <p>内部工具、服务包、驱动和外部软件安装包。默认展示 Tool 根目录，支持快速搜索和类型筛选。</p>
        </div>
        <div className="compact-stat-strip">
          {data && (
            <>
              <span>
                <strong>{fileCount}</strong>
                文件
              </span>
              <span>
                <strong>{directoryCount}</strong>
                目录
              </span>
              <span>
                <strong>{humanSize(data.summary.total_size)}</strong>
                总大小
              </span>
            </>
          )}
          <Link className="tools-action tools-directory-link" to="/browse/Tool">
            <FolderOpenOutlined aria-hidden />
            浏览目录
          </Link>
          <Button icon={<BookOutlined />} href="/scgd_general_wpf/02-developer-guide/scripts/">
            脚本文档
          </Button>
          <Button icon={<BookOutlined />} href="/scgd_general_wpf/02-developer-guide/backend/">
            后端文档
          </Button>
        </div>
      </section>

      <PublicResourceStatus loading={loading} error={error} onRetry={reload} />

      {spectrum && (
        <section className={`spectrum-download-card ${spectrumRelease ? '' : 'unavailable'}`}>
          <div className="spectrum-download-copy">
            <span className="spectrum-download-kicker">
              <ToolOutlined />
              独立软件
            </span>
            <h3>{spectrum.name}</h3>
            <p className="tools-spectrum-description">{spectrum.description}</p>
            {spectrumRelease ? (
              <div className="spectrum-release-meta">
                <Tag color="blue">v{spectrumRelease.version}</Tag>
                <span>{humanSize(spectrumRelease.size)}</span>
                <span>发布于 {shortDate(spectrumRelease.publishedAtUtc)}</span>
              </div>
            ) : (
              <span className="tools-spectrum-description">签名发布包准备中，可先浏览历史文件。</span>
            )}
            {spectrumRelease?.releaseNotes && (
              <p className="tools-spectrum-description spectrum-release-notes">
                {spectrumRelease.releaseNotes}
              </p>
            )}
          </div>
          <div className="spectrum-download-actions">
            {spectrumRelease && (
              <Button
                type="primary"
                size="large"
                icon={<DownloadOutlined />}
                href={spectrumRelease.downloadUrl}
              >
                下载最新 ZIP
              </Button>
            )}
            <Link className="tools-action tools-spectrum-link" to={spectrum.browseUrl}>
              <FolderOpenOutlined aria-hidden />
              浏览 Spectrum 文件
            </Link>
            <span className="tools-spectrum-note">
              首次下载后请解压到当前用户可写目录（需要 .NET 10 桌面运行时）；后续可由 Spectrum 内置检查更新完成替换。
            </span>
          </div>
        </section>
      )}

      {data && (
        <section className="portal-panel file-browser-panel">
          <div className="section-heading file-heading">
            <div>
              <span className="section-kicker">
                <FolderOpenOutlined />
                Tool 目录内容
              </span>
              <p className="tools-entry-count">{filteredItems.length} / {data.items.length} 个项目</p>
            </div>
            <div className="file-toolbar tools-toolbar">
              <div className="tools-search">
                <SearchOutlined aria-hidden />
                <input
                  ref={searchInput}
                  type="search"
                  aria-label="搜索工具"
                  placeholder="搜索工具、目录或压缩包"
                  value={query}
                  onChange={(event) => changeQuery(event.target.value)}
                />
                {query && (
                  <button
                    type="button"
                    aria-label="清除搜索"
                    onClick={() => {
                      changeQuery('')
                      searchInput.current?.focus()
                    }}
                  >
                    ×
                  </button>
                )}
              </div>
              <fieldset className="tools-type-filter" aria-label="文件类型">
                {itemFilters.map(({ label, value }) => (
                  <label key={value}>
                    <input
                      type="radio"
                      name="tool-item-type"
                      value={value}
                      checked={itemFilter === value}
                      onChange={() => {
                        setItemFilter(value)
                        setPage(1)
                      }}
                    />
                    <span>{label}</span>
                  </label>
                ))}
              </fieldset>
            </div>
          </div>
          <div className="tools-table-scroll" role="region" aria-label="工具目录表格" tabIndex={0}>
            <table className="tools-table" aria-label="工具目录内容">
              <thead>
                <tr>
                  <th scope="col">名称</th>
                  <th scope="col">类型</th>
                  <th scope="col">文件数</th>
                  <th scope="col">大小</th>
                  <th scope="col">修改时间</th>
                  <th scope="col">操作</th>
                </tr>
              </thead>
              <tbody>
                {visibleItems.map((item) => {
                  const browseUrl = browsePath(item.relative_path)
                  return (
                    <tr key={item.relative_path}>
                      <td>
                        <div className="file-name-cell">
                          <span className={`file-type-icon ${item.is_dir ? 'folder' : 'file'}`} aria-hidden>
                            {item.is_dir ? <FolderOpenOutlined /> : <FileOutlined />}
                          </span>
                          <span className="file-name-copy">
                            {item.is_dir ? (
                              <Link to={browseUrl} className="file-name-link">{item.name}</Link>
                            ) : <strong>{item.name}</strong>}
                            <span>{item.relative_path}</span>
                          </span>
                        </div>
                      </td>
                      <td><Tag>{item.is_dir ? '目录' : '文件'}</Tag></td>
                      <td>{item.file_count ?? '-'}</td>
                      <td>{humanSize(item.size)}</td>
                      <td>{shortDate(item.modified_iso || item.modified)}</td>
                      <td>
                        {item.is_dir ? (
                          <Link className="tools-action" to={browseUrl} aria-label={`浏览 ${item.name}`}>
                            <FolderOpenOutlined aria-hidden /> 浏览
                          </Link>
                        ) : (
                          <a className="tools-action tools-download-link" href={downloadPath(item.relative_path)} aria-label={`下载 ${item.name}`}>
                            <DownloadOutlined aria-hidden /> 下载
                          </a>
                        )}
                      </td>
                    </tr>
                  )
                })}
                {visibleItems.length === 0 && (
                  <tr><td className="tools-table-empty" colSpan={6}>没有匹配的工具项目</td></tr>
                )}
              </tbody>
            </table>
          </div>
          <nav className="tools-pager" aria-label="工具列表分页">
            <button type="button" disabled={currentPage === 1} onClick={() => setPage(currentPage - 1)}>上一页</button>
            <select aria-label="工具列表页码" value={currentPage} onChange={(event) => setPage(Number(event.target.value))}>
              {Array.from({ length: pageCount }, (_, index) => (
                <option key={index + 1} value={index + 1}>第 {index + 1} / {pageCount} 页</option>
              ))}
            </select>
            <button type="button" disabled={currentPage === pageCount} onClick={() => setPage(currentPage + 1)}>下一页</button>
            <label>
              每页
              <select
                aria-label="每页项目数"
                value={pageSize}
                onChange={(event) => {
                  const nextSize = Number(event.target.value)
                  setPageSize(nextSize)
                  setPage(Math.floor(pageStart / nextSize) + 1)
                }}
              >
                {pageSizes.map((size) => <option key={size} value={size}>{size} 项</option>)}
              </select>
            </label>
          </nav>
        </section>
      )}
    </Space>
  )
}
