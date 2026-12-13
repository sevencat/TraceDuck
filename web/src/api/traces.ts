import { request } from './client'
import type { StatsSnapshot, TraceDetail, TraceSearchRequest, TraceSearchResponse } from './types'

/** 链路列表。设计文档 §9.5。 */
export function searchTraces(body: TraceSearchRequest, signal?: AbortSignal) {
  return request<TraceSearchResponse>('/api/traces/search', { method: 'POST', body, signal })
}

/**
 * 链路详情（含关联日志）。
 * `from`/`to` 只是加速提示，服务端仍会在保留期内校验。
 */
export function getTraceDetail(traceId: string, from?: string, to?: string, signal?: AbortSignal) {
  const query = new URLSearchParams()

  if (from) {
    query.set('from', from)
  }

  if (to) {
    query.set('to', to)
  }

  const suffix = query.toString() ? `?${query}` : ''

  return request<TraceDetail>(`/api/traces/${encodeURIComponent(traceId)}${suffix}`, { signal })
}

/** 运行状态。设计文档 §9.9。 */
export function getStats(signal?: AbortSignal) {
  return request<StatsSnapshot>('/api/stats', { signal })
}

/** 存活探针（登录页用来确认服务在跑）。 */
export function getHealth() {
  return request<{ status: string; uptimeSeconds: number; logFile?: string | null }>('/healthz', {
    anonymous: true,
  })
}

/** 就绪探针。 */
export function getReadiness() {
  return request<{ status: string; reason?: string | null }>('/readyz', { anonymous: true })
}
