import { createApp } from 'vue'
import { createPinia } from 'pinia'
import { Dark, Dialog, Loading, Notify, Quasar } from 'quasar'
import zhCn from 'quasar/lang/zh-CN'

// Quasar 样式：用预编译版本，避免构建期 sass 依赖；品牌色通过 config.brand 注入
import 'quasar/dist/quasar.css'
import '@quasar/extras/material-icons/material-icons.css'

import App from './App.vue'
import router from './router'
import './styles/app.scss'

const app = createApp(App)

app.use(createPinia())
app.use(router)

app.use(Quasar, {
  // Dark 插件：暗色主题必须通过它切换，只改 DOM class 不会生效
  plugins: { Dark, Dialog, Notify, Loading },
  lang: zhCn,
  config: {
    dark: false,
    brand: {
      primary: '#1976d2',
      secondary: '#26a69a',
      accent: '#9c27b0',
      positive: '#21ba45',
      negative: '#c10015',
      info: '#31ccec',
      warning: '#f2c037',
    },
  },
})

// Dark 是单例：preferences store 直接 import 并调用 Dark.set()，
// 这里不需要挂到 globalProperties。
app.mount('#app')