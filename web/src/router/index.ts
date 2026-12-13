import { createRouter, createWebHistory, type RouteRecordRaw } from 'vue-router'

import { tokenStore } from '@/api/client'
import { useSessionStore } from '@/stores/session'

const routes: RouteRecordRaw[] = [
  {
    path: '/login',
    name: 'login',
    component: () => import('@/views/LoginView.vue'),
    meta: { public: true, title: '登录' },
  },
  {
    path: '/',
    redirect: '/logs',
  },
  {
    path: '/logs',
    name: 'logs',
    component: () => import('@/views/LogsView.vue'),
    meta: { title: '日志' },
  },
  {
    path: '/traces',
    name: 'traces',
    component: () => import('@/views/TracesView.vue'),
    meta: { title: '链路' },
  },
  {
    path: '/traces/:traceId',
    name: 'trace-detail',
    component: () => import('@/views/TraceDetailView.vue'),
    meta: { title: '链路详情' },
  },
  {
    path: '/settings/:tab?',
    name: 'settings',
    component: () => import('@/views/SettingsView.vue'),
    meta: { title: '设置' },
  },
  {
    path: '/:pathMatch(.*)*',
    name: 'not-found',
    component: () => import('@/views/NotFoundView.vue'),
    meta: { public: true, title: '页面不存在' },
  },
]

const router = createRouter({
  // 服务端对所有非 API 路径都回 index.html，因此用 history 模式不需要额外配置
  history: createWebHistory(),
  routes,
})

/**
 * 全局守卫：非公开页面要求已认证。
 *
 * 401 的处理策略：清掉本地令牌并带 `returnUrl` 跳登录页，登录后回到原处。
 */
router.beforeEach(async (to) => {
  if (to.meta.public === true) {
    return true
  }

  const session = useSessionStore()

  if (session.authenticated) {
    return true
  }

  // 有令牌就验一次；没有令牌但后端允许 loopback 匿名访问时也会失败，此时去登录页
  if (tokenStore.get()) {
    const ok = await session.ensureAuthenticated()

    if (ok) {
      return true
    }
  }

  return {
    name: 'login',
    query: { returnUrl: to.fullPath },
  }
})

router.afterEach((to) => {
  const title = typeof to.meta.title === 'string' ? to.meta.title : null
  document.title = title ? `${title} · TraceDuck` : 'TraceDuck'
})

export default router
