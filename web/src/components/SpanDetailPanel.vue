<script setup lang="ts">
import { computed, ref } from 'vue'
import { Notify } from 'quasar'

import type { TraceSpan } from '@/api/types'
import { copyText, formatLocalTime, formatMicros } from '@/utils/format'

/**
 * Span 详情面板。设计文档 §10.6.4。
 *
 * 三个 tab：属性 / 事件 / 关联日志。关联日志由父组件传入（已按 trace_id 查好），
 * 这里只负责"当前 Span 优先"的排序与高亮。
 */
interface Props {
  /** 选中的 Span；null 时不显示。 */
  span: TraceSpan | null
  /** 该 trace 的关联日志。 */
  logs: { logId: string; timestamp: string; level: string; service: string; spanId?: string | null; messagePreview?: string | null }[]
  /** 日志是否被截断。 */
  logsTruncated?: boolean
}

const props = withDefaults(defineProps<Props>(), {
  logsTruncated: false,
})

const emit = defineEmits<{
  /** 点击关联日志 → 打开日志抽屉（由父组件处理）。 */
  openLog: [logId: string]
  /** 跳到日志页查看全部。 */
  openLogsPage: []
}>()

const tab = ref<'attributes' | 'events' | 'logs'>('attributes')

const attributeEntries = computed(() => Object.entries(props.span?.attributes ?? {}))

/** 事件：后端存的是 JSON 数组文本，解析失败时退回原文展示。 */
const parsedEvents = computed(() => {
  const raw = props.span?.events

  if (!raw) {
    return []
  }

  try {
    const parsed = JSON.parse(raw)

    if (!Array.isArray(parsed)) {
      return []
    }

    return parsed as { name?: string; time?: string; attributes?: Record<string, string> }[]
  } catch {
    return []
  }
})

/** 关联日志：当前 Span 的排前面。 */
const sortedLogs = computed(() =>
  [...props.logs].sort((left, right) => {
    const leftMatch = left.spanId === props.span?.spanId ? 0 : 1
    const rightMatch = right.spanId === props.span?.spanId ? 0 : 1

    return leftMatch - rightMatch
  }),
)

const matchedLogCount = computed(
  () => props.logs.filter((log) => log.spanId === props.span?.spanId).length,
)

async function copy(text: string, label: string): Promise<void> {
  const ok = await copyText(text)

  Notify.create({
    type: ok ? 'positive' : 'warning',
    message: ok ? `${label}已复制` : '复制失败，请手动选中复制',
  })
}
</script>

<template>
  <div v-if="span" class="td-span-panel">
    <div class="td-span-head">
      <div class="td-span-head-main">
        <span class="td-span-op" :class="{ 'td-span-op--error': span.hasError }">
          <q-icon v-if="span.hasError" name="error" size="14px" color="negative" class="q-mr-xs" />
          {{ span.operation }}
        </span>
        <q-badge :color="span.hasError ? 'negative' : span.status === 'Ok' ? 'positive' : 'grey-7'">
          {{ span.status }}
        </q-badge>
        <q-badge outline color="grey-7">{{ span.kind }}</q-badge>
        <span class="td-span-dim">{{ span.service }}</span>
      </div>

      <div class="td-span-head-actions">
        <q-btn flat dense size="sm" icon="content_copy" label="SpanId" no-caps class="td-nowrap-btn"
          @click="copy(span.spanId, 'SpanId')" />
      </div>
    </div>

    <div class="td-span-meta">
      <span>开始 {{ formatLocalTime(span.startTime) }}</span>
      <span>偏移 +{{ formatMicros(span.offsetUs) }}</span>
      <span>耗时 {{ formatMicros(span.durationUs) }}</span>
      <span v-if="span.statusMessage" class="td-span-status-msg">{{ span.statusMessage }}</span>
    </div>

    <q-tabs v-model="tab" dense align="left" narrow-indicator class="td-span-tabs">
      <q-tab name="attributes" :label="`属性 ${attributeEntries.length || ''}`" />
      <q-tab name="events" :label="`事件 ${parsedEvents.length || ''}`" />
      <q-tab name="logs" :label="`关联日志 ${matchedLogCount || ''}`" />
    </q-tabs>

    <div class="td-span-content">
      <q-tab-panels v-model="tab" animated class="td-span-panels">
        <q-tab-panel name="attributes" class="td-span-panel-body">
          <table v-if="attributeEntries.length" class="td-attr-table td-mono">
            <tbody>
              <tr v-for="[key, value] in attributeEntries" :key="key">
                <td class="td-attr-key">{{ key }}</td>
                <td class="td-attr-value">{{ value }}</td>
              </tr>
            </tbody>
          </table>
          <div v-else class="td-span-empty">该 Span 没有属性</div>
        </q-tab-panel>

        <q-tab-panel name="events" class="td-span-panel-body">
          <template v-if="parsedEvents.length">
            <div v-for="(event, index) in parsedEvents" :key="index" class="td-event">
              <div class="td-event-head">
                <span class="td-event-name">{{ event.name || '(unnamed)' }}</span>
                <span v-if="event.time" class="td-event-time td-mono">
                  {{ formatLocalTime(event.time) }}
                </span>
              </div>

              <table v-if="event.attributes && Object.keys(event.attributes).length" class="td-attr-table td-mono">
                <tbody>
                  <tr v-for="[key, value] in Object.entries(event.attributes)" :key="key">
                    <td class="td-attr-key">{{ key }}</td>
                    <td class="td-attr-value">
                      <pre v-if="key.includes('stacktrace')" class="td-event-stack">{{ value }}</pre>
                      <span v-else>{{ value }}</span>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
          </template>
          <div v-else class="td-span-empty">该 Span 没有事件</div>
        </q-tab-panel>

        <q-tab-panel name="logs" class="td-span-panel-body">
          <div class="td-logs-toolbar">
            <span class="td-span-dim td-logs-toolbar-text">
              共 {{ logs.length }} 条{{ logsTruncated ? '（已截断）' : '' }}，
              {{ matchedLogCount }} 条属于当前 Span
            </span>
            <q-btn flat dense size="sm" label="在日志页查看全部" no-caps class="td-nowrap-btn" @click="emit('openLogsPage')" />
          </div>

          <div v-if="sortedLogs.length" class="td-log-mini-list">
            <div
              v-for="log in sortedLogs"
              :key="log.logId"
              class="td-log-mini"
              :class="{ 'td-log-mini--match': log.spanId === span.spanId }"
              @click="emit('openLog', log.logId)"
            >
              <span class="td-log-mini-time td-mono">{{ formatLocalTime(log.timestamp).slice(11) }}</span>
              <span class="td-log-mini-level" :class="`td-log-mini-level--${log.level.toLowerCase()}`">
                {{ log.level }}
              </span>
              <span class="td-log-mini-service td-ellipsis">{{ log.service }}</span>
              <span class="td-log-mini-message td-ellipsis">{{ log.messagePreview || '（无正文）' }}</span>
              <q-badge v-if="log.spanId === span.spanId" color="primary" class="td-log-mini-badge">匹配</q-badge>
            </div>
          </div>
          <div v-else class="td-span-empty">该链路没有关联日志</div>
        </q-tab-panel>
      </q-tab-panels>
    </div>
  </div>

  <div v-else class="td-span-placeholder">
    <q-icon name="touch_app" size="28px" />
    <div>点击左侧任意 Span 查看详情</div>
    <div class="td-span-placeholder-hint">属性、事件与关联日志都会显示在这里</div>
  </div>
</template>

<style scoped>
.td-span-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
}

.td-span-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 12px 4px;
}

.td-span-head-main {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  font-size: 13px;
}

.td-span-op {
  font-weight: 600;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.td-span-op--error {
  color: var(--q-negative);
}

.td-span-dim {
  font-size: 11.5px;
  opacity: 0.62;
}

.td-span-head-actions {
  flex: 0 0 auto;
}

.td-span-meta {
  display: flex;
  gap: 14px;
  flex-wrap: wrap;
  padding: 0 12px 6px;
  font-size: 11.5px;
  opacity: 0.72;
}

.td-span-status-msg {
  color: var(--q-negative);
}

.td-span-tabs {
  border-bottom: 1px solid rgba(128, 128, 128, 0.18);
}

.td-span-content {
  flex: 1;
  min-height: 0;
}

.td-span-panels {
  height: 100%;
}

.td-span-panel-body {
  padding: 8px 12px 14px;
  height: 100%;
  overflow: auto;
}

.td-span-empty {
  padding: 22px 0;
  text-align: center;
  font-size: 12.5px;
  opacity: 0.6;
}

.td-span-placeholder {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 6px;
  height: 100%;
  padding: 30px;
  font-size: 12.5px;
  opacity: 0.55;
  text-align: center;
}

.td-span-placeholder-hint {
  font-size: 11.5px;
  opacity: 0.8;
}

.td-attr-table {
  width: 100%;
  border-collapse: collapse;
  font-size: 12px;
}

.td-attr-table td {
  padding: 4px 6px;
  border-bottom: 1px dashed rgba(128, 128, 128, 0.16);
  vertical-align: top;
}

.td-attr-key {
  width: 36%;
  opacity: 0.72;
  word-break: break-all;
}

.td-attr-value {
  word-break: break-all;
}

.td-event + .td-event {
  margin-top: 12px;
}

.td-event-head {
  display: flex;
  align-items: baseline;
  gap: 10px;
  margin-bottom: 4px;
}

.td-event-name {
  font-size: 12.5px;
  font-weight: 600;
}

.td-event-time {
  font-size: 11px;
  opacity: 0.65;
}

.td-event-stack {
  margin: 0;
  padding: 8px 10px;
  border-radius: 4px;
  background: color-mix(in srgb, var(--q-negative) 8%, transparent);
  white-space: pre-wrap;
  word-break: break-word;
  font-size: 11.5px;
  line-height: 1.55;
}

.td-logs-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 6px;
  flex-wrap: wrap;
}

.td-logs-toolbar-text {
  min-width: 0;
}

.td-log-mini-list {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.td-log-mini {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 3px 6px;
  border-radius: 3px;
  font-size: 12px;
  cursor: pointer;
}

.td-log-mini:hover {
  background: rgba(128, 128, 128, 0.1);
}

.td-log-mini--match {
  background: rgba(25, 118, 210, 0.1);
}

.td-log-mini-time {
  flex: 0 0 auto;
  font-size: 11px;
  opacity: 0.7;
}

.td-log-mini-level {
  flex: 0 0 auto;
  font-size: 10.5px;
  font-weight: 600;
  padding: 0 5px;
  border-radius: 3px;
}

.td-log-mini-level--error,
.td-log-mini-level--fatal {
  background: var(--q-negative);
  color: #fff;
}

.td-log-mini-level--warn {
  background: var(--q-warning);
  color: #000;
}

.td-log-mini-level--info {
  background: var(--q-primary);
  color: #fff;
}

.td-log-mini-level--debug,
.td-log-mini-level--trace {
  background: rgba(128, 128, 128, 0.4);
}

.td-log-mini-service {
  flex: 0 0 auto;
  max-width: 100px;
  opacity: 0.72;
}

.td-log-mini-message {
  flex: 1;
  min-width: 0;
}

.td-log-mini-badge {
  flex: 0 0 auto;
}
</style>
