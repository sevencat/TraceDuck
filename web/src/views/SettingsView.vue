<script setup lang="ts">
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'

import ApiKeysPanel from '@/components/settings/ApiKeysPanel.vue'
import IntegrationPanel from '@/components/settings/IntegrationPanel.vue'
import OverviewPanel from '@/components/settings/OverviewPanel.vue'
import StoragePanel from '@/components/settings/StoragePanel.vue'

const route = useRoute()
const router = useRouter()

const tabs = [
  { name: 'overview', label: '运行状态', icon: 'monitor_heart' },
  { name: 'storage', label: '存储与保留', icon: 'storage' },
  { name: 'keys', label: 'API Key', icon: 'key' },
  { name: 'integration', label: '接入示例', icon: 'integration_instructions' },
] as const

type TabName = (typeof tabs)[number]['name']

const activeTab = computed<TabName>({
  get() {
    const value = route.params.tab
    const found = tabs.find((tab) => tab.name === value)

    return found ? found.name : 'overview'
  },
  set(value) {
    void router.replace({ name: 'settings', params: { tab: value } })
  },
})
</script>

<template>
  <q-page class="td-settings">
    <q-tabs v-model="activeTab" dense align="left" class="td-tabs" narrow-indicator>
      <q-tab v-for="tab in tabs" :key="tab.name" :name="tab.name" :icon="tab.icon" :label="tab.label" />
    </q-tabs>

    <q-separator />

    <div class="td-settings-body">
      <OverviewPanel v-if="activeTab === 'overview'" />
      <StoragePanel v-else-if="activeTab === 'storage'" />
      <ApiKeysPanel v-else-if="activeTab === 'keys'" />
      <IntegrationPanel v-else-if="activeTab === 'integration'" />
    </div>
  </q-page>
</template>

<style scoped>
.td-settings {
  padding: 0;
}

.td-tabs {
  padding: 0 12px;
  background: transparent;
}

.td-settings-body {
  max-width: 1080px;
  padding: 18px 20px 40px;
}
</style>
