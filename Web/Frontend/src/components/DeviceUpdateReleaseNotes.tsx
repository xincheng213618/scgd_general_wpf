import { Button, Flex, Typography } from 'antd'
import { useCallback, useMemo } from 'react'
import { Link } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { ApiRequestError } from '../services/request'
import { getChangelog, getPluginDetail } from '../services/site'
import { readReleaseHeading, selectReleaseSections } from '../utils/deviceUpdateReleaseNotes'
import type { ReleaseSection } from '../utils/deviceUpdateReleaseNotes'
import { sanitizeHtml } from '../utils/sanitizeHtml'

function readReleaseSections(html: string) {
  const documentFragment = document.createElement('template')
  documentFragment.innerHTML = sanitizeHtml(html)
  documentFragment.content.querySelectorAll('[id]').forEach((element) => element.removeAttribute('id'))
  const sections: ReleaseSection[] = []
  for (const heading of documentFragment.content.querySelectorAll('h2, h3')) {
    const version = readReleaseHeading(heading.textContent ?? '')
    if (!version) continue
    let body = ''
    for (let child = heading.nextElementSibling; child; child = child.nextElementSibling) {
      if (child.matches('h1, h2') || (child.matches('h3') && readReleaseHeading(child.textContent ?? ''))) break
      body += child.outerHTML
    }
    if (body) sections.push({ version, html: body })
  }
  return sections
}

export function DeviceUpdateReleaseNotes({ fromVersion, toVersion, pluginId }: {
  fromVersion: string | null
  toVersion: string
  pluginId?: string
}) {
  const load = useCallback(async (signal: AbortSignal) => {
    if (!pluginId) {
      const payload = await getChangelog({}, signal)
      return readReleaseSections(payload.app_info.changelog_html ?? '')
    }
    try {
      const payload = await getPluginDetail(pluginId, { archivePageSize: 5 }, signal)
      return readReleaseSections(payload.changelogHtml ?? '')
    } catch (error) {
      if (error instanceof ApiRequestError && error.status === 404) return null
      throw error
    }
  }, [pluginId])
  const { data, initialLoading, error, reload } = useAsyncResource(true, load, { requestKey: pluginId ? `plugin:${pluginId}` : 'app' })
  const { sections, hasTarget } = useMemo(
    () => selectReleaseSections(data ?? [], fromVersion, toVersion),
    [data, fromVersion, toVersion],
  )

  if (initialLoading) return <Typography.Text type="secondary" role="status">正在读取更新说明…</Typography.Text>
  if (error) {
    return <Flex align="center" gap={8} wrap>
      <Typography.Text type="secondary">更新说明暂时无法读取</Typography.Text>
      <Button size="small" type="link" onClick={reload}>重试</Button>
    </Flex>
  }
  return (
    <Flex vertical gap={8}>
      {!fromVersion && hasTarget && <Typography.Text type="secondary">原版本未知，仅显示目标版本的说明</Typography.Text>}
      {sections.map((section) => (
        <div key={section.version}>
          {(sections.length > 1 || !hasTarget) && <Typography.Text strong>{section.version}</Typography.Text>}
          <div className="markdown-body" dangerouslySetInnerHTML={{ __html: section.html }} />
        </div>
      ))}
      {!hasTarget && (
        <Flex align="center" gap={8} wrap>
          <Typography.Text type="secondary">发布日志中没有 {toVersion} 的说明</Typography.Text>
          {data && <Link to={pluginId ? `/plugins/${encodeURIComponent(pluginId)}` : '/changelog'}>查看发布日志</Link>}
        </Flex>
      )}
    </Flex>
  )
}
