<#
.SYNOPSIS
    向 TraceDuck 灌入一批"看起来像真的"演示数据：多服务链路 + 关联日志。

.DESCRIPTION
    生成 N 条链路（默认 60），每条含 1 个根 Span 与 2~3 个子 Span，
    并为每个 Span 生成 1~2 条关联日志（带 traceId / spanId，可在链路详情里点开）。
    数据分布在最近 60 分钟内，因此关键词检索（默认 2 小时窗口）能直接命中。

    通过标准 OTLP/HTTP JSON 接口写入，不需要任何额外依赖。

.PARAMETER BaseUrl
    服务地址。默认 http://127.0.0.1:5080

.PARAMETER Token
    具备 ingest 作用域的 API Key（td_ 开头）。不传则尝试从环境变量 TRACEDUCK_TOKEN 读取。

.PARAMETER Traces
    链路数量。默认 60（约 240 个 Span、约 360 条日志）。

.EXAMPLE
    ./scripts/seed-demo-data.ps1 -Token td_xxxxxxxx

.EXAMPLE
    ./scripts/seed-demo-data.ps1 -BaseUrl http://127.0.0.1:5080 -Token td_xxx -Traces 200
#>
[CmdletBinding()]
param(
    [string] $BaseUrl = 'http://127.0.0.1:5080',
    [string] $Token = $env:TRACEDUCK_TOKEN,
    [int] $Traces = 60
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# 脚本本身是 UTF-8，控制台默认是 GBK：不显式设成 UTF-8 中文会显示成乱码
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch {
    # 某些宿主不支持改编码，忽略
}

if ([string]::IsNullOrWhiteSpace($Token)) {
    Write-Host '缺少 API Key。请用 -Token td_xxx 传入，或先设置环境变量 TRACEDUCK_TOKEN。' -ForegroundColor Yellow
    Write-Host '获取方式：登录 Web UI → 设置 → API Key → 新建（勾选 ingest 与 query）。' -ForegroundColor Yellow
    exit 1
}

$headers = @{ Authorization = "Bearer $Token" }

# ---------------- 数据素材 ----------------

# 服务与其下游：根服务 → 子服务，形成有层次的调用链
$topologies = @(
    @{ Root = 'gateway';       Children = @('order-api', 'user-api') }
    @{ Root = 'order-api';     Children = @('pay-api', 'inventory-api') }
    @{ Root = 'pay-api';       Children = @('inventory-api') }
    @{ Root = 'gateway';       Children = @('order-api', 'order-api') }
    @{ Root = 'order-api';     Children = @('pay-api') }
)

$operations = @{
    'gateway'       = @('POST /api/orders', 'GET /api/orders/{id}', 'GET /api/health')
    'order-api'     = @('CreateOrder', 'GetOrder', 'ListOrders')
    'pay-api'       = @('ChargeCard', 'Refund', 'QueryPayment')
    'user-api'      = @('Authenticate', 'LoadProfile')
    'inventory-api' = @('ReserveStock', 'ReleaseStock')
}

$messages = @{
    'gateway'       = @('request accepted', 'route resolved', 'response sent')
    'order-api'     = @('order created', 'order loaded', 'order list built')
    'pay-api'       = @('payment authorized', 'payment captured', 'gateway responded')
    'user-api'      = @('token validated', 'profile loaded')
    'inventory-api' = @('stock reserved', 'stock released', 'insufficient stock')
}

$errorMessages = @(
    'downstream returned 503',
    'connection reset by peer',
    'read timeout after 30000 ms',
    'deadlock detected, transaction rolled back',
    'payment gateway rejected: card declined'
)

$timeoutMessage = 'Request timeout while calling downstream (30000 ms exceeded)'
$timeoutStack = @'
System.TimeoutException: The operation has timed out.
   at Pay.Api.HttpClientExtensions.SendWithRetry(HttpClient client, HttpRequestMessage request)
   at Pay.Api.PaymentGateway.ChargeAsync(ChargeRequest request) in /src/Pay.Api/PaymentGateway.cs:line 87
   --- End of inner exception stack trace ---
   at Order.Api.OrderService.CreateAsync(CreateOrderCommand command) in /src/Order.Api/OrderService.cs:line 142
'@

$random = [Random]::new(20261214)
$now = [DateTimeOffset]::UtcNow

function Get-UnixNanos([DateTimeOffset] $value) {
    # OTLP JSON 的 timeUnixNano 是纳秒字符串
    return ($value.ToUnixTimeMilliseconds() * 1000000).ToString()
}

function New-Attribute([string] $key, [string] $value) {
    return @{ key = $key; value = @{ stringValue = [string] $value } }
}

# ---------------- 生成 ----------------

$spans = New-Object System.Collections.Generic.List[object]
$logs = New-Object System.Collections.Generic.List[object]

for ($t = 0; $t -lt $Traces; $t++) {
    $topology = $topologies[$random.Next($topologies.Count)]
    $traceId = ([guid]::NewGuid().ToString('N'))

    # 时间分布在最近 60 分钟内，越近越密（模拟流量）
    $offsetSeconds = [math]::Round(3600 * [math]::Pow($random.NextDouble(), 1.6))
    $rootStart = $now.AddSeconds(-$offsetSeconds)

    $isErrorTrace = $random.NextDouble() -lt 0.08
    $isSlowTrace = $random.NextDouble() -lt 0.06

    $rootDurationMs = if ($isSlowTrace) { $random.Next(1200, 4200) } else { $random.Next(40, 260) }
    $rootSpanId = ([guid]::NewGuid().ToString('N')).Substring(0, 16)
    $rootOperation = $operations[$topology.Root][$random.Next($operations[$topology.Root].Count)]
    $rootService = $topology.Root

    $spanRecords = @()
    $spanRecords += @{
        Service   = $rootService
        SpanId    = $rootSpanId
        Parent    = $null
        Operation = $rootOperation
        Start     = $rootStart
        Duration  = $rootDurationMs
        IsError   = $isErrorTrace
        Kind      = 'Server'
    }

    # 子 Span 依次串在根后面，偏移量递增
    $cursorMs = 0
    $childSpanIds = @()

    foreach ($childService in $topology.Children) {
        $cursorMs += $random.Next(3, 40)
        $childDuration = [math]::Max(1, [math]::Min($rootDurationMs - $cursorMs, $random.Next(8, 120)))
        $childSpanId = ([guid]::NewGuid().ToString('N')).Substring(0, 16)
        $childOperation = $operations[$childService][$random.Next($operations[$childService].Count)]

        $spanRecords += @{
            Service   = $childService
            SpanId    = $childSpanId
            Parent    = $rootSpanId
            Operation = $childOperation
            Start     = $rootStart.AddMilliseconds($cursorMs)
            Duration  = $childDuration
            IsError   = $isErrorTrace -and ($random.NextDouble() -lt 0.5)
            Kind      = 'Client'
        }

        $childSpanIds += $childSpanId

        # 偶尔来一层孙子 Span，让瀑布图有三层
        if ($random.NextDouble() -lt 0.35) {
            $grandChildService = $topology.Children[$random.Next($topology.Children.Count)]
            $grandChildSpanId = ([guid]::NewGuid().ToString('N')).Substring(0, 16)

            $spanRecords += @{
                Service   = $grandChildService
                SpanId    = $grandChildSpanId
                Parent    = $childSpanId
                Operation = $operations[$grandChildService][$random.Next($operations[$grandChildService].Count)]
                Start     = $rootStart.AddMilliseconds($cursorMs + $random.Next(1, 10))
                Duration  = [math]::Max(1, [math]::Min($childDuration - 2, $random.Next(3, 40)))
                IsError   = $false
                Kind      = 'Internal'
            }
        }
    }

    foreach ($record in $spanRecords) {
        $endTime = $record.Start.AddMilliseconds($record.Duration)

        $attributes = @(
            (New-Attribute 'http.method' 'POST'),
            (New-Attribute 'http.status_code' $(if ($record.IsError) { '500' } else { '200' })),
            (New-Attribute 'order.id' ("ORD-{0:D5}" -f $random.Next(1, 99999)))
        )

        if ($record.IsError) {
            $attributes += (New-Attribute 'error' 'true')
        }

        $status = if ($record.IsError) {
            @{ code = 2; message = 'internal error' }
        } else {
            @{ code = 1 }
        }

        $spans.Add(@{
                traceId           = $traceId
                spanId            = $record.SpanId
                parentSpanId      = if ($record.Parent) { $record.Parent } else { $null }
                name              = $record.Operation
                kind              = if ($record.Kind -eq 'Server') { 2 } elseif ($record.Kind -eq 'Client') { 3 } else { 1 }
                startTimeUnixNano = Get-UnixNanos $record.Start
                endTimeUnixNano   = Get-UnixNanos $endTime
                status            = $status
                attributes        = $attributes
                _service          = $record.Service
            })
    }

    # 日志：每个 Span 1~2 条，时间点落在该 Span 内
    foreach ($record in $spanRecords) {
        $logCount = if ($random.NextDouble() -lt 0.55) { 1 } else { 2 }

        for ($l = 0; $l -lt $logCount; $l++) {
            $logTime = $record.Start.AddMilliseconds($random.Next(0, [math]::Max(1, $record.Duration)))

            $isErrorLog = $record.IsError -and ($l -eq 0)
            $isWarnLog = (-not $isErrorLog) -and ($random.NextDouble() -lt 0.12)
            $isTimeoutLog = $isErrorTrace -and ($random.NextDouble() -lt 0.25)

            if ($isTimeoutLog) {
                $message = $timeoutMessage
                $severity = 17   # Error
                $stack = $timeoutStack
            }
            elseif ($isErrorLog) {
                $message = "$($record.Operation) failed: $($errorMessages[$random.Next($errorMessages.Count)])"
                $severity = 17
                $stack = $null
            }
            elseif ($isWarnLog) {
                $message = "$($record.Operation) slow: $($record.Duration) ms"
                $severity = 13   # Warn
                $stack = $null
            }
            else {
                $catalog = $messages[$record.Service]
                $message = $catalog[$random.Next($catalog.Count)]
                $severity = 9    # Info
                $stack = $null
            }

            $logAttributes = @(
                (New-Attribute 'order.id' ("ORD-{0:D5}" -f $random.Next(1, 99999))),
                (New-Attribute 'thread.id' $random.Next(1, 64))
            )

            if ($stack) {
                $logAttributes += (New-Attribute 'exception.type' 'System.TimeoutException')
                $logAttributes += (New-Attribute 'exception.message' 'The operation has timed out.')
                $logAttributes += (New-Attribute 'exception.stacktrace' $stack)
            }

            $logs.Add(@{
                    timeUnixNano   = Get-UnixNanos $logTime
                    severityNumber = $severity
                    severityText   = if ($severity -ge 17) { 'ERROR' } elseif ($severity -ge 13) { 'WARN' } else { 'INFO' }
                    body           = @{ stringValue = $message }
                    traceId        = $traceId
                    spanId         = $record.SpanId
                    attributes     = $logAttributes
                    _service       = $record.Service
                })
        }
    }
}

# ---------------- 按服务分组发送 ----------------

$spanPayloads = $spans | Group-Object { $_._service }
$logPayloads = $logs | Group-Object { $_._service }

$sentSpans = 0
$sentLogs = 0

foreach ($group in $spanPayloads) {
    $service = $group.Name
    $items = @($group.Group | ForEach-Object {
            $clone = @{}
            foreach ($key in $_.Keys) { if (-not $key.StartsWith('_')) { $clone[$key] = $_[$key] } }
            $clone
        })

    $body = @{
        resourceSpans = @(
            @{
                resource   = @{
                    attributes = @(
                        (New-Attribute 'service.name' $service),
                        (New-Attribute 'deployment.environment.name' 'prod'),
                        (New-Attribute 'host.name' ('demo-' + $service))
                    )
                }
                scopeSpans = @(
                    @{
                        scope = @{ name = 'TraceDuck.Demo' }
                        spans = $items
                    }
                )
            }
        )
    } | ConvertTo-Json -Depth 12 -Compress

    Invoke-RestMethod -Method Post -Uri "$BaseUrl/v1/traces" -Headers $headers -ContentType 'application/json' -Body $body | Out-Null
    $sentSpans += $items.Count
    Write-Host ("  Span  {0,-16} {1,5} 条" -f $service, $items.Count)
}

foreach ($group in $logPayloads) {
    $service = $group.Name
    $items = @($group.Group | ForEach-Object {
            $clone = @{}
            foreach ($key in $_.Keys) { if (-not $key.StartsWith('_')) { $clone[$key] = $_[$key] } }
            $clone
        })

    $body = @{
        resourceLogs = @(
            @{
                resource  = @{
                    attributes = @(
                        (New-Attribute 'service.name' $service),
                        (New-Attribute 'deployment.environment.name' 'prod'),
                        (New-Attribute 'host.name' ('demo-' + $service))
                    )
                }
                scopeLogs = @(
                    @{
                        scope      = @{ name = 'TraceDuck.Demo' }
                        logRecords = $items
                    }
                )
            }
        )
    } | ConvertTo-Json -Depth 12 -Compress

    Invoke-RestMethod -Method Post -Uri "$BaseUrl/v1/logs" -Headers $headers -ContentType 'application/json' -Body $body | Out-Null
    $sentLogs += $items.Count
    Write-Host ("  Log   {0,-16} {1,5} 条" -f $service, $items.Count)
}

Write-Host ''
Write-Host ("已写入 {0} 条链路：{1} 个 Span，{2} 条日志。" -f $Traces, $sentSpans, $sentLogs) -ForegroundColor Green
Write-Host '等待 2 秒让管线刷盘…'
Start-Sleep -Seconds 2
Write-Host "打开 $BaseUrl 查看：日志页搜索 timeout / 按服务筛选，链路页看瀑布图。" -ForegroundColor Cyan
