import { CheckOutlined, CopyOutlined } from '@ant-design/icons'
import { Input, Modal, Tooltip, Typography } from 'antd'
import { type ComponentRef, useEffect, useRef, useState } from 'react'
import { writeClipboard } from '../utils/clipboard'

interface FeedbackCopyProps {
  text: string
  label?: string
  children?: string
  className?: string
  secondary?: boolean
}

export function FeedbackCopy({ text, label = '复制反馈编号', children, className, secondary }: FeedbackCopyProps) {
  const [copied, setCopied] = useState('')
  const [manual, setManual] = useState(false)
  const fallback = useRef<ComponentRef<typeof Input.TextArea>>(null)
  const done = copied === text && !!text
  const hint = done ? '已复制' : label
  useEffect(() => {
    if (!copied) return
    const timer = setTimeout(() => setCopied(''), 3000)
    return () => clearTimeout(timer)
  }, [copied])
  const copy = async () => {
    try {
      await writeClipboard(text)
      setCopied(text)
    } catch {
      setCopied('')
      setManual(true)
    }
  }
  return (
    <>
      <Typography.Text className={className} type={secondary ? 'secondary' : undefined}>
        {children ?? text}
        <Tooltip title={hint}>
          <button type="button" aria-label={hint} className={done ? 'ant-typography-copy ant-typography-copy-success' : 'ant-typography-copy'}
            onClick={(event) => { event.stopPropagation(); void copy() }}>
            {done ? <CheckOutlined /> : <CopyOutlined />}
          </button>
        </Tooltip>
      </Typography.Text>
      {manual && <Modal title="浏览器未能复制，请手动复制" open footer={null} onCancel={() => setManual(false)}
        afterOpenChange={(open) => { if (open) fallback.current?.focus({ cursor: 'all', preventScroll: true }) }}>
        <Input.TextArea ref={fallback} aria-label="待复制内容" readOnly value={text} autoSize={{ minRows: 2, maxRows: 12 }} />
      </Modal>}
    </>
  )
}
