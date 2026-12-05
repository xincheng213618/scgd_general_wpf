import { Alert, Button, Skeleton } from 'antd'

export function PublicResourceStatus({ loading, error, onRetry }: {
  loading: boolean
  error: string
  onRetry: () => void
}) {
  if (loading) {
    return <div role="status" aria-label="正在加载数据"><Skeleton paragraph={{ rows: 5 }} /></div>
  }
  if (!error) return null
  return <Alert type="error" showIcon message={error} action={<Button onClick={onRetry}>重试</Button>} />
}
