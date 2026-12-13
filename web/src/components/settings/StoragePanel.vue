<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { Notify } from 'quasar'

import { getSettings, listStorageFiles, updateSettings } from '@/api/admin'
import { describeError } from '@/api/client'
import type { SettingsSnapshot, StorageFileItem } from '@/api/types'
import { formatBytes, formatCount, formatLocalTimeShort } from '@/utils/format'

const settings = ref<SettingsSnapshot | null>(null)
const files = ref<StorageFileItem[]>([])
const loading = ref(false)
const saving = ref(false)
const errorText = ref('')

/** 表单草稿；保存成功后才回填。 */
const retentionDraft = ref(7)
const diskLimitGbDraft = ref(0)
const keywordHoursDraft = ref(2)

const busyDay = ref<string | null>(null)

async function load(): Promise<void> {
  loading.value = true

  try {
    const [settingsResult, storageResult] = await Promise.all([getSettings(), listStorageFiles()])

    settings.value = settingsResult
    files.value = storageResult.files
    retentionDraft.value = settingsResult.retentionDays
    diskLimitGbDraft.value = Math.round(settingsResult.maxDiskBytes / 1024 / 1024 / 1024)
    keywordHoursDraft.value = settingsResult.keywordMaxHours
    errorText.value = ''
  } catch (error) {
    errorText.value = describeError(error)
  } finally {
    loading.value = false
  }
}

const dirty = computed(() => {
  if (!settings.value) {
    return false
  }

  const diskBytes = Math.round(diskLimitGbDraft.value * 1024 * 1024 * 1024)

  return (
    retentionDraft.value !== settings.value.retentionDays ||
    diskBytes !== settings.value.maxDiskBytes ||
    keywordHoursDraft.value !== settings.value.keywordMaxHours
  )
})

async function save(): Promise<void> {
  if (retentionDraft.value < 1 || retentionDraft.value > 365) {
    Notify.create({ type: 'negative', message: '保留天数必须在 1~365 之间' })
    return
  }

  saving.value = true

  try {
    settings.value = await updateSettings({
      retentionDays: retentionDraft.value,
      maxDiskBytes: Math.round(diskLimitGbDraft.value * 1024 * 1024 * 1024),
      keywordMaxHours: keywordHoursDraft.value,
    })

    Notify.create({ type: 'positive', message: '设置已保存' })
  } catch (error) {
    Notify.create({ type: 'negative', message: describeError(error) })
  } finally {
    saving.value = false
  }
}

async function removeDay(day: string): Promise<void> {
  busyDay.value = day

  try {
    const { deleteStorageFile } = await import('@/api/admin')
    await deleteStorageFile(day)

    files.value = files.value.filter((file) => file.day !== day)
    Notify.create({ type: 'positive', message: `已删除 ${day} 的日文件（移入 trash）` })
  } catch (error) {
    Notify.create({ type: 'negative', message: describeError(error) })
  } finally {
    busyDay.value = null
  }
}

onMounted(() => void load())
</script>

<template>
  <div>
    <div class="td-panel-head">
      <div>
        <div class="td-panel-title">保留策略与存储</div>
        <div class="td-panel-desc">
          按 UTC 天整文件删除；默认只保留最近 7 天，服务每小时自动清理更早的日文件。
        </div>
      </div>
      <q-btn flat dense round icon="refresh" :loading="loading" @click="load">
        <q-tooltip>重新读取</q-tooltip>
      </q-btn>
    </div>

    <q-banner v-if="errorText" dense class="bg-negative text-white q-mb-md" rounded>
      {{ errorText }}
    </q-banner>

    <q-card flat bordered class="q-mb-md">
      <q-card-section class="td-form">
        <div class="td-form-row">
          <div class="td-form-label">
            <div>数据保留天数</div>
            <div class="td-form-hint">1~365；超期日文件会进 trash，再保留 7 天后删除</div>
          </div>
          <q-input
            v-model.number="retentionDraft"
            type="number"
            dense
            outlined
            min="1"
            max="365"
            style="width: 120px"
            suffix="天"
          />
        </div>

        <div class="td-form-row">
          <div class="td-form-label">
            <div>最大磁盘占用</div>
            <div class="td-form-hint">0 表示不限；超限时按最旧日文件优先清理</div>
          </div>
          <q-input
            v-model.number="diskLimitGbDraft"
            type="number"
            dense
            outlined
            min="0"
            style="width: 120px"
            suffix="GB"
          />
        </div>

        <div class="td-form-row">
          <div class="td-form-label">
            <div>关键词检索最大时间窗</div>
            <div class="td-form-hint">1~24 小时；超过上限的请求会被后端拒绝（默认 2 小时）</div>
          </div>
          <q-input
            v-model.number="keywordHoursDraft"
            type="number"
            dense
            outlined
            min="1"
            max="24"
            style="width: 120px"
            suffix="小时"
          />
        </div>

        <div class="td-form-actions">
          <q-btn
            color="primary"
            label="保存"
            no-caps
            class="td-nowrap-btn"
            :loading="saving"
            :disable="!dirty"
            @click="save"
          />
          <q-btn flat label="重置" no-caps class="td-nowrap-btn" :disable="!dirty" @click="load" />
          <span v-if="settings" class="td-form-meta">
            当前占用 {{ formatBytes(settings.diskUsedBytes) }} · 磁盘剩余
            {{ formatBytes(settings.freeBytes) }}
          </span>
        </div>
      </q-card-section>
    </q-card>

    <div class="td-panel-subtitle">日文件</div>

    <q-table
      class="td-dense-table"
      :rows="files"
      :columns="[
        { name: 'day', label: '日期', field: 'day', align: 'left', sortable: true },
        { name: 'status', label: '状态', field: 'status', align: 'left' },
        { name: 'size', label: '大小', field: 'sizeBytes', align: 'right' },
        { name: 'logs', label: '日志', field: 'logCount', align: 'right' },
        { name: 'spans', label: 'Span', field: 'spanCount', align: 'right' },
        { name: 'traces', label: 'Trace', field: 'traceCount', align: 'right' },
        { name: 'range', label: '时间范围', field: 'minTime', align: 'left' },
        { name: 'actions', label: '', field: 'day', align: 'right' },
      ]"
      row-key="day"
      :pagination="{ rowsPerPage: 30 }"
      :loading="loading"
      flat
      dense
      no-data-label="还没有数据，先接入一个服务"
    >
      <template #body-cell-status="props">
        <q-td :props="props">
          <q-badge
            :color="
              props.row.status === 'active'
                ? 'positive'
                : props.row.status === 'unreadable'
                  ? 'negative'
                  : 'grey-6'
            "
            :label="props.row.status"
          />
        </q-td>
      </template>

      <template #body-cell-size="props">
        <q-td :props="props">{{ formatBytes(props.row.sizeBytes) }}</q-td>
      </template>

      <template #body-cell-logs="props">
        <q-td :props="props">{{ formatCount(props.row.logCount) }}</q-td>
      </template>

      <template #body-cell-spans="props">
        <q-td :props="props">{{ formatCount(props.row.spanCount) }}</q-td>
      </template>

      <template #body-cell-traces="props">
        <q-td :props="props">{{ formatCount(props.row.traceCount) }}</q-td>
      </template>

      <template #body-cell-range="props">
        <q-td :props="props" class="td-mono">
          {{ formatLocalTimeShort(props.row.minTime) }}
        </q-td>
      </template>

      <template #body-cell-actions="props">
        <q-td :props="props">
          <q-btn
            v-if="props.row.status !== 'active'"
            flat
            dense
            size="sm"
            color="negative"
            icon="delete_outline"
            :loading="busyDay === props.row.day"
            @click="removeDay(props.row.day)"
          >
            <q-tooltip>删除该日文件（移入 trash）</q-tooltip>
          </q-btn>
          <q-btn v-else flat dense size="sm" icon="lock" disable>
            <q-tooltip>正在写入的日文件不能删除</q-tooltip>
          </q-btn>
        </q-td>
      </template>
    </q-table>

    <div v-if="settings" class="td-panel-foot td-mono">{{ settings.dataDir }}</div>
  </div>
</template>

<style scoped>
.td-form {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 16px;
}

.td-form-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 24px;
}

.td-form-label {
  font-size: 13px;
}

.td-form-hint {
  margin-top: 2px;
  font-size: 11.5px;
  opacity: 0.62;
}

.td-form-actions {
  display: flex;
  align-items: center;
  gap: 10px;
  padding-top: 4px;
}

.td-form-meta {
  font-size: 12px;
  opacity: 0.66;
}
</style>
