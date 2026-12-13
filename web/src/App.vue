<script setup lang="ts">
import { computed } from 'vue'
import { useRoute } from 'vue-router'

import { usePreferencesStore } from '@/stores/preferences'
import { useSessionStore } from '@/stores/session'

const route = useRoute()
const session = useSessionStore()
const preferences = usePreferencesStore()

/** 登录页与 404 用全屏布局，其余页面套壳。 */
const isBarePage = computed(
  () => route.meta.public === true || session.token === null || !session.authenticated,
)

const themeIcon = computed(() => {
  if (preferences.theme === 'system') {
    return 'brightness_auto'
  }

  return preferences.isDark ? 'dark_mode' : 'light_mode'
})

function cycleTheme(): void {
  const order = ['system', 'light', 'dark'] as const
  const index = order.indexOf(preferences.theme)
  preferences.setTheme(order[(index + 1) % order.length]!)
}
</script>

<template>
  <q-layout view="hHh Lpr fFf" class="td-app" :class="{ 'td-app--dark': preferences.isDark }">
    <template v-if="!isBarePage">
      <q-header bordered class="td-header">
        <q-toolbar class="td-toolbar">
          <q-toolbar-title class="td-brand">
            <q-icon name="timeline" size="20px" class="q-mr-xs" />
            <span class="td-brand-text">TraceDuck</span>
          </q-toolbar-title>

          <q-space />

          <q-btn
            flat
            dense
            round
            :icon="themeIcon"
            :title="`主题：${preferences.theme === 'system' ? '跟随系统' : preferences.theme === 'dark' ? '暗色' : '亮色'}`"
            @click="cycleTheme"
          >
            <q-tooltip>切换主题</q-tooltip>
          </q-btn>

          <q-btn
            v-if="session.token"
            flat
            dense
            round
            icon="logout"
            @click="session.clear(); $router.push({ name: 'login' })"
          >
            <q-tooltip>退出（清除本地令牌）</q-tooltip>
          </q-btn>
        </q-toolbar>
      </q-header>

      <q-drawer show-if-above :width="64" :breakpoint="600" bordered class="td-navrail">
        <nav class="td-nav">
          <router-link to="/logs" class="td-nav-item" active-class="td-nav-item--active">
            <q-icon name="article" size="20px" />
            <span class="td-nav-label">日志</span>
          </router-link>

          <router-link to="/traces" class="td-nav-item" active-class="td-nav-item--active">
            <q-icon name="account_tree" size="20px" />
            <span class="td-nav-label">链路</span>
          </router-link>

          <router-link to="/settings" class="td-nav-item" active-class="td-nav-item--active">
            <q-icon name="settings" size="20px" />
            <span class="td-nav-label">设置</span>
          </router-link>
        </nav>
      </q-drawer>
    </template>

    <q-page-container>
      <router-view />
    </q-page-container>
  </q-layout>
</template>

<style scoped>
.td-app {
  min-height: 100vh;
}

.td-header {
  background: var(--q-primary);
}

.td-toolbar {
  min-height: 52px;
}

.td-brand {
  display: flex;
  align-items: center;
  font-weight: 600;
  letter-spacing: 0.02em;
}

.td-brand-text {
  font-size: 15px;
}

/* 左侧窄导航栏；不要与日志详情抽屉的 .td-drawer 重名 */
.td-navrail {
  background: color-mix(in srgb, var(--q-primary) 6%, transparent);
}

.td-nav {
  display: flex;
  flex-direction: column;
  padding-top: 6px;
}
</style>
