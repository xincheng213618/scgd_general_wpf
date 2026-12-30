import { Alert, App, AutoComplete, Button, Flex, Form, Input, Modal, Radio, Typography } from 'antd'
import { useCallback, useRef, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import {
  addSample, changeSample, getSampleHistory, recordResult,
  type RegressionResult, type SampleDefinition, type SampleHeader,
} from '../services/regressionSamples'
import { ApiRequestError } from '../services/request'
import { stateLabels } from '../utils/regressionSamples'
import { ResourceError } from './ResourceRefresh'

export type SampleEdit =
  | { mode: 'add'; feedbackId: string; fixedVersion: string }
  | { mode: 'edit' | 'result'; item: SampleHeader }

const titles = { add: '登记回归样本', edit: '编辑样本', result: '记录回归结果' }
const required = [{ required: true, whitespace: true, message: '请填写此项' }]

export function RegressionSampleEditor({ edit: initial, onClose, onSaved, algorithms, target, onConflict }: {
  edit: SampleEdit
  onClose: () => void
  onSaved: (changed: boolean) => void
  algorithms: string[]
  target?: string
  onConflict: () => void
}) {
  const { modal } = App.useApp()
  const [edit, setEdit] = useState(initial)
  const [form] = Form.useForm()
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const [conflict, setConflict] = useState(false)
  const id = edit.mode === 'add' ? '' : edit.item.id
  const loadLatest = useCallback((signal: AbortSignal) => getSampleHistory(id, 1, signal), [id])
  const latest = useAsyncResource(conflict, loadLatest, { requestKey: id })
  const current = latest.data?.sample
  const changed = edit.mode !== 'add' && current && current.revision !== edit.item.revision
  const lock = useRef(false)
  const outcome = Form.useWatch('outcome', form)
  const cancel = () => {
    if (lock.current) return
    if (!form.isFieldsTouched()) return onClose()
    modal.confirm({ title: '放弃未保存的样本记录？', okText: '放弃修改', cancelText: '继续编辑', onOk: onClose })
  }
  const save = async (write: () => Promise<{ changed: boolean }>) => {
    if (lock.current || (conflict && (!current || changed))) return
    lock.current = true
    setSaving(true)
    setError('')
    try {
      const result = await write()
      onSaved(result.changed)
    } catch (error) {
      setError(error instanceof Error ? error.message : '保存失败，请重试')
      if (error instanceof ApiRequestError && error.status === 409) {
        onConflict()
        if (edit.mode !== 'add') {
          if (conflict) latest.reload()
          else setConflict(true)
        }
      }
    } finally {
      lock.current = false
      setSaving(false)
    }
  }

  const common = { form, layout: 'vertical', requiredMark: 'optional', disabled: saving, autoComplete: 'off' } as const

  return (
    <Modal open title={titles[edit.mode]} okText="保存" onOk={() => form.submit()} confirmLoading={saving}
      okButtonProps={{ disabled: conflict && (!current || changed || latest.loading || !!latest.error) }}
      maskClosable={false} onCancel={cancel} cancelButtonProps={{ disabled: saving }} closable={!saving} keyboard={!saving}
      styles={{ body: { maxHeight: '70dvh', overflow: 'auto', overflowWrap: 'anywhere' } }}>
      {edit.mode === 'result' ? (
          <Form<RegressionResult> {...common} initialValues={{ testedVersion: target || '' }}
            onFinish={values => save(() => recordResult(edit.item, values))}>
            <Typography.Paragraph strong>{edit.item.algorithm} · {edit.item.sampleRef}</Typography.Paragraph>
            <Typography.Paragraph style={{ whiteSpace: 'pre-wrap' }}>预期结果 · {edit.item.expected}</Typography.Paragraph>
            <Form.Item name="testedVersion" label="实测版本" rules={required}>
              <Input maxLength={100} placeholder="填写实际运行的算法、插件或主程序版本" />
            </Form.Item>
            <Form.Item name="outcome" label="回归结果" rules={[{ required: true, message: '请选择实测结论' }]}>
              <Radio.Group options={[{ value: 'pass', label: '通过' }, { value: 'fail', label: '未通过' },
                { value: 'blocked', label: '受阻' }]} />
            </Form.Item>
            <Form.Item name="observed" label="实测记录" rules={outcome === 'pass' ? [] : required}>
              <Input.TextArea autoSize={{ minRows: 3, maxRows: 8 }} maxLength={1200} showCount placeholder="记录实际结果或受阻原因" />
            </Form.Item>
          </Form>
      ) : (
          <Form<SampleDefinition> {...common} initialValues={edit.mode === 'add' ? { fixedVersion: edit.fixedVersion } : edit.item}
            onFinish={values => save(() => edit.mode === 'add' ? addSample(edit.feedbackId, values) : changeSample(edit.item, values))}>
            <Typography.Paragraph type="secondary">
              {edit.mode === 'add' ? '仅登记已获授权的样本编号，原图保留在现有样本库。' : '修改内容后需重新验证，已有回归结果保留在历史中。'}
            </Typography.Paragraph>
            <Form.Item name="algorithm" label="适用算法" rules={[...required, { max: 80, message: '最多 80 个字符' }]}>
              <AutoComplete options={algorithms.map(value => ({ value }))} placeholder="选择或输入算法名称"
                filterOption={(value, option) => !!option?.value.toLowerCase().includes(value.toLowerCase())} />
            </Form.Item>
            <Form.Item name="sampleRef" label="样本编号" rules={required}>
              <Input maxLength={160} placeholder="能在样本库中找到原图的编号" />
            </Form.Item>
            <Form.Item name="expected" label="预期结果" rules={required}>
              <Input.TextArea autoSize={{ minRows: 3, maxRows: 8 }} maxLength={1200} showCount placeholder="写明复测条件和判定标准" />
            </Form.Item>
            <Form.Item name="fixedVersion" label="修复版本"><Input maxLength={100} /></Form.Item>
          </Form>
      )}
      {error && <Alert type="error" showIcon message={error} />}
      {conflict && <ResourceError {...latest} />}
      {changed && current && (
        <Alert type="warning" message={current.archived ? '样本已归档，无法提交。请先保留草稿内容。' : '核对最新记录后，可以保留草稿继续填写。'}
          description={<Flex vertical gap={4}>
            <span>#{current.revision} · {current.algorithm} · {current.sampleRef} · {current.fixedVersion || '未标修复版本'}</span>
            <span style={{ whiteSpace: 'pre-wrap' }}>预期 · {current.expected}</span>
            {latest.data?.items[0]?.outcome && <span>
              最新实测 · {latest.data.items[0].testedVersion} · {stateLabels[latest.data.items[0].outcome]}
              {latest.data.items[0].observed && ' · ' + latest.data.items[0].observed}
            </span>}
            {!current.archived && <Button size="small" disabled={latest.loading || !!latest.error} onClick={() => {
              setEdit({ mode: edit.mode, item: current })
              setError('')
              setConflict(false)
              if (edit.mode === 'result' && current.definitionRevision !== edit.item.definitionRevision) {
                form.setFieldValue('outcome', undefined)
              }
            }}>已核对，继续编辑草稿</Button>}
          </Flex>} />
      )}
    </Modal>
  )
}
