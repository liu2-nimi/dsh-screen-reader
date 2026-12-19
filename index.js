import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { mkdir, readFile, readdir, stat, rm, copyFile, rename } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, dirname, basename } from 'node:path'
import { fileURLToPath } from 'node:url'

export const name = 'screen-reader'
export const inject = ['tools']

const execFileP = promisify(execFile)
const HERE = dirname(fileURLToPath(import.meta.url))
const OUT_DIR = join(tmpdir(), 'dsh-screen-reader')
const MAX_KEEP = 20
const MAX_TOTAL_BYTES = 20 * 1024 * 1024
const MAX_AGE_MS = 24 * 60 * 60 * 1000
const RUN_TIMEOUT_MS = 30000

const CJK = '\\u2e80-\\u9fff\\u3000-\\u303f\\uff00-\\uffef'
const CJK_GAP = new RegExp(`(?<=[${CJK}]) +(?=[${CJK}])`, 'g')

/** Browsers / Windows OCR insert spaces between CJK glyphs; collapse those only. */
function cleanText(text) {
  return String(text ?? '').replace(CJK_GAP, '').replace(/\s+/g, ' ').trim()
}

/**
 * Minimal registry-ready tool definition, built locally so this plugin needs no
 * bare imports from the DSH runtime (profile-installed bundles cannot resolve them).
 */
function localTool(options) {
  return { name: options.name, description: options.description, parameters: options.parameters, output: options.output, execute: options.execute }
}

const NOISE_ONLY = /^[^\p{L}\p{N}]+$/u

/** True for OCR garbage: symbol-only fragments or one glyph repeated (e.g. "一一一"). */
function isNoise(text) {
  if (text.length <= 12 && NOISE_ONLY.test(text)) return true
  const glyphs = [...text.replace(/\s+/g, '')]
  if (glyphs.length >= 3 && glyphs.length <= 12 && glyphs.every((c) => c === glyphs[0])) return true
  return false
}

/**
 * Compiled helper, staged in temp under a content-keyed name (an exe launched in
 * place from a plugin dir can fail to write into temp). Returns null if missing.
 */
async function ensureHelper() {
  const src = join(HERE, 'screen.exe')
  try {
    const s = await stat(src)
    const binDir = join(OUT_DIR, 'bin')
    const dst = join(binDir, `screen-${s.size}-${Math.round(s.mtimeMs)}.exe`)
    try { await stat(dst); return dst } catch {}
    await mkdir(binDir, { recursive: true })
    const tmp = `${dst}.${process.pid}-${Math.random().toString(36).slice(2, 8)}.tmp`
    await copyFile(src, tmp)
    await rename(tmp, dst)
    for (const n of await readdir(binDir)) {
      if (n.startsWith('screen-') && n.endsWith('.exe') && n !== basename(dst)) await rm(join(binDir, n), { force: true }).catch(() => {})
    }
    return dst
  } catch {
    return null
  }
}

async function runCapture({ action, window: windowTitle, signal }) {
  await mkdir(OUT_DIR, { recursive: true })
  const stamp = `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`
  const png = join(OUT_DIR, `screen-${stamp}.png`)
  const json = join(OUT_DIR, `screen-${stamp}.json`)
  const helper = await ensureHelper()
  let error
  try {
    if (helper) {
      const args = ['-OutPng', png, '-OutJson', json, '-Action', action]
      if (action === 'read' && windowTitle) args.push('-Window', windowTitle)
      await execFileP(helper, args, { timeout: RUN_TIMEOUT_MS, windowsHide: true, maxBuffer: 1024 * 1024, signal })
    } else {
      // Fallback for a copied plugin that is missing screen.exe.
      const script = join(HERE, 'screen.ps1')
      const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script, '-OutPng', png, '-OutJson', json, '-Action', action]
      if (action === 'read' && windowTitle) args.push('-Window', windowTitle)
      await execFileP('powershell.exe', args, { timeout: RUN_TIMEOUT_MS, windowsHide: true, maxBuffer: 1024 * 1024, signal })
    }
  } catch (err) {
    error = err
  }
  let result
  try {
    result = JSON.parse(await readFile(json, 'utf8'))
  } catch {
    // no usable result file
  }
  await rm(json, { force: true }).catch(() => {})
  if (!result) {
    if (error?.killed || error?.code === 'ETIMEDOUT') throw new Error(`screen capture timed out after ${RUN_TIMEOUT_MS / 1000}s`)
    if (error?.code === 'ABORTED' || error?.name === 'AbortError') throw new Error('screen capture was cancelled')
    const detail = (error?.stderr || error?.message || '').toString().trim().slice(0, 600)
    throw new Error(`screen capture failed: ${detail || 'no result returned'}`)
  }
  if (result.ok !== true && result.screenshot) await rm(result.screenshot, { force: true }).catch(() => {})
  void prune(png)
  return result
}

/** Bounded retention: newest first; drop beyond 20 files, over 20 MB total, or older than 24 h. */
async function prune(keepPath) {
  try {
    const names = (await readdir(OUT_DIR)).filter((n) => n.startsWith('screen-'))
    const items = await Promise.all(names.map(async (n) => {
      try {
        const s = await stat(join(OUT_DIR, n))
        return { n, mtime: s.mtimeMs, size: s.size }
      } catch {
        return null
      }
    }))
    const list = items.filter(Boolean).sort((a, b) => b.mtime - a.mtime)
    const keepName = keepPath ? basename(keepPath) : ''
    const now = Date.now()
    let kept = 0
    let bytes = 0
    for (const it of list) {
      const isCurrent = it.n === keepName
      const expired = now - it.mtime > MAX_AGE_MS
      const overCount = kept >= MAX_KEEP
      const overSize = kept > 0 && bytes + it.size > MAX_TOTAL_BYTES
      if (!isCurrent && (expired || overCount || overSize)) {
        await rm(join(OUT_DIR, it.n), { force: true }).catch(() => {})
      } else {
        kept++
        bytes += it.size
      }
    }
  } catch {
    // pruning is best-effort
  }
}

const windowsTool = localTool({
  name: 'screen_windows',
  description: 'List the visible top-level windows on the current Windows desktop: title, process name, pid, and screen rectangle. Local and offline; no OCR, no network, no model calls. Use it to pick a window title for screen_read.',
  parameters: {},
  output: {
    schema: { type: 'object', additionalProperties: true },
    render(_args, value) {
      const windows = Array.isArray(value.windows) ? value.windows : []
      const lines = windows.map((w) => `- "${w.title}" | ${w.process} (pid ${w.pid}) | screen x=${w.x} y=${w.y} ${w.w}x${w.h}`)
      return [{ type: 'text', text: `VISIBLE WINDOWS (${windows.length})\n${lines.join('\n') || '(none)'}` }]
    },
  },
  async execute(_args, exec) {
    const r = await runCapture({ action: 'windows', signal: exec?.signal })
    if (r.ok !== true) throw new Error(r.error || 'window listing failed')
    return { ok: true, windows: r.windows ?? [] }
  },
})

const readTool = localTool({
  name: 'screen_read',
  description:
    'Read the current Windows desktop as text. Captures the full desktop or the on-screen area of one visible window, runs the built-in local Windows OCR engine, and returns the recognized text plus the saved screenshot path. The text is compacted on-device before it reaches you (free, no model): CJK inter-glyph spaces removed, duplicate lines and symbol-only OCR noise dropped, output capped. Entirely local and offline: no network, no OCR API and no model call per run, so it adds no API spend beyond the returned text tokens. Use it to see what is on screen before or after UI actions; prefer `window` to capture only the relevant window. OCR reads text only: it does not describe pictures, charts, colors or layout, and misses very small or stylized text. Requires an unlocked desktop.',
  parameters: {
    type: 'object',
    properties: {
      window: { type: 'string', description: 'Part of a visible top-level window title to capture just that window (case-insensitive substring match). Omit to capture the full desktop.' },
      coords: { type: 'boolean', description: 'Prefix each OCR line with its screen rectangle as [x,y,w,h] pixels, for clicking. Disables dedupe/noise dropping so every line stays clickable. Default false.' },
      raw: { type: 'boolean', description: 'Skip dedupe and noise dropping; return every cleaned OCR line. Default false (compact).' },
      max_chars: { type: 'integer', description: 'Hard cap on OCR characters returned (default 2000, range 200-12000). Larger output costs more conversation tokens.' },
    },
    additionalProperties: false,
  },
  output: {
    schema: { type: 'object', additionalProperties: true },
    render(_args, value) {
      const saved = value.rawChars > 0 ? Math.round((1 - value.totalChars / value.rawChars) * 100) : 0
      const head = [
        `SCREEN ${value.width}x${value.height} | target: ${value.target} | OCR ${value.ocrLanguage || 'n/a'} | ${value.rawLineCount}->${value.lineCount} lines (${value.noiseLines} noise, ${value.duplicateLines} dup dropped) | ${value.rawChars}->${value.totalChars} chars (-${saved}%)${value.truncated ? ` | TRUNCATED to ${value.text.length} chars` : ''}`,
        value.lineCount === 0 ? '(no text recognized)' : value.text,
        `[screenshot saved: ${value.screenshot}]`,
      ]
      return [{ type: 'text', text: head.join('\n') }]
    },
  },
  async execute(args, exec) {
    const maxChars = Math.min(12000, Math.max(200, Math.round(Number(args?.max_chars) || 2000)))
    const wantCoords = args?.coords === true
    const raw = args?.raw === true || wantCoords
    const r = await runCapture({ action: 'read', window: args?.window, signal: exec?.signal })
    if (r.ok !== true) throw new Error(r.error || 'screen read failed')
    const lines = Array.isArray(r.lines) ? r.lines : []
    r.lines = null
    // Single pass: count raw/compacted sizes and build the capped output text
    // directly, without intermediate copies of the complete OCR text.
    const seen = raw ? null : new Set()
    let rawLineCount = 0
    let rawChars = 0
    let lineCount = 0
    let noise = 0
    let duplicates = 0
    let totalChars = 0
    let text = ''
    let capped = false
    for (const l of lines) {
      const trimmed = String(l.text ?? '').trim()
      if (!trimmed) continue
      rawLineCount++
      rawChars += trimmed.length + (rawLineCount > 1 ? 1 : 0)
      const cleaned = cleanText(l.text)
      if (!cleaned) continue
      if (!raw) {
        if (isNoise(cleaned)) { noise++; continue }
        if (seen.has(cleaned)) { duplicates++; continue }
        seen.add(cleaned)
      }
      lineCount++
      const piece = wantCoords ? `[${l.x},${l.y},${l.w},${l.h}] ${cleaned}` : cleaned
      totalChars += piece.length + (lineCount > 1 ? 1 : 0)
      if (!capped) {
        const chunk = lineCount > 1 ? '\n' + piece : piece
        const room = maxChars - text.length
        if (chunk.length <= room) text += chunk
        else { text += chunk.slice(0, room); capped = true }
      }
    }
    return {
      ok: true,
      target: r.target,
      width: r.width,
      height: r.height,
      ocrLanguage: r.ocrLanguage,
      rawLineCount,
      lineCount,
      noiseLines: noise,
      duplicateLines: duplicates,
      rawChars,
      totalChars,
      truncated: totalChars > maxChars,
      text,
      screenshot: r.screenshot,
    }
  },
})

export function apply(ctx) {
  ctx.effect(() => ctx.tools.register(windowsTool))
  ctx.effect(() => ctx.tools.register(readTool))
}
