import { AppstoreOutlined, CloudDownloadOutlined } from '@ant-design/icons'
import { Button, Empty, Space, Tag } from 'antd'
import { type FormEvent, useCallback, useMemo } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { PublicResourceStatus } from '../components/PublicResourceStatus'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getPlugins, indexedPluginIconUrl } from '../services/site'
import { shortDate } from '../utils/format'
import { publicResourceError } from '../utils/publicResourceError'
import './PluginsPage.css'

const pluginPageSizes = [12, 24, 48]

function positiveIntegerParam(value: string | null, fallback: number) {
  const parsed = Number(value)
  return Number.isInteger(parsed) && parsed > 0 ? parsed : fallback
}

function pageSizeParam(value: string | null) {
  const parsed = positiveIntegerParam(value, 12)
  return pluginPageSizes.includes(parsed) ? parsed : 12
}

function sortParam(value: string | null) {
  return value === 'name' || value === 'downloads' ? value : 'updated'
}

export function PluginsPage() {
  const [searchParams, setSearchParams] = useSearchParams()
  const navigate = useNavigate()
  const searchKey = searchParams.toString()

  const query = useMemo(() => ({
    keyword: searchParams.get('q') || '',
    category: searchParams.get('category') || '',
    author: searchParams.get('author') || '',
    sort: sortParam(searchParams.get('sort')),
    page: positiveIntegerParam(searchParams.get('page'), 1),
    pageSize: pageSizeParam(searchParams.get('pageSize')),
  }), [searchParams])
  const load = useCallback((signal: AbortSignal) => getPlugins({
    ...query,
    sortOrder: query.sort === 'name' ? 'asc' : 'desc',
  }, signal), [query])
  const { data, loading, error, reload } = useAsyncResource(true, load, {
    requestKey: searchKey,
    describeError: publicResourceError,
  })

  const applyQuery = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    const values = new FormData(event.currentTarget)
    const next = new URLSearchParams()
    for (const name of ['q', 'category', 'author']) {
      const value = values.get(name)
      if (typeof value === 'string' && value) next.set(name, value)
    }
    const sort = values.get('sort')
    if (sort === 'name' || sort === 'downloads') next.set('sort', sort)
    if (query.pageSize !== 12) next.set('pageSize', String(query.pageSize))
    setSearchParams(next)
  }

  const changePage = (page: number, pageSize: number) => {
    const next = new URLSearchParams(searchParams)
    next.set('page', String(page))
    next.set('pageSize', String(pageSize))
    setSearchParams(next)
  }

  const categories = data?.categories ?? []
  const categoryOptions = query.category && !categories.includes(query.category)
    ? [query.category, ...categories]
    : categories

  const header = (
    <>
      <section className="plugins-panel plugins-intro">
        <Tag icon={<AppstoreOutlined />} color="blue">插件市场</Tag>
        <h2>插件市场</h2>
        <p className="plugins-secondary">浏览、搜索、下载插件扩展。</p>
      </section>
      <div className="plugins-panel">
        <form
          key={searchKey}
          className="plugins-search"
          onSubmit={applyQuery}
        >
          <input type="search" name="q" aria-label="搜索插件" placeholder="名称、ID、描述" defaultValue={query.keyword} />
          <select name="category" aria-label="插件分类" defaultValue={query.category}>
            <option value="">全部分类</option>
            {categoryOptions.map((category) => <option key={category} value={category}>{category}</option>)}
          </select>
          <input type="search" name="author" aria-label="插件作者" placeholder="作者" defaultValue={query.author} />
          <select name="sort" aria-label="插件排序" defaultValue={query.sort}>
            <option value="updated">最近更新</option>
            <option value="name">名称</option>
            <option value="downloads">下载量</option>
          </select>
          <div className="plugins-search-actions">
            <Button type="primary" htmlType="submit">搜索</Button>
            <Button htmlType="reset" onClick={() => setSearchParams({})}>清除</Button>
          </div>
        </form>
      </div>
      {(loading || error) && <PublicResourceStatus loading={loading && !data} error={error} onRetry={reload} />}
    </>
  )

  if (!data) return <Space direction="vertical" size={16} className="page-stack">{header}</Space>

  const pageCount = Math.max(1, data.totalPages)

  return (
    <Space direction="vertical" size={16} className="page-stack">
      {header}
      <div className="plugin-results-bar" role="status" aria-live="polite">
        <span>
          共 <strong>{data.totalCount}</strong> 个插件
        </span>
        {loading && <span className="plugins-secondary">正在更新…</span>}
      </div>
      {data.items.length === 0 ? (
        <Empty description="暂无匹配插件" />
      ) : (
        <div className="plugin-grid">
          {data.items.map((plugin) => (
            <article className="plugins-panel plugin-card" key={plugin.pluginId}>
              <span className="plugin-list-icon" aria-hidden>
                <AppstoreOutlined />
                {plugin.iconUrl && (
                  <img
                    key={plugin.iconUrl}
                    src={indexedPluginIconUrl(plugin.pluginId, plugin.iconUrl)}
                    alt=""
                    width={48}
                    height={48}
                    loading="lazy"
                    decoding="async"
                    fetchPriority="low"
                    onLoad={(event) => { event.currentTarget.dataset.loaded = 'true' }}
                  />
                )}
              </span>
              <div className="plugin-card-main">
                <Link className="plugin-card-title" to={`/plugins/${plugin.pluginId}`}>
                  <strong>{plugin.name}</strong>
                </Link>
                <div className="muted-line">{plugin.pluginId}</div>
                <p className="plugin-card-description plugins-secondary">{plugin.description || '暂无描述'}</p>
                <Space wrap>
                  {plugin.latestVersion && <Tag color="blue">v{plugin.latestVersion}</Tag>}
                  {plugin.category && <Tag>{plugin.category}</Tag>}
                  {plugin.author && <Tag>{plugin.author}</Tag>}
                  <Tag>下载 {plugin.totalDownloads || 0}</Tag>
                </Space>
                <div className="card-footer-link">
                  <span className="plugins-secondary">{shortDate(plugin.updatedAt)}</span>
                  <Space wrap>
                    <Button
                      aria-label={`查看 ${plugin.name} 详情`}
                      onClick={() => navigate(`/plugins/${plugin.pluginId}`)}
                    >
                      详情
                    </Button>
                    <Button
                      type="primary"
                      icon={<CloudDownloadOutlined />}
                      aria-label={`下载 ${plugin.name} 最新版${plugin.latestVersion ? ` v${plugin.latestVersion}` : ''}`}
                      href={plugin.latestVersion ? `/api/packages/${encodeURIComponent(plugin.pluginId)}/${encodeURIComponent(plugin.latestVersion)}` : undefined}
                      download
                      disabled={!plugin.latestVersion}
                    >
                      下载最新版
                    </Button>
                  </Space>
                </div>
              </div>
            </article>
          ))}
        </div>
      )}
      <div className="plugins-panel">
        <nav className="plugins-pager" aria-label="插件列表分页">
          <span className="plugins-secondary">
            {data.totalCount ? (data.page - 1) * data.pageSize + 1 : 0}
            –{Math.min(data.page * data.pageSize, data.totalCount)} / 共 {data.totalCount} 个插件
          </span>
          <Button disabled={loading || data.page <= 1} onClick={() => changePage(data.page - 1, data.pageSize)}>
            上一页
          </Button>
          <select
            aria-label="插件列表页码"
            disabled={loading}
            value={data.page}
            onChange={(event) => changePage(Number(event.target.value), data.pageSize)}
          >
            {Array.from({ length: pageCount }, (_, index) => (
              <option key={index + 1} value={index + 1}>第 {index + 1} / {pageCount} 页</option>
            ))}
          </select>
          <Button disabled={loading || data.page >= pageCount} onClick={() => changePage(data.page + 1, data.pageSize)}>
            下一页
          </Button>
          <label>
            每页
            <select
              aria-label="每页插件数"
              disabled={loading}
              value={data.pageSize}
              onChange={(event) => {
                const pageSize = Number(event.target.value)
                changePage(Math.min(data.page, Math.max(1, Math.ceil(data.totalCount / pageSize))), pageSize)
              }}
            >
              {pluginPageSizes.map((size) => <option key={size} value={size}>{size} 个</option>)}
            </select>
          </label>
        </nav>
      </div>
    </Space>
  )
}
