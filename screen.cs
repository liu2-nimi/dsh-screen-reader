// dsh-screen-reader native helper (C# 5 / .NET Framework 4.x, x64, no dependencies).
// Build (Windows SDK + .NET Framework csc):
//   csc /nologo /optimize+ /platform:x64 /out:screen.exe screen.cs ^
//     /r:<sdk>\UnionMetadata\<ver>\Windows.winmd /r:System.Drawing.dll ^
//     /r:System.Runtime.WindowsRuntime.dll /r:System.Runtime.InteropServices.WindowsRuntime.dll ^
//     /r:<facades>\System.Runtime.dll /r:<facades>\System.Threading.Tasks.dll /r:<facades>\System.ObjectModel.dll
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int dx, int dy, int dw, int dh, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    internal static void DpiAware() { SetProcessDPIAware(); }
    internal static int Metric(int index) { return GetSystemMetrics(index); }

    // Copy the screen rectangle straight into a top-down 32-bit DIB (byte[] BGRA,
    // alpha forced opaque) without GDI+'s extra staging buffers.
    internal static byte[] Capture(int x, int y, int w, int h)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            mem = CreateCompatibleDC(screen);
            var bi = new BITMAPINFO();
            bi.bmiHeader.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bi.bmiHeader.biWidth = w;
            bi.bmiHeader.biHeight = -h;
            bi.bmiHeader.biPlanes = 1;
            bi.bmiHeader.biBitCount = 32;
            bi.bmiHeader.biCompression = 0;
            IntPtr bits;
            dib = CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            old = SelectObject(mem, dib);
            if (!BitBlt(mem, 0, 0, w, h, screen, x, y, 0x40CC0020))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            int bytes = w * h * 4;
            byte[] pixels = new byte[bytes];
            Marshal.Copy(bits, pixels, 0, bytes);
            for (int i = 3; i < bytes; i += 4) pixels[i] = 255;
            return pixels;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }

    internal static int[] Bounds(IntPtr h)
    {
        RECT r;
        if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0 && r.Right > r.Left && r.Bottom > r.Top)
            return new int[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top };
        if (GetWindowRect(h, out r) && r.Right > r.Left && r.Bottom > r.Top)
            return new int[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top };
        return null;
    }
}

internal sealed class WinInfo
{
    public string title, process;
    public int pid, x, y, w, h;
}

internal static class Program
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private static readonly bool Debug = Environment.GetEnvironmentVariable("DSH_SCREEN_DEBUG") == "1";
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static void Mark(string label)
    {
        if (!Debug) return;
        var p = Process.GetCurrentProcess();
        p.Refresh();
        Console.Error.WriteLine("{0,6} ms ws={1,6:F1} MB peak={2,6:F1} MB  {3}", Clock.ElapsedMilliseconds, p.WorkingSet64 / 1048576.0, p.PeakWorkingSet64 / 1048576.0, label);
    }

    private static int Main(string[] argv)
    {
        string outPng = null, outJson = null, window = "", action = "read";
        try
        {
            for (int i = 0; i < argv.Length; i++)
            {
                string a = argv[i].ToLowerInvariant();
                if (a == "-outpng") outPng = argv[++i];
                else if (a == "-outjson") outJson = argv[++i];
                else if (a == "-window") window = argv[++i];
                else if (a == "-action") action = argv[++i].ToLowerInvariant();
            }
            if (outJson == null) throw new ArgumentException("missing -OutJson");
            Native.DpiAware();
            Mark("start");
            List<WinInfo> windows = null;
            if (action == "windows" || window.Length > 0)
            {
                windows = VisibleWindows();
                Mark("windows");
            }
            if (action == "windows")
            {
                File.WriteAllText(outJson, "{\"ok\":true,\"windows\":" + WindowsJson(windows) + "}", Utf8);
                return 0;
            }
            int x, y, w, h;
            string label;
            if (window.Length > 0)
            {
                WinInfo hit = windows.FirstOrDefault(wi => wi.title.IndexOf(window, StringComparison.OrdinalIgnoreCase) >= 0);
                if (hit == null)
                {
                    string titles = string.Join("; ", windows.Select(wi => wi.title).ToArray());
                    File.WriteAllText(outJson, "{\"ok\":false,\"error\":" + Q("No visible window title contains '" + window + "'. Visible titles: " + titles) + ",\"windows\":" + WindowsJson(windows) + "}", Utf8);
                    return 0;
                }
                x = hit.x; y = hit.y; w = hit.w; h = hit.h; label = hit.title;
            }
            else
            {
                x = Native.Metric(76); y = Native.Metric(77); w = Native.Metric(78); h = Native.Metric(79);
                label = "(full desktop)";
            }
            if (w <= 0 || h <= 0) throw new InvalidOperationException("The capture rectangle is empty.");
            Read(outPng, outJson, x, y, w, h, label);
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                if (outJson != null)
                    File.WriteAllText(outJson, "{\"ok\":false,\"error\":" + Q(ex.Message) + "}", Utf8);
                Console.Error.WriteLine(ex.Message);
            }
            catch { }
            return 0;
        }
    }

    private static void Read(string outPng, string outJson, int x, int y, int w, int h, string label)
    {
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null)
            {
                string available = string.Join(", ", OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToArray());
                File.WriteAllText(outJson,
                    "{\"ok\":false,\"screenshot\":" + Q(outPng) + ",\"target\":" + Q(label) + ",\"x\":" + x + ",\"y\":" + y + ",\"width\":" + w + ",\"height\":" + h +
                    ",\"error\":" + Q("Windows OCR has no recognizer for the current user profile languages. Installed OCR languages: [" + available + "]. Install one in Windows Settings > Time & language > Language.") + "}", Utf8);
                return;
            }
            Mark("engine ready");
            string ocrFile = outPng;
            double scale = 1.0;
            SoftwareBitmap sbmp = null;
            OcrResult result;
            try
            {
                bool direct = false;
                int maxDim = (int)OcrEngine.MaxImageDimension;
                if (maxDim > 0 && Math.Max(w, h) > maxDim)
                {
                    // Rare: the image exceeds OCR's limit. Keep the full-res screenshot
                    // and OCR a scaled copy read back from disk.
                    using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                    {
                        using (var g = Graphics.FromImage(bmp))
                            g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
                        bmp.Save(outPng, ImageFormat.Png);
                        scale = (double)maxDim / Math.Max(w, h);
                        int sw = (int)Math.Max(1, Math.Round(w * scale));
                        int sh = (int)Math.Max(1, Math.Round(h * scale));
                        using (var scaled = new Bitmap(sw, sh))
                        {
                            using (var sg = Graphics.FromImage(scaled))
                            {
                                sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                sg.DrawImage(bmp, 0, 0, sw, sh);
                            }
                            ocrFile = outPng + ".ocr.png";
                            scaled.Save(ocrFile, ImageFormat.Png);
                        }
                    }
                    Mark("captured scaled");
                }
                else
                {
                    // Fast path: one BitBlt into a DIB, one SoftwareBitmap copy, then
                    // reuse that same bitmap for the PNG and for OCR.
                    byte[] pixels = Native.Capture(x, y, w, h);
                    Mark("captured");
                    sbmp = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                    pixels = null;
                    Mark("softwarebitmap");
                    SavePng(sbmp, outPng);
                    Mark("saved png");
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Mark("png buffers reclaimed");
                    direct = true;
                }
                if (direct)
                {
                    result = engine.RecognizeAsync(sbmp).AsTask().Result;
                    Mark("recognized");
                }
                else
                {
                    var sf = StorageFile.GetFileFromPathAsync(ocrFile).AsTask().Result;
                    var stream = sf.OpenAsync(FileAccessMode.Read).AsTask().Result;
                    try
                    {
                        var decoder = BitmapDecoder.CreateAsync(stream).AsTask().Result;
                        sbmp = decoder.GetSoftwareBitmapAsync().AsTask().Result;
                        result = engine.RecognizeAsync(sbmp).AsTask().Result;
                        Mark("recognized");
                    }
                    finally
                    {
                        if (stream != null) stream.Dispose();
                    }
                }
            }
            finally
            {
                if (sbmp != null) sbmp.Dispose();
                if (ocrFile != outPng) { try { File.Delete(ocrFile); } catch { } }
            }
            Mark("disposed");
            using (var writer = new StreamWriter(outJson, false, Utf8))
            {
                writer.Write("{\"ok\":true,\"screenshot\":" + Q(outPng) + ",\"target\":" + Q(label) +
                    ",\"x\":" + x + ",\"y\":" + y + ",\"width\":" + w + ",\"height\":" + h +
                    ",\"ocrLanguage\":" + Q(engine.RecognizerLanguage.LanguageTag) + ",\"scales\":" + scale.ToString("R", Inv) + ",\"lines\":[");
                bool first = true;
                foreach (var line in result.Lines)
                {
                    if (line.Words.Count == 0) continue;
                    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                    foreach (var word in line.Words)
                    {
                        var r = word.BoundingRect;
                        if (r.X < minX) minX = r.X;
                        if (r.Y < minY) minY = r.Y;
                        if (r.X + r.Width > maxX) maxX = r.X + r.Width;
                        if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;
                    }
                    if (!first) writer.Write(',');
                    writer.Write("{\"x\":" + (int)Math.Round(x + minX / scale) + ",\"y\":" + (int)Math.Round(y + minY / scale) +
                        ",\"w\":" + (int)Math.Max(1, Math.Round((maxX - minX) / scale)) +
                        ",\"h\":" + (int)Math.Max(1, Math.Round((maxY - minY) / scale)) +
                        ",\"text\":" + Q(line.Text) + "}");
                    first = false;
                }
                writer.Write("]}");
            }
        }
        catch (Exception ex)
        {
            var agg = ex as AggregateException;
            string msg = agg != null && agg.InnerException != null ? agg.InnerException.Message : ex.Message;
            File.WriteAllText(outJson,
                "{\"ok\":false,\"screenshot\":" + Q(outPng) + ",\"target\":" + Q(label) + ",\"x\":" + x + ",\"y\":" + y + ",\"width\":" + w + ",\"height\":" + h +
                ",\"error\":" + Q("Screen captured, but Windows OCR failed: " + msg) + "}", Utf8);
        }
    }

    private static void SavePng(SoftwareBitmap sbmp, string path)
    {
        using (var stream = new InMemoryRandomAccessStream())
        {
            var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask().Result;
            encoder.SetSoftwareBitmap(sbmp);
            encoder.FlushAsync().AsTask().Wait();
            stream.Seek(0);
            using (var input = stream.AsStreamForRead())
            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
        }
    }

    private static List<WinInfo> VisibleWindows()
    {
        var list = new List<WinInfo>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                IntPtr handle = p.MainWindowHandle;
                if (handle == IntPtr.Zero) continue;
                string title = p.MainWindowTitle;
                if (string.IsNullOrEmpty(title)) continue;
                int[] b = Native.Bounds(handle);
                if (b == null || b[0] <= -10000) continue;
                list.Add(new WinInfo { title = title, process = p.ProcessName, pid = p.Id, x = b[0], y = b[1], w = b[2], h = b[3] });
            }
            catch { }
            finally { p.Dispose(); }
        }
        list.Sort((a, b) => string.Compare(a.process, b.process, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    private static string WindowsJson(List<WinInfo> windows)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < windows.Count; i++)
        {
            var wi = windows[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"title\":").Append(Q(wi.title)).Append(",\"process\":").Append(Q(wi.process))
              .Append(",\"pid\":").Append(wi.pid).Append(",\"x\":").Append(wi.x).Append(",\"y\":").Append(wi.y)
              .Append(",\"w\":").Append(wi.w).Append(",\"h\":").Append(wi.h).Append('}');
        }
        return sb.Append(']').ToString();
    }

    private static string Q(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder(s.Length + 16);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", Inv));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
