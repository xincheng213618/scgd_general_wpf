import {
  CheckCircleFilled, CloseOutlined, PaperClipOutlined, PauseOutlined, PlusOutlined, UploadOutlined,
} from '@ant-design/icons'
import { Alert, App, Button, Drawer, Flex, Input, Modal, Popconfirm, Progress, Typography } from 'antd'
import { type ClipboardEvent, useEffect, useRef, useState } from 'react'
import { FeedbackReceiptUnknown, FeedbackUpload, feedbackFileError, type FeedbackUploadProgress } from '../services/feedbackUpload'
import { humanSize } from '../utils/format'
import { FeedbackCopy } from './FeedbackCopy'

const emptyFields = { message: '', machineName: '', appVersion: '' }
const attachmentLimit = 10
// Native maxLength silently clips pasted text and counts UTF-16 units. The API counts code points.
const countCharacters = (value: string) => Array.from(value).length
const messageCount = { max: 4000, strategy: countCharacters, show: true }
const machineCount = { max: 255, strategy: countCharacters }
const versionCount = { max: 4000, strategy: countCharacters }

function fieldError(fields: typeof emptyFields) {
  if (countCharacters(fields.message) > messageCount.max) return '问题描述最多 4000 个字符，较长的日志可作为附件上传。'
  if (countCharacters(fields.machineName) > machineCount.max) return '机器名称最多 255 个字符。'
  if (countCharacters(fields.appVersion) > versionCount.max) return '应用版本最多 4000 个字符。'
}

function Attachments({ add, setError }: { add: (files: File[]) => void; setError: (error: string) => void }) {
  const input = useRef<HTMLInputElement>(null)
  const [dragging, setDragging] = useState(false)
  return (
    <>
      <input ref={input} type="file" hidden multiple onChange={(event) => {
        add(Array.from(event.target.files ?? []))
        event.target.value = ''
      }} />
      <button className={`feedback-compose-drop${dragging ? ' is-dragging' : ''}`} type="button"
        onClick={() => input.current?.click()}
        onDragOver={(event) => { event.preventDefault(); setDragging(true) }}
        onDragLeave={() => setDragging(false)}
        onDrop={(event) => {
          event.preventDefault()
          setDragging(false)
          if (Array.from(event.dataTransfer.items).some((item) => item.webkitGetAsEntry?.()?.isDirectory)) {
            setError('请先将文件夹压缩成 ZIP，本次拖入的文件均未添加。')
          } else add(Array.from(event.dataTransfer.files))
        }}>
        <UploadOutlined aria-hidden /> 选择文件或拖入此处
        <span>也可以按 Ctrl + V 粘贴 PNG、JPEG 截图</span>
      </button>
    </>
  )
}

function UploadStatus({ progress, state }: { progress: FeedbackUploadProgress; state: 'sending' | 'failed' | 'paused' }) {
  const { phase, total, confirmed, hashed, retry } = progress
  const hashing = phase === 'hashing'
  const bytes = hashing ? hashed : confirmed
  const percent = phase === 'done' ? 100 : total ? Math.min(99, Math.floor(bytes * 100 / total)) : 0
  const title = {
    hashing: '正在校验附件',
    uploading: '正在上传',
    completing: '等待反馈编号',
    retrying: `正在重试（第 ${retry} 次）`,
    done: '已提交',
  }[phase]
  return (
    <div className="feedback-compose-progress">
      <Flex wrap justify="space-between" gap={6}>
        <span role="status">{state === 'sending' ? title : state === 'failed' ? '提交中断' : '已暂停'}</span>
        <span>{hashing ? '本地已校验' : '服务器已接收'} {humanSize(bytes)} / {humanSize(total)}</span>
      </Flex>
      <Progress percent={percent} showInfo={false} size="small" />
    </div>
  )
}

export function FeedbackCompose({ username, onSubmitted, onCheckRecent, onView }: {
  username?: string
  onSubmitted: () => void
  onCheckRecent: () => void
  onView: (feedbackId: string) => void
}) {
  const { modal, message } = App.useApp()
  const [open, setOpen] = useState(false)
  const [fields, setFields] = useState(emptyFields)
  const [files, setFiles] = useState<File[]>([])
  const [fileError, setFileError] = useState('')
  const [sending, setSending] = useState(false)
  const [progress, setProgress] = useState<FeedbackUploadProgress | null>(null)
  const [error, setError] = useState<Error | null>(null)
  const [receipt, setReceipt] = useState('')
  const upload = useRef<FeedbackUpload | null>(null)
  const active = useRef<AbortController | null>(null)
  const draft = files.length > 0 || Object.values(fields).some(Boolean)
  const validation = fieldError(fields)
  const ready = !validation && (files.length > 0 || !!fields.message.trim())
  const locked = sending || !!progress
  const paused = !!progress && !sending && !error
  const receiptUnknown = error instanceof FeedbackReceiptUnknown
  const total = files.reduce((sum, file) => sum + file.size, 0)

  useEffect(() => () => {
    active.current?.abort()
    active.current = null
  }, [])
  useEffect(() => {
    if (!draft) return
    const warn = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [draft])

  const resetTransfer = () => {
    upload.current = null
    setError(null)
    setProgress(null)
  }
  const clear = () => {
    resetTransfer()
    setFields(emptyFields)
    setFiles([])
    setFileError('')
  }
  const close = () => {
    if (active.current) return
    setOpen(false)
    setReceipt('')
  }
  const edit = (field: keyof typeof fields, value: string) => {
    resetTransfer()
    setFields({ ...fields, [field]: value })
  }
  const changeFiles = (next: File[]) => {
    resetTransfer()
    setFileError('')
    setFiles(next)
  }
  const addFiles = (incoming: File[]) => {
    if (!open || locked || active.current || !incoming.length) return
    if (incoming.length + files.length > attachmentLimit) {
      setFileError(`最多添加 ${attachmentLimit} 个附件，本次选择的 ${incoming.length} 个文件均未添加。`)
      return
    }
    for (const file of incoming) {
      const reason = feedbackFileError(file)
      if (reason) {
        setFileError(`${file.name} · ${reason}本次选择的文件均未添加。`)
        return
      }
    }
    changeFiles([...files, ...incoming])
    return true
  }
  const paste = (event: ClipboardEvent) => {
    if (!open || locked || active.current || !event.clipboardData) return
    const images = Array.from(event.clipboardData.files).filter((file) => /^image\/(png|jpeg)$/i.test(file.type))
    if (!images.length) return
    // A paste may also contain plain text. Leave native insertion and selection intact.
    if (!event.clipboardData.types.includes('text/plain')) event.preventDefault()
    if (addFiles(images)) message.success(`已添加 ${images.length} 张截图，请在提交前检查附件。`)
  }
  const confirmReset = () => modal.confirm(progress ? {
    title: '放弃上传进度并修改内容？',
    content: '问题描述和附件会保留。再次提交将创建新的上传，请先核对列表，避免重复。',
    okText: '放弃进度', cancelText: '保留进度', onOk: resetTransfer,
  } : {
    title: '清空反馈草稿？', content: '将移除当前填写的内容和已选附件。',
    okText: '清空', cancelText: '保留', onOk: clear,
  })
  const send = async () => {
    if (active.current || !ready) return
    const controller = new AbortController()
    active.current = controller
    setSending(true)
    setError(null)
    try {
      // Keep the manifest and file references fixed across retries, including a lost final receipt.
      upload.current ??= new FeedbackUpload(fields, files)
      const id = await upload.current.send(controller.signal, (next) => {
        if (active.current === controller && !controller.signal.aborted) setProgress(next)
      })
      if (active.current !== controller) return
      clear()
      setOpen(false)
      setReceipt(id)
      onSubmitted()
    } catch (reason) {
      if (active.current === controller && !controller.signal.aborted) {
        setError(reason instanceof Error ? reason : new Error('提交失败，请稍后重试。'))
      }
    } finally {
      if (active.current === controller) {
        active.current = null
        setSending(false)
      }
    }
  }

  return (
    <div style={{ display: 'contents' }} onPaste={paste}>
      <Button type="primary" icon={<PlusOutlined aria-hidden />} aria-haspopup="dialog" onClick={() => setOpen(true)}>
        {draft ? (progress ? '继续上传' : '继续填写') : '提交反馈'}
      </Button>
      <Modal open={!!receipt} width={460} centered onCancel={close} onOk={() => { close(); onView(receipt) }}
        okText="查看反馈详情" cancelText="完成" destroyOnHidden
        title={<Flex align="center" gap={8}><CheckCircleFilled style={{ color: 'var(--cv-success)' }} />反馈已提交</Flex>}>
        <div className="feedback-compose-receipt" role="status">
          <span>反馈编号</span>
          <FeedbackCopy text={receipt} />
        </div>
        <Typography.Text type="secondary">可在“我的反馈”查看处理状态。联系技术支持时请提供此编号。</Typography.Text>
      </Modal>
      <Drawer open={open} width="min(620px, 100vw)" title="提交反馈" onClose={close}
        closable={!sending} maskClosable={!sending} keyboard={!sending} destroyOnHidden
        footer={(
          <Flex vertical gap={8}>
            {progress && files.length > 0 && <UploadStatus progress={progress} state={sending ? 'sending' : error ? 'failed' : 'paused'} />}
            {!files.length && progress?.phase === 'retrying' && sending &&
              <span role="status">正在重新核对反馈回执（第 {progress.retry} 次）</span>}
            {validation && <Alert showIcon type="warning" message={validation} />}
            {error && <Alert showIcon type="error" message={error.message} />}
            <Flex align="center" wrap gap={8}>
              {!sending && draft && (
                <Button type="text" danger={!progress} onClick={confirmReset}>{progress ? '修改内容' : '清空草稿'}</Button>
              )}
              <Flex wrap gap={8} style={{ marginInlineStart: 'auto' }}>
                {!sending && <Button onClick={() => { close(); if (receiptUnknown) onCheckRecent() }}>
                  {receiptUnknown ? '核对列表' : draft ? '收起' : '取消'}
                </Button>}
                {sending && (
                  <Button icon={<PauseOutlined />} onClick={() => active.current?.abort()}>暂停</Button>
                )}
                {receiptUnknown ? (
                  <Popconfirm title="已确认列表中没有这条反馈？" description="再次提交可能产生重复记录。"
                    okText="再次提交" cancelText="返回" onConfirm={() => { resetTransfer(); void send() }}>
                    <Button>重试</Button>
                  </Popconfirm>
                ) : (
                  <Button type="primary" disabled={!ready} loading={sending} onClick={() => void send()}>
                    {sending ? '提交中' : error ? '重试' : paused ? '继续上传' : '提交反馈'}
                  </Button>
                )}
              </Flex>
            </Flex>
          </Flex>
        )}>
        <div className="feedback-compose">
          <div>这条反馈将归入 <strong>{username || '当前账号'}</strong>，可在“我的反馈”跟进。</div>
          <Alert showIcon type={location.protocol === 'http:' ? 'warning' : 'info'}
            message={location.protocol === 'http:'
              ? '当前使用 HTTP 明文传输。请勿提交密码、密钥、客户隐私或其他敏感资料。'
              : '提交前请检查描述和附件，移除密码、密钥与客户隐私。'} />
          <label>
            问题描述
            <Input.TextArea value={fields.message} count={messageCount} rows={5} disabled={locked}
              placeholder="请描述发生时间、操作步骤、实际现象和期望结果。也可以只提交附件。"
              onChange={(event) => edit('message', event.target.value)} />
          </label>
          <div className="feedback-compose-fields">
            <label>机器名称（选填）
              <Input value={fields.machineName} count={machineCount} disabled={locked} autoComplete="off"
                placeholder="Windows 计算机名" onChange={(event) => edit('machineName', event.target.value)} />
            </label>
            <label>应用版本（选填）
              <Input value={fields.appVersion} count={versionCount} disabled={locked} autoComplete="off"
                placeholder="ColorVision 版本号" onChange={(event) => edit('appVersion', event.target.value)} />
            </label>
          </div>
          <div className="feedback-compose-files">
            <Flex justify="space-between" wrap gap={4}>
              <span role="status">附件（{files.length} / {attachmentLimit}）</span>
              <Typography.Text type="secondary">{files.length ? humanSize(total) : '可添加诊断包、日志或截图'}</Typography.Text>
            </Flex>
            {!locked && <Attachments add={addFiles} setError={setFileError} />}
            {!locked && fileError && <Alert showIcon type="warning" message={fileError} closable onClose={() => setFileError('')} />}
            {files.map((file, index) => (
              <div key={index} className="feedback-compose-file">
                <PaperClipOutlined />
                <bdi>{file.name}</bdi>
                <span>{humanSize(file.size)}</span>
                {!locked && <Button type="text" size="small" icon={<CloseOutlined />} aria-label={`移除 ${file.name}`}
                  onClick={() => changeFiles(files.filter((_, i) => i !== index))} />}
              </div>
            ))}
          </div>
          <Typography.Text type="secondary">收起后可在本页继续。刷新或离开页面将丢失草稿和续传进度。</Typography.Text>
        </div>
      </Drawer>
    </div>
  )
}
