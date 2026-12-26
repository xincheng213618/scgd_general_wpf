import { DownOutlined, UpOutlined } from '@ant-design/icons'
import { Button } from 'antd'
import { useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { FeedbackItem } from '../types/admin'
import { feedbackSearchExcerpt, findPreviewText } from '../utils/feedbackPreview'
import { FeedbackCopy } from './FeedbackCopy'
import './FeedbackMessagePreview.css'

export function FeedbackMessagePreview({ item, query }: { item: FeedbackItem; query: string }) {
  const text = item.message_preview
  const hit = item.matched_field === 'message' && feedbackSearchExcerpt(text, query)
  if (hit) {
    return <span className="feedback-message-hit">{hit.prefix}<mark>{hit.match}</mark>{hit.suffix}</span>
  }
  return (
    <span className="feedback-message-preview">
      {text || (item.attachment_count ? '仅提交诊断附件' : '未填写问题描述')}
    </span>
  )
}

export function FeedbackDescription({ text, query }: { text: string; query: string }) {
  const hits = useMemo(() => findPreviewText(text, query.trim()), [text, query])
  const [position, setPosition] = useState(0)
  const [scrollable, setScrollable] = useState(false)
  const index = position < hits.length ? position : 0
  const hit = hits[index]
  const body = useRef<HTMLDivElement>(null)
  const marker = useRef<HTMLElement>(null)
  useLayoutEffect(() => {
    const container = body.current
    const mark = marker.current
    if (!container) return
    // Keep the drawer header and attachment tabs in place when navigating a long message.
    const observer = new ResizeObserver(() => {
      setScrollable(container.scrollHeight > container.clientHeight + 1)
      if (mark) container.scrollTop = mark.offsetTop - Math.max(0, (container.clientHeight - mark.offsetHeight) / 2)
    })
    observer.observe(container)
    return () => observer.disconnect()
  }, [hit, text])
  return (
    <div>
      {(hits.length > 1 || scrollable) && <div className="feedback-description-controls">
        {hits.length > 1 && <span>
          <span role="status">正文匹配 {index + 1} / {hits.length}</span>
          <Button size="small" aria-label="上一处正文匹配" title="上一处正文匹配" icon={<UpOutlined />}
            onClick={() => setPosition((index + hits.length - 1) % hits.length)} />
          <Button size="small" aria-label="下一处正文匹配" title="下一处正文匹配" icon={<DownOutlined />}
            onClick={() => setPosition((index + 1) % hits.length)} />
        </span>}
        {scrollable && <FeedbackCopy text={text} label="复制完整描述" secondary>
          {`共 ${Array.from(text).length} 字 · 可滚动查看`}
        </FeedbackCopy>}
      </div>}
      <div className="feedback-description" ref={body} role="region" aria-label="问题描述全文" tabIndex={scrollable ? 0 : undefined}>
        {hit ? <>
          {text.slice(0, hit.start)}
          <mark ref={marker}>{text.slice(hit.start, hit.start + hit.length)}</mark>
          {text.slice(hit.start + hit.length)}
        </> : text}
      </div>
    </div>
  )
}
