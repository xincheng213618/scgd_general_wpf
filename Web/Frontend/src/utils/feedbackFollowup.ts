import type {
  FollowupDetail, FollowupGroup, FollowupState, FollowupSummary, RetestEntry, RetestStatus, RetestValues,
} from '../types/feedbackFollowup.ts'

export const followupGroups: Record<FollowupGroup, string> = {
  all: '全部', ready: '可以回访', attention: '需核对', waiting: '等上报', passed: '已复测通过',
}

export const retestStatus: Record<RetestStatus, string> = {
  none: '未登记复测', passed: '复测通过', failed: '仍可复现', inconclusive: '需再测', invalid: '复测记录异常',
  passed_other: '其他版本通过', failed_other: '其他版本仍复现',
}

export const observedState: Record<FollowupState, { label: string; hint: string; color?: string }> = {
  no_target: { label: '待指定主程序版本', hint: '处理记录里没有完整的四段版本号，可临时指定主程序目标。' },
  no_device: { label: '缺少设备号', hint: '请先向现场核对原设备。同名或同 IP 的其他设备不参与判断。', color: 'gold' },
  unknown_time: { label: '接收时间异常', hint: '无法确定起始时间，请人工核对原反馈。', color: 'gold' },
  running: { label: '已上报目标版', hint: '请现场按原步骤复测。版本上报只能证明程序运行过。', color: 'blue' },
  older_again: { label: '又上报旧版', hint: '曾运行目标版，后来又上报旧版。请核对启动路径、并行版本或回退情况。', color: 'volcano' },
  higher: { label: '已上报更高版本', hint: '未见目标版运行记录，可能跳过该版本。请确认当前版本包含修复。', color: 'gold' },
  advanced: { label: '目标版后又升版', hint: '曾运行目标版，最近上报了更高版本。请复测并记录实际使用的版本。', color: 'gold' },
  installed: { label: '收到安装回执', hint: '尚未看到目标版运行上报。请等待后续查版或向现场确认。', color: 'cyan' },
  downloaded: { label: '仅见下载', hint: '预下载后可能尚未安装，也可能安装后还未启动。暂时无法确定。' },
  other_version: { label: '上报其他版本', hint: '未看到目标版运行记录，可向现场确认升级计划。' },
  changed: { label: '后续版本不一致', hint: '目标版运行或安装回执后又出现其他版本，请核对当前启动版本。', color: 'volcano' },
  other_install: { label: '另有其他版本安装', hint: '有其他主程序版本的安装记录，请先核对现场当前使用的版本。', color: 'gold' },
  uncertain: { label: '时间需核对', hint: '回执可能延迟送达、缺少接收时间或存在时钟偏差。请核对安装完成时间、查版时间和实际运行版本。', color: 'gold' },
  unknown: { label: '暂无后续记录', hint: '观察期内缺少相关记录，仍可能存在离线更新、更新源切换或记录过期。' },
}

export function appTarget(value: string | null | undefined): string | undefined {
  if (typeof value !== 'string') return undefined
  const target = value.trim()
  return target && /^(?:0|[1-9][0-9]{0,9})(?:\.(?:0|[1-9][0-9]{0,9})){3}$/.test(target)
    && target.split('.').every((part) => Number(part) <= 2147483647) ? target : undefined
}

export function followupSearch(current: URLSearchParams, target?: string | null, group: FollowupGroup = 'all', page = 1, state?: FollowupState) {
  const next = closeFollowup(current)
  next.set('followup', '1')
  if (target) next.set('target', target)
  if (group !== 'all') next.set('followup_group', group)
  if (state) next.set('followup_state', state)
  if (page > 1) next.set('followup_page', String(page))
  return next
}

export function closeFollowup(current: URLSearchParams) {
  const next = new URLSearchParams(current)
  for (const key of ['followup', 'target', 'followup_group', 'followup_page', 'followup_state', 'id']) next.delete(key)
  return next
}

export function checkFollowupSummary(data: FollowupSummary) {
  if (!data || (data.target !== null && (!appTarget(data.target) || data.target !== data.target.trim()))
    || !Number.isSafeInteger(data.ready) || data.ready < 0
    || !Number.isSafeInteger(data.older_again) || data.older_again < 0
    || (!data.target && (data.ready || data.older_again))) {
    throw new Error('无法核对回访版本及数量。')
  }
  return data
}

function validRetest(entry: RetestEntry) {
  return !!entry && !!appTarget(entry.target) && typeof entry.note === 'string'
    && typeof entry.actor_id === 'string' && typeof entry.actor_type === 'string'
    && typeof entry.recorded_at === 'string' && !!entry.recorded_at
    && ['passed', 'failed', 'inconclusive'].includes(entry.result)
    && typeof entry.tested_version === 'string'
    && (!!appTarget(entry.tested_version) || (entry.result === 'inconclusive' && !entry.tested_version))
}

export function checkFollowup(value: FollowupDetail, id: string, target?: string) {
  if (!value || value.feedback_id !== id || typeof value.fixed_version !== 'string'
    || (value.target ?? undefined) !== (target ?? appTarget(value.fixed_version))
    || !Number.isSafeInteger(value.revision) || value.revision < 0
    || !Number.isSafeInteger(value.handling_revision) || value.handling_revision < 0
    || !Object.hasOwn(observedState, value.observation?.state)
    || !Object.hasOwn(retestStatus, value.retest) || !Array.isArray(value.history)
    || (value.history[0]?.revision ?? 0) !== value.revision
    || value.history.some((entry, index) => !validRetest(entry) || entry.revision !== value.revision - index)) {
    throw new Error('无法核对反馈、回访版本或复测记录，请刷新。')
  }
  return value
}

export function retestPayload(base: FollowupDetail, values: RetestValues) {
  if (!base.target) throw new Error('请先指定目标版本。')
  const tested = values.tested_version.trim()
  if ((!tested && values.result !== 'inconclusive') || (tested && !appTarget(tested))) {
    throw new Error('请填写现场实际复测的四段主程序版本。')
  }
  if (Array.from(values.note).length > 500) throw new Error('复测说明最多 500 个字符。')
  return {
    target: base.target, revision: base.revision, device_id: base.device_id, handling_revision: base.handling_revision,
    result: values.result, tested_version: tested, note: values.note.trim(),
  }
}

export function checkRetest(base: FollowupDetail, values: RetestValues, saved: { feedback_id: string; entry: RetestEntry }) {
  const entry = saved?.entry
  if (!validRetest(entry) || saved.feedback_id !== base.feedback_id || entry.target !== base.target || entry.device_id !== base.device_id
    || entry.revision !== base.revision + 1 || entry.result !== values.result
    || entry.tested_version !== values.tested_version.trim() || entry.note !== values.note.trim()) {
    throw new Error('无法核对复测保存结果，请先刷新查看复测历史。')
  }
  return entry
}
