# dsh-screen-reader

Local screen reading for DSH agents on Windows. The agent calls `screen_read` to capture the desktop (or one window) and get back recognized text lines from the built-in Windows OCR engine; `screen_windows` lists visible windows so the agent can pick a target.

## Installation (DeepSeek Harness)

This repository is a DSH plugin bundle: `package.json` points `dsh.bundle.patch` at `cordis.patch.yml`, which inserts the `dsh-screen-reader` Cordis plugin that registers `screen_read` and `screen_windows`.

1. Clone this repository to a stable path, e.g. `C:\tools\dsh-screen-reader`.
2. In your DSH profile (`%USERPROFILE%\.dsh\profiles\<profile>\package.json`), add a dependency pointing at the folder — `"dsh-screen-reader": "link:C:/tools/dsh-screen-reader"` (use forward slashes) — and append `"dsh-screen-reader"` to `dsh.profile.bundles`.
3. Build the helper once (recommended): `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1` produces `screen.exe`. Without it the plugin still works through the slower `screen.ps1` fallback.
4. Reload DSH (or toggle the bundle in its plugin settings). Agents in that profile get the two tools.

Build requirements are Windows 10/11 x64, the in-box .NET Framework 4.x compiler (`csc.exe`), the Windows SDK reference metadata (`Windows Kits\10\UnionMetadata\<version>\Windows.winmd`) and .NET Framework reference assemblies with `Facades` (Visual Studio or the .NET Framework targeting pack). `build.ps1` compiles `screen.cs` into `screen.exe`; the plugin copies that binary to `%TEMP%` on first use. The compiled `screen.exe` is intentionally not committed.

## Tools

- `screen_read({ window?, coords?, raw?, max_chars? })` — screenshot the full desktop or the on-screen area of a window whose title contains `window`; returns OCR text lines, compaction stats, truncation info, and the saved screenshot path. With `coords: true` each line is prefixed `[x,y,w,h]` in screen pixels and no line is dropped. `max_chars` defaults to 2000 (range 200–12000) to keep output tokens bounded.
- `screen_windows()` — visible top-level windows with title, process, pid, and rectangle.

## Built-in text compaction

Before the OCR text reaches the model it is compacted locally (free): the spaces Windows OCR inserts between CJK glyphs are removed, repeated whitespace is collapsed, exact duplicate lines are dropped, symbol-only or single-glyph-repeated OCR noise is dropped, and the result is hard-capped at `max_chars`. The first line of every result shows the before/after line and character counts and the percentage saved, so the agent can tell when output was cut. Pass `raw: true` to keep every cleaned line.

## Cost

Every run is local: one short-lived native helper process (`screen.exe`), GDI screen capture, and the OS OCR engine. No network requests and no model or OCR API calls happen inside the plugin, so the only cost is the conversation tokens of the returned text (bounded by `max_chars`). Screenshots are kept under `%TEMP%\dsh-screen-reader` and are not sent to the model automatically.

`screen.exe` is built from the bundled `screen.cs` (C#, .NET Framework 4.x, Windows Runtime OCR projection). The plugin copies it to `%TEMP%\dsh-screen-reader\bin` under a size/mtime-keyed name and runs that copy; stale copies are removed. If `screen.exe` is missing (e.g. the plugin was copied without the binary), `screen.ps1` is used as a slower PowerShell fallback.

## Disk usage

Screenshots do not accumulate without limit. After every capture the folder is pruned to the newest 20 screen files, at most 20 MB in total, and nothing older than 24 hours. On a 2880×1800 desktop one PNG is roughly 0.6–1 MB, so a long session stays around 10–15 MB and is cleared automatically. Only `screen-*.png` in that temp folder are touched; nothing else on disk is deleted.

## Memory usage

Each call runs in its own short-lived `screen.exe` process, so nothing is kept between calls (idle footprint: none). The native helper replaced the PowerShell script, which alone cost ~80 MB and ~1.8 s to start. Inside a call the large objects are released as early as possible:

- Screen pixels are copied once by `BitBlt` straight into a 32-bpp top-down DIB, then into one `SoftwareBitmap`; there is no `System.Drawing` bitmap, no `LockBits` copy and no PNG-decode pass on the fast path. The pixel buffer is dropped before OCR and a GC pass returns the PNG encoder buffers first (peak without that pass was ~122 MB; with it ~105 MB).
- OCR runs on the same `SoftwareBitmap`; it is disposed as soon as recognition returns. OCR result lines are streamed one JSON object at a time to the temp file, so no in-memory line array and no single large JSON string are built. The screenshot PNG is encoded from the same bitmap (`BitmapEncoder`) after the reclaim step.
- `screen_read` never enumerates windows for a full-desktop read (only `screen_windows` and window-targeted reads enumerate; that walk cost ~0.2 s).
- On the Node side `screen_read` walks the OCR lines once, counts the statistics and builds only the `max_chars`-capped output text; a `Set` of kept line texts is still needed for exact deduplication in compact mode (none in `raw`/`coords` mode).
- Measured peak working set for a full-desktop read on a 2880×1800 desktop: ~105 MB, wall time ~1.5–1.9 s (down from ~173 MB and ~4.4 s with PowerShell). Most of the remaining peak is the Windows OCR engine's own working set and the one full-resolution bitmap (~20 MB). Window reads are similar or smaller depending on window size.

## Compatibility

- Windows 10/11 x64 with the .NET Framework 4.x that ships with Windows and the Windows Runtime OCR projection (present on Windows 10/11). The helper `screen.exe` is compiled against those in-box assemblies only; it is not self-contained and needs no installer or extra runtime. `screen.cs` is kept next to it so the binary can be rebuilt with `csc.exe`.
- The PowerShell fallback (`screen.ps1`, used only when `screen.exe` is missing) needs Windows PowerShell 5.1 (`powershell.exe`, never `pwsh`); the script stays ASCII-only so 5.1's ANSI reading of BOM-less scripts cannot garble it.
- Windows OCR needs an OCR language pack matching the screen text (e.g. Simplified Chinese on a zh-CN desktop), an unlocked desktop, and a real visible window for `window` capture.
- No new dependencies or runtime requirements: `index.js` uses only Node built-ins and syntax the plugin already required (Node 14+ / optional chaining and `??`). The disk retention policy is unchanged (newest 20 files, 20 MB total, 24 h max age).

## Limits

- Text only: OCR cannot describe pictures, charts, colors, or layout. A vision-capable model can be pointed at the saved screenshot path for that.
- Window capture copies the window's rectangle as currently visible on screen, so a window covered by another one shows what is in front.
- Requires an unlocked Windows desktop and a Windows OCR language matching the screen's text (install via Settings → Time & language → Language).
- Very small, stylized, or heavily anti-aliased text may be missed; capture a single window via `window` for better results.
- Peak memory is a brief ~105 MB working set on a 2880×1800 full-desktop capture, mostly the Windows OCR engine plus one full-resolution bitmap; see Memory usage.

## License

MIT — see [LICENSE](LICENSE).
