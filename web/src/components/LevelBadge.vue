<script setup lang="ts">
import type { LogLevel } from '@/api/types'

/** 级别徽章的颜色与文字。设计文档 §10.5.5：Fatal 紫、Error 红、Warn 黄、Info 蓝、Debug 灰。 */
const props = defineProps<{ level: LogLevel | string }>()

const palette: Record<string, { color: string; text: string }> = {
  Fatal: { color: '#7b1fa2', text: 'white' },
  Error: { color: '#c10015', text: 'white' },
  Warn: { color: '#f2c037', text: 'black' },
  Info: { color: '#1976d2', text: 'white' },
  Debug: { color: '#9e9e9e', text: 'white' },
  Trace: { color: '#bdbdbd', text: 'black' },
}

const style = palette[props.level] ?? palette.Info!
</script>

<template>
  <span
    class="td-level"
    :style="{ background: style.color, color: style.text }"
    :title="props.level"
  >
    {{ props.level }}
  </span>
</template>

<style scoped>
.td-level {
  display: inline-block;
  min-width: 46px;
  padding: 1px 6px;
  border-radius: 3px;
  font-size: 10.5px;
  font-weight: 600;
  letter-spacing: 0.02em;
  text-align: center;
  line-height: 16px;
}
</style>
