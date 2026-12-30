import type { SampleItem, SampleState } from '../services/regressionSamples.ts'

export const stateLabels: Record<SampleState, string> = {
  pending: '待验证', pass: '通过', fail: '未通过', blocked: '受阻',
}

export function sampleChecklist(items: SampleItem[], target?: string) {
  const header = '回归清单 · ' + (target ? '实测版本 ' + target : '各样本最近一次实测') + ' · 本页 ' + items.length + ' 条'
  return [header, ...items.map((item, index) => [
    (index + 1) + '. ' + item.algorithm + ' · ' + item.sampleRef + ' · 反馈 ' + item.feedbackId,
    '预期 · ' + item.expected,
    item.fixedVersion && '修复版本 · ' + item.fixedVersion,
    [stateLabels[item.outcome], item.testedVersion, item.observed].filter(Boolean).join(' · '),
  ].filter(Boolean).join('\n'))].join('\n\n')
}
