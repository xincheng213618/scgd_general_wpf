import { ArrowLeftOutlined } from '@ant-design/icons'
import { Alert, AutoComplete, Button, Empty, Flex, Pagination, Select, Spin, Tag } from 'antd'
import { useCallback, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getFollowups } from '../services/feedbackFollowup'
import type { FollowupGroup, FollowupPage, FollowupState } from '../types/feedbackFollowup'
import { feedbackBeijingTime, feedbackStatusLabels } from '../utils/feedback'
import { appTarget, closeFollowup, followupGroups, followupSearch, observedState, retestStatus } from '../utils/feedbackFollowup'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'
import './FeedbackFollowup.css'

function ReleasePicker({ data, onSelect }: { data: FollowupPage | null; onSelect: (target: string) => void }) {
  const [value, setValue] = useState('')
  const target = appTarget(value)
  const versions = data?.versions.map(({ target, count }) => ({ value: target, label: target + ' · ' + count + ' 条' }))
  return (
    <Flex gap={8} wrap align="center">
      <AutoComplete aria-label="选择或输入修复版本" style={{ width: 224, maxWidth: '100%' }}
        value={value} maxLength={43} placeholder="选择或输入四段主程序版本"
        allowClear options={versions} onChange={setValue} onSelect={onSelect}
        filterOption={(text, option) => !!option?.value.includes(text.trim())}
        onInputKeyDown={(event) => {
          if (event.key === 'Enter' && target && !event.nativeEvent.isComposing) onSelect(target)
        }} />
      <Button type="primary" disabled={!target} onClick={() => target && onSelect(target)}>查询</Button>
      {data && data.version_count > data.versions.length && <span className="feedback-secondary">
        候选仅列版本号最高的 {data.versions.length} 个，其他版本请直接输入。
      </span>}
    </Flex>
  )
}

export function FeedbackFollowupList({ revision, onOpen }: {
  revision: number
  onOpen: (id: string, ids: string[], target: string) => void
}) {
  const [params, setParams] = useSearchParams()
  const target = params.get('target') || undefined
  const selected = params.get('followup_group')
  const group = selected && Object.hasOwn(followupGroups, selected) ? selected as FollowupGroup : 'all'
  const condition = params.get('followup_state')
  const state = condition && condition !== 'no_target' && Object.hasOwn(observedState, condition)
    ? condition as FollowupState : undefined
  const requested = Number(params.get('followup_page'))
  const page = Number.isSafeInteger(requested) && requested > 0 ? requested : 1
  const load = useCallback((signal: AbortSignal) => getFollowups(target, group, state, page, signal), [target, group, state, page])
  const resource = useAsyncResource(true, load, { requestKey: JSON.stringify([target, group, state, page, revision]) })
  const data = resource.data
  const version = data?.target ?? target
  const ids = data?.items.map((item) => item.feedback_id) ?? []
  const filter = (group: FollowupGroup, page = 1) => setParams(followupSearch(params, version, group, page, state))
  return (
    <section aria-label="修复回访清单" className="feedback-controls followup-board">
      <Flex gap={12} align="center" justify="space-between" wrap>
        <Flex gap={12} align="center" wrap>
          <Button size="small" icon={<ArrowLeftOutlined />} onClick={() => setParams(closeFollowup(params))}>返回收件箱</Button>
          <strong>修复回访</strong>
          {version && <strong className="feedback-version">{version}</strong>}
        </Flex>
        <ResourceRefresh {...resource} label="刷新修复回访清单" />
      </Flex>
      <Flex wrap align="center" gap={12}>
        <ReleasePicker key={version} data={data} onSelect={(value) => setParams(followupSearch(params, value))} />
        {data && (data.feedback_count > 0 || state) && <Select<FollowupState> aria-label="筛选原机上报情况"
          style={{ width: 220, maxWidth: '100%' }} allowClear placeholder="全部上报情况" value={state}
          options={(Object.keys(data.state_counts) as FollowupState[]).map((key) => ({
            value: key, label: observedState[key].label + ' · ' + data.state_counts[key],
          }))}
          onChange={(value) => setParams(followupSearch(params, version, group, 1, value))} />}
      </Flex>
      <span className="feedback-secondary">
        按处理记录里的完整四段修复版本查询主程序，包含已解决反馈。默认显示最高版本号。下载、安装和运行上报均不能证明问题已修复。
      </span>
      <ResourceError {...resource} />
      {resource.initialLoading && <Spin aria-label="加载回访清单" />}
      {data && <>
        {!data.checks_enabled && <Alert showIcon type="warning" message="查版采集已停用，运行记录可能不全。" />}
        <Flex wrap gap={8} align="center">
          <strong>该版本共 {data.feedback_count} 条反馈 · {data.device_count} 个设备号</strong>
          {!!data.unidentified_count && <Tag color="gold">{data.unidentified_count} 条缺少设备号</Tag>}
          <span className="feedback-secondary">从每条反馈接收时起，观察至 {feedbackBeijingTime(data.as_of)}</span>
        </Flex>
        <div className="feedback-status-tabs" role="group" aria-label="按回访进展筛选">
          {(Object.keys(followupGroups) as FollowupGroup[]).map((key) => (
            <button key={key} type="button" aria-pressed={group === key} onClick={() => filter(key)}>
              {followupGroups[key]}<span>{data.counts[key]}</span>
            </button>
          ))}
        </div>
        {data.items.length ? (
          <ol className="followup-rows">
            {data.items.map((item) => {
              const observation = item.observation
              const status = observedState[observation.state]
              return <li key={item.feedback_id}>
                <div>
                  <strong>{item.display_name || item.machine_name || '未知机器'}</strong>
                  {item.display_name && <div>{item.machine_name}</div>}
                  <div className="feedback-secondary" title={item.device_id ?? undefined}>
                    {item.device_id ? '设备号 ' + item.device_id.slice(0, 10) + '…' : '缺少设备号'}
                  </div>
                </div>
                <div>
                  <div className="followup-description">{item.message_preview || '未填写描述'}</div>
                  <div className="feedback-secondary">{feedbackStatusLabels[item.status]} · {feedbackBeijingTime(item.created_at)}</div>
                  <span className="feedback-secondary">{item.feedback_id}</span>
                </div>
                <div>
                  <Tag color={status.color} title={status.hint}>{status.label}</Tag>
                  {observation.last_version && <div>最近上报 {observation.last_version}</div>}
                  {observation.checked_at && <div className="feedback-secondary">{feedbackBeijingTime(observation.checked_at)}</div>}
                  {observation.partial_window && <div className="feedback-secondary">早期记录可能不全</div>}
                  {observation.clock_skew && <div className="feedback-secondary">客户端时间异常</div>}
                </div>
                <Flex align="center" justify="space-between" wrap gap={6}>
                  <Tag color={item.retest === 'passed' ? 'green' : item.retest === 'failed' ? 'red' : undefined}>
                    {retestStatus[item.retest]}
                  </Tag>
                  <Button size="small" aria-label={'回访详情 ' + item.feedback_id}
                    onClick={() => item.target && onOpen(item.feedback_id, ids, item.target)}>查看</Button>
                </Flex>
              </li>
            })}
          </ol>
        ) : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={data.target
          ? '当前版本和筛选下没有反馈' : '尚未登记完整的四段主程序修复版本'}>
          {page > 1 && <Button onClick={() => filter(group)}>返回第一页</Button>}
        </Empty>}
        {data.total > data.limit && <Pagination current={page} pageSize={data.limit} total={data.total}
          responsive showLessItems showSizeChanger={false} onChange={(page) => filter(group, page)} />}
      </>}
    </section>
  )
}
