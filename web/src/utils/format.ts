import dayjs from 'dayjs'
import relativeTime from 'dayjs/plugin/relativeTime'
import utc from 'dayjs/plugin/utc'
import 'dayjs/locale/zh-cn'

dayjs.extend(relativeTime)
dayjs.extend(utc)
dayjs.locale('zh-cn')

/** 字节数转人类可读（1024 进制）。 */
export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || Number.isNaN(bytes)) {
    return '—'
  }

  if (bytes < 1024) {
    return `${bytes} B`
  }

  const units = ['KB', 'MB', 'GB', 'TB']
  let value = bytes / 1024
  let unit = 0

  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }

  return `${value >= 100 ? value.toFixed(0) : value.toFixed(1)} ${units[unit]}`
}

/** 大数字加千分位。 */
export function formatCount(value: number | null | undefined): string {
  if (value === null || value === undefined) {
    return '—'
  }

  return value.toLocaleString('zh-CN')
}

/** 微秒转毫秒展示；小于 1 ms 保留 3 位小数。 */
export function formatMicros(us: number | null | undefined): string {
  if (us === null || us === undefined) {
    return '—'
  }

  const ms = us / 1000

  if (ms < 1) {
    return `${ms.toFixed(3)} ms`
  }

  if (ms < 10) {
    return `${ms.toFixed(2)} ms`
  }

  if (ms < 1000) {
    return `${ms.toFixed(1)} ms`
  }

  return `${(ms / 1000).toFixed(2)} s`
}

/** UTC ISO 字符串 → 本地时间（毫秒精度）。 */
export function formatLocalTime(iso: string | null | undefined): string {
  if (!iso) {
    return '—'
  }

  return dayjs(iso).format('YYYY-MM-DD HH:mm:ss.SSS')
}

/** UTC ISO 字符串 → 本地时间（秒精度）。 */
export function formatLocalTimeShort(iso: string | null | undefined): string {
  if (!iso) {
    return '—'
  }

  return dayjs(iso).format('YYYY-MM-DD HH:mm:ss')
}

/** 只显示时分秒（列表里省空间）。 */
export function formatClock(iso: string | null | undefined): string {
  if (!iso) {
    return '—'
  }

  return dayjs(iso).format('HH:mm:ss.SSS')
}

/** 相对时间，如"3 分钟前"。 */
export function formatRelative(iso: string | null | undefined): string {
  if (!iso) {
    return '—'
  }

  return dayjs(iso).fromNow()
}

/** 秒数 → `1 小时 2 分` 之类。 */
export function formatDuration(totalSeconds: number | null | undefined): string {
  if (totalSeconds === null || totalSeconds === undefined || totalSeconds < 0) {
    return '—'
  }

  const seconds = Math.floor(totalSeconds)
  const days = Math.floor(seconds / 86400)
  const hours = Math.floor((seconds % 86400) / 3600)
  const minutes = Math.floor((seconds % 3600) / 60)
  const rest = seconds % 60

  if (days > 0) {
    return `${days} 天 ${hours} 小时`
  }

  if (hours > 0) {
    return `${hours} 小时 ${minutes} 分`
  }

  if (minutes > 0) {
    return `${minutes} 分 ${rest} 秒`
  }

  return `${rest} 秒`
}

/** 浏览器时区名，用于界面上标注"时间是本地时区"。 */
export function localZoneLabel(): string {
  const offsetMinutes = -new Date().getTimezoneOffset()
  const sign = offsetMinutes >= 0 ? '+' : '-'
  const abs = Math.abs(offsetMinutes)
  const hours = String(Math.floor(abs / 60)).padStart(2, '0')
  const minutes = String(abs % 60).padStart(2, '0')

  return `UTC${sign}${hours}:${minutes}`
}

/** 复制到剪贴板，失败时返回 false（由调用方提示）。 */
export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text)
    return true
  } catch {
    return false
  }
}

export { dayjs }
