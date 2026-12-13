<script setup lang="ts">
/**
 * 占位页：功能尚未落地时的统一空态。
 * 不假装能用——明确写出缺什么，避免用户以为是权限或数据问题。
 */
interface Props {
  icon: string
  title: string
  description: string
  pending?: string[]
}

defineProps<Props>()
</script>

<template>
  <q-page class="td-placeholder">
    <div class="td-placeholder-inner">
      <q-icon :name="icon" size="44px" class="td-placeholder-icon" />

      <div class="td-placeholder-title">{{ title }}</div>
      <div class="td-placeholder-desc">{{ description }}</div>

      <div v-if="pending && pending.length" class="td-placeholder-pending">
        <div class="td-placeholder-pending-title">待完成</div>
        <ul>
          <li v-for="item in pending" :key="item">{{ item }}</li>
        </ul>
      </div>

      <slot />
    </div>
  </q-page>
</template>

<style scoped>
.td-placeholder {
  display: flex;
  align-items: center;
  justify-content: center;
  min-height: calc(100vh - 52px);
}

.td-placeholder-inner {
  max-width: 520px;
  padding: 0 24px 40px;
  text-align: center;
}

.td-placeholder-icon {
  opacity: 0.35;
}

.td-placeholder-title {
  margin-top: 14px;
  font-size: 17px;
  font-weight: 600;
}

.td-placeholder-desc {
  margin-top: 8px;
  font-size: 13px;
  line-height: 1.6;
  opacity: 0.75;
}

.td-placeholder-pending {
  margin-top: 20px;
  padding: 14px 18px;
  border-radius: 8px;
  background: color-mix(in srgb, var(--q-primary) 7%, transparent);
  text-align: left;
}

.td-placeholder-pending-title {
  font-size: 12px;
  font-weight: 600;
  opacity: 0.7;
  margin-bottom: 6px;
}

.td-placeholder-pending ul {
  margin: 0;
  padding-left: 18px;
  font-size: 12.5px;
  line-height: 1.75;
  opacity: 0.85;
}
</style>
