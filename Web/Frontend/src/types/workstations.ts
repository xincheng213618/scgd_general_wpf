export interface WorkstationProfile {
  customer: string
  project: string
  name: string
  deviceId: string | null
  notes: string
  archived: boolean
}

export type WorkstationIdentity = Pick<WorkstationProfile, 'customer' | 'project' | 'name' | 'deviceId'>

export interface AcceptanceComponent {
  kind: 'project' | 'plugin'
  id: string
  version: string
}

export interface AcceptanceBaseline {
  acceptedOn: string
  appVersion: string
  components: AcceptanceComponent[]
  templates: string[]
  notes: string
}

interface RevisionInfo {
  revision: number
  actor: string
  recordedAt: string
}

export interface WorkstationRevision extends RevisionInfo {
  action: 'create' | 'edit' | 'accept' | 'archive' | 'restore'
  profile: WorkstationProfile
  baseline: AcceptanceBaseline | null
}

export type StationPeriod = 'before_binding' | 'before_baseline' | 'after' | 'uncertain'

interface StationReport {
  id: string
  revision: number
  updatedAt: string
  reportedVersion: string | null
  reportedAt: string | null
  reportedMachine: string | null
  boundAt: string | null
  baselineRecordedAt: string | null
  reportedPeriod: StationPeriod | null
}

export interface StationSummary extends WorkstationIdentity, StationReport {
  baselineVersion: string | null
  acceptedOn: string | null
  componentCount: number | null
}

export interface WorkstationDetail extends WorkstationProfile, StationReport {
  baseline: (AcceptanceBaseline & RevisionInfo) | null
  history: WorkstationRevision[]
  page: number
  pageSize: number
  installs: {
    kind: 'app' | 'plugin'
    componentId: string
    version: string
    completedAt: string
    receivedAt: string | null
    period: StationPeriod | null
  }[]
  moreInstalls: boolean
}

export interface ProjectGroup {
  customer: string
  project: string
  count: number
}

interface StationPage<T> {
  page: number
  pageSize: number
  items: T[]
  total: number
  scopeTotal: number
  accepted: number
  registered: number
}

export interface WorkstationList extends StationPage<StationSummary> {
  groups: ProjectGroup[]
  moreGroups: boolean
}

export interface WorkstationSaved {
  id: string
  revision: number
  action: WorkstationRevision['action'] | 'unchanged'
}

type PackageProblem = 'unavailable' | 'copyConflict' | 'copiesPending'

export interface CatalogPackage {
  version: string
  requiresVersion: string
  source: 'current' | 'archive' | 'planned'
  hashPending: boolean
  problem?: PackageProblem
}

export interface PreviewCatalog {
  groups: ProjectGroup[]
  moreGroups: boolean
  appVersion: string | null
  catalogReady: boolean
  components: { id: string; name: string | null; latestVersion: string | null }[]
  moreComponents: boolean
  component: {
    state: 'pending' | 'ambiguous' | 'ready'
    packages: CatalogPackage[]
    morePackages: boolean
  } | null
}

type Compatibility = PackageProblem | 'missing' | 'ambiguous' | 'pending' | 'invalidRequirement' | 'unknownHost' | 'blocked'
type VersionChange = 'upgrade' | 'downgrade' | 'same' | 'unknown'
type ComponentDecision = VersionChange | Compatibility | 'manualOnly'

export interface ComponentPreview {
  kind?: 'project' | 'plugin'
  id: string
  version: string
  recordedStatus: Compatibility | 'compatible'
  recordedMinimum: string | null
  candidate: CatalogPackage | null
  alternative: CatalogPackage | null
  choices?: (CatalogPackage & { status: ComponentDecision })[]
  moreChoices?: boolean
  marker?: { version: string; requiresVersion: string }
  batchBlock?: { reason: 'idCase'; requestedId: string } | { reason: 'notNewer' | 'invalidPointer'; latestVersion: string }
  status: ComponentDecision | 'ahead'
}

export interface StationImpact extends Omit<StationSummary, 'componentCount'> {
  hostVersion: string | null
  hostChange: VersionChange
  components: ComponentPreview[]
}

export interface PreviewResult extends StationPage<StationImpact> {
  publishedAppVersion: string | null
  manual: ComponentPreview | null
  catalogReady: boolean
}

export interface PreviewQuery {
  hostVersion?: string
  componentId?: string
  targetVersion?: string
  currentVersion?: string
  planned?: boolean
  minimumHost?: string
  query?: string
  customer?: string
  project?: string
  id?: string
}
