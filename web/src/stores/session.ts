import { defineStore } from 'pinia'
import { ref } from 'vue'

import { login as loginApi, verifyToken } from '@/api/admin'
import { tokenStore, UnauthorizedError } from '@/api/client'

/**
 * 会话状态。设计文档 §11.1：只做 Token，服务端不建会话。
 *
 * 令牌存 sessionStorage：同一标签页刷新仍有效；关闭或新开标签页需要重新输入。
 */
export const useSessionStore = defineStore('session', () => {
  const token = ref<string | null>(tokenStore.get())
  const authenticated = ref(false)
  const checking = ref(false)
  /** 未配置 AdminToken 时后端只允许本机访问，前端提示一下 */
  const loopbackOnly = ref(false)

  function setToken(value: string): void {
    token.value = value
    tokenStore.set(value)
  }

  function clear(): void {
    token.value = null
    authenticated.value = false
    tokenStore.clear()
  }

  /** 登录：调 /api/auth/verify 校验，成功后写入 sessionStorage。 */
  async function login(candidate: string): Promise<void> {
    checking.value = true

    try {
      await loginApi(candidate)
      setToken(candidate)
      authenticated.value = true
    } finally {
      checking.value = false
    }
  }

  /**
   * 启动时确认当前令牌是否有效。
   * 返回 `true` 表示可以直接进入主界面。
   */
  async function ensureAuthenticated(): Promise<boolean> {
    if (checking.value) {
      return authenticated.value
    }

    const current = token.value

    if (!current) {
      authenticated.value = false
      return false
    }

    checking.value = true

    try {
      await verifyToken(current)
      authenticated.value = true
      return true
    } catch (error) {
      if (error instanceof UnauthorizedError) {
        // 未配置 AdminToken 时后端允许 loopback 匿名访问，这里区分一下给用户提示
        loopbackOnly.value = true
      }

      authenticated.value = false
      return false
    } finally {
      checking.value = false
    }
  }

  /** 一次性的 `?token=xxx` 便捷入口：读取后立刻从地址栏移除。 */
  function consumeUrlToken(): string | null {
    const url = new URL(window.location.href)
    const fromQuery = url.searchParams.get('token')

    if (!fromQuery) {
      return null
    }

    url.searchParams.delete('token')
    window.history.replaceState({}, '', url.toString())

    return fromQuery
  }

  return {
    token,
    authenticated,
    checking,
    loopbackOnly,
    login,
    clear,
    ensureAuthenticated,
    consumeUrlToken,
  }
})
