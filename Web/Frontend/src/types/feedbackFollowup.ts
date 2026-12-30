import type { FeedbackStatus } from './admin'

export type FollowupState = 'no_target' | 'no_device' | 'unknown_time' | 'running' | 'older_again' | 'higher' | 'advanced'
  | 'installed' | 'downloaded' | 'other_version' | 'changed' | 'other_install' | 'uncertain' | 'unknown'
export type FollowupGroup = 'all' | 'ready' | 'attention' | 'waiting' | 'passed'
export type RetestOutcome = 'passed' | 'failed' | 'inconclusive'
export type RetestStatus = RetestOutcome | 'none' | 'invalid' | 'passed_other' | 'failed_other'

interface InstallationEvidence {
  version: string
  completed_at: string
  received_at: string | null
}

export interface FollowupObservation {
  state: FollowupState
  last_version?: string
  checked_at?: string
  target_checked_at?: string
  downloaded_at?: string
  install?: InstallationEvidence
  delayed_install?: InstallationEvidence
  skewed_install?: InstallationEvidence
  other_install?: InstallationEvidence
  partial_window?: boolean
  clock_skew?: boolean
}

export interface RetestValues {
  tested_version: string
  result: RetestOutcome
  note: string
}

export interface RetestEntry extends RetestValues {
  target: string
  revision: number
  device_id: string | null
  recorded_at: string
  actor_type: string
  actor_id: string
}

interface FollowupWindow {
  as_of: string
  checks_retained_from: string
  checks_enabled: boolean
}

interface FollowupRecord {
  feedback_id: string
  created_at: string
  device_id: string | null
  target: string | null
  retest: RetestStatus
  observation: FollowupObservation
}

export interface FollowupDetail extends FollowupRecord, FollowupWindow {
  fixed_version: string
  handling_revision: number
  revision: number
  history: RetestEntry[]
}

export interface FollowupItem extends FollowupRecord {
  machine_name: string
  display_name: string
  message_preview: string
  status: FeedbackStatus
}

export interface FollowupSummary {
  target: string | null
  ready: number
  older_again: number
}

export interface FollowupPage extends FollowupWindow {
  target: string | null
  versions: { target: string; count: number }[]
  version_count: number
  group: FollowupGroup
  state: FollowupState | null
  state_counts: Partial<Record<FollowupState, number>>
  feedback_count: number
  counts: Record<FollowupGroup, number>
  device_count: number
  unidentified_count: number
  total: number
  limit: number
  offset: number
  items: FollowupItem[]
}
