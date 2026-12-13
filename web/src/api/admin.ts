import { request } from './client'
import type {
  ApiKeySummary,
  CreatedApiKey,
  LogDetail,
  LogSearchRequest,
  LogSearchResponse,
  MetadataResponse,
  OperationsResponse,
  SettingsSnapshot,
  StorageFilesResponse,
  UpdateSettingsRequest,
} from './types'

/** 日志检索（列表 + 直方图 + facets 一次返回）。设计文档 §9.3。 */
export function searchLogs(body: LogSearchRequest, signal?: AbortSignal) {
  return request<LogSearchResponse>('/api/logs/search', { method: 'POST', body, signal })
}

/** 日志详情。设计文档 §9.4：`timestamp` 必填，用于定位日文件与分区。 */
export function getLogDetail(logId: string, timestamp: string, signal?: AbortSignal) {
  const query = new URLSearchParams({ timestamp })

  return request<LogDetail>(`/api/logs/${encodeURIComponent(logId)}?${query}`, { signal })
}

/** 服务 / 级别 / 环境列表（筛选下拉用）。设计文档 §9.7。 */
export function getMetadata(from: string, to: string, withCounts = true, signal?: AbortSignal) {
  const query = new URLSearchParams({ from, to, withCounts: String(withCounts) })

  return request<MetadataResponse>(`/api/metadata/services?${query}`, { signal })
}

/** 操作名列表；传 `service` 时只统计该服务。 */
export function getOperations(
  from: string,
  to: string,
  service?: string | null,
  signal?: AbortSignal,
) {
  const query = new URLSearchParams({ from, to })

  if (service) {
    query.set('service', service)
  }

  return request<OperationsResponse>(`/api/metadata/operations?${query}`, { signal })
}

/** 当前令牌是否有效（前端启动时判断要不要跳登录页）。设计文档 §9.10。 */
export function verifyToken(token?: string) {
  return request<{ authenticated: boolean; mode?: string }>('/api/auth/me', {
    token: token ?? undefined,
    anonymous: !token,
  })
}

/** 校验登录令牌；成功后前端把它写进 sessionStorage。 */
export function login(token: string) {
  return request<{ ok: boolean }>('/api/auth/verify', {
    method: 'POST',
    body: { token },
    anonymous: true,
  })
}

/** API Key 列表（脱敏）。 */
export function listApiKeys(signal?: AbortSignal) {
  return request<ApiKeySummary[]>('/api/settings/keys', { signal })
}

/** 创建 API Key；响应里的明文只出现这一次。 */
export function createApiKey(name: string, scopes: string[]) {
  return request<CreatedApiKey>('/api/settings/keys', {
    method: 'POST',
    body: { name, scopes },
  })
}

/** 启用 / 禁用。 */
export function updateApiKey(keyId: string, patch: { name?: string; isActive?: boolean }) {
  return request<void>(`/api/settings/keys/${encodeURIComponent(keyId)}`, {
    method: 'PATCH',
    body: patch,
  })
}

/** 删除。 */
export function deleteApiKey(keyId: string) {
  return request<void>(`/api/settings/keys/${encodeURIComponent(keyId)}`, { method: 'DELETE' })
}

/** 读取系统设置。 */
export function getSettings(signal?: AbortSignal) {
  return request<SettingsSnapshot>('/api/settings', { signal })
}

/** 更新系统设置（字段为 null 表示不改）。 */
export function updateSettings(patch: UpdateSettingsRequest) {
  return request<SettingsSnapshot>('/api/settings', { method: 'PUT', body: patch })
}

/** 日文件列表 + 磁盘占用。 */
export function listStorageFiles(signal?: AbortSignal) {
  return request<StorageFilesResponse>('/api/storage/files', { signal })
}

/** 删除某天的日文件（需要 `confirm=yyyyMMdd` 二次确认）。 */
export function deleteStorageFile(day: string) {
  const query = new URLSearchParams({ confirm: day })

  return request<void>(`/api/storage/files/${encodeURIComponent(day)}?${query}`, { method: 'DELETE' })
}
