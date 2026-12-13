// 把 vite build 产出的单体 index.html 压缩成 index.html.gz，并放进后端工程内嵌目录。
//
// 设计文档 §13.2：前端 singlefile → gzip → EmbeddedResource → DLL。
// 这样发布产物只有 exe + 配置，不需要随附静态目录。

import { createHash } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, statSync, writeFileSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { gzipSync } from 'node:zlib'

const scriptDir = dirname(fileURLToPath(import.meta.url))
const webRoot = resolve(scriptDir, '..')
const sourceHtml = join(webRoot, 'dist', 'index.html')
const targetDir = resolve(webRoot, '..', 'src', 'TraceDuck.Server', 'WebUI')
const targetGz = join(targetDir, 'index.html.gz')

if (!existsSync(sourceHtml)) {
  console.error(`[embed-webui] 找不到 ${sourceHtml}，请先执行 vite build`)
  process.exit(1)
}

const html = readFileSync(sourceHtml)
const gz = gzipSync(html, { level: 9 })

mkdirSync(targetDir, { recursive: true })
writeFileSync(targetGz, gz)

const hash = createHash('sha256').update(gz).digest('hex').slice(0, 12)

console.log(
  `[embed-webui] dist/index.html ${(html.length / 1024).toFixed(1)} KB` +
    ` → WebUI/index.html.gz ${(gz.length / 1024).toFixed(1)} KB` +
    `（sha256:${hash}）`,
)

// 单文件目标：gzip 后不超过 3 MB（设计文档 §10.9）；超过只警告，不阻断构建
const limitBytes = 3 * 1024 * 1024

if (gz.length > limitBytes) {
  console.warn(
    `[embed-webui] 警告：gzip 后 ${(gz.length / 1024 / 1024).toFixed(2)} MB，` +
      `超过 3 MB 目标，考虑按需引入 Quasar 组件或拆分图表模块`,
  )
}

// 附带写一份大小记录，便于在 CI 里跟踪体积变化
const statsPath = join(webRoot, 'dist', 'bundle-size.json')
writeFileSync(
  statsPath,
  JSON.stringify(
    {
      htmlBytes: html.length,
      gzipBytes: gz.length,
      sha256: hash,
      builtAt: new Date().toISOString(),
      source: statSync(sourceHtml).mtime.toISOString(),
    },
    null,
    2,
  ),
)
