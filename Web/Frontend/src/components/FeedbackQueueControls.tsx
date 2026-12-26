import { BarChartOutlined, CalendarOutlined, DesktopOutlined, FilterOutlined, TagOutlined } from '@ant-design/icons'
import { Button, Checkbox, Flex, Form, Input, Modal, Select, Tag } from 'antd'
import { useId, useState } from 'react'
import type { FeedbackBreakdown, FeedbackFocus, FeedbackInboxFilter, FeedbackInboxResponse, FeedbackSort } from '../types/admin'
import { feedbackFocusLabels, feedbackQueueLabels, statusForFeedbackFocus, type FeedbackFilters } from '../utils/feedback'

type FilterChange = (filters: FeedbackFilters) => void

function AdvancedFilters({ open, filters, queue, showNames, onClose, onChange }: {
  open: boolean
  filters: FeedbackFilters
  queue: boolean
  showNames: boolean
  onClose: () => void
  onChange: FilterChange
}) {
  return (
    <Modal title="筛选反馈" open={open} width={480} onCancel={onClose} footer={null} destroyOnHidden>
      <Form<FeedbackFilters> layout="vertical" initialValues={filters} onFinish={(values) => {
        onChange({ ...filters, ...values })
        onClose()
      }}>
        <div className="feedback-filter-pair">
          <Form.Item label={showNames ? '机器名或设备显示名' : '机器名'} name="machine">
            <Input allowClear maxLength={queue ? 255 : 200} placeholder={showNames ? '输入机器名或工位简称' : '输入机器名'} />
          </Form.Item>
          {queue && <Form.Item name="exactMachine" valuePropName="checked"><Checkbox>精确机器名</Checkbox></Form.Item>}
        </div>
        <div className="feedback-filter-pair">
          <Form.Item label="上报版本" name="appVersion">
            <Input allowClear maxLength={200} placeholder="例如 1.4.18" />
          </Form.Item>
          {queue && <Form.Item name="exactVersion" valuePropName="checked"><Checkbox>精确版本号</Checkbox></Form.Item>}
        </div>
        <div className="feedback-filter-dates">
          <Form.Item label="接收起日（北京时间）" name="start">
            <Input type="date" />
          </Form.Item>
          <Form.Item label="接收止日（北京时间）" name="end" dependencies={['start']}
            rules={[({ getFieldValue }) => ({
              validator: (_, end) => end && getFieldValue('start') > end
                ? Promise.reject(new Error('结束日期不能早于开始日期')) : Promise.resolve(),
            })]}>
            <Input type="date" />
          </Form.Item>
        </div>
        <Flex gap={8} justify="end">
          <Button onClick={onClose}>取消</Button>
          <Button type="primary" htmlType="submit">应用筛选</Button>
        </Flex>
      </Form>
    </Modal>
  )
}

function Ranking({ title, total, items, onFilter }: {
  title: string
  total: number
  items: FeedbackBreakdown['machines']
  onFilter: (value: string) => void
}) {
  return (
    <section className="feedback-ranking">
      <h3>{title} <span>共 {total} 种{total > items.length && ' · 前 5'}</span></h3>
      {!items.length && <p>未提供{title}</p>}
      {items.map((item) => (
        <button type="button" key={item.value} onClick={() => onFilter(item.value)}
          title={`筛选 ${item.value} 的 ${item.count} 条反馈`}>
          <span>{item.label || item.value}</span>
          <span className="feedback-count-meter"><i style={{ width: `${item.count * 100 / items[0].count}%` }} /></span>
          <b>{item.count}</b>
        </button>
      ))}
    </section>
  )
}

function FeedbackDistribution({ data, filters, onChange }: {
  data: FeedbackBreakdown
  filters: FeedbackFilters
  onChange: FilterChange
}) {
  const peak = Math.max(1, ...data.daily.map(({ count }) => count))
  const recent = data.daily.reduce((total, { count }) => total + count, 0)
  return (
    <div className="feedback-breakdown">
      <section>
        <h3>近 14 天接收 <span>{recent} 条 · 北京时间</span></h3>
        <div className="feedback-days">
          {data.daily.map(({ date, count }) => (
            <button key={date} type="button" disabled={!count}
              title={`${date} · ${count} 条`} aria-label={`筛选 ${date} 收到的 ${count} 条反馈`}
              onClick={() => onChange({ ...filters, start: date, end: date })}>
              <span>{count || ''}</span>
              <i style={{ height: `${Math.max(2, count * 70 / peak)}%` }} />
            </button>
          ))}
        </div>
        <div className="feedback-days-labels">
          <span>{data.daily[0]?.date.slice(5)}</span>
          <span>{data.daily.at(-1)?.date.slice(5)}</span>
        </div>
      </section>
      <Ranking title="机器名" total={data.machine_count} items={data.machines}
        onFilter={(machine) => onChange({ ...filters, machine, exactMachine: true })} />
      <Ranking title="上报版本" total={data.version_count} items={data.versions}
        onFilter={(appVersion) => onChange({ ...filters, appVersion, exactVersion: true })} />
    </div>
  )
}

interface Props {
  page: FeedbackInboxResponse | null
  queue: boolean
  showNames: boolean
  fullText: boolean
  filters: FeedbackFilters
  status: FeedbackInboxFilter
  query: string
  draft: string
  onDraft: (value: string) => void
  linked?: { deviceId?: string; legacyMachine?: string }
  onChange: FilterChange
  onQuery: (value: string) => void
  onStatus: (value: FeedbackInboxFilter) => void
  onClearLinked: () => void
  onReset: () => void
}

export function FeedbackQueueControls({
  page, queue, showNames, fullText, filters, status, query, draft, onDraft, linked, onChange, onQuery, onStatus, onClearLinked, onReset,
}: Props) {
  const [advanced, setAdvanced] = useState(false)
  const [distribution, setDistribution] = useState(false)
  const region = useId()
  const { machine, appVersion, exactMachine, exactVersion, start, end, focus, sort } = filters
  const summary = page?.summary
  const counts = {
    open: summary && summary.status_counts.new + summary.status_counts.in_progress,
    ...summary?.status_counts, all: summary?.records,
  }
  const filtered = !!(machine || appVersion || start || end)
  const pending = draft.trim() !== query
  const active = !!(filtered || linked || query || focus || pending)
  const clear = (keys: (keyof FeedbackFilters)[]) => {
    const next = { ...filters }
    for (const key of keys) delete next[key]
    onChange(next)
  }
  return (
    <section className="feedback-controls" aria-label="反馈筛选">
      <div className="feedback-status-tabs" role="group" aria-label="反馈状态">
        {(Object.keys(feedbackQueueLabels) as FeedbackInboxFilter[]).map((value) => (
          <button key={value} type="button" aria-pressed={status === value} onClick={() => onStatus(value)}
            title={focus && statusForFeedbackFocus(value, focus) !== value ? `切换后取消「${feedbackFocusLabels[focus]}」` : undefined}>
            {feedbackQueueLabels[value]} <span>{statusForFeedbackFocus(value, focus) === value ? counts[value] ?? '—' : '—'}</span>
          </button>
        ))}
        {queue && <Button className="feedback-distribution-toggle" type="text" size="small" icon={<BarChartOutlined />}
          aria-controls={region} aria-expanded={distribution} onClick={() => setDistribution(!distribution)}>
          {distribution ? '收起分布' : '查看分布'}
        </Button>}
      </div>
      <div className="feedback-tools">
        <Input.Search value={draft} maxLength={200} allowClear aria-label="搜索反馈"
          onChange={(event) => onDraft(event.target.value)}
          placeholder={queue ? '搜索描述、编号、机器、附件名或处理记录' : fullText ? '搜索描述、编号、版本或附件名' : '搜索摘要、编号、版本或用户名'}
          onSearch={(value) => onQuery(value.trim())} />
        {queue && <>
          <Select aria-label="反馈特征" className="feedback-focus" value={focus || ''} popupMatchSelectWidth={248}
            onChange={(value: FeedbackFocus | '') => onChange({ ...filters, focus: value || undefined })}
            options={[
              { label: '全部特征', value: '' },
              ...(Object.keys(feedbackFocusLabels) as FeedbackFocus[]).map((key) => ({
                value: key, label: feedbackFocusLabels[key],
              })),
            ]}
            optionRender={(option) => {
              const key = option.value as FeedbackFocus
              const target = statusForFeedbackFocus(status, key)
              return <Flex justify="space-between" gap={12}>
                <span>{option.label}</span>
                {key && <span className="feedback-secondary">
                  {target === status ? page?.focus_counts?.[key] ?? '—' : `切换至${feedbackQueueLabels[target]}`}
                </span>}
              </Flex>
            }} />
          <Select<FeedbackSort> aria-label="排序方式" className="feedback-order" value={sort || 'newest'}
            options={[{ value: 'newest', label: '最新接收' }, { value: 'oldest', label: '最早接收' }, { value: 'largest', label: '附件最大' }]}
            onChange={(value) => onChange({ ...filters, sort: value })} />
        </>}
        <Button icon={<FilterOutlined />} aria-haspopup="dialog" onClick={() => setAdvanced(true)}
          type={filtered ? 'primary' : 'default'} ghost={filtered}>筛选</Button>
      </div>
      {active && <div className="feedback-condition-tags">
        {pending && <span className="feedback-secondary" role="status">关键词尚未应用，按回车或点击搜索</span>}
        {focus && <Tag closable onClose={() => clear(['focus'])}>
          {feedbackFocusLabels[focus]}
        </Tag>}
        {linked && <Tag color="blue" closable onClose={onClearLinked}>
          {linked.deviceId ? `设备号 · ${linked.deviceId}` : `同名历史 · ${linked.legacyMachine}`}
        </Tag>}
        {query && <Tag closable onClose={() => onQuery('')}>搜索 · {query}</Tag>}
        {machine && <Tag icon={<DesktopOutlined />} closable onClose={() => clear(['machine', 'exactMachine'])}>
          {exactMachine ? '机器名' : '机器'} · {machine}
        </Tag>}
        {appVersion && <Tag icon={<TagOutlined />} closable onClose={() => clear(['appVersion', 'exactVersion'])}>
          {exactVersion ? '精确版本' : '版本'} · {appVersion}
        </Tag>}
        {(start || end) && <Tag icon={<CalendarOutlined />} closable onClose={() => clear(['start', 'end'])}>
          {start === end ? start : `${start || '不限'} 至 ${end || '不限'}`}（北京时间）
        </Tag>}
        <Button size="small" type="link" onClick={onReset}>清除筛选</Button>
      </div>}
      {queue && <div id={region} hidden={!distribution}>
        {distribution && page?.breakdown && <>
          <p>按当前筛选的 {page.total} 条反馈统计，点击条目继续筛选。机器按完整名称分组，同名设备会合并。</p>
          <FeedbackDistribution data={page.breakdown} filters={filters} onChange={onChange} />
        </>}
      </div>}
      <AdvancedFilters open={advanced} filters={filters} queue={queue} showNames={showNames}
        onClose={() => setAdvanced(false)} onChange={onChange} />
    </section>
  )
}
