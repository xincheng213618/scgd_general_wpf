import { ReloadOutlined } from '@ant-design/icons'
import { Alert, Button, Flex, Typography } from 'antd'

interface ResourceRefreshState {
  loading: boolean
  updatedAt: number | null
  reload: () => void
}

const refreshTime = new Intl.DateTimeFormat('zh-CN', {
  hour: '2-digit',
  minute: '2-digit',
  second: '2-digit',
  hourCycle: 'h23',
})

export function ResourceRefresh({ loading, updatedAt, reload, label, disabled }: ResourceRefreshState & { label?: string; disabled?: boolean }) {
  const received = updatedAt !== null
  return (
    <Flex align="center" gap={8} wrap>
      <Typography.Text type="secondary" role="status">
        {received ? (
          <>最近成功 <time dateTime={new Date(updatedAt).toISOString()}>{refreshTime.format(updatedAt)}</time></>
        ) : loading ? '正在读取' : null}
      </Typography.Text>
      <Button size="small" icon={<ReloadOutlined />} disabled={disabled} loading={loading} onClick={reload} aria-label={label}>
        {loading && received ? '刷新中' : '刷新'}
      </Button>
    </Flex>
  )
}

export function ResourceError({ error, hasResult, loading, reload }: {
  error: string
  hasResult: boolean
  loading: boolean
  reload: () => void
}) {
  if (!error) return null
  return (
    <Alert
      showIcon
      type={hasResult ? 'warning' : 'error'}
      message={hasResult ? '刷新失败，正在显示上一次成功结果' : '数据读取失败'}
      description={error}
      action={<Button size="small" loading={loading} onClick={reload}>重试</Button>}
    />
  )
}
