import { Button, Flex, Segmented } from 'antd'
import { useState } from 'react'
import type { DiagnosticReport, DiagnosticWindows, Statistic, TimingPeriod } from '../services/feedbackDiagnostics'
import { captureSettings, durationText, localWindows, stageKeys, stageLabels, timingAdvice, timingSummary } from '../utils/feedbackDiagnostics'
import { FeedbackCopy } from './FeedbackCopy'

function PeriodLabel({ label, period }: { label: string, period: TimingPeriod }) {
  const start = period.start.replace('T', ' ')
  const end = period.start.slice(0, 10) === period.end.slice(0, 10) ? period.end.slice(11) : period.end.replace('T', ' ')
  return (
    <div className="diagnostic-period">
      <b>{label} · {period.count} 条</b>
      <span>{start}{period.start !== period.end && ' 至 ' + end}</span>
    </div>
  )
}

type WindowChange = (windows?: DiagnosticWindows) => void

function TimeSelection({ before, after, onWindows }: {
  before: TimingPeriod
  after: TimingPeriod
  onWindows: WindowChange
}) {
  const [input, setInput] = useState<DiagnosticWindows>({
    before_start: before.start, before_end: before.end, after_start: after.start, after_end: after.end,
  })
  const valid = localWindows(input)
  const field = (name: keyof DiagnosticWindows, label: string) => (
    <label>{label}
      <input type="datetime-local" required step={1} value={input[name]}
        onChange={(event) => setInput({ ...input, [name]: event.target.value })} />
    </label>
  )
  return (
    <form className="diagnostic-form" onSubmit={(event) => { event.preventDefault(); if (valid) onWindows(valid) }}>
      <div>
        {field('before_start', 'A 开始')}{field('before_end', 'A 结束')}
        {field('after_start', 'B 开始')}{field('after_end', 'B 结束')}
      </div>
      <Flex wrap align="center" justify="space-between" gap={8}>
        {valid ? <span>按工位本地时间，包含起止秒。</span>
          : <span role="alert" className="diagnostic-caution">请填完整时段，A 的结束时间应早于 B 的开始时间。</span>}
        <Button type="primary" size="small" htmlType="submit" disabled={!valid}>应用时段</Button>
      </Flex>
    </form>
  )
}

export function FeedbackTiming({ data, stat, onStatChange, onWindows }: {
  data: DiagnosticReport, stat: Statistic, onStatChange: (next: Statistic) => void, onWindows: WindowChange
}) {
  const [custom, setCustom] = useState(false)
  const { timing, baseline } = data
  const { before, after } = timing
  const selected = timing.conditions.find((item) => item.key === timing.selected_key)
  if (!after || !selected) return null
  const settings = captureSettings(selected)
  const rows = stageKeys.map((key) => {
    const a = before?.metrics[key][stat] ?? null
    const b = after.metrics[key][stat]
    return {
      key, a, b, delta: a === null || b === null ? null : b - a,
      missingA: before ? before.count - before.metrics[key].count : null,
      missingB: after.count - after.metrics[key].count,
    }
  })
  const largest = Math.max(0.001, ...rows.flatMap((row) => [row.a ?? 0, row.b ?? 0]))
  const showPartial = rows.some((row) => row.missingA || row.missingB)
  const single = before && stageKeys.some((key) => before.metrics[key].count === 1 || after.metrics[key].count === 1)
  return (
    <div className="diagnostic-timing">
      {settings.length > 25 && <div className="diagnostic-legend">{settings}</div>}
      <Flex gap={8} align="center" justify="space-between" wrap>
        <Segmented<Statistic> aria-label="耗时统计方式" value={stat} onChange={onStatChange} options={[
          { label: '中位数', value: 'median_ms' }, { label: 'P95', value: 'p95_ms' },
        ]} />
        {before && <Flex gap={8} wrap>
          {timing.manual && <Button size="small" onClick={() => onWindows()}>恢复自动分段</Button>}
          <Button size="small" aria-expanded={custom} onClick={() => setCustom(!custom)}>{custom ? '收起时段' : '自选时段'}</Button>
        </Flex>}
      </Flex>
      {custom && before && <TimeSelection before={before} after={after} onWindows={onWindows} />}
      <div className="diagnostic-periods">
        {before && <PeriodLabel label={baseline ? 'A 对照包' : 'A 较早'} period={before} />}
        <PeriodLabel label={before ? (baseline ? 'B 本包' : 'B 较晚') : '本次'} period={after} />
      </div>
      <div className="diagnostic-legend">
        {before && (timing.manual ? '手动选择。' : '自动按样本量分成两个不重叠时段。')}
        时间为工位本地时间，未按浏览器时区换算。{stat === 'p95_ms' && '每项至少 20 个有效值，按最近秩计算。'}
      </div>
      <div className="diagnostic-chart" role="table" aria-label="相机各阶段耗时">
        <div className="diagnostic-row diagnostic-header" role="row">
          <span role="columnheader">阶段</span>
          <span role="columnheader">{before ? 'A → B' : '耗时'}（ms）</span>
          <span role="columnheader">增减（ms）</span>
          <span role="columnheader">缺失{before ? ' A / B' : ''}</span>
        </div>
        {rows.map(({ key, a, b, delta, missingA, missingB }) => (
          <div key={key} className="diagnostic-row" role="row">
            <strong role="rowheader">{stageLabels[key]}</strong>
            <span role="cell" className="diagnostic-values">
              <span aria-hidden="true">
                {a !== null && <i className="diagnostic-bar-a" style={{ width: 100 * a / largest + '%' }} />}
                {b !== null && <i className="diagnostic-bar-b" style={{ width: 100 * b / largest + '%' }} />}
              </span>
              <span>{before && durationText(a) + ' → '}<b>{durationText(b)}</b></span>
            </span>
            <b role="cell" className={delta === null ? undefined : delta > 0 ? 'diagnostic-caution' : delta < 0 ? 'diagnostic-faster' : ''}>{durationText(delta, true)}</b>
            <span role="cell">{before && missingA + ' / '}{missingB}</span>
          </div>
        ))}
      </div>
      <div className="diagnostic-advice" role="status">
        <Flex gap={8} align="center" wrap justify="space-between">
          <b>{timingAdvice(timing, stat)}</b>
          <FeedbackCopy text={timingSummary(data, stat)} label="复制所选条件、时段和耗时统计">耗时摘要</FeedbackCopy>
        </Flex>
        <div>{showPartial && '存在缺失值，各项分别统计，不补零。'}
          {single && '部分指标只有一条有效记录，建议补充样本。'}
          {before && '仅反映已保存的结果，时段差异不能单独证明故障原因。'}
        </div>
      </div>
    </div>
  )
}
