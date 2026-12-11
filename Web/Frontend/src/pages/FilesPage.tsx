import { DownloadOutlined, FolderOpenOutlined, SearchOutlined } from '@ant-design/icons'
import { Breadcrumb, Button, Card, Flex, Form, Input, Modal, Segmented, Select, Table, Tag, Typography } from 'antd'
import type { ColumnsType } from 'antd/es/table'
import { useState } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { maxStorageOffset, useStorageBrowse, type StorageItemFilter } from '../hooks/useStorageBrowse'
import type { StorageItem } from '../types/site'
import { browsePath, downloadPath, humanSize, shortDate } from '../utils/format'

const defaultLimit = 50

function directorySearch(subpath: string, limit: number) {
  const params = new URLSearchParams()
  if (subpath) params.set('path', subpath)
  if (limit !== defaultLimit) params.set('limit', String(limit))
  return params
}

export function FilesPage() {
  const [searchParams, setSearchParams] = useSearchParams()
  const subpath = searchParams.get('path') || ''
  const [draftPath, setDraftPath] = useState('')
  const [pathDialogOpen, setPathDialogOpen] = useState(false)
  const { resource, query, itemFilter, limit, offset, previousQuery, updateFilters, updatePage } = useStorageBrowse(subpath, defaultLimit)
  const directory = resource.data?.is_file === false ? resource.data : null
  const file = resource.data?.is_file ? resource.data : null
  const pageOffset = directory?.offset ?? offset
  const rangeStart = directory?.items.length ? pageOffset + 1 : 0
  const rangeEnd = directory?.items.length ? pageOffset + directory.items.length : 0
  const pathParts = (resource.data?.subpath ?? subpath).split('/').filter(Boolean)
  const pathLink = (path: string) => ({ search: directorySearch(path, limit).toString() })

  const columns: ColumnsType<StorageItem> = [
    {
      title: '名称',
      dataIndex: 'name',
      render: (value, record) =>
        record.is_dir ? (
          <Link to={pathLink(record.relative_path)}>{value}</Link>
        ) : (
          <Typography.Text strong>{value}</Typography.Text>
        ),
    },
    { title: '类型', dataIndex: 'is_dir', width: 84, render: (value) => <Tag>{value ? '目录' : '文件'}</Tag> },
    { title: '大小', dataIndex: 'size', width: 105, render: (value, record) => record.is_dir ? '—' : humanSize(value) },
    { title: '修改时间', dataIndex: 'modified', width: 158, render: (value, record) => shortDate(record.modified_iso || value) },
    {
      title: '操作',
      width: 104,
      render: (_, record) => record.is_dir ? (
        <Link to={browsePath(record.relative_path)}>前台打开</Link>
      ) : (
        <Button size="small" href={downloadPath(record.relative_path)}>下载</Button>
      ),
    },
  ]

  return (
    <>
      <Card title={file ? '文件' : '目录内容'} extra={(
        <Flex align="center" gap={8} wrap>
          <ResourceRefresh {...resource} label="刷新文件列表" />
          <Button size="small" icon={<FolderOpenOutlined />} aria-haspopup="dialog" onClick={() => {
            setDraftPath(subpath)
            setPathDialogOpen(true)
          }}>打开路径</Button>
        </Flex>
      )}>
        <Flex vertical gap={12}>
          <Breadcrumb style={{ overflowWrap: 'anywhere' }} items={[
            { title: <Link to={pathLink('')}>根目录</Link> },
            ...pathParts.map((part, index) => ({
              title: index === pathParts.length - 1 ? part : <Link to={pathLink(pathParts.slice(0, index + 1).join('/'))}>{part}</Link>,
            })),
          ]} />
          <ResourceError {...resource} />
          {file ? (
            <Flex align="center" gap={12} wrap>
              <Typography.Text strong>{file.name}</Typography.Text>
              <Button type="primary" icon={<DownloadOutlined />} href={file.download_url}>下载文件</Button>
            </Flex>
          ) : (
            <>
              <Flex align="center" gap={8} wrap>
                <Input aria-label="搜索整个目录" allowClear prefix={<SearchOutlined />} placeholder="搜索整个目录"
                  value={query} maxLength={100} onChange={(event) => updateFilters(event.target.value, itemFilter)} style={{ maxWidth: 260 }} />
                <Segmented<StorageItemFilter> aria-label="项目类型" value={itemFilter}
                  onChange={(value) => updateFilters(query, value)} options={[
                    { label: '全部', value: 'all' }, { label: '目录', value: 'directory' }, { label: '文件', value: 'file' },
                  ]} />
                {directory && <Typography.Text type="secondary">
                  {directory.total_count} 个匹配项{(directory.query || directory.item_type !== 'all') && ` · 目录共 ${directory.available_count} 项`}
                </Typography.Text>}
              </Flex>
              {previousQuery && <Typography.Text type="secondary" role="status">当前显示上一组筛选或分页的结果</Typography.Text>}
              <Table rowKey="relative_path" loading={resource.loading} columns={columns} dataSource={directory?.items || []}
                pagination={false} scroll={{ x: 600 }} />
              {directory && (
                <Flex gap={8} wrap align="center" justify="space-between">
                  <Typography.Text type="secondary">
                    {rangeStart}–{rangeEnd} / {directory.total_count} · 本页 {directory.summary.directory_count || 0} 个目录、{directory.summary.file_count || 0} 个文件 · {humanSize(directory.summary.total_size)}
                  </Typography.Text>
                  <Flex align="center" gap={8} wrap>
                    <Select size="small" aria-label="每页条数" value={limit} disabled={resource.loading || previousQuery}
                      onChange={(value) => updatePage(0, value)}
                      options={[...new Set([20, 50, 100, 200, limit])].sort((a, b) => a - b).map((value) => ({ value, label: `${value} 项 / 页` }))} />
                    <Button size="small" disabled={resource.loading || previousQuery || offset === 0}
                      onClick={() => updatePage(Math.max(0, offset - limit))}>上一页</Button>
                    <Button size="small" disabled={resource.loading || previousQuery || offset + limit >= directory.total_count || offset + limit > maxStorageOffset}
                      onClick={() => updatePage(offset + limit)}>下一页</Button>
                  </Flex>
                </Flex>
              )}
            </>
          )}
        </Flex>
      </Card>
      <Modal title="打开路径" open={pathDialogOpen} width={440} footer={null} onCancel={() => setPathDialogOpen(false)}>
        <Form layout="vertical" onFinish={() => {
          setPathDialogOpen(false)
          setSearchParams(directorySearch(draftPath, limit))
        }}>
          <Form.Item label="路径" htmlFor="admin-file-path">
            <Input id="admin-file-path" placeholder="输入目录或文件路径，例如 Tool/CVWindowsService"
              value={draftPath} onChange={(event) => setDraftPath(event.target.value)} />
          </Form.Item>
          <Flex justify="end"><Button type="primary" htmlType="submit">打开</Button></Flex>
        </Form>
      </Modal>
    </>
  )
}
