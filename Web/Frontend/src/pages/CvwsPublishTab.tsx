import { Alert, Button, Space, Spin } from 'antd'
import { useEffect, useState } from 'react'
import type { CvwsContext } from '../types/site'
import { handleChunkFailureLocally } from '../utils/chunkRecovery'
import type { PublishResource } from './publishPageResources'

type CvwsModule = typeof import('./CvwsPublishPanel')

type PanelState = { status: 'loading' }
  | { status: 'ready'; Panel: CvwsModule['CvwsPublishPanel'] }
  | { status: 'failed'; retryUrl: URL | null }

function cvwsAssetUrl(address?: string): URL | null {
  if (!address || !URL.canParse(address)) return null
  const url = new URL(address)
  if (url.origin !== window.location.origin || url.username || url.password) return null
  const isPanel = /^\/assets\/CvwsPublishPanel-[\w-]+\.js$/.test(url.pathname)
    || url.pathname === '/src/pages/CvwsPublishPanel.tsx'
  return isPanel ? url : null
}

function cvwsChunkUrl(error: unknown): URL | null {
  const address = error instanceof Error ? error.message.match(/https?:\/\/[^\s'"()]+/)?.[0] : undefined
  return cvwsAssetUrl(address) ?? performance.getEntriesByType('resource')
    .map((resource) => cvwsAssetUrl(resource.name)).findLast(Boolean) ?? null
}

async function loadPanel(retryUrl?: string): Promise<CvwsModule> {
  try {
    if (retryUrl) return await import(/* @vite-ignore */ retryUrl) as CvwsModule
    return await import('./CvwsPublishPanel')
  } catch (error) {
    handleChunkFailureLocally(error)
    throw error
  }
}

export function CvwsPublishTab({ resource }: { resource: PublishResource<CvwsContext> }) {
  const [state, setState] = useState<PanelState>({ status: 'loading' })
  const [retryUrl, setRetryUrl] = useState<string>()

  useEffect(() => {
    let active = true
    queueMicrotask(() => {
      if (!active) return
      void loadPanel(retryUrl).then(({ CvwsPublishPanel }) => {
        if (active) setState({ status: 'ready', Panel: CvwsPublishPanel })
      }, (error: unknown) => {
        if (active) setState({ status: 'failed', retryUrl: cvwsChunkUrl(error) })
      })
    })
    return () => { active = false }
  }, [retryUrl])

  if (state.status === 'ready') return <state.Panel resource={resource} />
  if (state.status === 'loading') return <div className="route-loading"><Spin aria-label="正在加载发布功能" /></div>

  const retry = () => {
    if (!state.retryUrl) return
    // Native ES modules remember failed URLs for this document.
    const url = new URL(state.retryUrl.pathname, state.retryUrl.origin)
    url.searchParams.set('retry', String(performance.now()))
    setState({ status: 'loading' })
    setRetryUrl(url.href)
  }

  return <Alert showIcon type="error" message="服务包面板加载失败" action={(
    <Space wrap>
      {state.retryUrl && <Button size="small" onClick={retry}>重试</Button>}
      {(!state.retryUrl || retryUrl) && (
        <Button size="small" onClick={() => window.location.reload()}>重新载入页面</Button>
      )}
    </Space>
  )} />
}
