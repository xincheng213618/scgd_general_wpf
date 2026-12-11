import {
  ArrowUpOutlined,
  DownloadOutlined,
  FileOutlined,
  FolderOpenOutlined,
  HomeOutlined,
  SearchOutlined,
} from '@ant-design/icons'
import { Breadcrumb, Button, Card, Empty, Input, Segmented, Skeleton, Space, Table, Tag, Typography } from 'antd'
import type { ColumnsType } from 'antd/es/table'
import { Link, useLocation } from 'react-router-dom'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { maxStorageOffset, useStorageBrowse, type StorageItemFilter } from '../hooks/useStorageBrowse'
import type { StorageItem } from '../types/site'
import { browsePath, downloadPath, humanSize, shortDate, storagePathFromBrowseLocation } from '../utils/format'

export function BrowsePage() {
  const { pathname } = useLocation()
  const subpath = storagePathFromBrowseLocation(pathname)
  const { resource, query, itemFilter, limit, offset, previousQuery, updateFilters, updatePage } = useStorageBrowse(subpath, 200)
  const { data, loading } = resource

  const columns: ColumnsType<StorageItem> = [
    {
      title: '名称',
      dataIndex: 'name',
      render: (value, record) => (
        <div className="file-name-cell">
          <span className={`file-type-icon ${record.is_dir ? 'folder' : 'file'}`}>
            {record.is_dir ? <FolderOpenOutlined /> : <FileOutlined />}
          </span>
          <span className="file-name-copy">
            {record.is_dir ? (
              <Link to={browsePath(record.relative_path)} className="file-name-link">
                {value}
              </Link>
            ) : (
              <Typography.Text strong>{value}</Typography.Text>
            )}
            <span>{record.relative_path}</span>
          </span>
        </div>
      ),
    },
    { title: '类型', dataIndex: 'is_dir', width: 90, render: (value) => <Tag>{value ? '目录' : '文件'}</Tag> },
    { title: '大小', dataIndex: 'size', width: 120, render: (value) => humanSize(value) },
    { title: '修改时间', dataIndex: 'modified', width: 170, render: (value, record) => shortDate(record.modified_iso || value) },
    {
      title: '操作',
      width: 120,
      align: 'right',
      render: (_, record) => (
        <Button
          size="small"
          type={record.is_dir ? 'default' : 'primary'}
          ghost={!record.is_dir}
          icon={record.is_dir ? <FolderOpenOutlined /> : <DownloadOutlined />}
          href={record.is_dir ? browsePath(record.relative_path) : downloadPath(record.relative_path)}
        >
          {record.is_dir ? '浏览' : '下载'}
        </Button>
      ),
    },
  ]

  if (loading && !data) return <Skeleton active paragraph={{ rows: 8 }} />
  if (!data) return <ResourceError {...resource} />

  if (data.is_file) {
    const parentSubpath = data.subpath.split('/').slice(0, -1).join('/')
    return (
      <Space direction="vertical" size={16} className="page-stack">
        <ResourceError {...resource} />
        <Card>
          <Tag icon={<FileOutlined />} color="blue">File</Tag>
          <Typography.Title level={2}>{data.name || data.subpath}</Typography.Title>
          <Typography.Paragraph type="secondary">{data.subpath}</Typography.Paragraph>
          <Space wrap>
            <Button type="primary" icon={<DownloadOutlined />} href={data.download_url}>
              下载文件
            </Button>
            <Link to={browsePath(parentSubpath)}>返回所在目录</Link>
            <ResourceRefresh {...resource} label="刷新文件信息" />
          </Space>
        </Card>
      </Space>
    )
  }

  const pageOffset = data.offset ?? offset
  const rangeStart = data.items.length > 0 ? pageOffset + 1 : 0
  const rangeEnd = data.items.length > 0 ? Math.min(pageOffset + data.items.length, data.total_count) : 0

  return (
    <Space direction="vertical" size={16} className="page-stack">
      <ResourceError {...resource} />
      <Breadcrumb
        items={(data.breadcrumbs || []).map(([label, href], index) => ({
          title: (
            <Link to={href}>
              {index === 0 && <HomeOutlined />} {label}
            </Link>
          ),
        }))}
      />
      <section className="compact-page-hero">
        <div>
          <span className="hero-kicker light">
            <FolderOpenOutlined />
            Storage
          </span>
          <Typography.Title level={2}>{data.subpath || 'Storage Root'}</Typography.Title>
          <Typography.Paragraph>按真实目录浏览发布制品、插件包、工具和历史归档。</Typography.Paragraph>
        </div>
        <div className="compact-stat-strip">
          <span>
            <strong>{data.summary.directory_count || 0}</strong>
            当前页目录
          </span>
          <span>
            <strong>{data.summary.file_count || 0}</strong>
            当前页文件
          </span>
          <span>
            <strong>{humanSize(data.summary.total_size)}</strong>
            当前页大小
          </span>
          {data.parent_subpath !== undefined && data.subpath && (
            <Button icon={<ArrowUpOutlined />} href={browsePath(data.parent_subpath)}>
              返回上级
            </Button>
          )}
        </div>
      </section>
      <section className="portal-panel file-browser-panel">
        <div className="section-heading file-heading">
          <div>
            <span className="section-kicker">
              <FolderOpenOutlined />
              {data.total_count} 个匹配项
            </span>
            <Typography.Paragraph>
              当前页 {rangeStart}-{rangeEnd} / {data.total_count}
              {(data.query || data.item_type !== 'all') && ` · 目录共 ${data.available_count} 项`}
            </Typography.Paragraph>
          </div>
          <div className="file-toolbar">
            <Input
              allowClear
              prefix={<SearchOutlined />}
              placeholder="搜索整个目录"
              maxLength={100}
              value={query}
              onChange={(event) => updateFilters(event.target.value, itemFilter)}
            />
            <Segmented<StorageItemFilter>
              value={itemFilter}
              onChange={(value) => updateFilters(query, value)}
              options={[
                { label: '全部', value: 'all' },
                { label: '目录', value: 'directory' },
                { label: '文件', value: 'file' },
              ]}
            />
            <ResourceRefresh {...resource} label="刷新目录" />
          </div>
        </div>
        {previousQuery && <Typography.Text type="secondary" role="status">当前显示上一组筛选或分页的结果</Typography.Text>}
        <Table
          rowKey="relative_path"
          columns={columns}
          dataSource={data.items}
          loading={loading}
          className="file-table"
          pagination={false}
          locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="没有匹配的文件" /> }}
          scroll={{ x: 760 }}
        />
        {(data.total_count > limit || offset > 0) && (
          <div className="table-pager">
            <Space>
              <Button disabled={loading || previousQuery || offset <= 0} onClick={() => updatePage(Math.max(0, offset - limit))}>
                上一页
              </Button>
              <Typography.Text type="secondary">
                {rangeStart}-{rangeEnd} / {data.total_count}
              </Typography.Text>
              <Button
                disabled={loading || previousQuery || offset + limit >= data.total_count || offset + limit > maxStorageOffset}
                onClick={() => updatePage(offset + limit)}
              >
                下一页
              </Button>
            </Space>
          </div>
        )}
      </section>
    </Space>
  )
}
