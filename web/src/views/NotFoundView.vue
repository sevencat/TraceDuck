<script setup lang="ts">
import { useRouter } from 'vue-router'

const router = useRouter()
</script>

<template>
  <div class="td-notfound">
    <div>
      <div class="td-notfound-code">404</div>
      <div class="td-notfound-text">页面不存在</div>
      <q-btn class="q-mt-md" outline color="primary" label="回到日志页" no-caps @click="router.push('/logs')" />
    </div>
  </div>
</template>

<style scoped>
.td-notfound {
  display: flex;
  align-items: center;
  justify-content: center;
  min-height: 100vh;
  text-align: center;
}

.td-notfound-code {
  font-size: 56px;
  font-weight: 700;
  opacity: 0.18;
  line-height: 1;
}

.td-notfound-text {
  margin-top: 6px;
  font-size: 15px;
  opacity: 0.75;
}
</style>
