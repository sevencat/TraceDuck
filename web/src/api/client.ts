/**
 * 统一 HTTP 封装。设计文档 §9.1、§11.1。
 *
 * - 令牌存在 sessionStorage，每次请求注入 `Authorization: Bearer`；不使用 Cookie，因此无 CSRF 面。
 * - 401 抛 `UnauthorizedError`，由路由守卫与调用方统一处理（跳登录页）。
 * - 后端错误体为 `problem+json` 或 `{ error, detail }`，这里统一解析成 `ApiError`。
 */

const TOKEN_KEY = 'traceduck.token'

/** 会话令牌读写（sessionStorage：刷新保留、换标签页失效）。 */
export const tokenStore = {
  get(): string | null {
    try {
      return sessionStorage.getItem(TOKEN_KEY)
    } catch {
      return null
    }
  },
  set(token: string): void {
    try {
      sessionStorage.setItem(TOKEN_KEY, token)
    } catch {
      // 隐私模式下 sessionStorage 可能不可用，忽略
    }
  },
  clear(): void {
    try {
      sessionStorage.removeItem(TOKEN_KEY)
    } catch {
      // 忽略
    }
  },
}

/** 未认证：调用方应跳转登录页。 */
export class UnauthorizedError extends Error {
  constructor(message = '未认证或令牌已失效') {
    super(message)
    this.name = 'UnauthorizedError'
  }
}

/** 后端返回的结构化错误。 */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    message: string,
    readonly detail?: string,
    readonly requestId?: string,
  ) {
    super(message)
    this.name = 'ApiError'
  }
}

/** 请求被取消。 */
export class AbortedError extends Error {
  constructor() {
    super('请求已取消')
    this.name = 'AbortedError'
  }
}

export interface RequestOptions {
  method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  body?: unknown
  signal?: AbortSignal
  /** 显式覆盖令牌（登录校验时还没写进 sessionStorage）。 */
  token?: string | null
  /** 不注入令牌（`/api/auth/verify`、`/healthz`）。 */
  anonymous?: boolean
}

/** 基础请求。 */
export async function request<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const headers: Record<string, string> = { Accept: 'application/json' }
  const method = options.method ?? 'GET'

  if (options.body !== undefined) {
    headers['Content-Type'] = 'application/json'
  }

  if (!options.anonymous) {
    const token = options.token ?? tokenStore.get()
    if (token) {
      headers.Authorization = `Bearer ${token}`
    }
  }

  let response: Response

  try {
    response = await fetch(path, {
      method,
      headers,
      body: options.body === undefined ? undefined : JSON.stringify(options.body),
      signal: options.signal,
    })
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') {
      throw new AbortedError()
    }
    throw new ApiError(0, '无法连接 TraceDuck 服务', error instanceof Error ? error.message : undefined)
  }

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw await toApiError(response)
  }

  if (response.status === 204) {
    return undefined as T
  }

  const contentType = response.headers.get('content-type') ?? ''

  if (!contentType.includes('json')) {
    // 非 JSON 成功响应（例如纯文本），按文本返回
    return (await response.text()) as unknown as T
  }

  return (await response.json()) as T
}

async function toApiError(response: Response): Promise<ApiError> {
  const requestId = response.headers.get('x-request-id') ?? undefined
  let message = `请求失败（HTTP ${response.status}）`
  let detail: string | undefined

  try {
    const text = await response.text()

    if (text) {
      try {
        const parsed = JSON.parse(text) as Record<string, unknown>

        // problem+json：{ type, title, status, detail, traceId }
        if (typeof parsed.title === 'string') {
          message = parsed.title
          detail = typeof parsed.detail === 'string' ? parsed.detail : undefined
        } else if (typeof parsed.error === 'string') {
          message = parsed.error
          detail = typeof parsed.detail === 'string' ? parsed.detail : undefined
        }
      } catch {
        detail = text.slice(0, 300)
      }
    }
  } catch {
    // 读取响应体失败时保留默认消息
  }

  return new ApiError(response.status, message, detail, requestId)
}

/** 把错误转成界面上可展示的一段文字。 */
export function describeError(error: unknown): string {
  if (error instanceof ApiError) {
    return error.detail ? `${error.message}：${error.detail}` : error.message
  }

  if (error instanceof Error) {
    return error.message
  }

  return String(error)
}
