import {
  ArrowLeftOutlined, DownOutlined, EyeOutlined, FileTextOutlined, LeftOutlined,
  RightOutlined, SearchOutlined, UpOutlined,
} from '@ant-design/icons'
import { Alert, Button, Checkbox, Empty, Flex, Input, Modal, Spin } from 'antd'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getFeedbackPreview, type ArchivePreview, type ImagePreview, type PreviewTarget, type TextPreview } from '../services/feedbackPreview'
import {
  feedbackImageLimit, feedbackImageType, filterArchiveEntries, findPreviewText, previewLevelHits, supportsFeedbackPreview,
} from '../utils/feedbackPreview'
import { humanSize } from '../utils/format'
import './FeedbackPreview.css'

type Attachment = Omit<PreviewTarget, 'entry'>

export function FeedbackPreview({ feedbackId, filename, sizeBytes }: Attachment) {
  if (!supportsFeedbackPreview(filename)) return null
  return <PreviewButton key={JSON.stringify([feedbackId, filename, sizeBytes])}
    feedbackId={feedbackId} filename={filename} sizeBytes={sizeBytes} />
}

function PreviewButton({ feedbackId, filename, sizeBytes }: Attachment) {
  const [open, setOpen] = useState(false)
  const image = feedbackImageType(filename)
  if (image && sizeBytes && sizeBytes > feedbackImageLimit) {
    return <span className="feedback-preview-meta" title="原图超过 12 MiB，请下载后查看">原图过大</span>
  }
  return (
    <>
      <Button type="link" icon={<EyeOutlined aria-hidden />} aria-haspopup="dialog"
        title={image ? '读取完整附件并记录下载' : undefined} onClick={() => setOpen(true)}>
        {image ? '查看原图' : '预览'}
      </Button>
      <Modal
        open={open} centered width={1040} destroyOnHidden footer={null} onCancel={() => setOpen(false)}
        className="feedback-preview"
        title={<div className="feedback-preview-heading">
          {image ? '查看原图' : '诊断预览'}
          <span title={filename}>{filename}</span>
        </div>}
      >
        {open && <PreviewContent feedbackId={feedbackId} filename={filename} sizeBytes={sizeBytes} />}
      </Modal>
    </>
  )
}

function PreviewContent({ feedbackId, filename, entry, sizeBytes }: PreviewTarget) {
  const load = useCallback((signal: AbortSignal) => (
    getFeedbackPreview({ feedbackId, filename, entry, sizeBytes }, signal)
  ), [feedbackId, filename, entry, sizeBytes])
  const { loading, error, data, reload } = useAsyncResource(true, load)
  if (loading) return <div role="status" className="feedback-preview-loading"><Spin /> 正在读取预览…</div>
  if (!data) return (
    <Alert showIcon type="warning" message={error || '暂时无法预览'}
      description="关闭预览后可从附件列表下载原文件。"
      action={<Button size="small" onClick={reload}>重试</Button>} />
  )
  if (data.kind === 'image') return <ImageViewer preview={data} />
  return data.kind === 'archive'
    ? <ArchiveBrowser feedbackId={feedbackId} archive={data} />
    : <LogViewer preview={data} />
}

function ImageViewer({ preview }: { preview: ImagePreview }) {
  const canvas = useRef<HTMLCanvasElement>(null)
  const [original, setOriginal] = useState(false)
  const [size, setSize] = useState<{ width: number; height: number } | 'error' | null>(null)
  useEffect(() => {
    const target = canvas.current!
    let active = true
    // Render pixels only. No attachment URL, HTML or user-controlled markup enters the document.
    const draw = async () => {
      const bitmap = await createImageBitmap(preview.blob)
      try {
        if (!active) return
        const { width, height } = bitmap
        // EXIF orientation may swap the axes.
        if (!(width === preview.width && height === preview.height || width === preview.height && height === preview.width)) {
          throw new Error('图片尺寸不符')
        }
        target.width = width
        target.height = height
        const context = target.getContext('2d')
        if (!context) throw new Error('无法显示图片')
        context.drawImage(bitmap, 0, 0)
        setSize({ width, height })
      } finally {
        bitmap.close()
      }
    }
    void draw().catch(() => { if (active) setSize('error') })
    return () => {
      active = false
      target.width = target.height = 0
    }
  }, [preview])
  if (size === 'error') return (
    <Alert type="warning" showIcon message="浏览器无法显示这张图片，请关闭预览后下载原文件。" />
  )
  return (
    <>
      {size ? (
        <Flex align="center" justify="space-between" gap={8} wrap>
          <span className="feedback-preview-meta">{size.width} × {size.height} · {humanSize(preview.blob.size)}</span>
          <Button size="small" onClick={() => setOriginal(!original)}>{original ? '适应窗口' : '原始尺寸'}</Button>
        </Flex>
      ) : <div className="feedback-preview-loading" role="status"><Spin /> 正在处理图片…</div>}
      <div hidden={!size} className="feedback-image-viewer" tabIndex={0}>
        <canvas ref={canvas} role="img" aria-label={preview.filename} className={original ? 'is-original' : undefined} />
      </div>
    </>
  )
}

function ArchiveBrowser({ feedbackId, archive }: { feedbackId: string; archive: ArchivePreview }) {
  const [query, setQuery] = useState('')
  const [onlyPreviewable, setOnlyPreviewable] = useState(false)
  const [selected, setSelected] = useState<number | null>(null)
  const filtered = useMemo(() => filterArchiveEntries(archive.entries, query, onlyPreviewable),
    [archive.entries, query, onlyPreviewable])
  const available = filtered.filter((item) => item.previewable)
  const active = selected === null ? undefined : available[selected]
  const listButton = useRef<HTMLButtonElement>(null)
  const backButton = useRef<HTMLButtonElement>(null)
  useLayoutEffect(() => {
    if (active) backButton.current?.focus()
    else listButton.current?.focus()
  }, [active])
  return (
    <>
      <section className="feedback-archive" hidden={!!active}>
        <Flex gap={12} align="center" wrap>
          <Input allowClear prefix={<SearchOutlined />} value={query} maxLength={200}
            placeholder="查找文件名或目录" aria-label="查找文件名或目录"
            onChange={(event) => setQuery(event.target.value)} />
          <Checkbox checked={onlyPreviewable} onChange={(event) => setOnlyPreviewable(event.target.checked)}>
            仅可预览
          </Checkbox>
        </Flex>
        <div className="feedback-preview-meta" role="status">
          <span>共 {archive.total} 个文件</span>
          <span>当前显示 {filtered.length} 个，{available.length} 个可预览</span>
          {archive.truncated && <strong>清单仅含部分文件，查找范围限于清单</strong>}
        </div>
        <ul className="feedback-archive-list" aria-label="压缩包文件">
          {filtered.map((item) => (
            <li key={item.name}>
              <button type="button" disabled={!item.previewable} onClick={(event) => {
                listButton.current = event.currentTarget
                setSelected(available.indexOf(item))
              }}>
                <FileTextOutlined />
                <bdi>{item.name}</bdi>
                <span>{humanSize(item.size_bytes)}</span>
                {item.previewable ? <strong>预览 <RightOutlined /></strong> : <span>{item.reason || '仅下载原包'}</span>}
              </button>
            </li>
          ))}
          {!filtered.length && <li><Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
            description={archive.total ? '清单里没有匹配的文件' : '压缩包内没有文件'} /></li>}
        </ul>
      </section>
      {active && selected !== null && (
        <>
          <div className="feedback-entry-nav">
            <Button ref={backButton} size="small" icon={<ArrowLeftOutlined />} onClick={() => setSelected(null)}>
              文件列表
            </Button>
            <bdi title={active.name}>{active.name}</bdi>
            <Flex gap={6} align="center">
              <Button size="small" aria-label="上一个可预览文件" icon={<LeftOutlined />}
                disabled={selected === 0} onClick={() => setSelected(selected - 1)} />
              <span aria-live="polite">{selected + 1} / {available.length}</span>
              <Button size="small" aria-label="下一个可预览文件" icon={<RightOutlined />}
                disabled={selected === available.length - 1} onClick={() => setSelected(selected + 1)} />
            </Flex>
          </div>
          <PreviewContent key={active.name} feedbackId={feedbackId} filename={archive.filename} entry={active.name} />
        </>
      )}
    </>
  )
}

function LogViewer({ preview }: { preview: TextPreview }) {
  const [query, setQuery] = useState('')
  const [level, setLevel] = useState<'error' | 'warning' | null>(null)
  const [index, setIndex] = useState(0)
  const log = useRef<HTMLPreElement>(null)
  const marker = useRef<HTMLElement>(null)
  const text = useMemo(() => preview.text.replace(/\r\n?/g, '\n'), [preview.text])
  const levels = useMemo(() => previewLevelHits(text), [text])
  const hits = useMemo(() => level ? levels[level] : findPreviewText(text, query), [level, levels, text, query])
  const current = hits[index]
  const move = (delta: number) => {
    if (hits.length) setIndex((index + delta + hits.length) % hits.length)
  }
  useLayoutEffect(() => {
    const container = log.current
    if (!container) return
    const match = marker.current
    if (match) container.scrollTop = match.offsetTop - (container.clientHeight - match.offsetHeight) / 2
    else if (preview.range === 'tail') container.scrollTop = container.scrollHeight
  }, [current, preview.range])
  return (
    <section className="feedback-log">
      <div className="feedback-preview-meta">
        <span>{humanSize(preview.size_bytes)} · {preview.encoding}</span>
        {preview.truncated && <strong>{preview.range === 'tail' ? '仅预览末段' : '仅预览开头'}，查找范围限于当前片段</strong>}
        {preview.redacted_lines > 0 && <strong>已隐藏 {preview.redacted_lines} 行可能含敏感信息的内容</strong>}
      </div>
      <div className="feedback-log-search">
        <Input allowClear value={query} maxLength={200} aria-label="查找预览文本" placeholder="查找预览文本"
          prefix={<SearchOutlined />} onChange={(event) => {
            setQuery(event.target.value)
            setLevel(null)
            setIndex(0)
          }} onPressEnter={(event) => {
            if (!event.nativeEvent.isComposing) move(event.shiftKey ? -1 : 1)
          }} />
        <Flex align="center" gap={6}>
          <span role="status">{(query || level) && (current ? `${index + 1} / ${hits.length}` : '无匹配')}</span>
          <Button size="small" aria-label="上一处匹配" title="上一处匹配 (Shift + Enter)" icon={<UpOutlined />}
            disabled={hits.length < 2} onClick={() => move(-1)} />
          <Button size="small" aria-label="下一处匹配" title="下一处匹配 (Enter)" icon={<DownOutlined />}
            disabled={hits.length < 2} onClick={() => move(1)} />
        </Flex>
        <Flex gap={6}>
          {(['error', 'warning'] as const).map((kind) => (
            <Button key={kind} size="small" aria-pressed={level === kind} disabled={!levels[kind].length}
              className={`feedback-log-${kind}`} title="按预览中的级别和关键词定位" onClick={() => {
                setLevel(level === kind ? null : kind)
                setQuery('')
                setIndex(0)
              }}>
              {kind === 'error' ? '错误行' : '告警行'} {levels[kind].length}
            </Button>
          ))}
        </Flex>
      </div>
      {text ? (
        <pre className="feedback-log-text" ref={log} tabIndex={0} aria-label="预览文本">{current ? (
          <>{text.slice(0, current.start)}<mark ref={marker}>{text.slice(current.start, current.start + current.length)}</mark>{text.slice(current.start + current.length)}</>
        ) : text}</pre>
      ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="当前预览没有文本" />}
    </section>
  )
}
