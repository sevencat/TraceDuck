<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Notify } from 'quasar'

import { AbortedError, describeError, UnauthorizedError } from '@/api/client'
import { getTraceDetail } from '@/api/traces'
import type { TraceDetail, TraceSpan } from '@/api/types'
import SpanDetailPanel from '@/components/SpanDetailPanel.vue'
import TraceWaterfall from '@/components/TraceWaterfall.vue'
import { copyText, formatCount, formatLocalTime, formatMicros } from '@/utils/format'

/**
 * 链路详情（瀑布图）。设计文档 §10.6.2、§10.6.3。
 */
const route = useRoute()
const router = useRouter()

const traceId = computed(() => String(route.params.traceId ?? ''))
const detail = ref<TraceDetail | null>(null)
const loading = ref(false)
const errorText = ref('')
const selectedSpan = ref<TraceSpan | null>(null)

const from = computed(() => (typeof route.query.from === 'string' ? route.query.from : undefined))
const to = computed(() => (typeof route.query.to === 'string' ? route.query.to : undefined))

let controller: AbortController | null = null

async function load(): Promise<void> {
  controller?.abort()
  controller = new AbortController()

  loading.value = true
  errorText.value = ''

  try {
    detail.value = await getTraceDetail(traceId.value, from.value, to.value, controller.signal)

    // 默认选中根 Span：一进来就能看到入口节点的属性
    selectedSpan.value = detail.value.spans[0] ?? null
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

async function copyTraceId(): Promise<void> {
  const ok = await copyText(traceId.value)

  Notify.create({
    type: ok ? 'positive' : 'warning',
    message: ok ? 'TraceId 已复制' : '复制失败',
  })
}

/** 跳到日志页：带 traceId 与 trace 时间窗。 */
function openLogsPage(): void {
  const start = detail.value?.startTime ?? from.value
  const end = detail.value?.endTime ?? to.value

  void router.push({
    name: 'logs',
    query: {
      traceId: traceId.value,
      ...(start ? { from: start } : {}),
      ...(end ? { to: end } : {}),
    },
  })
}

/** 从关联日志跳到日志页：带 traceId + 时间窗，日志页会按 traceId 过滤。 */
function openLog(id: string): void {
  void copyText(id).then(() => {
    Notify.create({ type: 'info', message: '日志 ID 已复制，请在日志页按 TraceId 过滤查看完整上下文' })
  })
}

/** 回到列表时保留原查询参数。 */
function backToList(): void {
  void router.push({ name: 'traces', query: { ...(from.value ? { from: from.value } : {}), ...(to.value ? { to: to.value } : {}) } })
}

/** 定位第一个错误 Span。 */
function locateFirstError(): void {
  const errorSpan = detail.value?.spans.find((span) => span.hasError)

  if (errorSpan) {
    selectedSpan.value = errorSpan
  }
}

onMounted(() => void load())
</script>

<template>
  <q-page class="td-trace-detail">
    <div class="td-detail-top">
      <div class="td-detail-breadcrumb">
        <q-btn flat dense size="sm" icon="arrow_back" label="链路列表" no-caps @click="backToList" />
      </div>

      <div class="td-detail-actions">
        <q-btn flat dense size="sm" icon="refresh" label="刷新" no-caps :loading="loading" @click="load" />
        <q-btn
          v-if="detail && detail.errorCount > 0"
          flat
          dense
          size="sm"
          icon="error"
          label="定位第一个错误"
          no-caps
          color="negative"
          @click="locateFirstError"
        />
        <q-btn flat dense size="sm" icon="article" label="在日志中查看" no-caps @click="openLogsPage" />
      </div>
    </div>

    <q-banner v-if="errorText" dense class="bg-negative text-white q-ma-sm" rounded>
      {{ errorText }}
      <template #action>
        <q-btn flat dense label="重试" no-caps @click="load" />
        <q-btn flat dense label="返回列表" no-caps @click="backToList" />
      </template>
    </q-banner>

    <template v-if="detail">
      <!-- 摘要卡 -->
      <div class="td-summary">
        <div class="td-summary-main">
          <div class="td-summary-title">
            <span class="td-mono">{{ detail.rootService ?? '—' }}</span>
            <span class="td-summary-op td-mono">{{ detail.rootOperation ?? '—' }}</span>
            <q-badge v-if="detail.errorCount > 0" color="negative">
              {{ detail.errorCount }} 错误
            </q-badge>
            <q-badge v-if="detail.incomplete" color="grey-7">未完整</q-badge>
            <q-badge v-if="detail.truncated" color="warning" text-color="black">已截断</q-badge>
          </div>

          <div class="td-summary-facts">
            <span>
              TraceId
              <span class="td-mono td-summary-traceid">{{ traceId }}</span>
              <q-btn flat dense round size="xs" icon="content_copy" @click="copyTraceId" />
            </span>
            <span>总耗时 <b>{{ formatMicros(detail.totalDurationUs) }}</b></span>
            <span>Span <b>{{ formatCount(detail.spanCount) }}</b></span>
            <span>服务 <b>{{ detail.services.length }}</b></span>
            <span>开始 {{ formatLocalTime(detail.startTime) }}</span>
          </div>
        </div>

        <div class="td-summary-services">
          <q-chip v-for="service in detail.services" :key="service" dense square outline color="primary">
            {{ service }}
          </q-chip>
        </div>
      </div>

      <!-- 警告 -->
      <div v-if="detail.warnings?.length" class="td-detail-warnings">
        <div v-for="warning in detail.warnings" :key="warning" class="td-detail-warning">
          <q-icon name="warning" size="13px" color="warning" />
          <span>{{ warning }}</span>
        </div>
      </div>

      <!-- 瀑布 + 详情 -->
      <div class="td-detail-body">
        <TraceWaterfall
          v-if="detail.spans.length > 0"
          :spans="detail.spans"
          :total-duration-us="detail.totalDurationUs"
          :selected-span-id="selectedSpan?.spanId ?? null"
          :loading="loading"
          @select="selectedSpan = $event"
        />

        <div v-else class="td-detail-empty">
          <q-icon name="info" size="32px" />
          <div class="td-detail-empty-title">没有读到 Span 明细</div>
          <div class="td-detail-empty-desc">
            {{
              detail.incomplete
                ? '该链路可能已过保留期，或 Span 尚未刷盘。'
                : '汇总表有记录，但对应时间的 Span 分区里没有数据。'
            }}
          </div>
        </div>

        <div class="td-detail-panel">
          <SpanDetailPanel
            :span="selectedSpan"
            :logs="detail.logs"
            :logs-truncated="detail.logsTruncated"
            @open-log="openLog"
            @open-logs-page="openLogsPage"
          />
        </div>
      </div>
    </template>

    <div v-else-if="loading" class="td-detail-loading">
      <q-spinner size="24px" />
      <span>正在读取链路…</span>
    </div>
  </q-page>
</template>

<style scoped>
.td-trace-detail {
  display: flex;
  flex-direction: column;
  height: calc(100vh - 52px);
  min-height: 0;
}

.td-detail-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 6px 10px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.16);
  flex: 0 0 auto;
}

.td-detail-actions {
  display: flex;
  align-items: center;
  gap: 4px;
}

.td-summary {
  padding: 8px 12px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.16);
  flex: 0 0 auto;
}

.td-summary-title {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  font-size: 13.5px;
  font-weight: 600;
}

.td-summary-op {
  font-weight: 400;
  opacity: 0.85;
}

.td-summary-facts {
  display: flex;
  align-items: center;
  gap: 16px;
  flex-wrap: wrap;
  margin-top: 4px;
  font-size: 11.5px;
  opacity: 0.75;
}

.td-summary-facts b {
  font-variant-numeric: tabular-nums;
}

.td-summary-traceid {
  margin-left: 4px;
  font-size: 11px;
  opacity: 0.9;
}

.td-summary-services {
  display: flex;
  gap: 6px;
  flex-wrap: wrap;
  margin-top: 6px;
}

.td-detail-warnings {
  padding: 4px 12px;
  background: color-mix(in srgb, var(--q-warning) 11%, transparent);
  flex: 0 0 auto;
}

.td-detail-warning {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 11.5px;
}

.td-detail-body {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}

.td-detail-panel {
  flex: 0 0 40%;
  min-height: 160px;
  max-height: 45%;
  border-top: 1px solid rgba(128, 128, 128, 0.2);
  overflow: hidden;
}

.td-detail-empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 6px;
  flex: 1;
  padding: 40px;
  text-align: center;
  opacity: 0.7;
}

.td-detail-empty-title {
  font-size: 14px;
  font-weight: 600;
}

.td-detail-empty-desc {
  font-size: 12.5px;
  opacity: 0.8;
  max-width: 420px;
  line-height: 1.6;
}

.td-detail-loading {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 40px;
  font-size: 12.5px;
  opacity: 0.7;
}
</style>
