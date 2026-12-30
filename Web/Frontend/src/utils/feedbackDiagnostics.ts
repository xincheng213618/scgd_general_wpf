import type {
  CameraCondition, DiagnosticReport, DiagnosticWindows, ExportStatus, StageName, Statistic, TimingComparison, TimingPeriod,
} from '../services/feedbackDiagnostics.ts'

export const exportLabels: Record<ExportStatus, string> = {
  ok: '已导出', empty: '范围内没有相机结果', partial: '部分导出', missing: '未附导出报告',
  invalid: '导出格式或条数异常', blocked: '重名或不支持的 ZIP 条目', too_large: '超过在线分析上限', error: '导出失败',
}

export const stageLabels: Record<StageName, string> = {
  capture: '取图', calibration: '校正', save: '保存', total: '总耗时',
}

const stageTips: Record<Exclude<StageName, 'total'>, string> = {
  capture: '检查相机连接、触发和传输日志。',
  calibration: '核对校正配置、计算后端和计算负载。',
  save: '核对保存路径、图像格式、文件大小和磁盘负载。',
}

export const stageKeys = Object.keys(stageLabels) as StageName[]

export function captureSettings(item: CameraCondition) {
  return item.device + ' · ' + (item.template || '未指定模板') + ' · ' + item.exposure_ms.join(' → ') + ' ms'
}

export function conditionName(item: CameraCondition) {
  const source = item.baseline_count === null ? item.count + ' 条' : '对照 ' + item.baseline_count + ' 条 / 本次 ' + item.count + ' 条'
  return captureSettings(item) + ' · ' + source
}

export function durationText(value: number | null, signed = false) {
  if (value === null) return '—'
  const amount = Math.abs(value)
  const text = amount > 0 && amount < 0.001 ? '<0.001' : String(Number(amount.toFixed(3)))
  return (value < 0 ? '−' : signed && value > 0 ? '+' : '') + text
}

export function localWindows(input: DiagnosticWindows): DiagnosticWindows | undefined {
  // datetime-local omits :00. Preserve station wall time without converting it via the browser timezone.
  const withSeconds = (s: string) => s.length === 16 ? s + ':00' : s
  const result = {
    before_start: withSeconds(input.before_start), before_end: withSeconds(input.before_end),
    after_start: withSeconds(input.after_start), after_end: withSeconds(input.after_end),
  }
  if (Object.values(result).some((value) => !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d$/.test(value))) return
  if (result.before_start <= result.before_end && result.before_end < result.after_start && result.after_start <= result.after_end) return result
}

export function timingAdvice(data: TimingComparison, stat: Statistic): string {
  const { before, after, reason } = data
  switch (reason) {
    case 'no_conditions': return '没有可用的拍摄条件，请核对相机、模板、曝光序列和记录时间。'
    case 'condition_mismatch': return '对照包中没有相同相机、校正模板和曝光序列的记录。仅显示本次数据。'
    case 'no_baseline': return '对照包没有可用记录，请换一个诊断包。'
    case 'different_zones': return '两个包的工位时区信息不一致，暂不比较。'
    case 'no_separate_windows': return '没有可按先后分开的两个时段，仅展示当前条件的统计。'
  }
  if (!before?.count || !after?.count) return '至少一个时段没有匹配记录，请调整范围。'
  const change = (key: StageName) => {
    const a = before.metrics[key][stat]
    const b = after.metrics[key][stat]
    return a === null || b === null ? null : b - a
  }
  const total = change('total')
  if (total === null) return stat === 'p95_ms' ? '每个时段至少需要 20 条有效总耗时才能比较 P95。' : '至少一个时段没有有效的总耗时。'
  if (total <= 0) return '所选时段的总耗时没有增加。可核对分段或重新选择时间范围。'
  const increased = '总耗时增加 ' + durationText(total) + ' ms。'
  const segments = (['capture', 'calibration', 'save'] as const).map((key) => ({ key, delta: change(key) }))
  if (segments.some((s) => s.delta === null)) return increased + '分段样本不足，暂时无法定位慢在哪一步。'
  const [largest] = segments.sort((a, b) => b.delta! - a.delta!)
  if (largest.delta! <= 0) return increased + '三个分段均未增加，请检查样本覆盖和其他开销。'
  const tied = segments.filter((s) => s.delta === largest.delta)
  if (tied.length > 1) return increased + tied.map(({ key }) => stageLabels[key]).join('、') + '的增量并列最大，建议一起核对。'
  return increased + stageLabels[largest.key] + '增加最多（' + durationText(largest.delta) + ' ms）。' + stageTips[largest.key]
}

export function timingSummary(data: DiagnosticReport, stat: Statistic): string {
  const { before, after, selected_key, conditions } = data.timing
  const settings = conditions.find((item) => item.key === selected_key)
  if (!settings || !after) return ''
  const period = (source: string, value: TimingPeriod) => {
    const metrics = stageKeys.map((key) => {
      const metric = value.metrics[key]
      return stageLabels[key] + ' ' + durationText(metric[stat]) + '（缺 ' + (value.count - metric.count) + '）'
    })
    return [source + ' · ' + value.count + ' 条 · ' + value.start + ' 至 ' + value.end, metrics.join('，')].join('\n')
  }
  return [
    '相机耗时 · ' + (stat === 'p95_ms' ? 'P95' : '中位数') + '（ms） · ' + captureSettings(settings),
    before && period('A ' + (data.baseline?.feedback_id ?? data.feedback_id), before),
    period((before ? 'B ' : '本次 ') + data.feedback_id, after),
    timingAdvice(data.timing, stat),
    '时间按工位本地时间，仅统计已保存的结果，不能单独证明故障原因。',
  ].filter(Boolean).join('\n')
}
