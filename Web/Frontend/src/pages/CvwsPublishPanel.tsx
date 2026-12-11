import { Alert, App, Button, Card, Checkbox, Input, Space, Table, Tag, Typography } from 'antd'
import type { ColumnsType } from 'antd/es/table'
import { useState } from 'react'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { UploadProgress } from '../components/UploadProgress'
import { usePublishUpload } from '../hooks/usePublishUpload'
import { publishCvwsPackage } from '../services/site'
import type { CvwsContext } from '../types/site'
import { humanSize, shortDate } from '../utils/format'
import type { PublishResource } from './publishPageResources'

const columns: ColumnsType<CvwsContext['packages'][number]> = [
  { title: '文件名', dataIndex: 'fileName' },
  { title: '版本', dataIndex: 'version', width: 140 },
  { title: '大小', dataIndex: 'size', width: 120, render: (value) => humanSize(value) },
  { title: '修改时间', dataIndex: 'modifiedDisplay', width: 180, render: (value, record) => shortDate(record.modified || value) },
  { title: '操作', width: 100, render: (_, record) => <Button href={record.downloadUrl}>下载</Button> },
]

export function CvwsPublishPanel({ resource }: { resource: PublishResource<CvwsContext> }) {
  const { message } = App.useApp()
  const { data: context } = resource
  const [file, setFile] = useState<File | null>(null)
  const [version, setVersion] = useState('')
  const [setLatest, setSetLatest] = useState(true)
  const upload = usePublishUpload(async (body, onProgress) => {
    const result = await publishCvwsPackage(body, onProgress)
    resource.invalidateAfterWrite()
    return result
  })

  const publish = async () => {
    if (upload.active) return
    if (!file) {
      message.error('请选择服务包')
      return
    }
    const data = new FormData()
    data.append('package', file)
    data.append('version', version)
    data.append('set_latest', String(setLatest))
    if (!await upload.submit(data)) return
    message.success('服务包已发布')
    setFile(null)
    setVersion('')
  }

  return (
    <Space direction="vertical" size={16} className="wide-space">
      <Card title="服务包">
        <Space direction="vertical" className="wide-space">
          <input
            key={upload.completed}
            type="file"
            accept=".zip"
            disabled={upload.active}
            onChange={(event) => {
              setFile(event.target.files?.[0] || null)
              upload.clearFeedback()
            }}
          />
          <Input placeholder="版本号，可留空从文件名推断" value={version} disabled={upload.active} onChange={(event) => setVersion(event.target.value)} />
          <Checkbox checked={setLatest} disabled={upload.active} onChange={(event) => setSetLatest(event.target.checked)}>设为最新版本</Checkbox>
          {upload.error && <Alert type="error" showIcon message={upload.error} />}
          <Button type="primary" loading={upload.active} onClick={publish}>发布服务包</Button>
          <UploadProgress active={upload.active} file={file} percent={upload.percent} />
        </Space>
      </Card>
      <Card title="现有服务包" extra={<ResourceRefresh {...resource} label="刷新现有服务包" />}>
        <Space direction="vertical" className="wide-space">
          <ResourceError {...resource} />
          {context && (
            <Space wrap>
              <Tag>当前版本 {context.latest_version || '未设置'}</Tag>
              <Tag>服务包 {context.package_count}</Tag>
              <Typography.Text type="secondary">{context.tool_dir_display}</Typography.Text>
            </Space>
          )}
          {!resource.error || context ? (
            <Table rowKey="fileName" columns={columns} dataSource={context?.packages || []}
              loading={resource.initialLoading} scroll={{ x: 650 }} />
          ) : null}
        </Space>
      </Card>
    </Space>
  )
}
