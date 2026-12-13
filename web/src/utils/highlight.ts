/**
 * 关键词高亮片段切分。设计文档 §10.5.6、§8.3.1。
 *
 * 后端返回原文、前端切分高亮（不用 `v-html`），因此：
 * - 不做 HTML 注入，纯文本 + `<mark>` 由模板渲染；
 * - 大小写不敏感，与后端 `ILIKE` 口径一致；
 * - 支持中文（不做词边界，直接子串匹配）。
 */

/** 文本片段：命中与否决定是否高亮。 */
export interface TextSegment {
  text: string
  matched: boolean
}

/**
 * 把文本按关键词切成片段。
 *
 * @param text 原文。
 * @param keyword 关键词；空则整段返回未命中。
 * @param maxLength 预览截断长度（在切分前截断，避免超长文本产生过多片段）。
 */
export function splitHighlight(text: string, keyword: string | null | undefined, maxLength = 0): TextSegment[] {
  const source = maxLength > 0 && text.length > maxLength ? text.slice(0, maxLength) : text

  if (!source) {
    return []
  }

  const needle = keyword?.trim()

  if (!needle) {
    return [{ text: source, matched: false }]
  }

  const segments: TextSegment[] = []
  const lowered = source.toLowerCase()
  const loweredNeedle = needle.toLowerCase()

  let cursor = 0

  while (cursor < source.length) {
    const index = lowered.indexOf(loweredNeedle, cursor)

    if (index < 0) {
      break
    }

    if (index > cursor) {
      segments.push({ text: source.slice(cursor, index), matched: false })
    }

    segments.push({ text: source.slice(index, index + needle.length), matched: true })
    cursor = index + needle.length
  }

  if (cursor < source.length) {
    segments.push({ text: source.slice(cursor), matched: false })
  }

  return segments.length === 0 ? [{ text: source, matched: false }] : segments
}

/** 是否包含关键词（用于决定是否显示"已高亮 N 处"）。 */
export function countMatches(text: string, keyword: string | null | undefined): number {
  if (!keyword?.trim() || !text) {
    return 0
  }

  const needle = keyword.trim().toLowerCase()
  const lowered = text.toLowerCase()

  let count = 0
  let cursor = 0

  while (cursor < lowered.length) {
    const index = lowered.indexOf(needle, cursor)

    if (index < 0) {
      break
    }

    count++
    cursor = index + needle.length
  }

  return count
}
