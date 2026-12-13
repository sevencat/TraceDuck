# web —— TraceDuck 前端

Vue 3 + TypeScript + Vite + Quasar，构建成**单文件** `index.html` 后 gzip 内嵌进后端 DLL。
设计文档 §10、§13.2。

## 环境要求

- Node.js ≥ 20（开发用 26 验证过）
- 后端 `.NET 10`

## 开发

```powershell
# 终端 1：起后端（前端 dev server 会代理 /api、/v1 到这里）
dotnet run --project src/TraceDuck.Server

# 终端 2：起前端开发服务器
cd web
npm install
npm run dev        # http://localhost:5173
```

开发时不需要构建内嵌资源；`vite.config.ts` 已把 `/api`、`/v1`、`/healthz`、`/readyz`
代理到 `http://127.0.0.1:5080`。

## 构建（生成内嵌资源）

```powershell
cd web
npm run build
```

`npm run build` 做两件事：

1. `vite build` → `dist/index.html`（JS/CSS 全部内联，单文件）
2. `scripts/embed-webui.mjs` → 压缩成 `src/TraceDuck.Server/WebUI/index.html.gz`

然后编译后端即可把界面打进 DLL：

```powershell
dotnet build src/TraceDuck.Server
dotnet run --project src/TraceDuck.Server
# 浏览器打开 http://127.0.0.1:5080
```

单文件目标：gzip 后 ≤ 3 MB（当前约 307 KB）。超限时构建只告警、不阻断。

## 目录

```text
web/src/
  main.ts                 应用入口（Quasar 插件、Dark、Notify、Dialog）
  App.vue                 外壳：顶部栏 + 左侧 64px 导航
  router/                 路由与鉴权守卫（未认证跳 /login）
  stores/
    session.ts            令牌（sessionStorage）+ 登录/校验
    preferences.ts        主题、时间预设、自动刷新
  api/
    client.ts             fetch 封装、problem+json 解析、401 处理
    admin.ts              日志/设置/Key/存储
    traces.ts             链路与统计
    types.ts              与后端契约一一对应的类型
  utils/format.ts         字节/耗时/时间/时长格式化
  views/                  LoginView、LogsView、TracesView、TraceDetailView、SettingsView
  components/
    PlaceholderPage.vue   功能未落地时的明确空态（不假装能用）
    settings/             Overview / Storage / ApiKeys / Integration 面板
```

## 当前实现状态

| 页面 | 状态 |
| --- | --- |
| 登录（令牌） | 已实现：`/api/auth/verify` 校验 → sessionStorage；支持一次性 `?token=` |
| 顶部栏 / 导航 / 主题 | 已实现：主题经 Quasar `Dark` 插件切换，跟随系统可选；偏好存 localStorage |
| 设置 · 运行状态 | 已实现：`/api/stats` 5 秒轮询，队列/写入/spool/磁盘 |
| 设置 · 存储与保留 | 已实现：`/api/settings` 读写（持久化到 meta 库）、日文件列表、手动删除 |
| 设置 · API Key | 已实现：增删改查，明文只展示一次 |
| 设置 · 接入示例 | 已实现：环境变量 / 代码 / curl / NLog 四段，依据当前 origin 生成 |
| 日志页 | **占位**：等 M3 查询 API |
| 链路页 / 链路详情 | **占位**：等 M3 查询 API |

## 注意

- **不要用 `import 'quasar/src/css/index.sass'`**：`@quasar/vite-plugin` 的 `sassVariables`
  以 Quasar 自身文件为基准解析路径，在 Windows 本地路径下会失败。这里用预编译的
  `quasar/dist/quasar.css`，品牌色走运行时 `config.brand`。
- **暗色主题必须调 `Dark.set()`**：只加 DOM class 不会让 Quasar 组件变暗。
- 令牌存 `sessionStorage`，同一标签页刷新保留，新标签页需重新输入（设计文档 §11.1）。
