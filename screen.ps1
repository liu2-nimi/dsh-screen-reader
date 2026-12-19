param(
  [Parameter(Mandatory = $true)][string]$OutPng,
  [Parameter(Mandatory = $true)][string]$OutJson,
  [string]$Window = '',
  [ValidateSet('read', 'windows')][string]$Action = 'read'
)

$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Write-Result($result) {
  $json = $result | ConvertTo-Json -Depth 8 -Compress
  [System.IO.File]::WriteAllText($OutJson, $json, $utf8)
}

$script:asTaskOp = $null
function Await-WinRt($winRtTask, $resultType) {
  if ($null -eq $script:asTaskOp) {
    $script:asTaskOp = @([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
      })[0]
  }
  if ($null -eq $script:asTaskOp) { throw 'WinRT AsTask bridge unavailable' }
  $asTask = $script:asTaskOp.MakeGenericMethod($resultType)
  $task = $asTask.Invoke($null, @($winRtTask))
  $task.Wait(-1) | Out-Null
  $task.Result
}

try {
  Add-Type -AssemblyName System.Drawing
  Add-Type -AssemblyName System.Windows.Forms
  Add-Type -AssemblyName System.Runtime.WindowsRuntime

  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DshScreenNative {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);
  public static int[] Bounds(IntPtr h) {
    RECT r;
    if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0 && r.Right > r.Left && r.Bottom > r.Top)
      return new int[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top };
    if (GetWindowRect(h, out r) && r.Right > r.Left && r.Bottom > r.Top)
      return new int[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top };
    return null;
  }
}
'@

  [void][DshScreenNative]::SetProcessDPIAware()

  $windows = @(Get-Process | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and $_.MainWindowTitle } | ForEach-Object {
      $b = [DshScreenNative]::Bounds($_.MainWindowHandle)
      if ($null -ne $b -and $b[0] -gt -10000) {
        [pscustomobject]@{
          title   = $_.MainWindowTitle
          process = $_.ProcessName
          pid     = $_.Id
          x       = $b[0]
          y       = $b[1]
          w       = $b[2]
          h       = $b[3]
        }
      }
    })

  if ($Action -eq 'windows') {
    Write-Result @{ ok = $true; windows = @($windows) }
    exit 0
  }

  if ($Window) {
    $hit = @($windows | Where-Object { $_.title.IndexOf($Window, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 }) | Select-Object -First 1
    if ($null -eq $hit) {
      $titles = ($windows | ForEach-Object { $_.title }) -join '; '
      Write-Result @{ ok = $false; error = "No visible window title contains '$Window'. Visible titles: $titles"; windows = @($windows) }
      exit 0
    }
    $x = [int]$hit.x; $y = [int]$hit.y; $w = [int]$hit.w; $h = [int]$hit.h
    $label = $hit.title
  }
  else {
    $vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $x = [int]$vs.Left; $y = [int]$vs.Top; $w = [int]$vs.Width; $h = [int]$vs.Height
    $label = '(full desktop)'
  }
  if ($w -le 0 -or $h -le 0) { throw 'The capture rectangle is empty.' }

  try {
    # The GDI screenshot is the largest managed object of a call: keep it only
    # for capture, PNG save, OCR init and the optional downscale. The finally
    # releases it before OCR decoding/recognition starts (and on error paths).
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $ocrFile = $OutPng
    $scale = 1.0
    try {
      $g = [System.Drawing.Graphics]::FromImage($bmp)
      try {
        $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
      }
      finally {
        $g.Dispose()
      }
      $bmp.Save($OutPng, [System.Drawing.Imaging.ImageFormat]::Png)

      # ---- Local OCR (Windows.Media.Ocr). Completely offline. ----
      $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
      $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType = WindowsRuntime]
      $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Foundation, ContentType = WindowsRuntime]
      $null = [Windows.Storage.StorageFile, Windows.Foundation, ContentType = WindowsRuntime]
      $null = [Windows.Globalization.Language, Windows.Foundation, ContentType = WindowsRuntime]

      $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
      if ($null -eq $engine) {
        $available = ([Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | ForEach-Object { $_.LanguageTag }) -join ', '
        Write-Result @{
          ok = $false; screenshot = $OutPng; target = $label; x = $x; y = $y; width = $w; height = $h
          error = "Windows OCR has no recognizer for the current user profile languages. Installed OCR languages: [$available]. Install one in Windows Settings > Time & language > Language."
        }
        exit 0
      }

      $maxDim = [int][Windows.Media.Ocr.OcrEngine]::MaxImageDimension
      if ($maxDim -gt 0 -and [Math]::Max($w, $h) -gt $maxDim) {
        $scale = [double]$maxDim / [double][Math]::Max($w, $h)
        $sw = [int][Math]::Max(1, [Math]::Round($w * $scale))
        $sh = [int][Math]::Max(1, [Math]::Round($h * $scale))
        $scaled = New-Object System.Drawing.Bitmap($sw, $sh)
        try {
          $sg = [System.Drawing.Graphics]::FromImage($scaled)
          try {
            $sg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $sg.DrawImage($bmp, 0, 0, $sw, $sh)
          }
          finally {
            $sg.Dispose()
          }
          $ocrFile = "$OutPng.ocr.png"
          $scaled.Save($ocrFile, [System.Drawing.Imaging.ImageFormat]::Png)
        }
        finally {
          $scaled.Dispose()
        }
      }
    }
    finally {
      $bmp.Dispose()
    }

    $sbmp = $null
    try {
      $sf = Await-WinRt ([Windows.Storage.StorageFile]::GetFileFromPathAsync($ocrFile)) ([Windows.Storage.StorageFile])
      $stream = Await-WinRt ($sf.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
      try {
        $decoder = Await-WinRt ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $sbmp = Await-WinRt ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        $result = Await-WinRt ($engine.RecognizeAsync($sbmp)) ([Windows.Media.Ocr.OcrResult])
      }
      finally {
        # SoftwareBitmap owns a native copy of the decoded image; free it as
        # soon as recognition has returned instead of leaving it to GC/exit.
        if ($null -ne $sbmp) { $sbmp.Dispose() }
        if ($null -ne $stream) { $stream.Dispose() }
      }
    }
    finally {
      if ($ocrFile -ne $OutPng) { Remove-Item -LiteralPath $ocrFile -Force -ErrorAction SilentlyContinue }
    }
    $sbmp = $null; $stream = $null; $decoder = $null; $sf = $null

    # Stream the result straight to the JSON file, one line object at a time:
    # no in-memory line array and no single large JSON string are built.
    $writer = New-Object System.IO.StreamWriter($OutJson, $false, $utf8)
    try {
      $meta = [ordered]@{
        ok = $true; screenshot = $OutPng; target = $label
        x = $x; y = $y; width = $w; height = $h
        ocrLanguage = $engine.RecognizerLanguage.LanguageTag
        scales = $scale
      }
      $head = $meta | ConvertTo-Json -Compress
      $writer.Write($head.Substring(0, $head.Length - 1))
      $writer.Write(',"lines":[')
      $first = $true
      foreach ($line in $result.Lines) {
        if ($line.Words.Count -eq 0) { continue }
        $minX = [double]::MaxValue; $minY = [double]::MaxValue
        $maxX = [double]::MinValue; $maxY = [double]::MinValue
        foreach ($word in $line.Words) {
          $r = $word.BoundingRect
          if ($r.X -lt $minX) { $minX = $r.X }
          if ($r.Y -lt $minY) { $minY = $r.Y }
          if (($r.X + $r.Width) -gt $maxX) { $maxX = $r.X + $r.Width }
          if (($r.Y + $r.Height) -gt $maxY) { $maxY = $r.Y + $r.Height }
        }
        $item = [ordered]@{
          x    = [int][Math]::Round($x + ($minX / $scale))
          y    = [int][Math]::Round($y + ($minY / $scale))
          w    = [int][Math]::Max(1, [Math]::Round(($maxX - $minX) / $scale))
          h    = [int][Math]::Max(1, [Math]::Round(($maxY - $minY) / $scale))
          text = $line.Text
        }
        if (-not $first) { $writer.Write(',') }
        $writer.Write(($item | ConvertTo-Json -Compress))
        $first = $false
      }
      $writer.Write(']}')
    }
    finally {
      $writer.Dispose()
    }
    $result = $null
  }
  catch {
    Write-Result @{
      ok = $false; screenshot = $OutPng; target = $label; x = $x; y = $y; width = $w; height = $h
      error = "Screen captured, but Windows OCR failed: $($_.Exception.Message)"
    }
  }
}
catch {
  Write-Result @{ ok = $false; error = $_.Exception.Message }
}
