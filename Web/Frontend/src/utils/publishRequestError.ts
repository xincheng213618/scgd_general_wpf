import { ApiRequestError } from '../services/request.ts'

export function publishRequestError(error: unknown): string {
  if (!(error instanceof ApiRequestError)) {
    return error instanceof Error ? error.message : '发布失败，请重试。'
  }

  const retryable = typeof error.payload === 'object' && error.payload !== null
    && 'retryable' in error.payload && error.payload.retryable === true
  if (retryable && (error.status === 503 || error.status === 409)) {
    const reason = error.status === 409 ? '同一版本正在发布。' : '发布服务暂时不可用。'
    const retry = error.retryAfter && error.retryAfter > 0
      ? `请在 ${Math.ceil(error.retryAfter)} 秒后重试。`
      : '请稍后重试。'
    return `${reason}表单和文件已保留，${retry}`
  }
  if (error.status === 202) {
    return '发布正在处理。请先核对目标版本的发布状态，再决定是否重试。'
  }
  if (error.status === 0 || error.status >= 500) {
    return '暂时无法确认发布结果。表单和文件已保留，请先核对目标版本，再决定是否重试。'
  }
  if (error.status === 409) {
    return `发布冲突，请核对目标版本、包文件和发布资料后再提交。${error.message}`
  }
  return error.message
}
