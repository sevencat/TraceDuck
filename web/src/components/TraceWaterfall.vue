<script setup lang="ts">
import { computed, ref } from 'vue'

import type { TraceSpan } from '@/api/types'
import { formatMicros } from '@/utils/format'

/**
 * 链路瀑布图。设计文档 §10.6.3。
 *
 * 选型说明：不用现成甘特库——这里是"固定左树 + 右侧按百分比定位"的双栏布局，
 * 用一个组件内的 SVG 画连接线即可，体积与可控性都优于引入通用图表库。
 *
 * 关键计算：
 * - 左侧宽度可拖拽（240~600px），持久化到 localStorage；
 * - 右侧用百分比定位，`left = offsetUs / totalDurationUs`，`width = durationUs / totalDurationUs`；
 * - 色块最小宽度 0.2%，避免极短 Span 完全看不见；
 * - 折叠：按 Span 的 `path` 前缀隐藏子树，后端已给出 depth，无需再次建树。
 */
interface Props {
  /** 已带 depth 的扁平 Span 列表（后端建树结果）。 */
  spans: TraceSpan[]
  /** 链路总跨度（微秒）。 */
  totalDurationUs: number
  /** 选中的 spanId。 */
  selectedSpanId?: string | null
  /** 是否正在加载。 */
  loading?: boolean
}

const props = withDefaults(defineProps<Props>(), {
  selectedSpanId: null,
  loading: false,
})

const emit = defineEmits<{
  /** 点击某个 Span。 */
  select: [span: TraceSpan]
}>()

const LEFT_WIDTH_KEY = 'traceduck.waterfall.leftWidth'

const leftWidth = ref(readLeftWidth())
const collapsed = ref<Set<string>>(new Set())
const zoom = ref(1)

/** 时间刻度：按总跨度挑一个整齐的步长，约 5~8 格。 */
const ticks = computed(() => {
  const total = Math.max(1, props.totalDurationUs)
  const target = total / 6;

  const steps = [
    100, 200, 500,
    1_000, 2_000, 5_000,
    10_000, 20_000, 50_000,
    100_000, 200_000, 500_000,
    1_000_000, 2_000_000, 5_000_000,
    10_000_000, 20_000_000, 60_000_000,
  ]

  const step = steps.find((candidate) => candidate >= target) ?? steps[steps.length - 1]!

  const result: { offsetUs: number; percent: number; label: string }[] = []

  for (let value = 0; value <= total; value += step) {
    result.push({
      offsetUs: value,
      percent: (value / total) * 100,
      label: formatMicros(value),
    })
  }

  return result
})

/**
 * 刻度标签是否显示。
 *
 * 容器窄 + 刻度多时标签会叠在一起糊成一片。没有真实像素宽度可用，
 * 按"相邻刻度间距 < 12%"估算，此时隔一个显示。
 */
const tickLabelVisible = computed(() => {
  const total = ticks.value.length

  if (total <= 2) {
    return ticks.value.map(() => true)
  }

  const gapPercent = 100 / (total - 1)
  const skipOdd = gapPercent < 12

  return ticks.value.map((_, index) => !skipOdd || index % 2 === 0)
})

/** 服务 → 颜色。稳定哈希保证同一服务颜色不变。 */
const serviceColors = computed(() => {
  const palette = [
    '#1976d2', '#26a69a', '#7e57c2', '#ef6c00', '#5c6bc0',
    '#00897b', '#c2185b', '#6d4c41', '#455a64', '#8bc34a',
  ]

  const map = new Map<string, string>()

  for (const span of props.spans) {
    if (map.has(span.service)) {
      continue
    }

    let hash = 0

    for (let i = 0; i < span.service.length; i++) {
      hash = (hash * 31 + span.service.charCodeAt(i)) >>> 0
    }

    map.set(span.service, palette[hash % palette.length]!)
  }

  return map
})

/** 每个 Span 的祖先路径（由 depth 反推），一次算好供折叠使用。 */
const pathMap = computed(() => {
  const map = new Map<string, string>()
  const stack: TraceSpan[] = []

  for (const span of props.spans) {
    // 保持栈里最后一个是当前节点的父节点
    while (stack.length > 0 && stack[stack.length - 1]!.depth >= span.depth) {
      stack.pop()
    }

    const parent = stack[stack.length - 1]
    map.set(span.spanId, parent ? `${map.get(parent.spanId)}/${span.spanId}` : span.spanId)
    stack.push(span)
  }

  return map
})

/** 当前可见的 Span：折叠时隐藏 path 以折叠节点开头的后代。 */
const visibleSpans = computed(() => {
  if (collapsed.value.size === 0) {
    return props.spans
  }

  const foldedPaths = [...collapsed.value]
    .map((id) => pathMap.value.get(id))
    .filter((path): path is string => !!path)
    .map((path) => path + '/')

  if (foldedPaths.length === 0) {
    return props.spans
  }

  return props.spans.filter((span) => {
    const path = pathMap.value.get(span.spanId) ?? ''

    return !foldedPaths.some((prefix) => path.startsWith(prefix))
  })
})

function toggle(span: TraceSpan): void {
  const next = new Set(collapsed.value)

  if (next.has(span.spanId)) {
    next.delete(span.spanId)
  } else {
    next.add(span.spanId)
  }

  collapsed.value = next
}

function barStyle(span: TraceSpan): Record<string, string> {
  const total = Math.max(1, props.totalDurationUs)
  const left = (span.offsetUs / total) * 100
  const width = Math.max(0.2, (span.durationUs / total) * 100)
  const color = serviceColors.value.get(span.service) ?? '#1976d2'

  return {
    left: `${Math.min(100, left)}%`,
    width: `${Math.min(100 - left, width)}%`,
    background: span.hasError ? 'var(--q-negative)' : color,
  }
}

function onDragStart(event: MouseEvent): void {
  const startX = event.clientX
  const startWidth = leftWidth.value

  function onMove(moveEvent: MouseEvent): void {
    const next = Math.min(600, Math.max(240, startWidth + (moveEvent.clientX - startX)))
    leftWidth.value = next
  }

  function onUp(): void {
    window.removeEventListener('mousemove', onMove)
    window.removeEventListener('mouseup', onUp)

    try {
      localStorage.setItem(LEFT_WIDTH_KEY, String(leftWidth.value))
    } catch {
      // 忽略
    }
  }

  window.addEventListener('mousemove', onMove)
  window.addEventListener('mouseup', onUp)
}

function readLeftWidth(): number {
  try {
    const stored = Number(localStorage.getItem(LEFT_WIDTH_KEY))

    return Number.isFinite(stored) && stored >= 240 && stored <= 600 ? stored : 360
  } catch {
    return 360
  }
}
</script>

<template>
  <div class="td-waterfall" :class="{ 'td-waterfall--loading': loading }" :style="{ '--td-tree-width': leftWidth + 'px' }">
    <div class="td-waterfall-head">
      <div class="td-waterfall-tree-head">Span</div>
      <div class="td-waterfall-axis">
        <div class="td-waterfall-ticks">
          <div
            v-for="(tick, index) in ticks"
            :key="tick.offsetUs"
            class="td-waterfall-tick"
            :style="{ left: tick.percent + '%' }"
          >
            <span v-if="tickLabelVisible[index]" class="td-waterfall-tick-label">{{ tick.label }}</span>
          </div>
        </div>

        <div class="td-waterfall-zoom">
          <q-btn flat dense round size="sm" icon="remove" :disable="zoom <= 1" @click="zoom = Math.max(1, zoom / 2)">
            <q-tooltip>缩小</q-tooltip>
          </q-btn>
          <span class="td-waterfall-zoom-label">{{ zoom }}×</span>
          <q-btn flat dense round size="sm" icon="add" :disable="zoom >= 10" @click="zoom = Math.min(10, zoom * 2)">
            <q-tooltip>放大</q-tooltip>
          </q-btn>
        </div>
      </div>
    </div>

    <div class="td-waterfall-body">
      <div class="td-waterfall-rows">
        <div
          v-for="span in visibleSpans"
          :key="span.spanId"
          class="td-waterfall-row"
          :class="{ 'td-waterfall-row--selected': span.spanId === selectedSpanId }"
          @click="emit('select', span)"
        >
          <!-- 左：树 -->
          <div class="td-waterfall-tree" :style="{ paddingLeft: 6 + span.depth * 14 + 'px' }">
            <button
              v-if="span.hasChildren"
              type="button"
              class="td-waterfall-toggle"
              :title="collapsed.has(span.spanId) ? '展开子树' : '折叠子树'"
              @click.stop="toggle(span)"
            >
              {{ collapsed.has(span.spanId) ? '▸' : '▾' }}
            </button>
            <span v-else class="td-waterfall-toggle td-waterfall-toggle--empty" />

            <span
              class="td-waterfall-dot"
              :style="{ background: serviceColors.get(span.service) ?? '#1976d2' }"
            />

            <span
              class="td-waterfall-op td-ellipsis"
              :class="{ 'td-waterfall-op--error': span.hasError }"
              :title="`${span.operation}（${span.service}）`"
            >
              <q-icon v-if="span.hasError" name="error" size="12px" color="negative" class="q-mr-xs" />
              <q-icon v-if="span.isOrphan" name="link_off" size="12px" class="q-mr-xs" />
              {{ span.operation }}
            </span>

            <span class="td-waterfall-service td-ellipsis">{{ span.service }}</span>
            <span class="td-waterfall-duration td-mono">{{ formatMicros(span.durationUs) }}</span>
          </div>

          <!-- 右：泳道 -->
          <div class="td-waterfall-lane">
            <div class="td-waterfall-lane-inner" :style="{ width: zoom * 100 + '%' }">
              <div
                v-for="tick in ticks"
                :key="tick.offsetUs"
                class="td-waterfall-gridline"
                :style="{ left: tick.percent + '%' }"
              />

              <div
                class="td-waterfall-bar"
                :style="barStyle(span)"
                :title="`${span.operation}\n${formatMicros(span.durationUs)} · 起点 +${formatMicros(span.offsetUs)}`"
              >
                <span v-if="span.durationUs / Math.max(1, totalDurationUs) > 0.06" class="td-waterfall-bar-label">
                  {{ formatMicros(span.durationUs) }}
                </span>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>

    <div class="td-waterfall-resizer" title="拖拽调整左侧宽度" @mousedown.prevent="onDragStart" />

    <div class="td-waterfall-legend">
      <span v-for="[service, color] in serviceColors" :key="service" class="td-waterfall-legend-item">
        <span class="td-waterfall-dot" :style="{ background: color }" />
        {{ service }}
      </span>
      <span class="td-waterfall-legend-item">
        <span class="td-waterfall-dot" style="background: var(--q-negative)" />
        错误
      </span>
    </div>
  </div>
</template>

<style scoped>
.td-waterfall {
  position: relative;
  display: flex;
  flex-direction: column;
  min-height: 0;
  flex: 1;
}

.td-waterfall--loading {
  opacity: 0.6;
}

.td-waterfall-head {
  display: flex;
  align-items: stretch;
  border-bottom: 1px solid rgba(128, 128, 128, 0.22);
  font-size: 11px;
  opacity: 0.72;
  flex: 0 0 auto;
}

.td-waterfall-tree-head {
  width: var(--td-tree-width);
  flex: 0 0 auto;
  padding: 4px 8px;
  border-right: 1px solid rgba(128, 128, 128, 0.18);
}

.td-waterfall-axis {
  position: relative;
  flex: 1;
  min-width: 0;
  height: 22px;
  overflow: hidden;
}

.td-waterfall-ticks {
  position: absolute;
  inset: 0;
}

.td-waterfall-tick {
  position: absolute;
  top: 0;
  bottom: 0;
  border-left: 1px solid rgba(128, 128, 128, 0.24);
}

.td-waterfall-tick-label {
  position: absolute;
  top: 4px;
  left: 3px;
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}

.td-waterfall-zoom {
  position: absolute;
  right: 4px;
  top: -2px;
  display: flex;
  align-items: center;
  gap: 2px;
  background: color-mix(in srgb, var(--q-dark-page, #fff) 80%, transparent);
  border-radius: 12px;
  padding: 0 4px;
}

.td-waterfall-zoom-label {
  font-size: 10.5px;
  min-width: 22px;
  text-align: center;
}

.td-waterfall-body {
  flex: 1;
  min-height: 0;
  overflow: auto;
}

.td-waterfall-row {
  display: flex;
  align-items: stretch;
  height: 26px;
  font-size: 12px;
  border-bottom: 1px solid rgba(128, 128, 128, 0.07);
  cursor: pointer;
}

.td-waterfall-row:hover {
  background: rgba(25, 118, 210, 0.07);
}

.td-waterfall-row--selected {
  background: rgba(25, 118, 210, 0.16);
}

.td-waterfall-tree {
  display: flex;
  align-items: center;
  gap: 5px;
  width: var(--td-tree-width);
  flex: 0 0 auto;
  padding-right: 8px;
  border-right: 1px solid rgba(128, 128, 128, 0.14);
  min-width: 0;
}

.td-waterfall-toggle {
  flex: 0 0 auto;
  width: 12px;
  padding: 0;
  border: 0;
  background: transparent;
  color: inherit;
  font-size: 10px;
  line-height: 1;
  cursor: pointer;
  opacity: 0.65;
}

.td-waterfall-toggle--empty {
  cursor: default;
  opacity: 0;
}

.td-waterfall-dot {
  flex: 0 0 auto;
  width: 7px;
  height: 7px;
  border-radius: 50%;
}

.td-waterfall-op {
  flex: 1 1 auto;
  min-width: 0;
}

.td-waterfall-op--error {
  color: var(--q-negative);
  font-weight: 600;
}

.td-waterfall-service {
  flex: 0 0 auto;
  max-width: 110px;
  font-size: 10.5px;
  opacity: 0.6;
}

.td-waterfall-duration {
  flex: 0 0 auto;
  width: 64px;
  text-align: right;
  font-size: 10.5px;
  opacity: 0.8;
}

.td-waterfall-lane {
  position: relative;
  flex: 1;
  min-width: 0;
  overflow: hidden;
}

.td-waterfall-lane-inner {
  position: relative;
  height: 100%;
}

.td-waterfall-gridline {
  position: absolute;
  top: 0;
  bottom: 0;
  border-left: 1px solid rgba(128, 128, 128, 0.11);
}

.td-waterfall-bar {
  position: absolute;
  top: 5px;
  height: 16px;
  border-radius: 2px;
  min-width: 2px;
  opacity: 0.9;
}

.td-waterfall-bar-label {
  position: absolute;
  left: 4px;
  top: 0;
  font-size: 10px;
  line-height: 16px;
  color: #fff;
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}

.td-waterfall-resizer {
  position: absolute;
  top: 0;
  bottom: 0;
  left: calc(var(--td-tree-width) - 3px);
  width: 6px;
  cursor: col-resize;
}

.td-waterfall-resizer:hover {
  background: rgba(25, 118, 210, 0.3);
}

.td-waterfall-legend {
  display: flex;
  align-items: center;
  gap: 12px;
  flex-wrap: wrap;
  padding: 6px 10px;
  border-top: 1px solid rgba(128, 128, 128, 0.16);
  font-size: 11px;
  opacity: 0.8;
  flex: 0 0 auto;
}

.td-waterfall-legend-item {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}
</style>
