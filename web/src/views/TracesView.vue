<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'

import { describeError, AbortedError, UnauthorizedError } from '@/api/client'
import { getMetadata, getOperations } from '@/api/admin'
import { searchTraces } from '@/api/traces'
import type { TraceListItem, TraceSearchResponse } from '@/api/types'
import { usePreferencesStore, timePresets } from '@/stores/preferences'
import { formatCount, formatLocalTime, formatMicros } from '@/utils/format'
import { parseUrlTime, rangeFromPreset, toUrlTime } from '@/utils/time'

/**
 * 链路列表页。设计文档 §10.6.1。
 *
 * 与日志页不同：这里只查 traces 汇总表，不扫 Span 明细，因此响应更快；
 * 带 Tag 过滤时会走"候选 + 二次扫描"，服务端会给出 warnings 提示。
 */
const route = useRoute()
const router = useRouter()
const preferences = usePreferencesStore()

const from = ref(toUrlTime(new Date(Date.now() - 3600_000)))
const to = ref(toUrlTime(new Date()))

const selectedService = ref<string | null>(null)
const operation = ref('')
const minDurationMs = ref<number | null>(null)
const onlyError = ref(false)
const tagKey = ref('')
const tagValue = ref('')

/** 服务与操作名下拉（来自 /api/metadata，10 秒缓存）。 */
const serviceOptions = ref<{ label: string; value: string }[]>([])
const operationOptions = ref<{ label: string; value: string }[]>([])
const loadingOperations = ref(false)

const result = ref<TraceSearchResponse | null>(null)
const loading = ref(false)
const errorText = ref('')

/** 累计加载（"加载更多"）。 */
const items = ref<TraceListItem[]>([])
let cursor: string | null = null
let controller: AbortController | null = null

/** 当前页最大耗时，用于画对比条。 */
const maxDuration = computed(() =>
  items.value.reduce((max, item) => Math.max(max, item.durationUs), 1),
)

const hasFilters = computed(
  () =>
    !!selectedService.value ||
    !!operation.value.trim() ||
    (minDurationMs.value ?? 0) > 0 ||
    onlyError.value ||
    (!!tagKey.value.trim() && !!tagValue.value.trim()),
)

function readFromUrl(): void {
  const query = route.query
  const urlFrom = parseUrlTime(query.from)
  const urlTo = parseUrlTime(query.to)

  if (urlFrom && urlTo) {
    from.value = urlFrom
    to.value = urlTo
  }

  selectedService.value = typeof query.service === 'string' ? query.service : null
  operation.value = typeof query.operation === 'string' ? query.operation : ''
  onlyError.value = query.onlyError === 'true'

  const min = Number(query.minDurationMs)

  minDurationMs.value = Number.isFinite(min) && min > 0 ? min : null

  tagKey.value = typeof query.tagKey === 'string' ? query.tagKey : ''
  tagValue.value = typeof query.tagValue === 'string' ? query.tagValue : ''
}

function writeToUrl(): void {
  const query: Record<string, string> = { from: from.value, to: to.value }

  if (selectedService.value) {
    query.service = selectedService.value
  }

  if (operation.value.trim()) {
    query.operation = operation.value.trim()
  }

  if ((minDurationMs.value ?? 0) > 0) {
    query.minDurationMs = String(minDurationMs.value)
  }

  if (onlyError.value) {
    query.onlyError = 'true'
  }

  if (tagKey.value.trim() && tagValue.value.trim()) {
    query.tagKey = tagKey.value.trim()
    query.tagValue = tagValue.value.trim()
  }

  void router.replace({ name: 'traces', query })
}

async function runSearch(append = false): Promise<void> {
  controller?.abort()
  controller = new AbortController()

  loading.value = true
  errorText.value = ''

  if (!append) {
    cursor = null
    items.value = []
  }

  const tag = tagKey.value.trim() && tagValue.value.trim()
    ? { key: tagKey.value.trim(), value: tagValue.value.trim(), op: 'eq' as const }
    : null

  try {
    const response = await searchTraces(
      {
        from: from.value,
        to: to.value,
        service: selectedService.value || null,
        operation: operation.value.trim() || null,
        minDurationMs: (minDurationMs.value ?? 0) > 0 ? minDurationMs.value : null,
        onlyError: onlyError.value,
        tag,
        sort: 'startTimeDesc',
        pageSize: 50,
        cursor: append ? cursor : null,
      },
      controller.signal,
    )

    items.value = append ? [...items.value, ...response.items] : response.items
    result.value = response
    cursor = response.nextCursor ?? null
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

function applyPreset(index: number): void {
  const preset = timePresets[index]

  if (!preset) {
    return
  }

  preferences.setPreset(index)

  const range = rangeFromPreset(preset.ms)
  from.value = range.from
  to.value = range.to

  void loadMetadata()
  void runSearch()
}

/**
 * 加载服务下拉；选了服务再加载该服务的操作名。
 *
 * 操作名依赖服务（跨服务的操作名混在一起没有意义），因此未选服务时清空并禁用。
 */
async function loadMetadata(): Promise<void> {
  try {
    const metadata = await getMetadata(from.value, to.value, true)

    serviceOptions.value = metadata.services.map((service) => ({
      label: `${service.name} (${formatCount(service.count)})`,
      value: service.name,
    }))
  } catch (error) {
    if (!(error instanceof AbortedError)) {
      console.warn('加载服务列表失败', describeError(error))
    }
  }

  await loadOperations()
}

async function loadOperations(): Promise<void> {
  const service = selectedService.value

  if (!service) {
    operationOptions.value = []
    return
  }

  loadingOperations.value = true

  try {
    const response = await getOperations(from.value, to.value, service)

    operationOptions.value = response.operations.map((item) => ({
      label: `${item.name} (${formatCount(item.count)})`,
      value: item.name,
    }))
  } catch (error) {
    if (!(error instanceof AbortedError)) {
      console.warn('加载操作名失败', describeError(error))
    }

    operationOptions.value = []
  } finally {
    loadingOperations.value = false
  }
}

/** 切换服务：清空已选操作名并重新加载。 */
function onServiceChanged(): void {
  operation.value = ''
  void loadOperations()
  void runSearch()
}

function resetFilters(): void {
  selectedService.value = null
  operation.value = ''
  minDurationMs.value = null
  onlyError.value = false
  tagKey.value = ''
  tagValue.value = ''
  operationOptions.value = []
  void runSearch()
}

function openTrace(item: TraceListItem): void {
  // 带上时间窗作加速提示；服务端仍会校验并在保留期内兜底
  void router.push({
    name: 'trace-detail',
    params: { traceId: item.traceId },
    query: { from: from.value, to: to.value },
  })
}

/** 耗时条的宽度百分比（相对当前页最大值）。 */
function barWidth(item: TraceListItem): string {
  return `${Math.max(2, (item.durationUs / maxDuration.value) * 100)}%`
}

watch(
  () => preferences.autoRefreshSeconds,
  (seconds) => {
    if (seconds > 0 && !loading.value) {
      void runSearch()
    }
  },
)

onMounted(() => {
  readFromUrl()

  // 下拉与列表并行加载：下拉失败不该挡住主查询
  void loadMetadata()
  void runSearch()
})
</script>

<template>
  <q-page class="td-traces">
    <div class="td-querybar">
      <div class="td-querybar-row">
        <q-input
          :model-value="`${formatLocalTime(from).slice(5, 19)} ~ ${formatLocalTime(to).slice(5, 19)}`"
          dense
          outlined
          readonly
          class="td-time-input"
          label="时间范围（本地）"
        />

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

        <q-select
          v-model="selectedService"
          :options="serviceOptions"
          dense
          outlined
          clearable
          use-input
          emit-value
          map-options
          input-debounce="200"
          class="td-service-select"
          label="根服务"
          placeholder="全部服务"
          @update:model-value="onServiceChanged"
        >
          <template #no-option>
            <q-item>
              <q-item-section class="text-grey">没有匹配的服务</q-item-section>
            </q-item>
          </template>
        </q-select>

        <q-select
          v-model="operation"
          :options="operationOptions"
          dense
          outlined
          clearable
          use-input
          emit-value
          map-options
          input-debounce="200"
          class="td-op-select"
          label="操作名"
          :disable="!selectedService"
          :loading="loadingOperations"
          :hint="selectedService ? undefined : '先选服务'"
          hide-hint
          placeholder="全部操作"
          @update:model-value="runSearch()"
        >
          <template #no-option>
            <q-item>
              <q-item-section class="text-grey">
                {{ selectedService ? '没有匹配的操作名' : '先选服务' }}
              </q-item-section>
            </q-item>
          </template>
        </q-select>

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

        <q-btn flat label="重置" no-caps class="td-nowrap-btn" :disable="!hasFilters" @click="resetFilters" />
      </div>

      <div class="td-querybar-row">
        <q-input
          v-model.number="minDurationMs"
          type="number"
          dense
          outlined
          class="td-min-duration"
          label="最小耗时"
          suffix="ms"
          min="0"
          @keyup.enter="runSearch()"
        />

        <q-checkbox v-model="onlyError" dense label="仅看异常" @update:model-value="runSearch()" />

        <q-input
          v-model="tagKey"
          dense
          outlined
          clearable
          class="td-tag-key"
          placeholder="Tag Key（如 order.id）"
          @keyup.enter="runSearch()"
        />

        <q-input
          v-model="tagValue"
          dense
          outlined
          clearable
          class="td-tag-value"
          placeholder="Tag Value"
          @keyup.enter="runSearch()"
        />

        <span class="td-querybar-hint">Tag 过滤会扩大扫描范围（最多 2000 条候选）</span>
      </div>
    </div>

    <q-banner v-if="errorText" dense class="bg-negative text-white q-ma-sm" rounded>
      {{ errorText }}
      <template #action>
        <q-btn flat dense label="重试" no-caps @click="runSearch()" />
      </template>
    </q-banner>

    <div v-if="result?.warnings?.length" class="td-warn-row">
      <q-icon name="info" size="14px" />
      <span v-for="warning in result.warnings" :key="warning">{{ warning }}</span>
    </div>

    <div class="td-list-head">
      <template v-if="result">
        共 {{ formatCount(result.total) }}{{ result.totalIsExact ? '' : '（约）' }} 条 ·
        {{ result.scannedDays.length }} 个日文件 · {{ result.durationMs }} ms
      </template>
      <template v-else>准备查询…</template>
    </div>

    <div v-if="loading && items.length === 0" class="td-list-loading">
      <q-spinner size="20px" />
      <span>正在检索…</span>
    </div>

    <div v-else-if="result && items.length === 0" class="td-list-empty">
      <q-icon name="account_tree" size="36px" />
      <div class="td-list-empty-title">
        {{ hasFilters ? '当前筛选没有匹配的链路' : '该时间范围没有链路' }}
      </div>
      <div class="td-list-empty-desc">
        {{ hasFilters ? '试试放宽筛选条件，或清空 Tag 过滤。' : '确认服务已上报 OTLP Traces，或扩大时间范围。' }}
      </div>
      <q-btn v-if="hasFilters" class="q-mt-sm" outline color="primary" label="清空筛选" no-caps @click="resetFilters" />
    </div>

    <div v-else class="td-trace-table">
      <div class="td-trace-row td-trace-row--head">
        <span />
        <span>根服务</span>
        <span>操作</span>
        <span>开始时间</span>
        <span>总耗时</span>
        <span>Span</span>
      </div>

      <div
        v-for="item in items"
        :key="item.traceId"
        class="td-trace-row td-row-clickable"
        :class="{ 'td-row-error': item.hasError }"
        @click="openTrace(item)"
      >
        <span class="td-trace-status">
          <q-icon v-if="item.hasError" name="error" size="14px" color="negative" />
          <q-icon v-else name="check_circle" size="13px" color="positive" />
        </span>

        <span class="td-ellipsis" :title="item.rootService ?? ''">{{ item.rootService ?? '—' }}</span>

        <span class="td-ellipsis td-mono" :title="item.rootOperation ?? ''">
          {{ item.rootOperation ?? '—' }}
          <q-badge v-if="item.incomplete" color="grey-7" class="q-ml-xs">未完整</q-badge>
        </span>

        <span class="td-mono td-trace-time">{{ formatLocalTime(item.startTime).slice(5) }}</span>

        <span class="td-trace-duration">
          <span class="td-trace-duration-text">{{ formatMicros(item.durationUs) }}</span>
          <span class="td-trace-bar-wrap">
            <span
              class="td-trace-bar"
              :class="{ 'td-trace-bar--error': item.hasError }"
              :style="{ width: barWidth(item) }"
            />
          </span>
        </span>

        <span class="td-trace-spans">
          {{ formatCount(item.spanCount) }}
          <span v-if="item.errorCount > 0" class="td-trace-errors">/ {{ item.errorCount }} 错误</span>        </span>
      </div>

      <div class="td-list-foot">
        <q-btn
          v-if="result?.hasMore"
          flat
          color="primary"
          label="加载更多"
          no-caps
          :loading="loading"
          @click="runSearch(true)"
        />
        <span v-else class="td-list-end">已到底</span>
      </div>
    </div>

    <div class="td-querybar-hint td-traces-foot">
      点任意一行打开瀑布图；按住 Ctrl 点击可在新标签页打开。
    </div>
  </q-page>
</template>

<style scoped>
.td-traces {
  display: flex;
  flex-direction: column;
  height: calc(100vh - 52px);
  min-height: 0;
  overflow-y: auto;
}

.td-querybar {
  padding: 10px 12px 6px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.18);
  flex: 0 0 auto;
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

.td-querybar-hint {
  font-size: 11.5px;
  opacity: 0.6;
}

.td-time-input {
  width: 200px;
}

.td-preset-select {
  width: 150px;
}

.td-service-select {
  width: 190px;
}

.td-op-select {
  width: 220px;
}

.td-min-duration {
  width: 130px;
}

.td-tag-key {
  width: 190px;
}

.td-tag-value {
  width: 150px;
}

.td-warn-row {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 4px 12px;
  font-size: 11.5px;
  background: color-mix(in srgb, var(--q-warning) 12%, transparent);
}

.td-list-head {
  padding: 6px 12px;
  font-size: 11.5px;
  opacity: 0.66;
  flex: 0 0 auto;
}

.td-list-loading {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 30px;
  font-size: 12.5px;
  opacity: 0.7;
}

.td-list-empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 60px 24px;
  text-align: center;
  opacity: 0.8;
}

.td-list-empty-title {
  margin-top: 12px;
  font-size: 14px;
  font-weight: 600;
}

.td-list-empty-desc {
  margin-top: 6px;
  font-size: 12.5px;
  opacity: 0.7;
  max-width: 400px;
  line-height: 1.6;
}

.td-trace-table {
  flex: 1;
  min-height: 0;
}

.td-trace-row {
  display: grid;
  grid-template-columns: 20px minmax(90px, 130px) minmax(120px, 1.6fr) 118px minmax(120px, 1fr) minmax(72px, auto);
  align-items: center;
  gap: 8px;
  padding: 4px 12px;
  font-size: 12.5px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.08);
  min-height: 30px;
}

.td-trace-row--head {
  font-size: 11px;
  font-weight: 600;
  opacity: 0.62;
  background: color-mix(in srgb, var(--q-primary) 4%, transparent);
  position: sticky;
  top: 0;
  z-index: 1;
}

.td-trace-status {
  display: flex;
  align-items: center;
}

.td-trace-time {
  font-size: 11.5px;
  opacity: 0.78;
}

.td-trace-duration {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.td-trace-duration-text {
  flex: 0 0 auto;
  width: 62px;
  font-variant-numeric: tabular-nums;
  font-size: 11.5px;
}

.td-trace-bar-wrap {
  flex: 1;
  height: 6px;
  min-width: 0;
  background: rgba(128, 128, 128, 0.13);
  border-radius: 3px;
  overflow: hidden;
}

.td-trace-bar {
  display: block;
  height: 100%;
  background: var(--q-primary);
  border-radius: 3px;
}

.td-trace-bar--error {
  background: var(--q-negative);
}

.td-trace-spans {
  font-size: 11.5px;
  opacity: 0.8;
}

.td-trace-errors {
  color: var(--q-negative);
}

.td-list-foot {
  padding: 12px;
  text-align: center;
}

.td-list-end {
  font-size: 11.5px;
  opacity: 0.5;
}

.td-traces-foot {
  padding: 8px 12px 14px;
}
</style>
