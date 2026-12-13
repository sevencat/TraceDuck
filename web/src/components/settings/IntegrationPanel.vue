<script setup lang="ts">
import { computed, ref } from 'vue'
import { Notify } from 'quasar'

import { copyText } from '@/utils/format'

/** 接入地址：按当前页面推断，用户在反向代理后也能拿到正确前缀。 */
const baseUrl = computed(() => window.location.origin)

/** 用户填的 Key 只用于生成示例文本，不会发出去。 */
const apiKey = ref('')

const keyPlaceholder = 'td_xxxxxxxx_yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy'

const effectiveKey = computed(() => (apiKey.value.trim() ? apiKey.value.trim() : keyPlaceholder))

/** 环境变量方式：SDK 会自动补 /v1/logs、/v1/traces（设计文档 §6.1.1）。 */
const envSnippet = computed(
  () =>
    `export OTEL_EXPORTER_OTLP_ENDPOINT="${baseUrl.value}"\n` +
    `export OTEL_EXPORTER_OTLP_HEADERS="X-Api-Key=${effectiveKey.value}"\n` +
    `export OTEL_EXPORTER_OTLP_PROTOCOL="http/protobuf"\n` +
    `export OTEL_SERVICE_NAME="order-api"`,
)

/** 代码方式：Endpoint 必须写全信号路径，否则会 POST 到 / 得到 405。 */
const codeSnippet = computed(
  () =>
    `builder.Services.AddOpenTelemetry()\n` +
    `    .WithTracing(tracing => tracing\n` +
    `        .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("order-api"))\n` +
    `        .AddOtlpExporter(options =>\n` +
    `        {\n` +
    `            // 注意：Endpoint 必须包含 /v1/traces，只给 base URL 会 405\n` +
    `            options.Endpoint = new Uri("${baseUrl.value}/v1/traces");\n` +
    `            options.Protocol = OtlpExportProtocol.HttpProtobuf;\n` +
    `            options.Headers = "X-Api-Key=${effectiveKey.value}";\n` +
    `        }))\n` +
    `    .WithLogging(logging => logging\n` +
    `        .AddOtlpExporter(options =>\n` +
    `        {\n` +
    `            options.Endpoint = new Uri("${baseUrl.value}/v1/logs");\n` +
    `            options.Protocol = OtlpExportProtocol.HttpProtobuf;\n` +
    `            options.Headers = "X-Api-Key=${effectiveKey.value}";\n` +
    `        }));`,
)

/** 私有 JSON：地址本身就是完整路径，无需拼接。 */
const curlSnippet = computed(
  () =>
    `curl -X POST "${baseUrl.value}/api/ingest/logs" \\\n` +
    `  -H "Content-Type: application/json" \\\n` +
    `  -H "X-Api-Key: ${effectiveKey.value}" \\\n` +
    `  -d '{ "defaults": { "service": "order-api", "environment": "prod" },\n` +
    `        "items": [ { "level": "Info", "message": "order created",\n` +
    `                     "attributes": { "order.id": "ORD-8899" } } ] }'`,
)

/** NLog 自定义 Target：与 examples/NLogExample 保持一致。 */
const nlogSnippet = computed(
  () =>
    `<extensions>\n` +
    `  <add assembly="TraceDuck.NLogExample" />\n` +
    `</extensions>\n\n` +
    `<target xsi:type="TraceDuck" name="traceduck"\n` +
    `        endpoint="${baseUrl.value}/api/ingest/logs"\n` +
    `        apiKey="${effectiveKey.value}"\n` +
    `        service="order-api" environment="prod"\n` +
    `        batchSize="200" flushIntervalMs="1000" compress="true" />`,
)

const blocks = computed(() => [
  {
    id: 'env',
    label: 'OTLP 环境变量（推荐）',
    note: 'SDK 会自动补 /v1/logs 与 /v1/traces；TraceDuck 的接入地址就是服务根地址。',
    text: envSnippet.value,
  },
  {
    id: 'code',
    label: 'OTLP 代码配置',
    note: '代码里配 Endpoint 必须写全信号路径，否则会 POST 到 / 并得到 405（SDK 会静默吞掉这个错误）。',
    text: codeSnippet.value,
  },
  {
    id: 'curl',
    label: '私有 JSON（curl）',
    note: '自定义 Target / 轻量客户端用；走 /api/ingest/logs，不受 OTLP 协议约束。',
    text: curlSnippet.value,
  },
  {
    id: 'nlog',
    label: 'NLog 自定义 Target',
    note: '完整可运行示例见仓库 examples/NLogExample（支持 --dry-run 打印将发送的 JSON）。',
    text: nlogSnippet.value,
  },
])

async function copyBlock(text: string): Promise<void> {
  const ok = await copyText(text)

  Notify.create({
    type: ok ? 'positive' : 'warning',
    message: ok ? '已复制' : '复制失败，请手动选中复制',
  })
}
</script>

<template>
  <div>
    <div class="td-panel-head">
      <div>
        <div class="td-panel-title">接入示例</div>
        <div class="td-panel-desc">
          填入已有的 Key 会把示例里的占位符替换掉；Key 只用于生成本地文本，不会发往服务端。
        </div>
      </div>
    </div>

    <q-input
      v-model="apiKey"
      class="q-mb-md"
      outlined
      dense
      label="API Key（可选）"
      placeholder="粘贴一个 ingest 权限的 Key"
      clearable
    >
      <template #prepend>
        <q-icon name="key" />
      </template>
    </q-input>

    <q-card v-for="block in blocks" :key="block.id" flat bordered class="td-block">
      <div class="td-block-head">
        <div>
          <div class="td-block-title">{{ block.label }}</div>
          <div class="td-block-note">{{ block.note }}</div>
        </div>
        <q-btn flat dense round icon="content_copy" size="sm" @click="copyBlock(block.text)">
          <q-tooltip>复制</q-tooltip>
        </q-btn>
      </div>

      <pre class="td-code td-mono">{{ block.text }}</pre>
    </q-card>
  </div>
</template>

<style scoped>
.td-block {
  margin-bottom: 12px;
}

.td-block-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 16px;
  padding: 12px 14px 8px;
}

.td-block-title {
  font-size: 13px;
  font-weight: 600;
}

.td-block-note {
  margin-top: 3px;
  font-size: 11.5px;
  opacity: 0.66;
  line-height: 1.55;
}

.td-code {
  margin: 0;
  padding: 12px 14px;
  border-top: 1px solid rgba(128, 128, 128, 0.18);
  background: rgba(128, 128, 128, 0.06);
  overflow-x: auto;
  line-height: 1.6;
  font-size: 12px;
  white-space: pre;
}
</style>
