<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Notify } from 'quasar'

import { getMetadata, searchLogs } from '@/api/admin'
import { AbortedError, describeError, UnauthorizedError } from '@/api/client'
import type {
  AttributeFilter,
  FacetValue,
  LogLevel,
  LogListItem,
  LogSearchResponse,
  MetadataResponse,
} from '@/api/types'
import LevelBadge from '@/components/LevelBadge.vue'
import LogDetailDrawer from '@/components/LogDetailDrawer.vue'
import LogHistogram from '@/components/LogHistogram.vue'
import { usePreferencesStore, timePresets } from '@/stores/preferences'
import { copyText, dayjs, formatClock, formatCount, formatLocalTime } from '@/utils/format'
import { describeSpan, exceedsHours, parseUrlTime, rangeFromPreset, toUrlTime } from '@/utils/time'

/**
 * 日志检索工作台。设计文档 §10.5。
 *
 * 查询状态全部写进 URL（可分享、刷新可恢复），组件内只保留"草稿"与"结果"。
 */
const route = useRoute()
const router = useRouter()
const preferences = usePreferencesStore()

// ---------------- 查询条件 ----------------

const keyword = ref('')
const traceId = ref('')
const selectedServices = ref<string[]>([])
const selectedLevels = ref<LogLevel[]>([])
const attributeFilters = ref<AttributeFilter[]>([])

const from = ref(toUrlTime(new Date(Date.now() - 3600_000)))
const to = ref(toUrlTime(new Date()))

const pageSize = 100

/** 单次最多加载页数：约 1000 条，避免浏览器内存膨胀（§10.5.5）。 */
const maxPages = 10

// ---------------- 结果 ----------------

const result = ref<LogSearchResponse | null>(null)
const metadata = ref<MetadataResponse | null>(null)
const loading = ref(false)
const errorText = ref('')
const selectedLog = ref<LogListItem | null>(null)

/** 已加载的累计条数（"加载更多"用）。 */
const loadedItems = ref<LogListItem[]>([])
const cursor = ref<string | null>(null)

/** 键盘导航当前行（-1 表示未选中）。 */
const activeIndex = ref(-1)
const listEl = ref<HTMLElement | null>(null)
const keywordInput = ref<{ focus: () => void } | null>(null)

/** 已加载页数（按累计条数推算，避免额外状态）。 */
const pageCount = computed(() => Math.max(1, Math.ceil(loadedItems.value.length / pageSize)))

/** 还有更多但已达单次上限。 */
const reachedPageLimit = computed(() => !!result.value?.hasMore && pageCount.value >= maxPages)

let controller: AbortController | null = null
let refreshTimer: ReturnType<typeof setInterval> | null = null

const levels: LogLevel[] = ['Trace', 'Debug', 'Info', 'Warn', 'Error', 'Fatal']

const keywordTooWide = computed(() => {
  if (!keyword.value.trim()) {
    return false
  }

  return exceedsHours(from.value, to.value, preferences.keywordAllowed ? 2 : 24)
})

const spanText = computed(() => describeSpan(from.value, to.value))

/** 只读输入里展示的范围（本地时间）。 */
const rangeText = computed(
  () => `${formatLocalTime(from.value).slice(5, 19)} ~ ${formatLocalTime(to.value).slice(5, 19)}`,
)

/** 自定义时间对话框。 */
const customOpen = ref(false)
const customFrom = ref('')
const customTo = ref('')

const hasFilters = computed(
  () =>
    !!keyword.value.trim() ||
    !!traceId.value.trim() ||
    selectedServices.value.length > 0 ||
    selectedLevels.value.length > 0 ||
    attributeFilters.value.length > 0,
)

/** 服务名下拉：来自 metadata，按条数降序。 */
const serviceOptions = computed(() =>
  (metadata.value?.services ?? []).map((service) => ({
    label: `${service.name} (${formatCount(service.count)})`,
    value: service.name,
  })),
)

const serviceFacet = computed<FacetValue[]>(() => result.value?.facets?.service ?? [])
const levelFacet = computed<FacetValue[]>(() => result.value?.facets?.level ?? [])

// ---------------- URL 同步 ----------------

/** 从 URL 读取初始状态。 */
function readFromUrl(): void {
  const query = route.query

  const urlFrom = parseUrlTime(query.from)
  const urlTo = parseUrlTime(query.to)

  if (urlFrom && urlTo) {
    from.value = urlFrom
    to.value = urlTo
  }

  keyword.value = typeof query.keyword === 'string' ? query.keyword : ''
  traceId.value = typeof query.traceId === 'string' ? query.traceId : ''
  selectedServices.value = readList(query.services)
  selectedLevels.value = readList(query.levels) as LogLevel[]
}

function readList(value: unknown): string[] {
  if (typeof value !== 'string' || !value) {
    return []
  }

  return value.split(',').filter(Boolean)
}

/** 把当前条件写回 URL（replace，避免污染历史）。 */
function writeToUrl(): void {
  const query: Record<string, string> = {
    from: from.value,
    to: to.value,
  }

  if (keyword.value.trim()) {
    query.keyword = keyword.value.trim()
  }

  if (traceId.value.trim()) {
    query.traceId = traceId.value.trim()
  }

  if (selectedServices.value.length) {
    query.services = selectedServices.value.join(',')
  }

  if (selectedLevels.value.length) {
    query.levels = selectedLevels.value.join(',')
  }

  void router.replace({ name: 'logs', query });
}

// ---------------- 查询 ----------------

async function runSearch(append = false): Promise<void> {
  controller?.abort()
  controller = new AbortController()

  loading.value = true
  errorText.value = ''

  if (!append) {
    cursor.value = null
    loadedItems.value = []
    activeIndex.value = -1
  }

  const request = {
    from: from.value,
    to: to.value,
    services: selectedServices.value.length ? [...selectedServices.value] : undefined,
    levels: selectedLevels.value.length ? [...selectedLevels.value] : undefined,
    keyword: keyword.value.trim() || undefined,
    traceId: traceId.value.trim() || undefined,
    attributes: attributeFilters.value.length ? [...attributeFilters.value] : undefined,
    facets: ['service', 'level'],
    histogram: { buckets: 60 },
    sort: 'desc' as const,
    pageSize,
    cursor: append ? cursor.value : null,
  }

  try {
    const response = await searchLogs(request, controller.signal)

    if (append && result.value) {
      // 第 2 页起后端不再重复 count、也不再算直方图与 facets，
      // 这些只能取第一页的结果，否则"共 0 条"且图表被清空。
      loadedItems.value = [...loadedItems.value, ...response.items]
      result.value = {
        ...result.value,
        items: loadedItems.value,
        nextCursor: response.nextCursor ?? null,
        hasMore: response.hasMore,
        durationMs: response.durationMs,
      }
    } else {
      loadedItems.value = response.items
      result.value = response
    }

    cursor.value = response.nextCursor ?? null
    writeToUrl()
  } catch (error) {
    if (error instanceof AbortedError) {
      return
    }

    if (error instanceof UnauthorizedError) {
      await router.push({ name: 'login', query: { returnUrl: route.fullPath } })
      return
    }

    errorText.value = describeError(error)
  } finally {
    loading.value = false
  }
}

async function loadMore(): Promise<void> {
  if (!cursor.value || loading.value) {
    return
  }

  if (reachedPageLimit.value) {
    Notify.create({ type: 'warning', message: `单次最多加载 ${maxPages} 页，请缩小时间范围后再检索` })
    return
  }

  await runSearch(true)
}

async function loadMetadata(): Promise<void> {
  try {
    metadata.value = await getMetadata(from.value, to.value, true)
  } catch (error) {
    if (!(error instanceof AbortedError)) {
      // 元数据失败不该挡住主查询，仅记录
      console.warn('加载服务列表失败', describeError(error))
    }
  }
}

// ---------------- 交互 ----------------

function applyPreset(index: number): void {
  const preset = timePresets[index]

  if (!preset) {
    return
  }

  preferences.setPreset(index)

  const range = rangeFromPreset(preset.ms)
  from.value = range.from
  to.value = range.to

  if (!preset.keywordAllowed && keyword.value.trim()) {
    Notify.create({
      type: 'warning',
      message: `关键词检索最多 2 小时，已为「${preset.label}」清空关键词`,
    })
    keyword.value = ''
  }

  void runSearch()
}

function toggleService(value: string): void {
  selectedServices.value = toggle(selectedServices.value, value)
  void runSearch()
}

function toggleLevel(value: LogLevel): void {
  selectedLevels.value = toggle(selectedLevels.value, value) as LogLevel[]
  void runSearch()
}

function toggle<T>(list: T[], value: T): T[] {
  return list.includes(value) ? list.filter((item) => item !== value) : [...list, value]
}

/** 直方图上框选某个桶 → 缩小时间范围。 */
function zoomToBucket(range: { from: string; to: string }): void {
  from.value = range.from
  to.value = range.to
  void runSearch()
}

function resetZoom(): void {
  const preset = timePresets[preferences.presetIndex] ?? timePresets[1]!

  const range = rangeFromPreset(preset.ms)
  from.value = range.from
  to.value = range.to
  void runSearch()
}

/** 打开自定义时间：把当前范围填进本地时间的输入框。 */
function openCustomRange(): void {
  customFrom.value = dayjs(from.value).format('YYYY-MM-DDTHH:mm:ss')
  customTo.value = dayjs(to.value).format('YYYY-MM-DDTHH:mm:ss')
  customOpen.value = true
}

/** 应用自定义时间。非法或倒置时给提示，不改范围。 */
function applyCustomRange(): void {
  const start = dayjs(customFrom.value)
  const end = dayjs(customTo.value)

  if (!start.isValid() || !end.isValid()) {
    Notify.create({ type: 'negative', message: '请填写有效的开始与结束时间' })
    return
  }

  if (!start.isBefore(end)) {
    Notify.create({ type: 'negative', message: '结束时间必须晚于开始时间' })
    return
  }

  if (end.diff(start, 'day', true) > 7) {
    Notify.create({ type: 'negative', message: '时间跨度最多 7 天' })
    return
  }

  from.value = toUrlTime(start)
  to.value = toUrlTime(end)
  customOpen.value = false
  preferences.setPreset(-1)
  void runSearch()
}

/** 详情抽屉里点"过滤此值/排除此值"。 */
function applyAttributeFilter(payload: { key: string; value: string; exclude: boolean }): void {
  attributeFilters.value = [
    ...attributeFilters.value.filter((filter) => filter.key !== payload.key),
    { key: payload.key, op: payload.exclude ? 'neq' : 'eq', value: payload.value },
  ]

  selectedLog.value = null
  void runSearch()
}

function removeAttributeFilter(index: number): void {
  attributeFilters.value = attributeFilters.value.filter((_, i) => i !== index)
  void runSearch()
}

function resetFilters(): void {
  keyword.value = ''
  traceId.value = ''
  selectedServices.value = []
  selectedLevels.value = []
  attributeFilters.value = []
  void runSearch()
}

/** 点击行：同步键盘游标并打开详情。 */
function openRow(item: LogListItem, index: number): void {
  activeIndex.value = index
  selectedLog.value = item
}

async function copyRow(item: LogListItem): Promise<void> {
  const ok = await copyText(item.messagePreview ?? '')

  Notify.create({
    type: ok ? 'positive' : 'warning',
    message: ok ? '正文已复制' : '复制失败',
  })
}

// ---------------- 键盘导航 ----------------

/** 输入框 / 弹层里不处理快捷键，避免与输入和对话框冲突。 */
function isTypingTarget(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) {
    return false
  }

  return (
    target.isContentEditable ||
    target.tagName === 'INPUT' ||
    target.tagName === 'TEXTAREA' ||
    target.tagName === 'SELECT' ||
    target.closest('.q-dialog') !== null
  )
}

function moveActive(delta: number): void {
  const items = result.value?.items ?? []

  if (!items.length) {
    return
  }

  const next = Math.min(Math.max(activeIndex.value + delta, 0), items.length - 1)
  activeIndex.value = next

  void nextTick(() => {
    listEl.value?.querySelector<HTMLElement>(`[data-row-index="${next}"]`)?.scrollIntoView({ block: 'nearest' })
  })
}

/** `j/k` 移动、`Enter` 展开、`/` 聚焦关键词、`r` 刷新、`Esc` 关闭抽屉。 */
function onWindowKeydown(event: KeyboardEvent): void {
  if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey) {
    return
  }

  // 抽屉打开时只认 Esc：关闭它，不把按键透传给底层列表
  if (selectedLog.value) {
    if (event.key === 'Escape') {
      event.preventDefault()
      selectedLog.value = null
    }

    return
  }

  if (isTypingTarget(event.target) || customOpen.value) {
    return
  }

  switch (event.key) {
    case 'j':
      event.preventDefault()
      moveActive(1)
      break

    case 'k':
      event.preventDefault()
      moveActive(-1)
      break

    case 'Enter': {
      const item = result.value?.items[activeIndex.value]

      if (item) {
        event.preventDefault()
        selectedLog.value = item
      }

      break
    }

    case '/':
      event.preventDefault()
      keywordInput.value?.focus()
      break

    case 'r':
      if (!loading.value) {
        event.preventDefault()
        void runSearch()
      }

      break

    default:
      break
  }
}

// ---------------- 自动刷新 ----------------

watch(
  () => preferences.autoRefreshSeconds,
  (seconds) => {
    if (refreshTimer) {
      clearInterval(refreshTimer)
      refreshTimer = null
    }

    if (seconds > 0) {
      refreshTimer = setInterval(() => {
        // 相对模式：窗口跟着时间向前滑
        if (preferences.relativeMode) {
          const preset = timePresets[preferences.presetIndex]

          if (preset) {
            const range = rangeFromPreset(preset.ms)
            from.value = range.from
            to.value = range.to
          }
        }

        if (!loading.value) {
          void runSearch()
        }
      }, seconds * 1000)
    }
  },
  { immediate: true },
)

onMounted(async () => {
  readFromUrl()
  window.addEventListener('keydown', onWindowKeydown)
  await Promise.all([runSearch(), loadMetadata()])
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onWindowKeydown)

  if (refreshTimer) {
    clearInterval(refreshTimer)
    refreshTimer = null
  }
})
</script>

<template>
  <q-page class="td-logs">
    <!-- 查询栏 -->
    <div class="td-querybar">
      <div class="td-querybar-row">
        <q-input
          :model-value="rangeText"
          dense
          outlined
          readonly
          class="td-time-input"
          label="时间范围（本地）"
          @click="openCustomRange"
        >
          <template #prepend>
            <q-icon name="schedule" size="16px" />
          </template>
        </q-input>

        <q-select
          :model-value="preferences.presetIndex"
          :options="timePresets.map((preset, index) => ({ label: preset.label, value: index }))"
          dense
          outlined
          emit-value
          map-options
          class="td-preset-select"
          @update:model-value="applyPreset"
        />

        <q-space />

        <q-btn
          color="primary"
          icon="search"
          label="搜索"
          no-caps
          unelevated
          class="td-nowrap-btn"
          :loading="loading"
          @click="runSearch()"
        />

        <q-btn
          flat
          label="重置"
          no-caps
          class="td-nowrap-btn"
          :disable="!hasFilters"
          @click="resetFilters"
        />
      </div>

      <div class="td-querybar-row">
        <q-input
          ref="keywordInput"
          v-model="keyword"
          dense
          outlined
          clearable
          class="td-keyword-input"
          placeholder="搜索 message / exception（最多 2 小时窗口）"
          :error="keywordTooWide"
          :error-message="keywordTooWide ? '关键词检索最多 2 小时，请缩小时间范围' : ''"
          @keyup.enter="runSearch()"
        >
          <template #prepend>
            <q-icon name="text_search" size="16px" />
          </template>
        </q-input>

        <q-input
          v-model="traceId"
          dense
          outlined
          clearable
          class="td-trace-input"
          placeholder="TraceId（32 位 hex）"
          @keyup.enter="runSearch()"
        >
          <template #prepend>
            <q-icon name="account_tree" size="16px" />
          </template>
        </q-input>

        <span class="td-querybar-meta">
          跨度 {{ spanText }} · 按时间{{ '倒序' }}
        </span>
      </div>

      <div v-if="attributeFilters.length" class="td-querybar-row td-chip-row">
        <q-chip
          v-for="(filter, index) in attributeFilters"
          :key="`${filter.key}-${index}`"
          dense
          removable
          square
          color="primary"
          text-color="white"
          @remove="removeAttributeFilter(index)"
        >
          {{ filter.key }} {{ filter.op === 'neq' ? '≠' : '=' }} {{ filter.value }}
        </q-chip>
      </div>
    </div>

    <q-banner v-if="errorText" dense class="bg-negative text-white q-ma-sm" rounded>
      {{ errorText }}
      <template #action>
        <q-btn flat dense label="重试" no-caps @click="runSearch()" />
        <q-btn
          flat
          dense
          label="缩小到最近 1 小时"
          no-caps
          @click="applyPreset(1)"
        />
      </template>
    </q-banner>

    <!-- 直方图 -->
    <LogHistogram
      :buckets="result?.histogram ?? []"
      :loading="loading"
      @select="zoomToBucket"
      @reset="resetZoom"
    />

    <div class="td-logs-body">
      <!-- Facet 面板 -->
      <aside class="td-facets">
        <div class="td-facet-group">
          <div class="td-facet-title">服务</div>
          <div
            v-for="facet in serviceFacet"
            :key="facet.value"
            class="td-facet-item"
            :class="{ 'td-facet-item--active': selectedServices.includes(facet.value) }"
            @click="toggleService(facet.value)"
          >
            <q-icon
              :name="selectedServices.includes(facet.value) ? 'check_box' : 'check_box_outline_blank'"
              size="14px"
            />
            <span class="td-ellipsis" :title="facet.value">{{ facet.value }}</span>
            <span class="td-facet-count">{{ formatCount(facet.count) }}</span>
          </div>
          <div v-if="!serviceFacet.length" class="td-facet-empty">无数据</div>
        </div>

        <div class="td-facet-group">
          <div class="td-facet-title">级别</div>
          <div
            v-for="level in levels"
            :key="level"
            class="td-facet-item"
            :class="{ 'td-facet-item--active': selectedLevels.includes(level) }"
            @click="toggleLevel(level)"
          >
            <q-icon
              :name="selectedLevels.includes(level) ? 'check_box' : 'check_box_outline_blank'"
              size="14px"
            />
            <LevelBadge :level="level" />
            <span class="td-facet-count">
              {{ formatCount(levelFacet.find((f) => f.value === level)?.count ?? 0) }}
            </span>
          </div>
        </div>

        <div v-if="serviceOptions.length" class="td-facet-group">
          <div class="td-facet-title">按服务名筛选</div>
          <q-select
            v-model="selectedServices"
            :options="serviceOptions"
            dense
            outlined
            multiple
            use-chips
            emit-value
            map-options
            class="td-service-select"
            @update:model-value="runSearch()"
          />
        </div>
      </aside>

      <!-- 列表 -->
      <section ref="listEl" class="td-loglist">
        <div class="td-loglist-head">
          <span :title="`共 ${formatCount(result?.total ?? 0)} 条`">
            <template v-if="result">
              共 {{ formatCount(result.total) }} 条 · 已加载 {{ pageCount }} 页 · 扫描
              {{ result.scannedPartitions }} 个分区 · {{ result.durationMs }} ms
            </template>
            <template v-else>准备查询…</template>
          </span>
          <span class="td-loglist-hint">j/k 选择 · Enter 展开 · / 搜索 · r 刷新</span>
        </div>

        <div v-if="loading && !result" class="td-loglist-loading">
          <q-spinner size="20px" />
          <span>正在检索…</span>
        </div>

        <div v-else-if="result && result.items.length === 0" class="td-logempty">
          <q-icon name="search_off" size="34px" />
          <div class="td-logempty-title">
            {{ hasFilters ? '当前筛选没有匹配的日志' : '该时间范围没有日志' }}
          </div>
          <div class="td-logempty-desc">
            {{ hasFilters ? '试试放宽筛选条件、扩大时间范围，或清空关键词。' : '确认服务是否已接入，或把时间范围调大一些。' }}
          </div>
          <q-btn
            v-if="hasFilters"
            class="q-mt-sm"
            outline
            color="primary"
            label="清空筛选"
            no-caps
            @click="resetFilters"
          />
        </div>

        <template v-else-if="result">
          <div
            v-for="(item, index) in result.items"
            :key="item.logId"
            class="td-logrow"
            :data-row-index="index"
            :class="{
              'td-row-clickable': true,
              'td-row-error': item.level === 'Error' || item.level === 'Fatal',
              'td-row-warn': item.level === 'Warn',
              'td-row-active': index === activeIndex,
            }"
            @click="openRow(item, index)"
          >
            <span class="td-logrow-time td-mono">{{ formatClock(item.timestamp) }}</span>
            <LevelBadge :level="item.level" />
            <span class="td-logrow-service td-ellipsis" :title="item.service">{{ item.service }}</span>
            <span class="td-logrow-message td-ellipsis" :title="item.messagePreview ?? ''">
              {{ item.messagePreview || '（无正文）' }}
            </span>
            <q-btn
              v-if="item.traceId"
              flat
              dense
              round
              size="sm"
              icon="account_tree"
              color="primary"
              @click.stop="$router.push({ name: 'trace-detail', params: { traceId: item.traceId } })"
            >
              <q-tooltip>查看链路 {{ item.traceId.slice(0, 12) }}…</q-tooltip>
            </q-btn>
            <q-btn
              flat
              dense
              round
              size="sm"
              icon="content_copy"
              class="td-logrow-copy"
              @click.stop="copyRow(item)"
            >
              <q-tooltip>复制正文</q-tooltip>
            </q-btn>
          </div>

          <div class="td-loglist-foot">
            <template v-if="result.hasMore">
              <q-btn
                v-if="!reachedPageLimit"
                flat
                color="primary"
                :label="`加载更多（第 ${pageCount + 1}/${maxPages} 页）`"
                no-caps
                :loading="loading"
                @click="loadMore"
              />
              <div v-else class="td-loglist-limit">
                <q-icon name="info" size="14px" />
                <span>
                  已达单次上限 {{ maxPages }} 页（约 {{ formatCount(loadedItems.length) }} 条），请缩小时间范围后再加载
                </span>
                <q-btn flat dense size="sm" color="primary" label="缩小到最近 1 小时" no-caps @click="applyPreset(1)" />
              </div>
            </template>
            <span v-else class="td-loglist-end">已到底 · 共 {{ pageCount }} 页</span>
          </div>
        </template>
      </section>
    </div>

    <LogDetailDrawer
      :item="selectedLog"
      :keyword="keyword"
      @close="selectedLog = null"
      @filter="applyAttributeFilter"
    />

    <!-- 自定义时间范围 -->
    <q-dialog v-model="customOpen">
      <q-card style="width: 380px">
        <q-card-section>
          <div class="text-h6">自定义时间范围</div>
          <div class="td-dialog-hint">按本地时区填写；跨度最多 7 天，关键词检索最多 2 小时。</div>
        </q-card-section>

        <q-card-section class="q-gutter-y-md">
          <q-input v-model="customFrom" type="datetime-local" dense outlined label="开始" />
          <q-input v-model="customTo" type="datetime-local" dense outlined label="结束" />
        </q-card-section>

        <q-card-actions align="right">
          <q-btn flat label="取消" no-caps v-close-popup />
          <q-btn color="primary" label="应用" no-caps @click="applyCustomRange" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>

<style scoped>
.td-logs {
  display: flex;
  flex-direction: column;
  height: calc(100vh - 52px);
  min-height: 0;
}

.td-querybar {
  padding: 10px 12px 6px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.18);
}

.td-querybar-row {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}

.td-querybar-row + .td-querybar-row {
  margin-top: 6px;
}

.td-time-input {
  width: 200px;
}

.td-preset-select {
  width: 150px;
}

.td-keyword-input {
  flex: 1 1 320px;
  min-width: 240px;
}

.td-trace-input {
  width: 260px;
}

.td-querybar-meta {
  font-size: 11.5px;
  opacity: 0.6;
}

.td-chip-row {
  padding-top: 2px;
}

.td-logs-body {
  flex: 1;
  display: flex;
  min-height: 0;
}

.td-facets {
  width: 224px;
  flex: 0 0 auto;
  overflow-y: auto;
  padding: 10px 10px 20px;
  border-right: 1px solid rgba(128, 128, 128, 0.18);
}

.td-facet-group + .td-facet-group {
  margin-top: 16px;
}

.td-facet-title {
  margin-bottom: 6px;
  font-size: 11.5px;
  font-weight: 600;
  opacity: 0.7;
  text-transform: uppercase;
  letter-spacing: 0.04em;
}

.td-facet-item {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 3px 4px;
  border-radius: 4px;
  font-size: 12.5px;
  cursor: pointer;
}

.td-facet-item:hover {
  background: rgba(128, 128, 128, 0.1);
}

.td-facet-item--active {
  background: rgba(25, 118, 210, 0.1);
  font-weight: 600;
}

.td-facet-count {
  margin-left: auto;
  font-size: 11px;
  opacity: 0.6;
  font-variant-numeric: tabular-nums;
}

.td-facet-empty {
  font-size: 12px;
  opacity: 0.5;
}

.td-service-select {
  font-size: 12px;
}

.td-loglist {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  overflow-y: auto;
}

.td-loglist-head {
  position: sticky;
  top: 0;
  z-index: 1;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 6px 12px;
  font-size: 11.5px;
  opacity: 0.66;
  background: color-mix(in srgb, var(--q-primary) 4%, transparent);
  backdrop-filter: blur(4px);
  border-bottom: 1px solid rgba(128, 128, 128, 0.12);
}

/* 头部的统计文字可伸缩；窄视口下截断成一行，不竖排 */
.td-loglist-head > span:first-child {
  flex: 1 1 auto;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.td-loglist-hint {
  flex: 0 0 auto;
  white-space: nowrap;
  opacity: 0.8;
}

@media (max-width: 900px) {
  .td-loglist-hint {
    display: none;
  }
}

.td-loglist-loading {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 30px;
  font-size: 12.5px;
  opacity: 0.7;
}

.td-logrow {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 3px 12px;
  min-height: 26px;
  font-size: 12.5px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.08);
}

.td-logrow-time {
  flex: 0 0 96px;
  font-size: 11.5px;
  opacity: 0.72;
}

.td-logrow-service {
  flex: 0 0 130px;
  font-weight: 500;
}

.td-logrow-message {
  flex: 1;
  min-width: 0;
  opacity: 0.9;
}

.td-logrow-copy {
  opacity: 0;
}

.td-logrow:hover .td-logrow-copy {
  opacity: 0.7;
}

/* 键盘导航当前行 */
.td-row-active,
.td-row-active:hover {
  background: rgba(25, 118, 210, 0.14);
}

.td-loglist-foot {
  padding: 12px;
  text-align: center;
}

.td-loglist-limit {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  flex-wrap: wrap;
  font-size: 12px;
  opacity: 0.75;
}

.td-loglist-end {
  font-size: 11.5px;
  opacity: 0.5;
}

.td-logempty {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 60px 24px;
  text-align: center;
  opacity: 0.8;
}

.td-logempty-title {
  margin-top: 12px;
  font-size: 14px;
  font-weight: 600;
}

.td-logempty-desc {
  margin-top: 6px;
  font-size: 12.5px;
  opacity: 0.7;
  max-width: 420px;
  line-height: 1.6;
}

.td-dialog-hint {
  margin-top: 4px;
  font-size: 11.5px;
  opacity: 0.66;
  line-height: 1.6;
}
</style>
