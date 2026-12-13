<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'

import { describeError } from '@/api/client'
import { getStats } from '@/api/traces'
import type { StatsSnapshot } from '@/api/types'
import { formatBytes, formatCount, formatDuration, formatRelative } from '@/utils/format'

const snapshot = ref<StatsSnapshot | null>(null)
const loading = ref(false)
const errorText = ref('')
const loadedAt = ref<string | null>(null)

let timer: ReturnType<typeof setInterval> | null = null

async function load(): Promise<void> {
  loading.value = true

  try {
    snapshot.value = await getStats()
    loadedAt.value = new Date().toISOString()
    errorText.value = ''
  } catch (error) {
    errorText.value = describeError(error)
  } finally {
    loading.value = false
  }
}

onMounted(() => {
  void load()
  // 5 秒轮询：状态页的意义就是"现在怎么样"
  timer = setInterval(() => void load(), 5000)
})

onBeforeUnmount(() => {
  if (timer) {
    clearInterval(timer)
    timer = null
  }
})
</script>

<template>
  <div>
    <div class="td-panel-head">
      <div>
        <div class="td-panel-title">运行状态</div>
        <div class="td-panel-desc">
          每 5 秒自动刷新<template v-if="loadedAt">，上次更新 {{ formatRelative(loadedAt) }}</template>
        </div>
      </div>
      <q-btn flat dense round icon="refresh" :loading="loading" @click="load">
        <q-tooltip>立即刷新</q-tooltip>
      </q-btn>
    </div>

    <q-banner v-if="errorText" dense class="bg-negative text-white q-mb-md" rounded>
      {{ errorText }}
    </q-banner>

    <template v-if="snapshot">
      <q-banner v-if="snapshot.warnings.length" dense class="bg-warning text-dark q-mb-md" rounded>
        <div v-for="warning in snapshot.warnings" :key="warning">{{ warning }}</div>
      </q-banner>

      <div class="td-card-grid">
        <q-card flat bordered class="td-card">
          <div class="td-card-label">已写入日志</div>
          <div class="td-card-value">{{ formatCount(snapshot.ingest.logsWritten) }}</div>
          <div class="td-card-foot">
            接收 {{ formatCount(snapshot.ingest.logsReceived) }} · 拒绝
            {{ formatCount(snapshot.ingest.logsRejected) }}
          </div>
        </q-card>

        <q-card flat bordered class="td-card">
          <div class="td-card-label">已写入 Span</div>
          <div class="td-card-value">{{ formatCount(snapshot.ingest.spansWritten) }}</div>
          <div class="td-card-foot">
            接收 {{ formatCount(snapshot.ingest.spansReceived) }} · 拒绝
            {{ formatCount(snapshot.ingest.spansRejected) }}
          </div>
        </q-card>

        <q-card flat bordered class="td-card">
          <div class="td-card-label">队列积压</div>
          <div class="td-card-value">
            {{ formatCount(snapshot.ingest.queueDepthLogs + snapshot.ingest.queueDepthSpans) }}
          </div>
          <div class="td-card-foot">
            日志 {{ formatCount(snapshot.ingest.queueDepthLogs) }} · Span
            {{ formatCount(snapshot.ingest.queueDepthSpans) }} · 容量
            {{ formatCount(snapshot.ingest.queueCapacity) }}
          </div>
        </q-card>

        <q-card flat bordered class="td-card">
          <div class="td-card-label">日文件</div>
          <div class="td-card-value">{{ formatCount(snapshot.storage.dayFiles) }}</div>
          <div class="td-card-foot">
            占用 {{ formatBytes(snapshot.storage.totalBytes) }} · 剩余
            {{ formatBytes(snapshot.storage.freeBytes) }}
          </div>
        </q-card>
      </div>

      <q-card flat bordered class="q-mt-md">
        <q-card-section class="td-field-list">
          <div class="td-field">
            <span>运行时长</span>
            <span>{{ formatDuration(snapshot.uptimeSeconds) }}</span>
          </div>
          <div class="td-field">
            <span>版本</span>
            <span class="td-mono">{{ snapshot.version }}</span>
          </div>
          <div class="td-field">
            <span>数据目录</span>
            <span class="td-mono td-ellipsis" :title="snapshot.storage.dataDir">
              {{ snapshot.storage.dataDir }}
            </span>
          </div>
          <div class="td-field">
            <span>最近一次刷盘耗时</span>
            <span>{{ snapshot.ingest.lastFlushMs }} ms</span>
          </div>
          <div class="td-field">
            <span>写入失败 / 进入 spool</span>
            <span>
              {{ formatCount(snapshot.ingest.writeFailures) }} /
              {{ formatCount(snapshot.ingest.spoiledBatches) }}
            </span>
          </div>
          <div class="td-field">
            <span>spool 占用</span>
            <span>{{ formatBytes(snapshot.ingest.spoolBytes) }}</span>
          </div>
          <div class="td-field">
            <span>trash 占用</span>
            <span>{{ formatBytes(snapshot.storage.trashBytes) }}</span>
          </div>
        </q-card-section>
      </q-card>
    </template>

    <div v-else-if="loading" class="td-panel-loading">
      <q-spinner size="22px" />
      <span>正在读取状态…</span>
    </div>
  </div>
</template>

<style scoped>
.td-card-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
  gap: 12px;
}

.td-card {
  padding: 14px 16px;
}

.td-card-label {
  font-size: 12px;
  opacity: 0.68;
}

.td-card-value {
  margin-top: 4px;
  font-size: 22px;
  font-weight: 650;
  letter-spacing: -0.01em;
}

.td-card-foot {
  margin-top: 6px;
  font-size: 11.5px;
  opacity: 0.65;
  line-height: 1.5;
}

.td-field-list {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(280px, 1fr));
  gap: 2px 24px;
  padding: 10px 16px;
}

.td-field {
  display: flex;
  justify-content: space-between;
  gap: 16px;
  padding: 7px 0;
  font-size: 12.5px;
  border-bottom: 1px dashed rgba(128, 128, 128, 0.18);
}

.td-field > span:first-child {
  opacity: 0.7;
  flex: 0 0 auto;
}

.td-field > span:last-child {
  text-align: right;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
}

.td-panel-loading {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 28px;
  font-size: 13px;
  opacity: 0.75;
}
</style>
