import { computed } from 'vue'

import { dayjs, formatMicros } from './format'

/**
 * 时间范围与 URL 的互相转换。设计文档 §10.4、§10.2。
 *
 * URL 里始终存 UTC ISO 字符串，这样分享链接不会因时区不同而漂移；
 * 界面显示按浏览器本地时区。
 */

/** URL 里的查询状态。 */
export interface RangeState {
  from: string
  to: string
  /** 预设索引；-1 表示自定义。 */
  preset: number
}

/** 秒级精度的 UTC ISO（URL 里不必带毫秒）。 */
export function toUrlTime(value: dayjs.Dayjs | Date | string): string {
  return dayjs(value).utc().format('YYYY-MM-DDTHH:mm:ss[Z]')
}

/** 解析 URL 时间；非法返回 null。 */
export function parseUrlTime(value: unknown): string | null {
  if (typeof value !== 'string' || !value) {
    return null
  }

  const parsed = dayjs(value)

  return parsed.isValid() ? toUrlTime(parsed) : null
}

/**
 * 由预设时长算出范围。终点取"当前时刻"，这样自动刷新时窗口自然向前滑动。
 */
export function rangeFromPreset(durationMs: number, now: dayjs.Dayjs = dayjs()): { from: string; to: string } {
  const to = now.utc()

  return {
    from: toUrlTime(to.subtract(durationMs, 'millisecond')),
    to: toUrlTime(to),
  }
}

/** 本地时区标签，如 `UTC+08:00`。 */
export function zoneLabel(): string {
  const offsetMinutes = -new Date().getTimezoneOffset()
  const sign = offsetMinutes >= 0 ? '+' : '-'
  const abs = Math.abs(offsetMinutes)

  return `UTC${sign}${String(Math.floor(abs / 60)).padStart(2, '0')}:${String(abs % 60).padStart(2, '0')}`
}

/** 两个时间的跨度描述，用于提示关键词窗口是否超限。 */
export function describeSpan(from: string, to: string): string {
  const start = dayjs(from)
  const end = dayjs(to)
  const minutes = end.diff(start, 'minute')

  if (minutes < 60) {
    return `${minutes} 分钟`
  }

  const hours = end.diff(start, 'hour', true)

  return hours < 24 ? `${hours.toFixed(1)} 小时` : `${(hours / 24).toFixed(1)} 天`
}

/** 桶宽度（毫秒）→ 适合展示的刻度文本。 */
export function bucketLabel(milliseconds: number): string {
  return formatMicros(milliseconds * 1000)
}

/** 计算两个时间之间是否超过给定小时数。 */
export function exceedsHours(from: string, to: string, hours: number): boolean {
  return dayjs(to).diff(dayjs(from), 'hour', true) > hours
}

/** 供组件复用的只读组合：当前时间范围是否有效。 */
export function useRangeValidity(from: string, to: string) {
  return computed(() => {
    const start = dayjs(from)
    const end = dayjs(to)

    return start.isValid() && end.isValid() && start.isBefore(end)
  })
}
