import { defineStore } from 'pinia'
import { computed, ref, watch } from 'vue'
import { Dark } from 'quasar'

/** 主题模式。 */
export type ThemeMode = 'light' | 'dark' | 'system'

/** 时间范围的预设。 */
export interface TimePreset {
  label: string
  /** 时长（毫秒）；0 表示自定义。 */
  ms: number
  /** 关键词检索是否允许（上限 2 小时，见设计文档 §8.8）。 */
  keywordAllowed: boolean
}

/** 时间预设；超过 2 小时的不允许带关键词检索。 */
export const timePresets: TimePreset[] = [
  { label: '最近 15 分钟', ms: 15 * 60_000, keywordAllowed: true },
  { label: '最近 1 小时', ms: 60 * 60_000, keywordAllowed: true },
  { label: '最近 2 小时', ms: 2 * 60 * 60_000, keywordAllowed: true },
  { label: '最近 6 小时', ms: 6 * 60 * 60_000, keywordAllowed: false },
  { label: '最近 24 小时', ms: 24 * 60 * 60_000, keywordAllowed: false },
  { label: '最近 7 天', ms: 7 * 24 * 60 * 60_000, keywordAllowed: false },
]

const THEME_KEY = 'traceduck.theme'

/**
 * 界面偏好：主题、时间范围、自动刷新间隔。
 * 与"查询条件"不同——查询条件以 URL 为准（可分享），这里只放跨页面共享的偏好。
 */
export const usePreferencesStore = defineStore('preferences', () => {
  const theme = ref<ThemeMode>(readTheme())
  const systemPrefersDark = ref(matchMediaDark())

  const isDark = computed(
    () => theme.value === 'dark' || (theme.value === 'system' && systemPrefersDark.value),
  )

  /** 自动刷新间隔（秒）；0 表示关闭。 */
  const autoRefreshSeconds = ref(0)

  /** 当前时间预设索引；-1 表示自定义。 */
  const presetIndex = ref(1)

  /** 是否处于"相对时间"模式（自动刷新时窗口向前滑动）。 */
  const relativeMode = ref(true)

  function setTheme(value: ThemeMode): void {
    theme.value = value

    try {
      localStorage.setItem(THEME_KEY, value)
    } catch {
      // 忽略
    }
  }

  function setPreset(index: number): void {
    presetIndex.value = index
  }

  /** 当前预设的时长（毫秒）；自定义时返回 0。 */
  const presetDurationMs = computed(() => {
    const preset = timePresets[presetIndex.value]
    return preset ? preset.ms : 0
  })

  /** 当前预设是否允许关键词检索。 */
  const keywordAllowed = computed(() => {
    const preset = timePresets[presetIndex.value]
    return preset ? preset.keywordAllowed : true
  })

  // 跟随系统主题变化
  if (typeof window !== 'undefined' && typeof window.matchMedia === 'function') {
    const media = window.matchMedia('(prefers-color-scheme: dark)')
    media.addEventListener('change', (event) => {
      systemPrefersDark.value = event.matches
    })
  }

  // 主题变化时同步 Quasar 的 Dark 插件。
  // 只改 DOM 的 data-theme / body class 是不够的：Quasar 组件的暗色样式由 Dark.set() 驱动。
  watch(
    isDark,
    (dark) => {
      Dark.set(dark)
      document.documentElement.setAttribute('data-theme', dark ? 'dark' : 'light')
    },
    { immediate: true },
  )

  return {
    theme,
    isDark,
    autoRefreshSeconds,
    presetIndex,
    presetDurationMs,
    keywordAllowed,
    relativeMode,
    setTheme,
    setPreset,
  }
})

function readTheme(): ThemeMode {
  try {
    const stored = localStorage.getItem(THEME_KEY)

    if (stored === 'light' || stored === 'dark' || stored === 'system') {
      return stored
    }
  } catch {
    // 忽略
  }

  return 'system'
}

function matchMediaDark(): boolean {
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') {
    return false
  }

  return window.matchMedia('(prefers-color-scheme: dark)').matches
}
