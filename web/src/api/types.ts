/// 与后端契约对应的类型声明。字段名与后端 JSON 保持一致（camelCase）。
/// 设计文档 §9。

/** 日志级别；后端已归一化成这六个值。 */
export type LogLevel = 'Trace' | 'Debug' | 'Info' | 'Warn' | 'Error' | 'Fatal'

/** Span 类型。 */
export type SpanKind = 'Unspecified' | 'Internal' | 'Server' | 'Client' | 'Producer' | 'Consumer'

/** Span 状态。 */
export type SpanStatus = 'Unset' | 'Ok' | 'Error'

/** 属性过滤操作符。 */
export type AttributeOperator = 'eq' | 'neq' | 'contains' | 'exists'

/** 单条属性过滤条件。 */
export interface AttributeFilter {
  key: string
  op: AttributeOperator
  value?: string | null
}

/** 日志检索请求。 */
export interface LogSearchRequest {
  from: string
  to: string
  services?: string[]
  levels?: LogLevel[]
  keyword?: string | null
  traceId?: string | null
  spanId?: string | null
  attributes?: AttributeFilter[]
  facets?: string[]
  histogram?: { buckets: number } | null
  sort?: 'asc' | 'desc'
  pageSize?: number
  cursor?: string | null
}

/** 直方图的一根柱子。 */
export interface HistogramBucket {
  from: string
  to: string
  count: number
  errorCount: number
}

/** facet 的一项。 */
export interface FacetValue {
  value: string
  count: number
}

/** 日志列表项（正文为截断预览，完整内容走详情接口）。 */
export interface LogListItem {
  logId: string
  timestamp: string
  level: LogLevel
  service: string
  environment?: string | null
  logger?: string | null
  messagePreview?: string | null
  messageLength?: number
  hasException: boolean
  traceId?: string | null
  spanId?: string | null
  attributes?: Record<string, string> | null
}

/** 日志检索响应。 */
export interface LogSearchResponse {
  total: number
  totalIsExact: boolean
  items: LogListItem[]
  nextCursor?: string | null
  hasMore: boolean
  histogram: HistogramBucket[]
  facets: Record<string, FacetValue[]>
  scannedDays: string[]
  scannedPartitions?: number
  durationMs: number
  truncated?: boolean
  warnings?: string[]
}

/** 日志详情。 */
export interface LogDetail {
  logId: string
  timestamp: string
  observedAt?: string | null
  level: LogLevel
  service: string
  environment?: string | null
  host?: string | null
  logger?: string | null
  message?: string | null
  exception?: string | null
  traceId?: string | null
  spanId?: string | null
  attributes?: Record<string, string> | null
  resource?: Record<string, string> | null
}

/** 链路检索请求。 */
export interface TraceSearchRequest {
  from: string
  to: string
  service?: string | null
  operation?: string | null
  minDurationMs?: number | null
  onlyError?: boolean
  tag?: { key: string; value: string; op?: AttributeOperator } | null
  sort?: 'startTimeDesc' | 'durationDesc'
  pageSize?: number
  cursor?: string | null
}

/** 链路列表项。 */
export interface TraceListItem {
  traceId: string
  rootService?: string | null
  rootOperation?: string | null
  startTime: string
  endTime?: string | null
  durationUs: number
  spanCount: number
  errorCount: number
  hasError: boolean
  incomplete: boolean
}

/** 链路检索响应。 */
export interface TraceSearchResponse {
  total: number
  totalIsExact: boolean
  items: TraceListItem[]
  nextCursor?: string | null
  hasMore: boolean
  scannedDays: string[]
  durationMs: number
  warnings?: string[]
}

/** 链路中的 Span（已带层级，无需前端再建树）。 */
export interface TraceSpan {
  spanId: string
  parentSpanId?: string | null
  depth: number
  service: string
  operation: string
  kind: SpanKind
  startTime: string
  offsetUs: number
  durationUs: number
  status: SpanStatus
  statusMessage?: string | null
  hasError: boolean
  /** 父节点不在结果集中（断链或晚到）。 */
  isOrphan: boolean
  /** 是否有子节点（用于折叠按钮）。 */
  hasChildren: boolean
  attributes?: Record<string, string> | null
  events?: string | null
}

/** 链路关联的日志（截断预览）。 */
export interface TraceLogItem {
  logId: string
  timestamp: string
  level: LogLevel
  service: string
  spanId?: string | null
  messagePreview?: string | null
  attributes?: Record<string, string> | null
}

/** 链路详情。 */
export interface TraceDetail {
  traceId: string
  startTime: string
  endTime?: string | null
  totalDurationUs: number
  rootService?: string | null
  rootOperation?: string | null
  spanCount: number
  errorCount: number
  services: string[]
  incomplete: boolean
  orphanCount: number
  truncated: boolean
  warnings?: string[]
  spans: TraceSpan[]
  logs: TraceLogItem[]
  logsTruncated: boolean
}

/** 服务列表（用于筛选下拉）。 */
export interface MetadataResponse {
  services: { name: string; count: number }[]
  levels: LogLevel[]
  environments?: string[]
  scannedDays?: string[]
  durationMs?: number
  warnings?: string[]
}

/** 操作名列表（Trace 筛选下拉）。 */
export interface OperationsResponse {
  service?: string | null
  operations: { name: string; count: number }[]
  scannedDays?: string[]
  durationMs?: number
  warnings?: string[]
}

/** API Key（脱敏）。 */
export interface ApiKeySummary {
  keyId: string
  name: string
  prefix: string
  scopes: string[]
  createdAt: string
  lastUsedAt?: string | null
  isActive: boolean
}

/** 新建 Key 的响应（明文只出现一次）。 */
export interface CreatedApiKey {
  keyId: string
  name: string
  key: string
  scopes: string[]
}

/** 运行状态。 */
export interface StatsSnapshot {
  uptimeSeconds: number
  version: string
  ingest: {
    logsReceived: number
    logsAccepted: number
    logsRejected: number
    logsWritten: number
    spansReceived: number
    spansAccepted: number
    spansRejected: number
    spansWritten: number
    queueDepthLogs: number
    queueDepthSpans: number
    queueCapacity: number
    lastFlushMs: number
    writeFailures: number
    spoiledBatches: number
    spoolBytes: number
  }
  storage: {
    dayFiles: number
    totalBytes: number
    trashBytes: number
    dataDir: string
    freeBytes?: number | null
  }
  warnings: string[]
}

/** 系统设置。 */
export interface SettingsSnapshot {
  retentionDays: number
  maxDiskBytes: number
  lateWindowDays: number
  keywordMaxHours: number
  dataDir: string
  diskUsedBytes: number
  freeBytes?: number | null
  version: string
}

/** 更新设置的请求体；字段为 null 表示不改。 */
export interface UpdateSettingsRequest {
  retentionDays?: number | null
  maxDiskBytes?: number | null
  lateWindowDays?: number | null
  keywordMaxHours?: number | null
}

/** 日文件状态。 */
export type DayFileStatus = 'active' | 'closed' | 'deleting' | 'unreadable'

/** 单个日文件。 */
export interface StorageFileItem {
  day: string
  status: DayFileStatus
  sizeBytes?: number | null
  logCount: number
  spanCount: number
  traceCount: number
  minTime?: string | null
  maxTime?: string | null
  schemaVersion: number
  createdAt?: string | null
  closedAt?: string | null
}

/** 日文件列表响应。 */
export interface StorageFilesResponse {
  totalBytes: number
  freeBytes?: number | null
  dataDir: string
  files: StorageFileItem[]
}
