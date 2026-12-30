export type UiDensity = 'middle' | 'small'

export interface ActivationLicense {
  id: string
  device_limit: number
  active_devices: number
  issued_at: number
  expires_at: number
  status: 'active' | 'expired'
}

export interface ActivationDevice {
  device_id: string
  device_name: string
  mode: 'offline' | 'online'
  activated_at: number
  last_seen_at: number
  expires_at: number
  released_at: number | null
  status: 'active' | 'expired' | 'released'
}

export interface AdminStats {
  totalDownloads: number
  downloadsToday: number
  pluginCount: number
  packageCount: number
  latestReleaseVersion: string
  pluginCatalogCached: boolean
  dbSizeBytes: number
  visitsToday: number
  uniqueVisitorsToday: number
  avgResponseMsToday: number
  errorResponsesToday: number
}

export type UpdateHistoryComponentType = 'app' | 'plugin'

export interface DeviceUpdateHistoryItem {
  deviceId: string
  machineName: string
  eventId: string
  componentType: UpdateHistoryComponentType
  componentId: string
  fromVersion: string | null
  toVersion: string
  updatedAt: string
}

export interface DeviceUpdateHistoryQuery {
  machine: string
  machineMatch?: 'exact'
  groupBy?: 'machineIp'
  componentType?: UpdateHistoryComponentType
  page: number
  pageSize: number
  before?: string
}

export interface DeviceReportedAppVersion {
  id: number
  version: string
  previousVersion: string | null
  firstReportedAt: string
  lastReportedAt: string
  reportIp: string | null
  reportLocation: string | null
}

export interface DeviceInstalledUpdate {
  kind: 'installed'
  operationId: string
  completedAt: string
  reportIp: string | null
  reportLocation: string | null
  components: Pick<DeviceUpdateHistoryItem, 'componentType' | 'componentId' | 'fromVersion' | 'toVersion'>[]
}

export type DeviceUpdateTimelineItem = DeviceInstalledUpdate | (DeviceReportedAppVersion & { kind: 'observed' })

export interface DeviceVersionRecord {
  id: number | string
  kind: 'check' | 'installed'
  recordedAt: string
  timeSource: 'received' | 'completed'
  version: string | null
  reportIp: string | null
  reportLocation: string | null
}

export interface DeviceUpdateRequestItem {
  id: number
  requestedAt: string
  deviceId: string | null
  machineName: string | null
  sourceHint: string | null
  componentType: UpdateHistoryComponentType
  componentId: string | null
  requestKind: 'check' | 'full' | 'incremental' | 'package'
  fromVersion: string | null
  targetVersion: string | null
  status: number
}

export interface DeviceUpdateOverviewItem {
  deviceId: string
  machineName: string | null
  grouped?: boolean
  feedbackOnly?: boolean
  legacyCandidateCount?: number
  lastFeedbackAt?: string
  lastRequestAt: string | null
  lastDownloadAt: string | null
  requestCount: number
  downloadCount: number
  lastReportedAppVersion: string | null
  installedAppVersionAfterReport?: string | null
  latestDownload: Pick<DeviceUpdateHistoryItem, 'updatedAt' | 'fromVersion' | 'toVersion' | 'componentType' | 'componentId'> | null
  latestUpdateSource?: {
    kind: 'installed' | 'observed' | 'baseline'
    updatedAt: string
    reportIp: string | null
    reportLocation: string | null
  } | null
  fallbackCheckSource?: {
    requestedAt: string
    reportIp: string
    reportLocation: string | null
  } | null
  feedbackSummary?: { count: number, legacyCount?: number, machineDisplayName?: string } | null
}

export interface LegacyFeedbackMachine {
  machineName: string
  machineDisplayName: string | null
  count: number
  candidateCount?: number
  lastFeedbackAt: string | null
}

export interface DeviceUpdatePage<T> {
  items: T[]
  total: number
  page: number
  pageSize: number
}

export interface TrafficErrorBreakdown {
  errorResponses: number
  errorRate: number
  clientErrorResponses: number
  clientErrorRate: number
  serverErrorResponses: number
  serverErrorRate: number
  unclassifiedErrorResponses: number
  unclassifiedErrorRate: number
}

export interface TrafficSummary extends TrafficErrorBreakdown {
  periodStart: string
  periodEnd: string
  days: number
  timeZone: string
  utcOffsetMinutes: number
  calendarBoundaryEffectiveAt: string | null
  legacyCalendarDataThroughDay: string | null
  hasLegacyCalendarData: boolean
  visits: number
  uniqueVisitorDays: number
  avgResponseMs: number
  totalResponseBytes: number
}

export interface TrafficDayStats extends TrafficErrorBreakdown {
  day: string
  visits: number
  uniqueVisitors: number
  avgResponseMs: number
  maxResponseMs: number
  totalDurationMs: number
  totalResponseBytes: number
}

export interface TrafficRouteStats extends TrafficErrorBreakdown {
  route: string
  method: string
  visits: number
  avgResponseMs: number
  maxResponseMs: number
  responseBytes: number
}

export interface TrafficClientStats extends TrafficErrorBreakdown {
  client: 'desktop' | 'mobile' | 'tablet' | 'bot' | 'other'
  visits: number
  uniqueVisitorDays: number
  share: number
  avgResponseMs: number
}

export interface TrafficErrorRouteStats {
  route: string
  method: string
  statusCode: number
  responses: number
  share: number
}

export interface TrafficErrorDiagnostics {
  totalErrorResponses: number
  recordedResponses: number
  coverageRate: number
  partial: boolean
  items: TrafficErrorRouteStats[]
}

export interface WebPageStats {
  route: string
  pageViews: number
  uniqueVisitorDays: number
  hardNavigations: number
  spaNavigations: number
}

export interface WebPageDayStats {
  day: string
  pageViews: number
  uniqueVisitors: number
  hardNavigations: number
  spaNavigations: number
}

export interface WebVitalStats {
  metric: 'LCP' | 'CLS' | 'INP'
  unit: 'ms' | 'score'
  samples: number
  average: number
  maximum: number
  goodSamples: number
  needsImprovementSamples: number
  poorSamples: number
  goodRate: number
}

export interface TrafficRecorderStatus {
  pending: number
  dropped: number
  lastError: string | null
  lastFlushAt?: string | null
  capacity?: number
}

export interface TrafficStatsResponse {
  summary: TrafficSummary
  today: TrafficDayStats
  daily: TrafficDayStats[]
  topRoutes: TrafficRouteStats[]
  errorDiagnostics: TrafficErrorDiagnostics
  clients: TrafficClientStats[]
  web: {
    summary: {
      pageViews: number
      uniqueVisitorDays: number
      hardNavigations: number
      spaNavigations: number
    }
    daily: WebPageDayStats[]
    topPages: WebPageStats[]
    vitals: WebVitalStats[]
  }
  recorder: TrafficRecorderStatus
}

export interface CacheStatus {
  cache_entry_count: number
  expired_cache_entry_count: number
  plugin_index_count: number
  package_index_count: number
  release_index_count: number
  update_index_count: number
  tool_index_count: number
  plugins_dir_exists: boolean
  storage_path: string
}

export type IndexScope = 'plugins' | 'releases' | 'updates' | 'tools' | 'docs'

export interface IndexState {
  scope: IndexScope
  status: string
  last_started_at?: string | null
  last_finished_at?: string | null
  last_error?: string
  item_count: number
  duration_ms: number
}

export interface IndexStatusResponse {
  states: Partial<Record<IndexScope, IndexState>>
  counts: Record<string, number>
  error?: string
}

export interface IndexStatusRow extends IndexState {
  name: string
  indexed_count: number
}

export interface IndexRefreshResult {
  status?: string
  indexed_count?: number
  deleted_count?: number
  duration_ms?: number
  errors?: string[]
}

export type AllIndexRefreshResult = Record<IndexScope, IndexRefreshResult>

export interface DatabaseBackupItem {
  name: string
  created_at: string
  size_bytes: number
  stamp?: string
  drill_blocked?: string | null
}

export interface RestoreDrill {
  id: number
  backup_name: string
  file_stamp: string
  checked_at: string
  actor_id: string
  duration_ms: number
  source_version: number | null
  target_version: number
  status: 'passed' | 'failed'
  checks: {
    stage: 'copy' | 'integrity' | 'schema' | 'privacy' | 'read_write' | 'cleanup'
    status: 'passed' | 'failed' | 'skipped'
    detail: string
  }[]
}

export interface DatabaseBackupInventory {
  backups: DatabaseBackupItem[]
  count: number
  keep_count: number
  latest_drill?: RestoreDrill | null
}

export interface DatabaseBackupResult {
  status: string
  backup_name: string
  backup_size_bytes: number
  security_rows_deleted: number
  security_accounts_invalidated: number
  backup_retention: {
    status: string
    keepCount: number
    beforeCount: number
    afterCount: number
    removedCount: number
    removedBytes: number
    preservedUnclassified: number
    securityRowsDeleted: number
    securityAccountsInvalidated: number
    securitySnapshotsScrubbed: number
    errors: string[]
  }
}

export interface DocsStatus {
  basePath: string
  entryUrl: string
  redirectUrl: string
  sourcePath: string
  distPath: string
  sourceExists: boolean
  built: boolean
  healthStatus?: 'ok' | 'warning' | 'error'
  healthMessage?: string
  actionHint?: string
  buildCommand?: string
  sourceDocumentCount: number
  builtPageCount: number
  lastSourceUpdate?: string | null
  lastBuildUpdate?: string | null
  manifestExists: boolean
  manifestSizeBytes: number
  searchIndexExists: boolean
  searchIndexSizeBytes: number
  indexCached: boolean
  indexedDocumentCount: number
  indexUpdatedAt?: string | null
  categoryCounts: Record<string, number>
  localeCounts: Record<string, number>
  recentDocuments: Array<{
    title: string
    excerpt?: string
    path: string
    href: string
    category: string
    categoryLabel: string
    locale: string
    localeLabel: string
    modified?: string | null
    size?: number
  }>
}

export interface CacheMetric {
  key: string
  name: string
  value: number
  description: string
}

export interface JobRun {
  id: number
  job_id: string
  status: string
  started_at?: string
  finished_at?: string
  duration_ms?: number
  summary?: string
  error?: string
}

export interface JobRunCounts {
  total: number
  success: number
  error: number
  interrupted: number
  running: number
}

export interface JobRunPage {
  items: JobRun[]
  total: number
  limit: number
  offset: number
}

export interface JobRunResult {
  job_id: string
  run_id: number | null
  status: string
  duration_ms: number
  summary: string
  error: string
}

export interface SlowRequestSample {
  recorded_at: string
  method: string
  path: string
  status: number
  duration_ms: number
}

export interface PerformanceSummary {
  recent?: RecentRequestDiagnostics | null
  generated_at: string
  process_started_at: string
  threshold_ms: number
  request_buffer_count: number
  request_buffer_capacity: number
  slow_requests: SlowRequestSample[]
  slow_jobs: JobRun[]
}

export interface RecentRequestGroup {
  requests: number
  client_errors: number
  server_errors: number
  avg_ms: number | null
  p95_upper_ms: number | null
  p95_overflow: boolean
  slow_requests?: SlowRequestSample[]
}

export interface RecentRequestDiagnostics {
  window_seconds: number
  observed_seconds: number
  groups: Record<'application' | 'transfer', RecentRequestGroup>
}

export interface TrafficHealth {
  today: TrafficStatsResponse['today']
  recorder: TrafficStatsResponse['recorder']
  recent?: RecentRequestDiagnostics | null
}

export interface OperationsHostSnapshot {
  application: string
  version: string
  isRunning: boolean
  uptimeSeconds: number
  capturedAt: string
  process: { memoryMb: number }
  mainWindow: {
    exists: boolean
    state: string
    isVisible: boolean
  }
  secureOperations: {
    isRunning: boolean
    pairedDeviceCount: number
    relayConfigured: boolean
    relayRunning: boolean
  }
}

export interface OperationsHost {
  hostId: string
  displayName: string
  appVersion: string
  reportedStatus: string
  online: boolean
  signedRelayReady: boolean
  capabilities: string[]
  snapshot: OperationsHostSnapshot
  lastSeenAt: string
  createdAt: string
}

export interface OperationsTask {
  taskId: string
  hostId: string
  hostName: string
  capabilityId: string
  status: string
  sourceType: 'operator' | 'device'
  deviceId: string | null
  deviceName: string | null
  createdAt: string
  expiresAt: string
  deliveredAt: string | null
  expired: boolean
  receiptCount: number
  lastReceiptStatus: string | null
  lastReceiptAt: string | null
}

export interface OperationsRelayDevice {
  hostId: string
  hostName: string
  deviceId: string
  displayName: string
  scopes: string[]
  active: boolean
  approvedAt: string
  revokedAt: string | null
  updatedAt: string
}

export interface OperationsSupportSession {
  hostId: string
  hostName: string
  sessionId: string
  state: string
  createdAt: string
  lastEventAt: string
  eventCount: number
  messageCount: number
}

export interface OperationsOverview {
  hostId: string | null
  generatedAt: string
  onlineThresholdSeconds: number
  summary: {
    totalHosts: number
    onlineHosts: number
    staleHosts: number
    totalTasks: number
    pendingTasks: number
    failedTasks: number
    deviceTasks: number
    activeSupportSessions: number
    signedRelayHosts: number
    totalRelayDevices: number
    activeRelayDevices: number
    revokedRelayDevices: number
  }
  hosts: OperationsHost[]
  relayDevices: OperationsRelayDevice[]
  recentTasks: OperationsTask[]
  supportSessions: OperationsSupportSession[]
}

export interface ScheduledJobOverview {
  id: string
  name: string
  job_type: string
  enabled: number | boolean
  latest_run?: Pick<JobRun, 'status' | 'summary' | 'error'> | null
}

export interface ScheduledJob extends ScheduledJobOverview {
  interval_seconds: number
  next_run_at?: string
  updated_at?: string
  latest_run?: JobRun | null
  run_counts: JobRunCounts
}

export type ApiKeyStatus = 'active' | 'expired' | 'revoked' | 'invalid_expiry'

export interface ApiKeyItem {
  id: number
  name: string
  description?: string
  key_prefix: string
  scopes: string
  created_by?: string
  created_at?: string
  expires_at?: string | null
  last_used_at?: string | null
  revoked_at?: string | null
  is_active: number | boolean
  status?: ApiKeyStatus
}

export interface CreateApiKeyPayload {
  name: string
  description?: string
  scopes: string
  expires_at?: string
}

export interface ApiKeyFormValues {
  name: string
  description?: string
  scopes: string[]
  expires_at?: string | { toISOString: () => string }
}

export interface CreateApiKeyResult extends ApiKeyItem {
  key: string
}

export type ApiKeyScopeAccess = 'read' | 'write' | 'service' | 'admin'

export interface ApiKeyScopeDefinition {
  value: string
  label: string
  description: string
  category: string
  access: ApiKeyScopeAccess
}

export interface ApiKeyScopeCatalog {
  items: ApiKeyScopeDefinition[]
  default_scopes: string[]
}

export interface ApiKeyAuditActivityItem {
  action: string
  target_type?: string
  target_id?: string
  detail?: string
  created_at?: string
}

export interface ApiKeyUsage extends ApiKeyItem {
  audit_activity: {
    total: number
    items: ApiKeyAuditActivityItem[]
  }
}

export interface AuditLogEntry {
  id?: number
  actor_type: string
  actor_id: string
  action: string
  target_type?: string
  target_id?: string
  detail?: string
  ip?: string
  user_agent?: string
  created_at?: string
}

export interface AuditLogResponse {
  entries: AuditLogEntry[]
  total: number
  limit: number
  offset: number
}

export interface DeploymentRetentionSummary {
  status?: string
  keep_records?: number
  before_count?: number
  after_count?: number
  removed_count?: number
  removed_successful?: number
  removed_failed?: number
  removed_bytes?: number
  preserved_unclassified?: number
  preserved_invalid?: number
}

export interface DeploymentHistoryEntry {
  sequence: number
  timestamp?: string | null
  status: string
  source?: string | null
  release_id?: string | null
  previous_release_id?: string | null
  commit?: string | null
  previous_commit?: string | null
  backup_name?: string | null
  frontend_build?: string | null
  backend_targeted_tests?: string | null
  health?: string | null
  ready?: boolean | null
  runtime_log_verified?: boolean | null
  old_pid?: number | null
  new_pid?: number | null
  failure_reason?: string | null
  recovery: string[]
  history_retention?: DeploymentRetentionSummary | null
  backup_retention?: DeploymentRetentionSummary | null
  git_bundle_retention?: DeploymentRetentionSummary | null
}

export interface DeploymentHistoryResponse {
  entries: DeploymentHistoryEntry[]
  total: number
  limit: number
  offset: number
  summary: {
    records: number
    malformed_records: number
    retention_limit: number
    statuses: Record<string, number>
    sources: Record<string, number>
  }
}

export interface ProTableResponse<T> {
  data: T[]
  success: boolean
  total: number
}

export interface PublishDraftFormValues {
  name: string
  kind: string
  note?: string
}

export type FeedbackStatus = 'new' | 'in_progress' | 'resolved'
export type FeedbackInboxFilter = 'all' | 'open' | FeedbackStatus
export type FeedbackFocus = 'week_open' | 'only_files' | 'has_files' | 'no_files' | 'no_handling' | 'unverified' | 'invalid' | 'repeated'
export type FeedbackSort = 'newest' | 'oldest' | 'largest'
export type FeedbackMatch = 'feedback_id' | 'user_name' | 'owner_username' | 'machine_name' | 'app_version'
  | 'message' | 'attachment' | 'display_name' | 'conclusion' | 'fixed_version' | 'verification' | 'editor'

export interface FeedbackBreakdown {
  daily: Array<{ date: string; count: number }>
  machines: Array<{ value: string; label?: string | null; count: number }>
  versions: Array<{ value: string; count: number }>
  machine_count: number
  version_count: number
}

export interface FeedbackAttachment {
  name: string
  size_bytes: number
  modified_at: string
  sha256?: string
}

export interface FeedbackItem {
  /** Stable record identifier from metadata; independent of machine and storage path. */
  feedback_id: string
  status: FeedbackStatus
  created_at: string
  updated_at: string | null
  user_name: string
  owner_user_id: number | null
  owner_username: string
  ownership: 'account' | 'legacy_unbound'
  machine_name: string
  machine_display_name?: string
  matched_field?: FeedbackMatch
  same_description?: { other_count: number; resolved_count: number }
  handling_invalid?: boolean
  handling_summary?: {
    recorded: boolean
    fixed_version: string
    verification_recorded: boolean
    editor: string
  }
  update_device_id?: string | null
  app_version: string
  message_preview: string
  attachment_count: number
  attachment_bytes: number
  metadata_valid: boolean
  state_valid: boolean
}

export interface FeedbackDetail extends FeedbackItem {
  message: string
  machine_info: string
  client_ip: string
  attachments: FeedbackAttachment[]
  client_submitted_at: string | null
  diagnostics_collected_at: string | null
  access: FeedbackAccess
}

export interface FeedbackAccess {
  scope: 'own' | 'all'
  can_manage: boolean
}

export interface FeedbackHandlingValues {
  conclusion: string
  fixed_version: string
  verification: string
}

export interface FeedbackHandlingEntry extends FeedbackHandlingValues {
  revision: number
  updated_at: string | null
  actor_type: string
  actor_id: string
}

export interface FeedbackHandling extends FeedbackHandlingEntry {
  feedback_id: string
  history: FeedbackHandlingEntry[]
  changed?: boolean
}

export type FeedbackDrawerHandling = { record: FeedbackHandling } | { error: string }

export interface FeedbackDrawerDetail extends FeedbackDetail {
  handling: FeedbackDrawerHandling
}

export interface FeedbackStatusUpdate {
  feedback_id: string
  status: FeedbackStatus
  updated_at: string | null
}

export interface FeedbackBulkStatusResponse {
  changed: number
  unchanged: number
  failed: number
  results: Array<(FeedbackStatusUpdate & { changed: boolean; before: FeedbackStatus })
    | { feedback_id: string; error: string }>
}

export interface FeedbackInboxResponse {
  items: FeedbackItem[]
  focus_counts?: Record<FeedbackFocus, number>
  breakdown?: FeedbackBreakdown
  total: number
  limit: number
  offset: number
  summary: {
    records: number
    status_counts: Record<FeedbackStatus, number>
    attachment_count: number
    attachment_bytes: number
    invalid_metadata: number
    invalid_state: number
    oldest_open_at: string | null
  }
  access: FeedbackAccess
}

export interface RetentionSettingsValues {
  app_release_keep_count: number
  plugin_package_keep_count: number
  access_analytics_retention_days: number
  job_run_retention_days: number
  audit_log_retention_days: number
  admin_db_backup_keep_count: number
}

export interface RetentionSettingLimit {
  minimum: number
  maximum: number
}

export interface RetentionSettingsResponse {
  values: RetentionSettingsValues
  limits: Record<keyof RetentionSettingsValues, RetentionSettingLimit>
  restart_required: boolean
}

export interface RetentionSettingsUpdateResponse extends RetentionSettingsResponse {
  status: 'updated' | 'unchanged'
  changed: Array<keyof RetentionSettingsValues>
}

export interface AccountSettingsValues {
  public_registration_enabled: boolean
}

export interface AccountSettingsResponse extends AccountSettingsValues {
  restart_required: boolean
}

export interface AccountSettingsUpdateResponse extends AccountSettingsResponse {
  status: 'updated' | 'unchanged'
  changed: Array<keyof AccountSettingsValues>
}

export type UserRole = 'admin' | 'developer' | 'user'
export type UserAccountOrigin = 'self_registered' | 'administrator_created' | 'legacy'
export type UserAccountStatus = 'active' | 'inactive'
export type UserPasswordState = 'pending' | 'ready'
export type UserRecoveryState = 'pending' | 'none'
export type UserSortField =
  | 'username'
  | 'display_name'
  | 'email'
  | 'role'
  | 'account_origin'
  | 'is_active'
  | 'active_session_count'
  | 'created_at'
  | 'last_login_at'
  | 'password_recovery_requested_at'
export type UserSortOrder = 'asc' | 'desc'

export interface UserAccount {
  id: number
  username: string
  display_name: string
  email: string
  role: UserRole
  account_origin: UserAccountOrigin
  is_active: number | boolean
  is_current?: boolean
  is_config_admin?: boolean
  must_change_password: boolean
  active_session_count: number
  password_recovery_pending?: boolean
  password_recovery_request_count?: number
  password_recovery_requested_at?: string | null
  created_at?: string
  updated_at?: string | null
  last_login_at?: string | null
  password_changed_at?: string | null
}

export interface CreateUserPayload {
  username: string
  password: string
  role: UserRole
  display_name?: string
  email?: string
}

export interface UserProfilePayload {
  display_name: string
  email: string
}

export interface UserPasswordResetResult extends UserAccount {
  sessions_invalidated: boolean
  current_session_preserved: boolean
  password_recovery_requests_resolved: number
  login_failure_sources_cleared: number
}

export interface UserPasswordChangeRequiredResult extends UserAccount {
  sessions_invalidated: boolean
  sessions_revoked: number
  login_failure_sources_cleared: number
}

export interface UserStatusUpdateResult extends UserAccount {
  sessions_revoked: number
  password_recovery_requests_resolved: number
  login_failure_sources_cleared: number
}

export interface UserSessionsRevokeResult {
  status: 'revoked'
  user_id: number
  username: string
  revoked: number
}

export interface UserDeleteResult {
  status: 'deleted'
  id: number
  username: string
  role: UserRole
  account_origin: UserAccountOrigin
  sessions_deleted: number
  password_recovery_requests_deleted: number
  login_failure_sources_cleared: number
}

export type UserBulkSecurityAction = 'force_logout' | 'require_password_change'

export interface UserBulkSecurityResultItem {
  user_id: number
  username: string
  status: 'succeeded' | 'failed'
  sessions_revoked?: number
  login_failure_sources_cleared?: number
  code?: string
  error?: string
}

export interface UserBulkSecurityResult {
  action: UserBulkSecurityAction
  requested: number
  succeeded: number
  failed: number
  sessions_revoked: number
  login_failure_sources_cleared: number
  results: UserBulkSecurityResultItem[]
}

export interface UserAccountSummary {
  total: number
  active: number
  inactive: number
  admins: number
  developers: number
  users: number
  self_registered: number
  administrator_created: number
  legacy: number
  pending_password_changes: number
  pending_password_recovery: number
}

export interface UserAccountPage {
  items: UserAccount[]
  total: number
  limit: number
  offset: number
  summary: UserAccountSummary
}

export interface UserDetailSession {
  id: string
  ip_address: string
  user_agent: string
  created_at: string
  last_seen_at: string
  is_current: boolean
}

export type UserDetailActivitySource = 'self' | 'administrator' | 'anonymous'

export interface UserDetailActivityEntry {
  id: number
  action: string
  source: UserDetailActivitySource
  ip: string
  user_agent: string
  detail: string
  created_at: string
  security: boolean
}

export interface UserAccountDetails {
  user: UserAccount
  sessions: {
    items: UserDetailSession[]
    total: number
  }
  permissions: PermissionDefinition[]
  password_recovery: {
    request_count: number
    first_requested_at: string
    last_requested_at: string
    last_ip: string
    expires_at: string | null
  } | null
  activity: {
    entries: UserDetailActivityEntry[]
    total: number
    limit: number
    offset: number
    summary: {
      failed_logins: number
      throttled_logins: number
      security_events: number
    }
  }
}

export type LoginSecurityAccountType = 'registered' | 'config_admin' | 'unknown'
export type LoginSecurityStatus = 'locked' | 'tracking'

export interface LoginSecuritySource {
  ip_address: string
  failed_count: number
  last_failed_at: string
}

export interface LoginSecurityEntry {
  username: string
  account_type: LoginSecurityAccountType
  user_id: number | null
  display_name: string
  email: string
  role: UserRole | null
  is_active: boolean | null
  failed_count: number
  attempts_remaining: number
  source_count: number
  sources: LoginSecuritySource[]
  last_failed_at: string
  locked: boolean
  locked_until: string | null
  retry_after: number
}

export interface LoginSecuritySummary {
  total: number
  locked: number
  tracking: number
  sources: number
}

export interface LoginSecurityPage {
  items: LoginSecurityEntry[]
  total: number
  limit: number
  offset: number
  summary: LoginSecuritySummary
}

export interface LoginSecurityListParams {
  current?: number
  pageSize?: number
  query?: string
  status?: LoginSecurityStatus
}

export interface LoginSecurityUnlockResult {
  status: 'unlocked'
  username: string
  cleared_sources: number
}

export type RegistrationSecurityStatus = 'blocked' | 'tracking'

export interface RegistrationSecurityEntry {
  ip_address: string
  attempt_count: number
  attempt_limit: number
  attempts_remaining: number
  attempt_window_expires_at: string | null
  success_count: number
  success_limit: number
  successes_remaining: number
  success_window_expires_at: string | null
  pending_count: number
  last_attempt_at: string
  blocked: boolean
  reason: string
  retry_after: number
  blocked_until: string | null
}

export interface RegistrationSecuritySummary {
  total: number
  blocked: number
  tracking: number
  pending: number
}

export interface RegistrationSecurityPage {
  items: RegistrationSecurityEntry[]
  total: number
  limit: number
  offset: number
  summary: RegistrationSecuritySummary
}

export interface RegistrationSecurityListParams {
  current?: number
  pageSize?: number
  query?: string
  status?: RegistrationSecurityStatus
}

export interface RegistrationSecurityClearResult {
  status: 'cleared' | 'unchanged'
  ip_address: string
  cleared: boolean
  pending_count: number
}

export interface UserListParams {
  current?: number
  pageSize?: number
  query?: string
  role?: UserRole
  origin?: UserAccountOrigin
  status?: UserAccountStatus
  passwordState?: UserPasswordState
  recoveryState?: UserRecoveryState
  sortBy?: UserSortField
  sortOrder?: UserSortOrder
}

export interface PermissionDefinition {
  code: string
  name: string
  description: string
  category: string
  sort_order: number
}

export interface RolePermissionItem {
  code: UserRole
  name: string
  description: string
  is_system: boolean
  editable: boolean
  member_count: number
  active_member_count: number
  revision: string
  permissions: string[]
}

export interface RolePermissionChange {
  role: UserRole
  added: string[]
  removed: string[]
  affected_active_members: number
  revision: string
}

export interface PermissionMatrix {
  permissions: PermissionDefinition[]
  roles: RolePermissionItem[]
  change?: RolePermissionChange
}

export interface PublishIntegrityCheck {
  key: string
  title: string
  status: 'ok' | 'warning' | 'error'
  detail: string
  actionHref?: string
}

export interface PublishIntegrityPluginIssue {
  pluginId: string
  name: string
  latestVersion?: string
}

export interface PublishIntegrityReport {
  status: 'ok' | 'warning' | 'error'
  score: number
  okCount: number
  warningCount: number
  errorCount: number
  generatedAt: string
  checks: PublishIntegrityCheck[]
  app: {
    latestVersion?: string
    currentReleaseCount: number
    updatePackageCount: number
    matchedUpdateCount: number
    changelogExists: boolean
    changelogMentionsLatest: boolean
  }
  plugins: {
    total: number
    missingReadme: PublishIntegrityPluginIssue[]
    missingChangelog: PublishIntegrityPluginIssue[]
    missingPackage: PublishIntegrityPluginIssue[]
  }
  docs: {
    built: boolean
    indexedDocumentCount: number
    indexUpdatedAt?: string | null
  }
}
export interface HostBenchmarkMetric {
  id: string
  medianMilliseconds: number
  p95Milliseconds: number
  referenceMilliseconds: number
  score: number
  timeRatio: number
  samplesMilliseconds: number[]
}

export interface HostBenchmarkRun {
  id: string
  workloadVersion: string
  scoringVersion: string
  measuredAtUtc: string
  appStartedAtUtc: string
  approximateSystemStartedAtUtc: string
  appVersion: string
  runtime: string
  logicalProcessors: number
  availableMemoryMiBBefore: number
  overallScore: number
  metrics: HostBenchmarkMetric[]
  receivedAtUtc?: string
  cpuModel?: string
  gpuModels?: string[]
  totalMemoryMiB?: number
}

export interface HostBenchmarkDeviceRank {
  deviceId: string
  deviceName: string
  runCount: number
  score: number
  best: HostBenchmarkRun
  latest: HostBenchmarkRun
}

export interface HostBenchmarkLeaderboard {
  workloadVersion: string
  scoringVersion: string
  referenceName: string
  devices: HostBenchmarkDeviceRank[]
}

export interface HostBenchmarkDeviceHistory {
  deviceId: string
  deviceName: string
  runCount: number
  runs: HostBenchmarkRun[]
}
