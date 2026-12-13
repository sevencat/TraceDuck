<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Notify } from 'quasar'

import { getLogDetail } from '@/api/admin'
import { describeError } from '@/api/client'
import type { LogDetail, LogListItem } from '@/api/types'
import HighlightText from '@/components/HighlightText.vue'
import LevelBadge from '@/components/LevelBadge.vue'
import { copyText, formatLocalTime } from '@/utils/format'
import { countMatches } from '@/utils/highlight'

/**
 * 日志详情抽屉。设计文档 §10.5.6。
 *
 * 列表只带正文预览与 hasException，完整正文与堆栈按需拉取 `/api/logs/{id}`，
 * 避免列表响应过大。
 */
const props = defineProps<{
  /** 选中的列表项。 */
  item: LogListItem | null
  /** 当前查询的关键词，用于正文/异常高亮。 */
  keyword?: string | null
}>()

const emit = defineEmits<{
  close: []
  /** 点击属性值上的"过滤/排除"。 */
  filter: [payload: { key: string; value: string; exclude: boolean }]
}>()

const detail = ref<LogDetail | null>(null)
const loading = ref(false)
const errorText = ref('')
const tab = ref<'message' | 'exception' | 'attributes' | 'raw'>('message')

const open = computed(() => props.item !== null)

watch(
  () => props.item,
  async (item) => {
    detail.value = null
    errorText.value = ''

    if (!item) {
      return
    }

    // 有异常时默认停在异常页，排障最常看的就这个
    tab.value = item.hasException ? 'exception' : 'message'
    loading.value = true

    try {
      detail.value = await getLogDetail(item.logId, item.timestamp)
    } catch (error) {
      errorText.value = describeError(error)
    } finally {
      loading.value = false
    }
  },
  { immediate: true },
)

const attributeEntries = computed(() => Object.entries(detail.value?.attributes ?? {}))
const resourceEntries = computed(() => Object.entries(detail.value?.resource ?? {}))

/** 原始 JSON（折叠视图用）。 */
const rawJson = computed(() => (detail.value ? JSON.stringify(detail.value, null, 2) : ''))

/** 当前关键词在正文 / 异常里的命中次数，用于提示"高亮了几处"。 */
const messageMatchCount = computed(() => countMatches(detail.value?.message ?? '', props.keyword))
const exceptionMatchCount = computed(() => countMatches(detail.value?.exception ?? '', props.keyword))

async function copy(text: string, label: string): Promise<void> {
  const ok = await copyText(text)

  Notify.create({
    type: ok ? 'positive' : 'warning',
    message: ok ? `${label}已复制` : '复制失败，请手动选中复制',
  })
}
</script>

<template>
  <q-dialog :model-value="open" position="right" full-height @update:model-value="emit('close')">
    <q-card class="td-drawer">
      <div v-if="item" class="td-drawer-body">
        <div class="td-drawer-head">
          <div class="td-drawer-head-main">
            <LevelBadge :level="item.level" />
            <span class="td-mono">{{ formatLocalTime(item.timestamp) }}</span>
          </div>
          <q-btn flat dense round icon="close" @click="emit('close')" />
        </div>

        <div class="td-drawer-meta">
          <span>{{ item.service }}</span>
          <span v-if="item.environment" class="td-drawer-dim">· {{ item.environment }}</span>
          <span v-if="item.logger" class="td-drawer-dim td-ellipsis" :title="item.logger">
            · {{ item.logger }}
          </span>
        </div>

        <div class="td-drawer-chips">
          <q-chip
            v-if="item.traceId"
            dense
            clickable
            icon="account_tree"
            @click="$router.push({ name: 'trace-detail', params: { traceId: item.traceId } })"
          >
            {{ item.traceId.slice(0, 12) }}…
          </q-chip>
          <q-btn
            v-if="item.traceId"
            flat
            dense
            size="sm"
            label="复制 TraceId"
            no-caps
            @click="copy(item.traceId, 'TraceId')"
          />
        </div>

        <q-banner v-if="errorText" dense class="bg-negative text-white q-mb-sm" rounded>
          {{ errorText }}
        </q-banner>

        <q-tabs v-model="tab" dense align="left" narrow-indicator class="td-drawer-tabs">
          <q-tab name="message" label="正文" />
          <q-tab name="exception" :label="item.hasException ? '异常' : '异常（无）'" />
          <q-tab name="attributes" :label="`属性 ${attributeEntries.length || ''}`" />
          <q-tab name="raw" label="原始" />
        </q-tabs>

        <div class="td-drawer-content">
          <div v-if="loading" class="td-drawer-loading">
            <q-spinner size="18px" />
            <span>读取完整内容…</span>
          </div>

          <template v-else>
            <q-tab-panels v-model="tab" animated class="td-drawer-panels">
              <q-tab-panel name="message" class="td-drawer-panel">
                <div v-if="messageMatchCount" class="td-drawer-toolbar td-drawer-hit">
                  关键词命中 {{ messageMatchCount }} 处
                </div>
                <pre v-if="detail?.message" class="td-mono td-pre"><HighlightText :text="detail.message ?? ''" :keyword="keyword" /></pre>
                <div v-else class="td-drawer-empty">（无正文）</div>
              </q-tab-panel>

              <q-tab-panel name="exception" class="td-drawer-panel">
                <template v-if="detail?.exception">
                  <div class="td-drawer-toolbar td-drawer-toolbar--row">
                    <q-btn
                      flat
                      dense
                      size="sm"
                      icon="content_copy"
                      label="复制堆栈"
                      no-caps
                      @click="copy(detail.exception, '异常堆栈')"
                    />
                    <span v-if="exceptionMatchCount" class="td-drawer-hit">
                      关键词命中 {{ exceptionMatchCount }} 处
                    </span>
                  </div>
                  <pre class="td-mono td-pre td-pre--error"><HighlightText :text="detail.exception ?? ''" :keyword="keyword" /></pre>
                </template>
                <div v-else class="td-drawer-empty">该日志没有异常堆栈</div>
              </q-tab-panel>

              <q-tab-panel name="attributes" class="td-drawer-panel">
                <table v-if="attributeEntries.length" class="td-attr-table td-mono">
                  <tbody>
                    <tr v-for="[key, value] in attributeEntries" :key="key">
                      <td class="td-attr-key">{{ key }}</td>
                      <td class="td-attr-value">
                        <span>{{ value }}</span>
                        <span class="td-attr-actions">
                          <q-btn
                            flat
                            dense
                            size="xs"
                            label="过滤"
                            no-caps
                            @click="emit('filter', { key, value, exclude: false })"
                          />
                          <q-btn
                            flat
                            dense
                            size="xs"
                            label="排除"
                            no-caps
                            @click="emit('filter', { key, value, exclude: true })"
                          />
                        </span>
                      </td>
                    </tr>
                  </tbody>
                </table>
                <div v-else class="td-drawer-empty">没有结构化属性</div>

                <template v-if="resourceEntries.length">
                  <div class="td-drawer-subtitle">资源属性</div>
                  <table class="td-attr-table td-mono">
                    <tbody>
                      <tr v-for="[key, value] in resourceEntries" :key="key">
                        <td class="td-attr-key">{{ key }}</td>
                        <td class="td-attr-value">{{ value }}</td>
                      </tr>
                    </tbody>
                  </table>
                </template>
              </q-tab-panel>

              <q-tab-panel name="raw" class="td-drawer-panel">
                <q-btn
                  flat
                  dense
                  size="sm"
                  icon="content_copy"
                  label="复制 JSON"
                  no-caps
                  @click="copy(rawJson, 'JSON')"
                />
                <pre class="td-mono td-pre">{{ rawJson }}</pre>
              </q-tab-panel>
            </q-tab-panels>
          </template>
        </div>
      </div>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.td-drawer {
  width: 560px;
  max-width: 92vw;
  display: flex;
  flex-direction: column;
}

.td-drawer-body {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
}

.td-drawer-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 12px 14px 6px;
}

.td-drawer-head-main {
  display: flex;
  align-items: center;
  gap: 10px;
  font-size: 12.5px;
}

.td-drawer-meta {
  display: flex;
  gap: 4px;
  padding: 0 14px;
  font-size: 12px;
  flex-wrap: wrap;
}

.td-drawer-dim {
  opacity: 0.62;
}

.td-drawer-chips {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 6px 14px 0;
}

.td-drawer-tabs {
  margin-top: 6px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.18);
}

.td-drawer-content {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}

.td-drawer-panels {
  flex: 1;
  min-height: 0;
}

.td-drawer-panel {
  padding: 10px 14px 16px;
  height: 100%;
  overflow: auto;
}

.td-drawer-toolbar {
  margin-bottom: 6px;
}

.td-drawer-toolbar--row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.td-drawer-hit {
  font-size: 11.5px;
  opacity: 0.7;
  font-variant-numeric: tabular-nums;
}

.td-pre {
  margin: 0;
  padding: 10px 12px;
  border-radius: 6px;
  background: rgba(128, 128, 128, 0.08);
  white-space: pre-wrap;
  word-break: break-word;
  line-height: 1.6;
  font-size: 12.5px;
}

.td-pre--error {
  background: color-mix(in srgb, var(--q-negative) 8%, transparent);
}

.td-drawer-loading {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 24px 16px;
  font-size: 12.5px;
  opacity: 0.7;
}

.td-drawer-empty {
  padding: 20px 0;
  text-align: center;
  font-size: 12.5px;
  opacity: 0.6;
}

.td-drawer-subtitle {
  margin: 14px 0 6px;
  font-size: 12px;
  font-weight: 600;
  opacity: 0.72;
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
  width: 38%;
  opacity: 0.72;
  word-break: break-all;
}

.td-attr-value {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 8px;
  word-break: break-all;
}

.td-attr-actions {
  flex: 0 0 auto;
  white-space: nowrap;
  opacity: 0.5;
}

.td-attr-actions:hover {
  opacity: 1;
}
</style>
