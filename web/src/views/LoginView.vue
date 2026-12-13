<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Notify } from 'quasar'

import { describeError, tokenStore, UnauthorizedError } from '@/api/client'
import { getHealth } from '@/api/traces'
import { useSessionStore } from '@/stores/session'

const route = useRoute()
const router = useRouter()
const session = useSessionStore()

const tokenInput = ref('')
const submitting = ref(false)
const errorText = ref('')
const serviceOnline = ref<boolean | null>(null)
const serviceVersionNote = ref('')

/** 登录后回到原来的页面；没有就直接进日志页。 */
const returnUrl = computed(() => {
  const value = route.query.returnUrl
  return typeof value === 'string' && value.startsWith('/') ? value : '/logs'
})

onMounted(async () => {
  // 支持一次性的 /?token=xxx：读出来直接尝试登录，然后从地址栏移除
  const urlToken = session.consumeUrlToken()

  if (urlToken) {
    tokenInput.value = urlToken
    await submit()
    return
  }

  // 已有有效令牌就无需再登录
  if (tokenStore.get()) {
    const ok = await session.ensureAuthenticated()

    if (ok) {
      await router.replace(returnUrl.value)
      return
    }
  }

  try {
    const health = await getHealth()
    serviceOnline.value = health.status === 'ok'
    serviceVersionNote.value = health.logFile ? `日志：${health.logFile}` : ''
  } catch (error) {
    serviceOnline.value = false
    serviceVersionNote.value = describeError(error)
  }
})

async function submit(): Promise<void> {
  const candidate = tokenInput.value.trim()

  if (!candidate) {
    errorText.value = '请输入管理员令牌'
    return
  }

  submitting.value = true
  errorText.value = ''

  try {
    await session.login(candidate)
    await router.replace(returnUrl.value)
  } catch (error) {
    if (error instanceof UnauthorizedError) {
      errorText.value = '令牌无效。请检查 Auth:AdminToken 配置，或服务端是否允许本机访问。'
    } else {
      errorText.value = describeError(error)
    }

    Notify.create({ type: 'negative', message: errorText.value, position: 'top' })
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <div class="td-login">
    <div class="td-login-card">
      <div class="td-login-head">
        <q-icon name="timeline" size="34px" color="primary" />
        <div>
          <div class="td-login-title">TraceDuck</div>
          <div class="td-login-subtitle">日志与调用链可观测性平台</div>
        </div>
      </div>

      <q-form class="q-mt-lg" @submit.prevent="submit">
        <q-input
          v-model="tokenInput"
          type="password"
          label="管理员令牌"
          placeholder="Auth:AdminToken"
          autofocus
          outlined
          dense
          :disable="submitting"
          :error="!!errorText"
          :error-message="errorText"
          @update:model-value="errorText = ''"
        >
          <template #prepend>
            <q-icon name="key" />
          </template>
        </q-input>

        <q-btn
          class="q-mt-md full-width"
          type="submit"
          color="primary"
          label="进入"
          :loading="submitting"
          no-caps
        />
      </q-form>

      <div class="td-login-foot">
        <template v-if="serviceOnline === true">
          <q-icon name="check_circle" color="positive" size="14px" />
          <span>服务已就绪</span>
        </template>
        <template v-else-if="serviceOnline === false">
          <q-icon name="error" color="negative" size="14px" />
          <span>无法连接服务：{{ serviceVersionNote }}</span>
        </template>

        <div class="q-mt-xs td-login-hint">
          令牌仅保存在本标签页（sessionStorage），关闭标签页后需重新输入。
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.td-login {
  display: flex;
  align-items: center;
  justify-content: center;
  min-height: 100vh;
  background:
    radial-gradient(circle at 20% 20%, rgba(25, 118, 210, 0.14), transparent 42%),
    radial-gradient(circle at 80% 70%, rgba(38, 166, 154, 0.12), transparent 45%),
    var(--q-dark-page, #f5f6f8);
}

.td-login-card {
  width: 360px;
  padding: 28px 26px 22px;
  border-radius: 12px;
  background: var(--q-color-surface, #fff);
  box-shadow: 0 12px 40px rgba(0, 0, 0, 0.14);
}

.td-login-head {
  display: flex;
  align-items: center;
  gap: 12px;
}

.td-login-title {
  font-size: 20px;
  font-weight: 650;
  letter-spacing: 0.01em;
}

.td-login-subtitle {
  font-size: 12.5px;
  opacity: 0.65;
}

.td-login-foot {
  margin-top: 18px;
  font-size: 12px;
  opacity: 0.8;
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}

.td-login-hint {
  opacity: 0.7;
  line-height: 1.5;
}
</style>
