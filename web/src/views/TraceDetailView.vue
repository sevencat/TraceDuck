<script setup lang="ts">
import { useRoute } from 'vue-router'

import PlaceholderPage from '@/components/PlaceholderPage.vue'

const route = useRoute()
const traceId = String(route.params.traceId ?? '')
</script>

<template>
  <PlaceholderPage
    icon="account_tree"
    title="链路详情"
    description="瀑布图需要后端返回带 depth 的 Span 树与关联日志（/api/traces/{traceId}）。"
    :pending="[
      'M3 查询 API：先在 traces 表按主键定位，再按时间窗读 Span/Log 分区并建树',
      'M4-4：摘要卡、左侧树形结构、右侧时间轴泳道、Span 详情与关联日志',
    ]"
  >
    <div class="q-mt-md td-mono" style="opacity: 0.7">{{ traceId }}</div>
  </PlaceholderPage>
</template>
