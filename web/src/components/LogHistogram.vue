<script setup lang="ts">
import { computed } from 'vue'

import { formatCount } from '@/utils/format'

/**
 * 时间分布直方图（自绘 SVG，不引 ECharts）。
 *
 * 理由：只需要"总数 + 错误数"双色柱 + 框选缩放，ECharts 的体积（~700 KB min）
 * 对单文件内嵌目标是负担。设计文档 §10.5.3 只要求柱状直方图与框选下钻。
 */
interface Props {
  /** 每根柱子。 */
  buckets: { from: string; to: string; count: number; errorCount: number }[]
  /** 当前选中的桶范围（用于高亮）；null 表示未选中。 */
  selection?: { from: string; to: string } | null
  /** 是否正在查询。 */
  loading?: boolean
}

const props = withDefaults(defineProps<Props>(), {
  selection: null,
  loading: false,
})

const emit = defineEmits<{
  /** 框选（或点击）某个时间桶。 */
  select: [range: { from: string; to: string }]
  /** 清除缩放。 */
  reset: []
}>()

const maxCount = computed(() => Math.max(1, ...props.buckets.map((b) => b.count)))
const total = computed(() => props.buckets.reduce((sum, b) => sum + b.count, 0))
const errorTotal = computed(() => props.buckets.reduce((sum, b) => sum + b.errorCount, 0))

/** 柱子宽度百分比（留 1px 间隙，避免柱子黏在一起）。 */
const barWidthPercent = computed(() => {
  const count = props.buckets.length

  return count === 0 ? 0 : 100 / count
})

const selectedIndex = computed(() => {
  if (!props.selection) {
    return -1
  }

  return props.buckets.findIndex((b) => b.from === props.selection!.from)
})

function heightPercent(count: number): number {
  // 最小可见高度 1.5%，让稀疏数据也有反馈
  return count === 0 ? 0 : Math.max(1.5, (count / maxCount.value) * 100)
}

function errorHeightPercent(errorCount: number): number {
  return errorCount === 0 ? 0 : Math.max(1, (errorCount / maxCount.value) * 100)
}

function onBarClick(index: number): void {
  const bucket = props.buckets[index]

  if (!bucket) {
    return
  }

  emit('select', { from: bucket.from, to: bucket.to })
}

/** 悬停提示用的文本。 */
function barTitle(bucket: { from: string; to: string; count: number; errorCount: number }): string {
  const start = new Date(bucket.from)
  const end = new Date(bucket.to)

  return `${start.toLocaleTimeString('zh-CN')} ~ ${end.toLocaleTimeString('zh-CN')}\n共 ${formatCount(
    bucket.count,
  )} 条，其中错误 ${formatCount(bucket.errorCount)} 条`
}
</script>

<template>
  <div class="td-histogram" :class="{ 'td-histogram--loading': loading }">
    <div class="td-histogram-head">
      <div class="td-histogram-title">
        时间分布
        <span class="td-histogram-stat">
          {{ formatCount(total) }} 条
          <template v-if="errorTotal > 0">
            · <span class="td-histogram-error">{{ formatCount(errorTotal) }} 错误</span>
          </template>
        </span>
      </div>

      <q-btn
        v-if="selection"
        flat
        dense
        size="sm"
        label="重置缩放"
        no-caps
        class="td-nowrap-btn"
        @click="emit('reset')"
      />
    </div>

    <div v-if="buckets.length === 0" class="td-histogram-empty">
      该时间范围没有日志
    </div>

    <div v-else class="td-histogram-plot">
      <div
        v-for="(bucket, index) in buckets"
        :key="bucket.from"
        class="td-histogram-bar"
        :class="{ 'td-histogram-bar--selected': index === selectedIndex }"
        :style="{ width: barWidthPercent + '%' }"
        :title="barTitle(bucket)"
        @click="onBarClick(index)"
      >
        <div class="td-histogram-stack">
          <div
            class="td-histogram-segment td-histogram-segment--total"
            :style="{ height: heightPercent(bucket.count) + '%' }"
          />
          <div
            class="td-histogram-segment td-histogram-segment--error"
            :style="{ height: errorHeightPercent(bucket.errorCount) + '%' }"
          />
        </div>
      </div>
    </div>

    <div v-if="buckets.length > 0" class="td-histogram-axis">
      <span>{{ new Date(buckets[0]!.from).toLocaleTimeString('zh-CN') }}</span>
      <span class="td-histogram-max">峰值 {{ formatCount(maxCount) }}</span>
      <span>{{ new Date(buckets[buckets.length - 1]!.to).toLocaleTimeString('zh-CN') }}</span>
    </div>
  </div>
</template>

<style scoped>
.td-histogram {
  padding: 10px 12px 8px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.18);
}

.td-histogram--loading {
  opacity: 0.55;
}

.td-histogram-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 6px;
}

.td-histogram-title {
  font-size: 12.5px;
  font-weight: 600;
}

.td-histogram-stat {
  margin-left: 8px;
  font-weight: 400;
  opacity: 0.66;
}

.td-histogram-error {
  color: var(--q-negative);
}

.td-histogram-plot {
  display: flex;
  align-items: flex-end;
  gap: 1px;
  height: 64px;
}

.td-histogram-bar {
  display: flex;
  align-items: flex-end;
  height: 100%;
  cursor: pointer;
  border-radius: 1px;
}

.td-histogram-bar:hover {
  background: rgba(25, 118, 210, 0.12);
}

.td-histogram-bar--selected {
  background: rgba(25, 118, 210, 0.24);
}

.td-histogram-stack {
  position: relative;
  width: 100%;
  height: 100%;
  display: flex;
  align-items: flex-end;
}

.td-histogram-segment {
  position: absolute;
  bottom: 0;
  left: 0;
  right: 0;
  border-radius: 1px 1px 0 0;
}

.td-histogram-segment--total {
  background: var(--q-primary);
  opacity: 0.55;
}

.td-histogram-segment--error {
  background: var(--q-negative);
}

.td-histogram-empty {
  padding: 22px 0;
  text-align: center;
  font-size: 12.5px;
  opacity: 0.6;
}

.td-histogram-axis {
  display: flex;
  justify-content: space-between;
  gap: 12px;
  margin-top: 4px;
  font-size: 11px;
  opacity: 0.6;
}

.td-histogram-max {
  font-variant-numeric: tabular-nums;
}
</style>
