# NLog 接入示例

用 NLog 自定义 Target 把日志批量发送到 TraceDuck 的私有 JSON 接入端点
`POST /api/ingest/logs`，用于验证接入契约、排查“日志进不来”的问题。

对应设计文档：`需求.md` §6.4（私有 JSON 批量接口）、§9.1（鉴权与错误码）。

## 这个示例做了什么

- 自定义 `TraceDuckTarget`：攒批（200 条或 1 秒）→ 序列化 → 可选 gzip → HTTP POST。
- 字段映射对齐契约：`level` 归一到 `Trace/Debug/Info/Warn/Error/Fatal`，`exception` 单独成列，其余属性统一转字符串放进 `attributes`。
- `traceId`/`spanId` 自动从 `Activity.Current` 读取：ASP.NET Core 入站请求、`HttpClient` 出站调用会自己创建 Activity，业务代码不用手工传。
- 请求头 `X-Api-Key` 携带 API Key；401 只提示一次，429/503 有限重试并退避。
- `--dry-run`：只把将发送的 JSON 打到控制台，不真正请求，方便核对字段。

## 运行

需要 .NET 10 SDK。

```powershell
# 1) 不需要 TraceDuck 在运行：先看看会发什么
dotnet run --project examples/NLogExample -- --dry-run

# 2) 真实发送（先在 TraceDuck“设置 → API Keys”创建 ingest 权限的 Key）
$env:TRACEDUCK_API_KEY = "td_xxxxxxxx_yyyyyyyy"
$env:TRACEDUCK_ENDPOINT = "http://127.0.0.1:5080/api/ingest/logs"   # 可省略
dotnet run --project examples/NLogExample
```

发完后打开 TraceDuck 的 Logs 页面，按服务名 `nlog-example` 过滤；点其中一条带 `traceId` 的日志可以跳到链路视图。

## 预期的请求体

```json
{
  "defaults": { "service": "nlog-example", "environment": "dev", "host": "MACHINE" },
  "items": [
    {
      "timestamp": "2026-12-13T12:15:19.8339104Z",
      "level": "Info",
      "message": "order created",
      "logger": "TraceDuck.NLogExample.Program",
      "traceId": "41a883df66f292e8eaee9a5c4483b009",
      "spanId": "c533e13fca176062",
      "attributes": { "order.id": "ORD-1000", "user.id": "u-363" }
    },
    {
      "timestamp": "2026-12-13T12:15:20.0109666Z",
      "level": "Error",
      "message": "payment failed",
      "exception": "System.TimeoutException: payment gateway did not respond within 3000ms",
      "attributes": { "order.id": "ORD-1007", "pay.gateway": "acme-pay", "retry": "2" }
    }
  ]
}
```

成功返回 `202 Accepted`，形如 `{ "accepted": 51, "rejected": 0 }`；队列满或磁盘不足返回 `429`，客户端应退避重试。

## 关键配置（nlog.config）

```xml
<extensions>
  <add assembly="TraceDuck.NLogExample" />
</extensions>

<target xsi:type="TraceDuck"
        name="traceduck"
        endpoint="${environment:variable=TRACEDUCK_ENDPOINT:default=http://127.0.0.1:5080/api/ingest/logs}"
        apiKey="${environment:variable=TRACEDUCK_API_KEY:default=}"
        service="nlog-example"
        environment="dev"
        batchSize="200"
        flushIntervalMs="1000"
        compress="true" />
```

| 属性 | 默认 | 说明 |
| --- | --- | --- |
| `endpoint` | `http://127.0.0.1:5080/api/ingest/logs` | 接入地址 |
| `apiKey` | 空 | 放在 `X-Api-Key` 请求头；为空会收到 401 |
| `service` / `environment` | `nlog-example` / `dev` | 请求体 `defaults`，单条未指定时生效 |
| `batchSize` | 200 | 攒够多少条立即发送 |
| `flushIntervalMs` | 1000 | 最长等待多久强制发送 |
| `compress` | true | gzip 压缩请求体（服务端支持 `Content-Encoding: gzip`） |
| `maxAttributeLength` | 4096 | 单条属性值截断长度 |

## 接入到自己项目

1. 把 `TraceDuckTarget.cs` 复制到目标项目（或做成独立公共库）。
2. `nlog.config` 加 `<extensions><add assembly="你的程序集名" /></extensions>`。
3. 目标里配置 `endpoint` 与 `apiKey`，`<rules>` 加一条 `logger` 指向该 target。
4. 业务日志按需加属性：`logEvent.Properties["order.id"] = orderId;`（NLog 的 `Logger.WithProperty`、`ScopeContext` 也可）。

> 注意：本示例只发日志。链路（Span）请用 OTLP 接入 `/v1/traces`，两边通过同一个 `traceId` 关联。

## 排查

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| 控制台有日志、TraceDuck 没有 | Key 缺失/错误（401），或服务端未启动 | 设置 `TRACEDUCK_API_KEY`；确认端口与进程 |
| 只有部分日志到达 | 批次未攒满且进程被强杀 | 正常关闭（`LogManager.Shutdown()`）会强制刷盘 |
| `traceId` 为空 | 当前线程没有 Activity | 在 ASP.NET Core/`HttpClient` 调用链内记录，或手工创建 `Activity` |
| 中文乱码 | 控制台编码 | 数据本身是 UTF-8；设置 `Console.OutputEncoding = Encoding.UTF8` 即可 |

NLog 内部错误（发送失败原因）默认不输出，需要时在 `Program.cs` 开头加：

```csharp
NLog.Common.InternalLogger.LogLevel = NLog.LogLevel.Debug;
NLog.Common.InternalLogger.LogToConsole = true;
```
