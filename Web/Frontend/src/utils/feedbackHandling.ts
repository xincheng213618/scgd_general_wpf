import type { FeedbackHandling, FeedbackHandlingEntry, FeedbackHandlingValues } from '../types/admin.ts'

export const handlingFields = [
  { name: 'conclusion', label: '处理结论', max: 4000, placeholder: '原因、采取的措施和处理结果' },
  { name: 'fixed_version', label: '修复版本', max: 100, placeholder: '例如 1.4.14.80，无需发版可留空' },
  { name: 'verification', label: '验证结果', max: 4000, placeholder: '验证环境、步骤和结果，尚未验证请明确记录' },
] as const

export function handlingCharacterCount(value: string) {
  return Array.from(value).length
}

function validHandlingEntry(entry: FeedbackHandlingEntry) {
  return Number.isSafeInteger(entry?.revision) && entry.revision >= 0
    && handlingFields.every(({ name }) => typeof entry[name] === 'string')
    && typeof (entry.actor_type ?? '') === 'string' && typeof (entry.actor_id ?? '') === 'string'
    && typeof (entry.updated_at ?? '') === 'string'
}

export function checkHandlingRecord(record: FeedbackHandling, feedbackId: string) {
  if (record?.feedback_id !== feedbackId || !validHandlingEntry(record)
    || !Array.isArray(record.history) || !record.history.every(validHandlingEntry)) {
    throw new Error('无法核对处理记录的编号或内容，请重新读取。')
  }
  return record
}

// A full record also contains actor, history and revision. Only these three values belong to a draft.
export function handlingValues({ conclusion, fixed_version, verification }: FeedbackHandlingValues): FeedbackHandlingValues {
  return { conclusion, fixed_version, verification }
}

export function handlingChanged(first: FeedbackHandlingValues, second: FeedbackHandlingValues) {
  return handlingFields.some(({ name }) => first[name] !== second[name])
}

export type HandlingChoices = Partial<Record<keyof FeedbackHandlingValues, 'draft' | 'latest'>>

export function reviewHandling(
  base: FeedbackHandlingValues, draft: FeedbackHandlingValues, latest: FeedbackHandlingValues, choices: HandlingChoices,
) {
  const values = handlingValues(latest)
  const differences = handlingFields.filter(({ name }) => draft[name] !== latest[name]).map(({ name, label }) => {
    // Suggest the side that actually changed. If both changed, wait for a field-level decision.
    const suggested = draft[name] === base[name] ? 'latest' : latest[name] === base[name] ? 'draft' : null
    const choice = choices[name] ?? suggested
    if (choice === 'draft') values[name] = draft[name]
    return { name, label, suggested, choice }
  })
  return { differences, values: differences.every((item) => !!item.choice) ? values : undefined }
}
