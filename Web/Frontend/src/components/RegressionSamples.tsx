import {
  Alert, App, AutoComplete, Button, Empty, Flex, Form, Input, List, Modal, Pagination, Popconfirm,
  Radio, Select, Spin, Tag, Typography,
} from 'antd'
import { useCallback, useState } from 'react'
import { Link } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import {
  changeSample, getSampleHistory, getSamples, samplePageSize,
  type SampleFilter, type SampleItem, type SampleState,
} from '../services/regressionSamples'
import { feedbackBeijingTime, feedbackDetailPath } from '../utils/feedback'
import { sampleChecklist, stateLabels } from '../utils/regressionSamples'
import { FeedbackCopy } from './FeedbackCopy'
import { RegressionSampleEditor, type SampleEdit } from './RegressionSampleEditor'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'
import './RegressionSamples.css'

const colors = { pending: 'default', pass: 'green', fail: 'red', blocked: 'gold' }
const eventLabels = { create: '登记', edit: '编辑', result: '记录回归结果', archive: '归档', restore: '恢复' }

function SampleHistory({ sample, onClose }: { sample: SampleItem; onClose: () => void }) {
  const [page, setPage] = useState(1)
  const load = useCallback((signal: AbortSignal) => getSampleHistory(sample.id, page, signal), [page, sample.id])
  const history = useAsyncResource(true, load, { requestKey: String(page) })
  return (
    <Modal open title="样本历史" footer={null} onCancel={onClose} width={620}
      styles={{ body: { maxHeight: '68dvh', overflow: 'auto', overflowWrap: 'anywhere' } }}>
      <ResourceError {...history} />
      <List loading={history.initialLoading} dataSource={history.data?.items} rowKey="revision" renderItem={event => (
        <List.Item>
          <Flex vertical gap={5}>
            <Flex align="center" wrap gap={6}>
              <Typography.Text strong>#{event.revision} · {eventLabels[event.action]}</Typography.Text>
              {event.outcome && <Tag color={colors[event.outcome]}>{event.testedVersion} · {stateLabels[event.outcome]}</Tag>}
            </Flex>
            <Typography.Text type="secondary">{feedbackBeijingTime(event.recordedAt)} · {event.actor}</Typography.Text>
            {event.observed && <span className="regression-text">{event.observed}</span>}
            <span>{event.definition.algorithm} · {event.definition.sampleRef}
              {event.definition.fixedVersion && ' · 修复版 ' + event.definition.fixedVersion}</span>
            <span className="regression-text">预期结果 · {event.definition.expected}</span>
          </Flex>
        </List.Item>
      )} />
      <Pagination size="small" current={page} total={history.data?.total ?? 0} pageSize={samplePageSize}
        showSizeChanger={false} hideOnSinglePage onChange={setPage} />
    </Modal>
  )
}

export function RegressionSamples({ feedbackId, fixedVersion }: { feedbackId?: string; fixedVersion?: string }) {
  const { message } = App.useApp()
  const [form] = Form.useForm<SampleFilter>()
  const [filter, setFilter] = useState<SampleFilter>({})
  const [page, setPage] = useState(1)
  const [edit, setEdit] = useState<SampleEdit>()
  const [history, setHistory] = useState<SampleItem>()
  const [updating, setUpdating] = useState('')
  const [error, setError] = useState('')
  const load = useCallback((signal: AbortSignal) => getSamples(filter, page, feedbackId, signal), [filter, page, feedbackId])
  const resource = useAsyncResource(true, load, { requestKey: JSON.stringify([filter, page, feedbackId]) })
  const data = resource.data
  const active = data?.canManage && !resource.loading && !resource.error
  const submit = (values: SampleFilter) => {
    setFilter({ ...values, algorithm: values.algorithm?.trim(), target: values.target?.trim(), query: values.query?.trim() })
    setPage(1)
    setError('')
  }
  const reload = (mayRemove = false) => {
    if (mayRemove && page > 1 && data?.items.length === 1) setPage(page - 1)
    else resource.reload()
  }
  const archive = async (item: SampleItem) => {
    setUpdating(item.id)
    setError('')
    try {
      await changeSample(item, { archived: !item.archived })
      message.success({ key: 'regression-save', content: item.archived ? '已恢复样本' : '已归档样本' })
      reload(true)
    } catch (e) {
      setError(e instanceof Error ? e.message : '保存失败')
      resource.reload()
    } finally { setUpdating('') }
  }
  const saveComplete = (changed: boolean) => {
    setEdit(undefined)
    const content = edit?.mode === 'result' ? '已记录回归结果' : edit?.mode === 'add' ? '已登记样本' : '已更新样本，需重新验证'
    message.success({ key: 'regression-save', content: changed ? content : '样本内容未变更' })
    if (edit?.mode === 'add') {
      form.resetFields()
      submit({})
    } else if (page > 1) setPage(1)
    else resource.reload()
  }

  return (
    <Flex vertical gap={12} className="regression-samples">
      <Flex justify="space-between" gap={8} align="center" wrap>
        <Typography.Text type="secondary">
          {feedbackId ? '这里的样本只关联本条反馈。' : '从反馈详情的“回归样本”登记。按实测版本查找需要重跑的样本。'}
        </Typography.Text>
        {feedbackId && data?.canManage && <Button type="primary" disabled={!active || !!updating}
          onClick={() => setEdit({ mode: 'add', feedbackId, fixedVersion: fixedVersion ?? '' })}>登记样本</Button>}
      </Flex>
      <Form form={form} onFinish={submit} layout="inline" className="regression-filters" autoComplete="off">
        <Form.Item name="query" className="regression-query">
          <Input placeholder="编号、算法、预期或修复版本" maxLength={200} allowClear aria-label="查找回归样本" />
        </Form.Item>
        <Form.Item name="algorithm">
          <AutoComplete options={data?.algorithms.map(value => ({ value }))} placeholder="指定算法" aria-label="指定算法"
            allowClear filterOption={(value, option) => !!option?.value.toLowerCase().includes(value.toLowerCase())} />
        </Form.Item>
        <Form.Item name="target">
          <Input placeholder="指定实测版本" aria-label="指定实测版本" maxLength={100} allowClear />
        </Form.Item>
        <Form.Item name="outcome">
          <Select placeholder="全部结果" allowClear aria-label="回归结果"
            options={Object.entries(stateLabels).map(([value, label]) => ({ value, label }))} />
        </Form.Item>
        <Form.Item name="archived" initialValue={false} className="regression-scope">
          <Radio.Group optionType="button" options={[{ label: '在用', value: false }, { label: '归档', value: true }]} />
        </Form.Item>
        <Flex gap={6}>
          <Button htmlType="submit" type="primary">查询</Button>
          <Button onClick={() => { form.resetFields(); submit({}) }}>重置</Button>
        </Flex>
      </Form>
      {data?.moreAlgorithms && <Typography.Text type="secondary">仅提供前 100 个算法名称，可手动输入完整名称。</Typography.Text>}
      <Flex justify="space-between" align="center" gap={8} wrap>
        <Typography.Text>
          {filter.archived ? '已归档' : '在用'} · {filter.target ? '实测 ' + filter.target : '最近一次实测'}
          {filter.outcome && ' · ' + stateLabels[filter.outcome]}{data && ' · ' + data.total + ' 条'}
        </Typography.Text>
        <ResourceRefresh {...resource} label="刷新回归样本" disabled={!!updating} />
      </Flex>
      <ResourceError {...resource} />
      {error && <Alert type="error" message={error} showIcon />}
      {resource.initialLoading && <Spin aria-label="正在读取回归样本" />}
      {data && <>
        {!filter.outcome && data.total > 0 && <Flex wrap gap={5}>
          {(Object.keys(stateLabels) as SampleState[]).map(key =>
            <Tag key={key} color={colors[key]}>{stateLabels[key]} {data.counts[key]}</Tag>)}
        </Flex>}
        <List dataSource={data.items} rowKey="id" locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={feedbackId && !filter.archived && !filter.query && !filter.outcome && !filter.algorithm
            ? '本条反馈尚无在用样本' : '没有符合筛选条件的样本'} /> }}
          renderItem={item => (
            <List.Item>
              <Flex vertical gap={6} style={{ width: '100%' }}>
                <Flex justify="space-between" align="center" wrap gap={6}>
                  <Flex wrap gap={8} align="center">
                    <Typography.Text strong>{item.algorithm}</Typography.Text>
                    <FeedbackCopy text={item.sampleRef} label="复制样本编号" />
                    {item.fixedVersion && <Typography.Text type="secondary">修复版 {item.fixedVersion}</Typography.Text>}
                  </Flex>
                  <Tag color={colors[item.outcome]}>{stateLabels[item.outcome]}</Tag>
                </Flex>
                <span className="regression-text">预期 · {item.expected}</span>
                {item.testedAt && <div>
                  <Typography.Text type="secondary">实测 {item.testedVersion} · {feedbackBeijingTime(item.testedAt)} · {item.testedBy}</Typography.Text>
                  {item.observed && <div className="regression-text">{item.observed}</div>}
                </div>}
                <Flex justify="space-between" gap={6} wrap align="center">
                  {!feedbackId && <Link to={feedbackDetailPath('/admin/feedback', item.feedbackId)}
                    target="_blank" rel="noopener noreferrer">原反馈 {item.feedbackId} ↗</Link>}
                  <Flex gap={6} wrap>
                    {data.canManage && !item.archived && <>
                      <Button size="small" type="primary" ghost disabled={!active || !!updating}
                        onClick={() => setEdit({ mode: 'result', item })}>记录回归</Button>
                      <Button size="small" disabled={!active || !!updating} onClick={() => setEdit({ mode: 'edit', item })}>编辑</Button>
                    </>}
                    <Button size="small" onClick={() => setHistory(item)}>历史</Button>
                    {data.canManage && <Popconfirm title={item.archived ? '恢复样本？' : '归档后将保留样本和全部结果，继续？'}
                      onConfirm={() => archive(item)} okText="确认" cancelText="取消">
                      <Button size="small" type="text" loading={updating === item.id} disabled={!active || !!updating}>
                        {item.archived ? '恢复' : '归档'}
                      </Button>
                    </Popconfirm>}
                  </Flex>
                </Flex>
              </Flex>
            </List.Item>
          )} />
        <Flex wrap gap={8} justify="space-between">
          {!!data.items.length && <Flex wrap gap={14}>
            <FeedbackCopy text={data.items.map(i => i.sampleRef).join('\n')} label="复制本页样本编号">本页样本编号</FeedbackCopy>
            <FeedbackCopy text={sampleChecklist(data.items, filter.target)} label="复制本页回归清单">本页回归清单</FeedbackCopy>
          </Flex>}
          <Pagination size="small" current={page} pageSize={samplePageSize} total={data.total} showSizeChanger={false}
            hideOnSinglePage={page === 1} onChange={setPage} />
        </Flex>
      </>}
      {edit && <RegressionSampleEditor edit={edit} target={filter.target} algorithms={data?.algorithms ?? []}
        onClose={() => setEdit(undefined)} onSaved={saveComplete} onConflict={resource.reload} />}
      {history && <SampleHistory sample={history} onClose={() => setHistory(undefined)} />}
    </Flex>
  )
}
