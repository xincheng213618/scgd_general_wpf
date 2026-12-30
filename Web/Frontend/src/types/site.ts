export interface StorageSummary {
  item_count?: number
  directory_count?: number
  file_count?: number
  total_file_count?: number
  top_level_file_count?: number
  total_size?: number
  top_level_size?: number
}

export interface StorageItem {
  name: string
  is_dir: boolean
  path: string
  relative_path: string
  modified?: string
  modified_iso?: string
  modified_display?: string
  size?: number
  file_count?: number
}

export interface BrowseFilePayload {
  is_file: true
  name: string
  subpath: string
  download_url: string
}

export interface BrowseDirectoryPayload {
  is_file: false
  subpath: string
  items: StorageItem[]
  summary: StorageSummary
  total_count: number
  available_count: number
  query: string
  item_type: 'all' | 'directory' | 'file'
  breadcrumbs: [string, string][]
  parent_subpath: string
  exists: boolean
  limit?: number
  offset?: number
}

export type BrowsePayload = BrowseFilePayload | BrowseDirectoryPayload

export interface ReleaseArtifact {
  display_title?: string
  filename?: string
  version?: string
  relative_path: string
  kind?: string
  kind_label?: string
  era?: string
  era_label?: string
  platform?: string
  platform_label?: string
  size?: number
  modified?: string
  modified_display?: string
}

export interface AppInfo {
  latest_version?: string
  latest_release?: ReleaseArtifact
  latest_android_release?: ReleaseArtifact
  current_count?: number
  archive_count?: number
  android_count?: number
  current_android_count?: number
  archive_android_count?: number
  archive_timeline_count?: number
  archive_more_count?: number
  current_preview?: ReleaseArtifact[]
  current_releases?: ReleaseArtifact[]
  android_releases?: ReleaseArtifact[]
  current_android_releases?: ReleaseArtifact[]
  archived_android_releases?: ReleaseArtifact[]
  archive_recent?: ReleaseArtifact[]
  archive_timeline_groups?: ReleaseGroup[]
  release_timeline?: unknown
  changelog?: string
  changelog_html?: string
}

export interface ReleaseGroup {
  major_minor?: string
  branch?: string
  count?: number
  visible_count?: number
  page_item_count?: number
  kind_summary?: string
  visible_kind_summary?: string
  visible_era_summary?: string
  time_range_display?: string
  latest_modified?: string
  latest_modified_display?: string
  earliest_modified?: string
  earliest_modified_display?: string
  contains_archive_only_formats?: boolean
  is_expanded?: boolean
  items?: ReleaseArtifact[]
  visible_items?: ReleaseArtifact[]
}

export interface DownloadAssistant {
  relative_path: string
  size: number
}

export interface HomeDownloads {
  latest_release: DownloadArtifact | null
  latest_android_release: DownloadArtifact | null
  download_assistant: DownloadAssistant | null
}

export type DownloadArtifact = Pick<ReleaseArtifact, 'relative_path' | 'version' | 'size' | 'modified'>

export interface DocsHomeItem {
  title: string
  excerpt?: string
  path: string
  href: string
  category?: string
  categoryLabel?: string
  locale?: string
  localeLabel?: string
  modified?: string | null
}

export interface DocsHomeSummary {
  entryUrl: string
  total: number
  featured: DocsHomeItem[]
  recent: DocsHomeItem[]
  categoryCounts: Record<string, number>
}

export interface ReleasesPayload {
  download_assistant?: DownloadAssistant | null
  app_info: AppInfo
  archive_visible_groups: ReleaseGroup[]
  archive_visible_group_count: number
  archive_visible_item_count: number
  archive_page: number
  archive_page_size: number
  archive_total_pages: number
  archive_has_previous: boolean
  archive_has_next: boolean
  archive_page_item_count: number
  archive_page_group_count: number
  android_page: number
  android_page_size: number
  android_total_pages: number
  android_has_previous: boolean
  android_has_next: boolean
  android_page_item_count: number
  android_total_item_count: number
  release_filters: {
    major_minor: string
    branch: string
    kind: string
    era: string
    has_filters: boolean
  }
  archive_major_minor_options: SelectOption[]
  archive_branch_options: SelectOption[]
  archive_kind_options: SelectOption[]
  archive_era_options: SelectOption[]
}

export interface SelectOption {
  value: string
  label: string
  selected?: boolean
  count?: number
}

export interface UpdatePackage {
  filename: string
  version: string
  branch?: string
  fix?: number
  size?: number
  modified?: string
  relative_path: string
}

export interface UpdateSummary {
  canonical_count?: number
  retained_count?: number
  latest_version?: string
  total_size?: number
}

export interface UpdatesPayload {
  update_packages: UpdatePackage[]
  other_update_items: StorageItem[]
  update_summary: UpdateSummary
  retention_note: string
}

export interface ToolsPayload {
  items: StorageItem[]
  summary: StorageSummary
  spectrum: SpectrumToolCard
  subpath: string
  exists: boolean
}

export interface ChangelogPayload {
  app_info: Pick<AppInfo, 'latest_version' | 'changelog_html'>
  changelog_page: number
  changelog_page_size: number
  changelog_total_entries: number
  changelog_total_pages: number
  changelog_page_entry_count: number
  changelog_has_previous: boolean
  changelog_has_next: boolean
}

export interface SpectrumRelease {
  version: string
  publishedAtUtc: string
  releaseNotes: string
  fileName: string
  size: number
  sha256: string
  downloadUrl: string
}

export interface SpectrumToolCard {
  productId: 'Spectrum'
  name: string
  description: string
  latest: SpectrumRelease | null
  browseUrl: string
}

export interface PluginSummary {
  pluginId: string
  name: string
  description?: string
  author?: string
  category?: string
  iconUrl?: string | null
  latestVersion?: string
  totalDownloads?: number
  updatedAt?: string
}

export interface PluginListResponse {
  items: PluginSummary[]
  categories: string[]
  totalCount: number
  page: number
  pageSize: number
  totalPages: number
  sortBy: string
  sortOrder: string
}

export interface PluginVersion {
  version: string
  requiresVersion?: string
  changeLog?: string
  changeLogHtml?: string
  fileSize?: number
  fileHash?: string | null
  hashPending?: boolean
  downloadCount?: number
  createdAt?: string
  source?: string
}

export interface RelatedDocLink {
  title: string
  href: string
  description?: string
}

export interface PluginDetail extends PluginSummary {
  readme?: string
  readmeHtml?: string
  changelog?: string
  changelogHtml?: string
  relatedDocs?: RelatedDocLink[]
  currentPackageCount?: number
  historicalPackageCount?: number
  versions: PluginVersion[]
  archivedVersions: PluginVersion[]
  archivedPage: number
  archivedPageSize: number
  archivedTotalPages: number
  archivedHasPrevious: boolean
  archivedHasNext: boolean
  requiresVersion?: string
  url?: string
}

export interface UploadContext {
  max_upload_size_bytes: number
  plugin_package_keep_count: number
  supports_api_publish: boolean
  supports_html_upload: boolean
}

export interface AuthSession {
  authenticated: boolean
  two_factor_required?: boolean
  anonymous_transfer_max_bytes?: number
  anonymous_transfer_upload_enabled?: boolean
  csrf_token?: string
  can_access_admin?: boolean
  is_admin?: boolean
  is_config_admin?: boolean
  feedback_drawer_supported?: boolean
  feedback_features?: ('queue' | 'preview' | 'submit' | 'diagnostics' | 'followup' | 'samples')[]
  must_change_password?: boolean
  permissions?: string[]
  public_registration_enabled?: boolean
  role?: 'admin' | 'developer' | 'user' | string
  username?: string
}

export type AuthSessionUpdater = (nextSession?: AuthSession) => Promise<boolean>

export interface AccountProfile {
  username: string
  display_name: string
  email: string
  role: string
  account_origin: 'self_registered' | 'administrator_created' | 'legacy' | null
  is_admin: boolean
  can_access_admin: boolean
  permissions: string[]
  permission_details: AccountPermissionDefinition[]
  created_at?: string | null
  updated_at?: string | null
  last_login_at?: string | null
  password_changed_at?: string | null
  can_change_password: boolean
  can_edit_profile: boolean
  can_manage_sessions: boolean
  must_change_password: boolean
}

export interface AccountPermissionDefinition {
  code: string
  name: string
  description: string
  category: string
  sort_order: number
}

export interface LoginSession {
  id: string
  ip_address: string
  user_agent: string
  created_at: string
  last_seen_at: string
  is_current: boolean
}

export interface LoginSessionsResponse {
  items: LoginSession[]
  total: number
}

export interface FeedbackDevice {
  machine_name: string
  app_version: string
  latest_feedback_id: string
  latest_at: string
  feedback_count: number
}

export interface AccountFeedbackDevices<T extends FeedbackDevice = FeedbackDevice> {
  items: T[]
  total: number
  unidentified_count: number
  limit: number
  offset: number
}

export type AccountActivitySource = 'self' | 'administrator' | 'anonymous'

export interface AccountActivityEntry {
  id: number
  action: string
  source: AccountActivitySource
  ip: string
  user_agent: string
  detail: string
  created_at: string
  security: boolean
}

export interface AccountActivityResponse {
  entries: AccountActivityEntry[]
  total: number
  limit: number
  offset: number
  summary: {
    failed_logins: number
    throttled_logins: number
    security_events: number
  }
}

export interface TransferFile {
  expires_at?: string | null
  name: string
  size: number
  modified: string
  modified_display?: string
  download_url: string
  share_url: string
  temporary?: boolean
}

export interface TransferFilesResponse {
  root: string
  files: TransferFile[]
  total_size: number
}

export interface TransferShare {
  token: string
  name: string
  size: number
  modified: string
  modified_display?: string
  created_at: string
  expires_at?: string | null
  temporary: boolean
  share_url: string
  download_url: string
}

export interface CvwsPackage {
  fileName: string
  version: string
  suffix?: string
  size: number
  sizeText?: string
  modified?: string
  modifiedDisplay?: string
  downloadUrl: string
}

export interface CvwsContext {
  latest_version: string
  packages: CvwsPackage[]
  package_count: number
  tool_dir_display: string
}
export interface PublicBenchmarkScore {
  label: string
  cpuModel: string | null
  gpuModels: string[]
  totalMemoryMiB: number | null
  overallScore: number
  latestScore?: number | null
  previousScore?: number | null
}

export interface PublicBenchmarkComparison {
  workloadVersion: string
  scoringVersion: string
  referenceName: string
  referenceScore: number
  references: PublicBenchmarkScore[]
  exampleReferences: PublicBenchmarkScore[]
  selectedRun: PublicBenchmarkScore | null
}
