<script setup lang="ts">
import { computed } from 'vue'

import { splitHighlight } from '@/utils/highlight'

/**
 * 关键词高亮文本。设计文档 §10.5.6、§11.3。
 *
 * 后端只返回原文，这里按关键词切成片段渲染 `<span>`，不使用 `v-html`，
 * 因此日志内容里的 HTML 不会被解释，杜绝 XSS。
 */
const props = withDefaults(
  defineProps<{
    text: string
    keyword?: string | null
    /** 预览截断长度，0 表示不截断。 */
    maxLength?: number
  }>(),
  { keyword: null, maxLength: 0 },
)

const segments = computed(() => splitHighlight(props.text, props.keyword, props.maxLength))
</script>

<template>
  <span><span v-for="(segment, index) in segments" :key="index" :class="{ 'td-mark': segment.matched }">{{ segment.text }}</span></span>
</template>

<style scoped>
.td-mark {
  background: color-mix(in srgb, var(--q-warning) 42%, transparent);
  color: inherit;
  border-radius: 2px;
}
</style>
