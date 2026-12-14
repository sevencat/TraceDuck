# TraceDuck

单机日志与链路可观测平台：一个可执行文件，自带 Web UI，接收 OTLP，按天落盘，用 DuckDB 或 SQLite 存储。

- **接入**：OTLP/HTTP（Protobuf + JSON）、私有 JSON 批量接口，全部支持 gzip
- **存储**：按 UTC 天分文件，`Storage:Backend` 可在 `duckdb` 与 `sqlite` 之间切换
- **界面**：日志检索（关键词 / 服务 / 级别 / 属性过滤 / 直方图 / facets）、链路瀑布图、设置页
- **部署**：单个可执行文件 + 前端内嵌，无外部数据库、无 Node 运行时依赖

---

## 目录

- [快速开始](#快速开始)
- [服务器配置](#服务器配置)
- [接入数据](#接入数据)
- [NLog 相关](#nlog-相关)
- [灌演示数据](#灌演示数据)
- [端点速查](#端点速查)
- [开发与构建](#开发与构建)
- [故障排查](#故障排查)

---

## 快速开始

### 前置

- .NET 10 SDK（构建）/ .NET 10 运行时（仅运行）
- 前端已构建并内嵌在 `src/TraceDuck.Server/WebUI/index.html.gz`，克隆后直接运行即可；改了前端才需要 Node 20+

### 运行

```bash
dotnet run --project src/TraceDuck.Server
```

打开 <http://127.0.0.1:5080>，登录页输入管理员令牌。

**第一步必须配管理员令牌**，否则管理接口只能从本机访问、且无法创建 API Key：

```bash
# 方式一：命令行参数
dotnet run --project src/TraceDuck.Server -- --Auth:AdminToken=你的令牌

# 方式二：改 appsettings.json 的 Auth:AdminToken
```

登录后到 **设置 → API Key → 新建**，勾选 `ingest`（或 `ingest`+`query`），
**明文只显示一次**，复制保存。

> 未配置 `Auth:AdminToken` 时，管理接口（`/api/settings`、`/api/stats`）只允许 loopback 访问。
> 远程访问必须在配置文件里设令牌。

### 数据目录

默认在**可执行文件同级**的 `data/` 下：

```
data/
├── meta/         # 元数据库（设置、API Key、日文件注册表）
├── telemetry/    # 遥测数据，按 UTC 天一个文件
├── spool/        # 刷盘失败的批次暂存，重启后重放
├── trash/        # 删除的日文件（保留以便误删恢复）
├── logs/         # 服务自身日志（位置由 nlog.config 决定，见下）
├── temp/
└── locks/        # 单实例锁
```

同一数据目录**同时只能被一个实例打开**（文件锁）。停止进程才能启动第二个。

---

## 服务器配置

配置文件是 `src/TraceDuck.Server/appsettings.json`（发布后与可执行文件同级）。
所有项都可以用命令行参数或环境变量覆盖，例如：

```bash
# 命令行（冒号分隔层级）
--TraceDuck:DataDir=D:\traceduck-data --TraceDuck:Backend=sqlite

# 环境变量（双下划线代替冒号）
set TraceDuck__Backend=sqlite
```

### `TraceDuck` — 存储与保留

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `DataDir` | 空 → `<exe目录>/data` | 数据根目录。空/相对路径按 **exe 所在目录**解析，绝对路径原样使用。必须可写；不要放网络盘 |
| `Backend` | `duckdb` | `duckdb` 或 `sqlite`。未知值启动失败并列出可选值。**切换后端不会迁移数据**，见下方说明 |
| `RetentionDays` | `7` | 保留天数（1~365），按 UTC 天整文件删除 |
| `MaxDiskBytes` | `0` | 磁盘上限，`0` 表示不限；超限按最旧已关闭文件优先清理 |
| `LateWindowDays` | `3` | 晚到数据可回写的历史天数，必须 ≤ `RetentionDays` |
| `IdleSwitchSeconds` | `120` | 日文件从读写切回只读前的空闲秒数（仅 DuckDB） |
| `DuckDbMemoryLimit` | `1GB` | DuckDB 内存上限（仅 DuckDB） |
| `DuckDbThreads` | `0` | DuckDB 线程数，`0` 表示自动（仅 DuckDB） |

**`duckdb` 与 `sqlite` 怎么选**

| | `duckdb` | `sqlite` |
| --- | --- | --- |
| 布局 | 一天一个库，库内 96 个 15 分钟分区 | 一天一个文件，日志/Span 各一张表 + 索引 |
| 聚合查询 | 快（列存，毫秒级） | 慢一个量级（百毫秒级） |
| 点查（最近 N 条 / 按 traceId） | 较慢 | 快（B-tree 索引） |
| 磁盘 | 压缩，约占原始 1/4 | 基本不压缩，约为 DuckDB 的 5 倍 |
| 适合 | 每天千万条以上 | 每天几百万条、单机自用 |

实测数据（300 万日志 + 50 万 Span 单日）见 `spikes/StorageCompare/report-3m.md`。

> 两种后端的文件格式互不认识（`.duckdb` vs `.sqlite`）。换后端前必须清空或备份 `data/meta` 与 `data/telemetry`，
> 否则会看到"有文件但查不到数据"。

### `Ingest` — 接入管线

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `ChannelCapacity` | `100000` | 内存队列容量；满了直接拒绝并返回 429，让客户端退避 |
| `BatchSize` | `2000` | 单批写入条数 |
| `FlushIntervalMs` | `1000` | 攒批最长等待时间 |
| `SpoolMaxBytes` | `2147483648` | spool 目录上限（2 GB） |
| `WriteRetries` | `3` | 刷盘失败重试次数 |
| `Http:MaxBodyBytes` | `16777216` | 请求体上限（16 MB），超限 413 |
| `Http:MaxDecompressedBytes` | `67108864` | 解压后上限（64 MB），防 gzip 炸弹 |
| `Http:RequestsPerMinute` | `2000` | 每个 API Key 每分钟请求数 |
| `Http:RateLimitEnabled` | `true` | 是否启用上面的按 Key 限流 |
| `Limits:MaxMessageChars` | `65536` | 正文最大字符数，超出截断 |
| `Limits:MaxExceptionChars` | `262144` | 异常堆栈最大值 |
| `Limits:MaxAttributeKeyChars` | `128` | 属性键长度上限 |
| `Limits:MaxAttributeValueChars` | `4096` | 属性值长度上限 |
| `Limits:MaxAttributesBytes` | `32768` | 单条记录全部属性总字节上限 |
| `Limits:MaxSpanEvents` | `64` | 单个 Span 的事件数上限 |
| `Limits:MaxItemsPerRequest` | `1000` | 私有 JSON 单请求条数上限 |
| `Limits:MaxOtlpRecordsPerRequest` | `20000` | OTLP 单请求记录数上限 |

### `Auth` — 鉴权

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `AdminToken` | 空 | 管理员令牌。空则管理接口仅允许 loopback。**只通过请求头校验，不建会话、不用 Cookie** |
| `MaxFailedAttemptsPerMinute` | `5` | 同一 IP 每分钟允许的鉴权失败次数 |
| `FailureWindowSeconds` | `60` | 失败计数窗口 |
| `LockoutSeconds` | `60` | 超限后的封禁时长（返回 429 + `Retry-After`） |
| `TrustForwardedFor` | `false` | 是否信任 `X-Forwarded-For`。**该头可伪造**，只有全部入口都经过可信代理时才开，否则限流可被绕过 |

### `Query` — 查询限制

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `MaxRangeDays` | `7` | 单次查询最大跨度（天） |
| `KeywordMaxHours` | `2` | 关键词检索最大时间窗（小时） |
| `MaxPageSize` | `500` | 日志单页上限 |
| `DefaultPageSize` | `100` | 日志默认页大小 |
| `TimeoutSeconds` | `15` | 单次查询超时，超时返回 504 |
| `MaxAttributeFilters` | `10` | 属性过滤条件数上限 |
| `MaxFacetValues` | `50` | facets 每组返回的值上限 |
| `MaxListValues` | `50` | 服务名/级别列表长度上限 |
| `MaxKeywordLength` | `256` | 关键词最大长度 |
| `TraceMaxSpans` | `20000` | 链路详情最多返回的 Span 数 |
| `TraceMaxLogs` | `1000` | 链路详情关联日志上限 |
| `TraceMaxPageSize` | `100` | 链路列表单页上限 |
| `TraceTagCandidateLimit` | `2000` | Tag 过滤时的候选链路上限 |

### `Urls` 与监听地址

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `Urls` | `http://127.0.0.1:5080` | Kestrel 监听地址。对外提供服务改成 `http://0.0.0.0:5080` |
| `AllowedHosts` | `*` | 主机名白名单 |

> `launchSettings.json` 里另有一套 `dotnet run` 用的端口（5099），
> 命令行/环境变量的 `Urls` 优先级更高。

### `Logging` — 服务自身日志

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `Logging:LogLevel:Default` | `Information` | Microsoft 侧过滤器 |
| `Logging:LogLevel:Microsoft.AspNetCore` | `Warning` | 压低框架噪声 |

落盘位置、滚动、保留**由 `nlog.config` 决定**，不在 appsettings 里（见下一节）。

---

## 接入数据

三个入口，都要求 API Key（`X-Api-Key: td_xxx` 或 `Authorization: Bearer td_xxx`）：

| 端点 | 用途 |
| --- | --- |
| `POST /v1/logs` | 标准 OTLP/HTTP Logs（Protobuf 或 JSON，可 gzip） |
| `POST /v1/traces` | 标准 OTLP/HTTP Traces |
| `POST /api/ingest/logs` | 私有 JSON 批量（NLog/Serilog 自定义 Target 用） |

`GET /v1/metrics` 显式返回 **404**（v1 不支持 metrics）。

### 方式一：OTLP（推荐，任意语言）

任何 OTel SDK 指向本服务即可。以 OpenTelemetry .NET 为例：

```csharp
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("order-api"))
    .WithTracing(t => t.AddOtlpExporter(o =>
    {
        o.Endpoint = new Uri("http://127.0.0.1:5080/v1/traces");
        o.Protocol = OtlpExportProtocol.HttpProtobuf;
        o.Headers = "x-api-key=td_你的Key";
    }))
    .WithLogging(l => l.AddOtlpExporter(o =>
    {
        o.Endpoint = new Uri("http://127.0.0.1:5080/v1/logs");
        o.Protocol = OtlpExportProtocol.HttpProtobuf;
        o.Headers = "x-api-key=td_你的Key";
    }));
```

服务名来自资源属性 `service.name`，环境来自 `deployment.environment.name`，主机来自 `host.name`。

### 方式二：私有 JSON 批量

适合不想引 OTel SDK 的场景，一个 POST 就能写一批：

```bash
curl -X POST http://127.0.0.1:5080/api/ingest/logs \
  -H "X-Api-Key: td_你的Key" \
  -H "Content-Type: application/json" \
  -d '{
    "defaults": { "service": "order-api", "environment": "prod", "host": "h1", "logger": "OrderService" },
    "items": [
      {
        "level": "Error",
        "message": "create order failed: timeout",
        "traceId": "0af7651916cd43dd8448eb211c80319c",
        "spanId": "b7ad6b7169203331",
        "exception": "System.TimeoutException: gateway timeout",
        "attributes": { "order.id": "ORD-1001", "http.status_code": "500" }
      }
    ]
  }'
```

> **手动测试时不要写死 `timestamp`**。省略该字段时服务端会用**接收时间**，数据立刻就能查到；
> 写一个固定的过去/未来时间，很容易落到默认 1 小时查询窗口之外，看起来像"没写进去"。

字段说明：

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `defaults.service` | 建议 | 缺省服务名，单条可用 `service` 覆盖；都缺时为 `unknown_service` |
| `defaults.environment` / `host` / `logger` | 否 | 同上，可被单条覆盖 |
| `items[].timestamp` | 否 | ISO 8601；**省略则用服务端接收时间**（手动测试推荐省略） |
| `items[].level` | 否 | `Trace`/`Debug`/`Info`/`Warn`/`Error`/`Fatal`（大小写不敏感），缺省 `Info` |
| `items[].message` | 否 | 正文，超长按 `MaxMessageChars` 截断 |
| `items[].exception` | 否 | 堆栈原文 |
| `items[].traceId` | 否 | 32 位 hex；非法值会被丢弃而不是报错 |
| `items[].spanId` | 否 | 16 位 hex |
| `items[].attributes` | 否 | 任意键值对，值会统一转成字符串 |

返回 `202 Accepted`：`{ accepted, rejected, errors: [{ index, reason }] }`。
队列满时返回 `429` + `Retry-After: 5`，客户端应整体退避重试。

### 用 API Key 而不是管理员令牌

- **管理员令牌**（`Auth:AdminToken`）：进 Web UI、调 `/api/settings`、`/api/stats`、建/删 Key。
- **API Key**（`td_...`）：只有接入与查询权限，按作用域细分 `ingest` / `query` / `admin`。

接入端禁止用管理员令牌——必须走 API Key。这样日志采集端泄露不会导致管理面失守。

---

## NLog 相关

两个完全不同的东西，容易混淆：

### 1. 服务自身的内部日志（`nlog.config`）

TraceDuck 服务自己的日志用 NLog 输出，配置文件是 `src/TraceDuck.Server/nlog.config`，
发布后随程序复制到输出目录，**可以直接改，不用重新编译**。

**代码不覆盖其中任何设置**：写哪个文件、怎么滚动、保留多久、什么级别，全部以配置文件为准。

当前配置的行为：

- 目标：控制台 + `logs/traceduck.log`（相对**程序目录** `AppContext.BaseDirectory`，不是 DataDir）
- 按天归档：`archiveEvery="Day"` → `traceduck_yyyyMMdd.log`
- 保留最近 30 份归档（`maxArchiveFiles="30"`）
- 异步写入（`<targets async="true">`）
- 每行格式：`${longdate}|${logger}|${scope}|${message}`，本地时间

**常见改法**

把日志放到数据目录下（避免程序装到无写权限的目录）：

```xml
<!-- nlog.config -->
<target xsi:type="File" name="allfile"
        fileName="${var:logDirectory}/traceduck.log" ... />
```

`logDirectory` 变量由程序在启动时设为 `<DataDir>/logs`。

只保留 7 天：

```xml
maxArchiveFiles="7"
```

调低级别（默认只输出 Info 及以上）：

```xml
<logger name="*" minlevel="Debug" writeTo="allfile,con" />
```

**配置写错不会导致服务起不来**：读取失败时会在 stderr 打印原因，并退化成"只输出控制台"。

`/healthz` 的 `logFile` 字段返回的是配置文件里文件目标渲染后的真实路径。

> `appsettings.json` 里的 `Logging:LogLevel` 仍然有效——它是 Microsoft 侧的过滤器，
> 与 nlog.config 的规则共同决定最终输出。

### 2. 业务应用用 NLog 接入 TraceDuck

业务侧用 NLog 时，通过私有 JSON 接口把日志推过来。完整可运行示例在
[`examples/NLogExample`](examples/NLogExample)：

```bash
# 1. 在 TraceDuck 创建一个 ingest Key
# 2. 设置环境变量后运行
set TRACEDUCK_ENDPOINT=http://127.0.0.1:5080/api/ingest/logs
set TRACEDUCK_API_KEY=td_你的Key
dotnet run --project examples/NLogExample
```

它的 `nlog.config` 里注册了自定义 Target：

```xml
<extensions>
  <add assembly="TraceDuck.NLogExample" />
</extensions>

<targets>
  <target xsi:type="TraceDuck" name="traceduck"
          endpoint="http://127.0.0.1:5080/api/ingest/logs"
          apiKey="td_你的Key"
          service="order-api"
          environment="prod"
          batchSize="200"
          flushIntervalMs="1000"
          compress="true" />
</targets>

<rules>
  <logger name="*" minlevel="Info" writeTo="traceduck" />
</rules>
```

Target 的行为：

- 攒批（`batchSize` 条或 `flushIntervalMs` 毫秒触发）→ 序列化 → 可选 gzip → POST
- `traceId` / `spanId` **自动取 `Activity.Current`**，业务代码不用手传；
  ASP.NET Core 入站请求与 `HttpClient` 出站调用会自动创建 Activity
- NLog 的 `LogEventInfo.Properties` 会变成 `attributes`
- 401 只提示一次；429/503 有限重试并退避；其它错误写内部日志后丢弃本批
- 关闭时（`LogManager.Shutdown()`）同步刷完剩余条目

`TraceDuckTarget.cs` 可以直接复制进你自己的项目，只依赖 `NLog` 包，没有别的依赖。

> 示例项目只演示日志。**链路（Span）必须走 OTLP** `/v1/traces`，私有 JSON 接口不支持 Span。

---

## 灌演示数据

`scripts/seed-demo-data.ps1` 会生成一批"看起来像真的"数据：多服务链路 + 关联日志。

```powershell
./scripts/seed-demo-data.ps1 -Token td_你的Key
```

参数：

| 参数 | 默认值 | 说明 |
| --- | --- | --- |
| `-BaseUrl` | `http://127.0.0.1:5080` | 服务地址 |
| `-Token` | 环境变量 `TRACEDUCK_TOKEN` | 具备 `ingest` 作用域的 API Key |
| `-Traces` | `60` | 链路数量；每条链路 3~5 个 Span、每个 Span 1~2 条日志 |

生成的内容：

- 5 类服务拓扑（`gateway` → `order-api` / `pay-api` / `inventory-api` / `user-api`），
  2~3 层嵌套，瀑布图能看出层次
- **时间戳在脚本里按"最近 60 分钟"动态生成**，不会过期，灌完直接能查
- 约 8% 链路带错误 Span，6% 是慢链路（1.2~4.2 秒）
- 每 1000 条日志有 1 条 `Request timeout while calling downstream`，附带完整异常堆栈
- 日志带 `traceId` / `spanId`，可以在日志详情里点进链路
- 脚本结束会打印实际写入的 Span 与日志条数

灌完后建议这样看：

1. **日志页** → 关键词 `timeout` → 应该能看到带红色条的错误行
2. 点开任一行 → 切到"异常"页 → 看到完整堆栈
3. 点 TraceId 芯片 → 跳到链路详情 → 瀑布图里看层级与耗时
4. **链路页** → 勾"仅看异常" → 看到失败链路
5. Facet 面板点 `pay-api` → 只看支付服务的日志

---

## 端点速查

### 探针（无需鉴权）

| 端点 | 说明 |
| --- | --- |
| `GET /healthz` | 进程存活，返回 `{ status, uptimeSeconds, logFile }` |
| `GET /readyz` | 元数据库可读 + 数据目录可写；不满足返回 503 |

### 接入（需 `ingest` 作用域的 API Key）

| 端点 | 说明 |
| --- | --- |
| `POST /v1/logs` | OTLP Logs |
| `POST /v1/traces` | OTLP Traces |
| `POST /api/ingest/logs` | 私有 JSON 批量 |
| `GET/POST /v1/metrics` | 固定返回 404 |

### 查询（需 `query` 作用域，或用管理员令牌）

| 端点 | 说明 |
| --- | --- |
| `POST /api/logs/search` | 日志检索：时间窗、服务、级别、关键词、traceId、属性过滤、分页、直方图、facets |
| `GET /api/logs/{logId}?timestamp=…` | 日志详情（完整正文与堆栈） |
| `POST /api/traces/search` | 链路列表 |
| `GET /api/traces/{traceId}` | 链路详情（Span 树 + 关联日志） |
| `GET /api/metadata/services` | 服务名列表（带条数） |
| `GET /api/metadata/operations` | 操作名列表 |

### 管理（需管理员令牌或 loopback）

| 端点 | 说明 |
| --- | --- |
| `POST /api/auth/verify` | 校验令牌，登录页用 |
| `GET /api/settings` / `PUT /api/settings` | 读/改保留天数、磁盘上限等运行时设置 |
| `GET /api/settings/keys` / `POST` / `PATCH` / `DELETE` | API Key 管理（明文只在创建时返回一次） |
| `GET /api/storage/files` | 日文件列表与占用 |
| `DELETE /api/storage/files/{yyyyMMdd}?confirm={yyyyMMdd}` | 删除某天（**必须带 `confirm`**；active 状态拒绝删除） |
| `GET /api/stats` | 队列、吞吐、查询并发、磁盘等快照 |

---

## 开发与构建

### 前端开发（热更新）

```bash
# 终端 1：后端
dotnet run --project src/TraceDuck.Server

# 终端 2：前端（vite 已配置代理到 5080）
cd web
npm install
npm run dev      # http://localhost:5173
```

`vite.config.ts` 把 `/api`、`/v1`、`/healthz`、`/readyz` 代理到 `http://127.0.0.1:5080`。

### 修改前端后重新内嵌

```bash
cd web
npm run typecheck
npm run build    # vite build + 压缩成 WebUI/index.html.gz
```

`npm run build` 会自动执行 `scripts/embed-webui.mjs`，把单文件产物压缩后写进
`src/TraceDuck.Server/WebUI/index.html.gz`，随后被编译进程序集。

> 改了前端不重新 build，界面上看到的还是旧版。

### 测试

```bash
dotnet build TraceDuck.slnx
dotnet test TraceDuck.slnx
```

### 发布单文件

```bash
dotnet publish src/TraceDuck.Server/TraceDuck.Server.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true
```

Linux 把 `-r win-x64` 换成 `-r linux-x64`。Alpine（musl）需要单独发布，不能与 glibc 混用。

发布目录里需要 `appsettings.json` 和 `nlog.config`，改配置不用重新编译。

---

## 故障排查

**启动失败：`数据目录不可写`**
`DataDir` 指向了无写权限的位置（如 `Program Files`）。改成绝对路径指向可写目录。

**启动失败：`已有实例占用数据目录`**
同一目录同时只能跑一个实例。停掉旧进程，或换 `DataDir`。

**登录页进不去 / 管理接口 403**
没配 `Auth:AdminToken` 且不是从本机访问。配上令牌，或从 `127.0.0.1` 访问。

**连续输错令牌后全部 429**
按 IP 限流生效（默认 5 次/分钟 → 封 60 秒）。等 `Retry-After` 秒，或调 `Auth:MaxFailedAttemptsPerMinute`。

**接入返回 401**
API Key 错误、被禁用或已删除。确认 Key 有 `ingest` 作用域，且请求头名是 `X-Api-Key` 或 `Authorization: Bearer`。

**接入返回 403**
Key 没有 `ingest` 作用域。到设置页重建一个。

**接入返回 413**
请求体超过 `Ingest:Http:MaxBodyBytes`（默认 16 MB）或解压后超过 `MaxDecompressedBytes`。减小批量。

**接入返回 429**
队列满或超过按 Key 的每分钟请求数。按 `Retry-After` 退避；长期出现则调大 `ChannelCapacity`。

**查询返回 400 `keyword-range-too-large`**
关键词检索限制在 2 小时窗口内（`Query:KeywordMaxHours`）。缩小时间范围或去掉关键词。

**明明写进去了却查不到**
三个常见原因，按顺序排查：

1. **时间窗口对不上**：界面默认只看最近 1 小时。手动 curl 时如果写死了 `timestamp`（尤其写成了未来时间），
   数据会落在窗口外。去掉该字段，或把界面时间范围调大。
2. **关键词窗口**：带关键词时最多 2 小时，超过会直接 400 而不是返回空。
3. **跨了 UTC 天**：按天分文件，检查 `/api/storage/files` 里是否有预期日期，
   以及界面时间范围是否覆盖了那个 UTC 日。

**查询返回 504**
超过 `Query:TimeoutSeconds`（默认 15 秒）。缩小范围、加过滤条件，或换 `duckdb` 后端。

**切了 `Backend` 之后查不到数据**
两种后端文件格式不同。清空 `data/meta` 与 `data/telemetry` 重新开始，或换回原后端。

**界面是旧版**
前端产物内嵌在程序集里。`cd web && npm run build` 后重新编译后端。

**日志文件在哪**
`/healthz` 的 `logFile` 字段。默认在程序目录的 `logs/` 下（由 `nlog.config` 决定）。
若程序装在无写权限目录，改成 `${var:logDirectory}` 让它落到数据目录。

**服务日志一行都没有**
检查 `nlog.config` 是否被复制到输出目录，以及 stderr 是否有"读取 nlog.config 失败"的提示。

---

## 相关文档

- [`需求.md`](需求.md) — 完整设计文档：架构、数据模型、协议契约、性能目标、实施记录
- [`examples/NLogExample`](examples/NLogExample) — NLog 接入的完整可运行示例
- [`spikes/StorageCompare`](spikes/StorageCompare) — DuckDB 与 SQLite 的选型实测
- [`spikes/M0Probe`](spikes/M0Probe) — DuckDB 关键假设验证程序
