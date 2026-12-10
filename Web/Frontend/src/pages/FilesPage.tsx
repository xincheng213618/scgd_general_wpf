import { FolderOpenOutlined } from '@ant-design/icons'
import { App, Button, Card, Flex, Form, Input, Modal, Table, Tag, Typography } from 'antd'
import type { ColumnsType } from 'antd/es/table'
import { useCallback, useEffect, useState } from 'react'
import { getBrowse } from '../services/site'
import type { BrowseDirectoryPayload, StorageItem } from '../types/site'
import { browsePath, downloadPath, humanSize, shortDate } from '../utils/format'

export function FilesPage() {
  const { message } = App.useApp()
  const [subpath, setSubpath] = useState('')
  const [draftPath, setDraftPath] = useState('')
  const [data, setData] = useState<BrowseDirectoryPayload | null>(null)
  const [loading, setLoading] = useState(true)
  const [pathDialogOpen, setPathDialogOpen] = useState(false)

  const load = useCallback(async (path: string) => {
    setLoading(true)
    try {
      const payload = await getBrowse(path)
      if (payload.is_file) {
        window.location.assign(payload.download_url)
        return
      }
      setData(payload)
      setSubpath(path)
      setDraftPath(path)
    } catch (error) {
      message.error(error instanceof Error ? error.message : '目录加载失败')
    } finally {
      setLoading(false)
    }
  }, [message])

  useEffect(() => {
    let mounted = true
    getBrowse('')
      .then((payload) => {
        if (!mounted) return
        if (payload.is_file) return
        setData(payload)
        setSubpath('')
        setDraftPath('')
      })
      .catch((error) => {
        if (mounted) message.error(error instanceof Error ? error.message : '目录加载失败')
      })
      .finally(() => {
        if (mounted) setLoading(false)
      })
    return () => {
      mounted = false
    }
  }, [message])

  const columns: ColumnsType<StorageItem> = [
    {
      title: '名称',
      dataIndex: 'name',
      render: (value, record) =>
        record.is_dir ? (
          <Button type="link" onClick={() => load(record.relative_path)}>
            {value}
          </Button>
        ) : (
          <Typography.Text strong>{value}</Typography.Text>
        ),
    },
    { title: '类型', dataIndex: 'is_dir', width: 100, render: (value) => <Tag>{value ? '目录' : '文件'}</Tag> },
    { title: '大小', dataIndex: 'size', width: 120, render: (value) => humanSize(value) },
    { title: '修改时间', dataIndex: 'modified', width: 180, render: (value, record) => shortDate(record.modified_iso || value) },
    {
      title: '操作',
      width: 140,
      render: (_, record) => (
        <Button href={record.is_dir ? browsePath(record.relative_path) : downloadPath(record.relative_path)}>
          {record.is_dir ? '前台打开' : '下载'}
        </Button>
      ),
    },
  ]

  return (
    <>
      <Card title={`${data?.items.length || 0} 个项目`} extra={(
        <Button icon={<FolderOpenOutlined />} aria-haspopup="dialog" onClick={() => setPathDialogOpen(true)}>打开路径</Button>
      )}>
        <Flex vertical gap={12}>
          <Flex gap={8} wrap align="center">
            <Tag icon={<FolderOpenOutlined />} color="blue" style={{ maxWidth: '100%', whiteSpace: 'normal', overflowWrap: 'anywhere' }}>
              {subpath || '根目录'}
            </Tag>
            <Button size="small" onClick={() => load('')}>根目录</Button>
            {data?.parent_subpath !== undefined && subpath && <Button size="small" onClick={() => load(data.parent_subpath)}>上级</Button>}
            <Tag>目录 {data?.summary.directory_count || 0}</Tag>
            <Tag>文件 {data?.summary.file_count || 0}</Tag>
            <Tag>大小 {humanSize(data?.summary.total_size)}</Tag>
          </Flex>
          <Table rowKey="relative_path" loading={loading} columns={columns} dataSource={data?.items || []} scroll={{ x: 680 }} />
        </Flex>
      </Card>
      <Modal title="打开路径" open={pathDialogOpen} width={440} footer={null} onCancel={() => setPathDialogOpen(false)}>
        <Form layout="vertical" onFinish={() => {
          setPathDialogOpen(false)
          void load(draftPath)
        }}>
          <Form.Item label="路径" htmlFor="admin-file-path">
            <Input
              id="admin-file-path"
              placeholder="输入目录，例如 Plugins 或 Tool/CVWindowsService"
              value={draftPath}
              onChange={(event) => setDraftPath(event.target.value)}
            />
          </Form.Item>
          <Flex justify="end"><Button type="primary" htmlType="submit">打开</Button></Flex>
        </Form>
      </Modal>
    </>
  )
}
