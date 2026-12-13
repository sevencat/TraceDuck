import { fileURLToPath, URL } from 'node:url'

import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { quasar, transformAssetUrls } from '@quasar/vite-plugin'
import { viteSingleFile } from 'vite-plugin-singlefile'

/**
 * 前端构建：Vue 3 + Quasar + singlefile。
 *
 * 产物为单个 `dist/index.html`（JS/CSS 全部内联），再由 `scripts/embed-webui.mjs`
 * 压缩成 `src/TraceDuck.Server/WebUI/index.html.gz` 嵌入 DLL。设计文档 §13.2。
 */
export default defineConfig({
  plugins: [
    vue({ template: { transformAssetUrls } }),

    // Quasar 插件：处理 Quasar 组件里的资源引用（transformAssetUrls）。
    //
    // 这里不传 `sassVariables`：它会以 Quasar 自身文件为基准去 import 变量文件，
    // 在 Windows + 本地路径下解析失败。样式改用预编译的 `quasar/dist/quasar.css`，
    // 品牌色通过 Quasar 运行时 config.brand 注入（见 main.ts），效果一致且构建更稳。
    quasar({}),

    // 单文件：把 JS/CSS 内联进 index.html，避免发布时还要带静态目录
    viteSingleFile({ removeViteModuleLoader: true }),
  ],

  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },

  build: {
    target: 'es2022',
    outDir: 'dist',
    emptyOutDir: true,
    cssCodeSplit: false,
    assetsInlineLimit: 100_000_000,
    reportCompressedSize: false,
    chunkSizeWarningLimit: 4096,
  },

  server: {
    port: 5173,
    // 开发时把 API 代理到本机 TraceDuck，避免跨域与手工配 base URL
    proxy: {
      '/api': 'http://127.0.0.1:5080',
      '/v1': 'http://127.0.0.1:5080',
      '/healthz': 'http://127.0.0.1:5080',
      '/readyz': 'http://127.0.0.1:5080',
    },
  },
})
