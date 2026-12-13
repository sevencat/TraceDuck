<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { Dialog, Notify } from 'quasar'

import { createApiKey, deleteApiKey, listApiKeys, updateApiKey } from '@/api/admin'
import { describeError } from '@/api/client'
import type { ApiKeySummary, CreatedApiKey } from '@/api/types'
import { copyText, formatLocalTimeShort, formatRelative } from '@/utils/format'

const keys = ref<ApiKeySummary[]>([])
const loading = ref(false)
const errorText = ref('')

const createDialog = ref(false)
const createName = ref('')
const createScopes = ref<string[]>(['ingest'])
const creating = ref(false)

/** 新建成功后展示一次明文。 */
const created = ref<CreatedApiKey | null>(null)
const revealDialog = ref(false)

const scopeOptions = [
  { label: 'ingest（写遥测数据）', value: 'ingest' },
  { label: 'query（读查询 API）', value: 'query' },
  { label: 'admin（管理，含以上全部）', value: 'admin' },
]

async function load(): Promise<void> {
  loading.value = true

  try {
    keys.value = await listApiKeys()
    errorText.value = ''
  } catch (error) {
    errorText.value = describeError(error)
  } finally {
    loading.value = false
  }
}

function openCreate(): void {
  createName.value = ''
  createScopes.value = ['ingest']
  createDialog.value = true
}

async function submitCreate(): Promise<void> {
  if (!createName.value.trim()) {
    Notify.create({ type: 'negative', message: '请填名称' })
    return
  }

  if (createScopes.value.length === 0) {
    Notify.create({ type: 'negative', message: '至少选一个作用域' })
    return
  }

  creating.value = true

  try {
    const result = await createApiKey(createName.value.trim(), createScopes.value)

    created.value = result
    createDialog.value = false
    revealDialog.value = true
    await load()
  } catch (error) {
    Notify.create({ type: 'negative', message: describeError(error) })
  } finally {
    creating.value = false
  }
}

async function copyCreated(): Promise<void> {
  if (!created.value) {
    return
  }

  const ok = await copyText(created.value.key)

  Notify.create({
    type: ok ? 'positive' : 'warning',
    message: ok ? '已复制到剪贴板' : '复制失败，请手动选中复制',
  })
}

async function toggleActive(key: ApiKeySummary): Promise<void> {
  try {
    await updateApiKey(key.keyId, { isActive: !key.isActive })
    await load()
  } catch (error) {
    Notify.create({ type: 'negative', message: describeError(error) })
  }
}

function confirmDelete(key: ApiKeySummary): void {
  Dialog.create({
    title: '删除 API Key',
    message: `确定删除「${key.name}」？删除后使用该 Key 的客户端会立即收到 401，且不可恢复。`,
    cancel: { label: '取消', flat: true },
    ok: { label: '删除', color: 'negative' },
    persistent: true,
  }).onOk(() => {
    void (async () => {
      try {
        await deleteApiKey(key.keyId)
        Notify.create({ type: 'positive', message: '已删除' })
        await load()
      } catch (error) {
        Notify.create({ type: 'negative', message: describeError(error) })
      }
    })()
  })
}

onMounted(() => void load())
</script>

<template>
  <div>
    <div class="td-panel-head">
      <div>
        <div class="td-panel-title">API Key</div>
        <div class="td-panel-desc">
          明文只在创建时显示一次；数据库只存 SHA-256 哈希与前缀，丢失只能重新生成。
        </div>
      </div>
      <q-btn
        color="primary"
        label="新建 Key"
        no-caps
        unelevated
        class="td-nowrap-btn"
        @click="openCreate"
      />
    </div>

    <q-banner v-if="errorText" dense class="bg-negative text-white q-mb-md" rounded>
      {{ errorText }}
    </q-banner>

    <q-table
      class="td-dense-table"
      :rows="keys"
      :columns="[
        { name: 'name', label: '名称', field: 'name', align: 'left', sortable: true },
        { name: 'prefix', label: '前缀', field: 'prefix', align: 'left' },
        { name: 'scopes', label: '作用域', field: 'scopes', align: 'left' },
        { name: 'created', label: '创建时间', field: 'createdAt', align: 'left' },
        { name: 'used', label: '最近使用', field: 'lastUsedAt', align: 'left' },
        { name: 'status', label: '状态', field: 'isActive', align: 'left' },
        { name: 'actions', label: '', field: 'keyId', align: 'right' },
      ]"
      row-key="keyId"
      :loading="loading"
      flat
      dense
      no-data-label="还没有 API Key，点右上角新建一个"
    >
      <template #body-cell-prefix="props">
        <q-td :props="props" class="td-mono">{{ props.row.prefix }}…</q-td>
      </template>

      <template #body-cell-scopes="props">
        <q-td :props="props">
          <q-badge v-for="scope in props.row.scopes" :key="scope" color="primary" class="q-mr-xs">
            {{ scope }}
          </q-badge>
        </q-td>
      </template>

      <template #body-cell-created="props">
        <q-td :props="props">{{ formatLocalTimeShort(props.row.createdAt) }}</q-td>
      </template>

      <template #body-cell-used="props">
        <q-td :props="props">
          {{ props.row.lastUsedAt ? formatRelative(props.row.lastUsedAt) : '从未使用' }}
        </q-td>
      </template>

      <template #body-cell-status="props">
        <q-td :props="props">
          <q-badge :color="props.row.isActive ? 'positive' : 'grey-6'">
            {{ props.row.isActive ? '启用' : '已禁用' }}
          </q-badge>
        </q-td>
      </template>

      <template #body-cell-actions="props">
        <q-td :props="props">
          <q-btn flat dense size="sm" :label="props.row.isActive ? '禁用' : '启用'" no-caps
            @click="toggleActive(props.row)" />
          <q-btn flat dense size="sm" color="negative" label="删除" no-caps
            @click="confirmDelete(props.row)" />
        </q-td>
      </template>
    </q-table>

    <!-- 新建 -->
    <q-dialog v-model="createDialog" persistent>
      <q-card style="width: 420px">
        <q-card-section>
          <div class="text-h6">新建 API Key</div>
        </q-card-section>

        <q-card-section class="q-gutter-y-md">
          <q-input v-model="createName" label="名称" outlined dense autofocus placeholder="prod-otel" />

          <div>
            <div class="td-dialog-label">作用域</div>
            <q-option-group v-model="createScopes" :options="scopeOptions" type="checkbox" dense />
          </div>
        </q-card-section>

        <q-card-actions align="right">
          <q-btn flat label="取消" no-caps v-close-popup />
          <q-btn color="primary" label="创建" no-caps :loading="creating" @click="submitCreate" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <!-- 一次性明文 -->
    <q-dialog v-model="revealDialog" persistent>
      <q-card style="width: 520px">
        <q-card-section>
          <div class="text-h6">保存这个 Key</div>
          <div class="td-dialog-hint">
            关闭后无法再次查看明文。请现在复制并妥善保管。
          </div>
        </q-card-section>

        <q-card-section v-if="created">
          <div class="td-secret td-mono">{{ created.key }}</div>
          <div class="td-dialog-hint q-mt-sm">
            名称：{{ created.name }} · 作用域：{{ created.scopes.join(', ') }}
          </div>
        </q-card-section>

        <q-card-actions align="right">
          <q-btn flat label="复制" icon="content_copy" no-caps @click="copyCreated" />
          <q-btn color="primary" label="我已保存" no-caps @click="revealDialog = false; created = null" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </div>
</template>

<style scoped>
.td-dialog-label {
  font-size: 12px;
  opacity: 0.7;
  margin-bottom: 4px;
}

.td-dialog-hint {
  margin-top: 6px;
  font-size: 12px;
  opacity: 0.66;
  line-height: 1.6;
}

.td-secret {
  padding: 10px 12px;
  border-radius: 6px;
  background: color-mix(in srgb, var(--q-primary) 9%, transparent);
  word-break: break-all;
  font-size: 13px;
}
</style>
