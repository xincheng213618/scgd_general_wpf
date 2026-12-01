import { ApiRequestError } from '../services/request'

export function publicResourceError(error: unknown, timedOut: boolean) {
  if (timedOut) return '请求超时。'
  if (error instanceof ApiRequestError && error.status >= 500) return '服务暂时无法响应。'
  return '暂时无法加载数据。'
}
