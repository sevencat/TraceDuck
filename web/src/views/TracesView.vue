<script setup lang="ts">
import PlaceholderPage from '@/components/PlaceholderPage.vue'
</script>

<template>
  <PlaceholderPage
    icon="account_tree"
    title="链路追踪"
    description="链路列表与瀑布图依赖后端的查询 API（/api/traces/search、/api/traces/{traceId}）。查询层落地后这里会换成完整分析视图。"
    :pending="[
      'M3 查询 API：链路列表、详情建树、关联日志',
      'M4-4：链路列表、自研瀑布图（虚拟滚动 + 折叠/缩放）、Span 详情与关联日志',
    ]"
  />
</template>
