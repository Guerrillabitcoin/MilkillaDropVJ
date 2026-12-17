using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t96b: miniaturas de la hoja. Cuando un preset se carga y se ve en un deck, se captura
/// una imagen pequeña de esa ventana del visualizador y se guarda en
/// %APPDATA%\MilkillaDropVJ\sheet-thumbs\&lt;sha1 de la clave relativa&gt;.png.
/// No carga presets solo para hacer miniaturas ni recorre la biblioteca.
/// </summary>
public static class SheetThumbCache
{
    public const int ThumbWidth = 128;
    public const int ThumbHeight = 72;

    public static string Folder => Path.Combine(PlaylistSheetsStore.Folder, "sheet-thumbs");

    private static readonly Dictionary<string, BitmapSource?> _mem = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _lock = new();

    /// <summary>Nombre estable: SHA-1 de la clave relativa normalizada (minúsculas, '\').</summary>
    public static string FileFor(string relativeKey)
    {
        var norm = (relativeKey ?? "").Replace('/', '\\').Trim().ToLowerInvariant();
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(norm));
        return Path.Combine(Folder, Convert.ToHexString(hash).ToLowerInvariant() + ".png");
    }

    /// <summary>Miniatura en caché (memoria o disco) o null. Solo lee; se llama desde la UI.</summary>
    public static BitmapSource? TryGetImage(string? relativeKey)
    {
        if (string.IsNullOrWhiteSpace(relativeKey)) return null;
        lock (_lock)
        {
            if (_mem.TryGetValue(relativeKey, out var cached)) return cached;
        }
        BitmapSource? img = null;
        try
        {
            var path = FileFor(relativeKey);
            if (File.Exists(path))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bi.UriSource = new Uri(path);
                bi.EndInit();
                bi.Freeze();
                img = bi;
            }
        }
        catch { img = null; }
        lock (_lock) _mem[relativeKey] = img;
        return img;
    }

    private static void Forget(string relativeKey)
    {
        lock (_lock) _mem.Remove(relativeKey);
    }

    public sealed class CaptureResult
    {
        public bool Saved;
        public string Method = "ninguno";
        public string Detail = "";
        public double MeanLuma;
    }

    /// <summary>
    /// Captura la ventana del deck en un hilo de trabajo y guarda la miniatura si no sale negra/vacía.
    /// Prueba PrintWindow(PW_RENDERFULLCONTENT=2), luego PrintWindow(0), luego BitBlt del DC de la ventana.
    /// </summary>
    public static CaptureResult CaptureAndSave(IntPtr hwnd, string relativeKey)
    {
        var r = new CaptureResult();
        try
        {
            if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(relativeKey)) { r.Detail = "sin ventana"; return r; }
            if (!WindowSafe.IsResponsive(hwnd, 60)) { r.Detail = "deck ocupado"; return r; }
            if (!GetClientRect(hwnd, out var rc)) { r.Detail = "sin rect"; return r; }
            var cw = rc.Right - rc.Left;
            var ch = rc.Bottom - rc.Top;
            if (cw < 8 || ch < 8) { r.Detail = "ventana pequeña"; return r; }

            byte[]? good = null;
            foreach (var (name, mode) in new[] { ("PrintWindow(2)", 2u), ("PrintWindow(0)", 0u), ("BitBlt", 99u) })
            {
                var px = Grab(hwnd, cw, ch, mode);
                if (px is null) { r.Detail += name + "=fallo; "; continue; }
                var (mean, spread) = Stats(px);
                r.Detail += name + "=" + mean.ToString("0.0") + "/" + spread.ToString("0.0") + "; ";
                // Negra o vacía: casi todo oscuro y sin variación.
                if (mean < 3.0 && spread < 3.0) continue;
                good = px;
                r.Method = name;
                r.MeanLuma = mean;
                break;
            }
            if (good is null) { r.Detail += "negra/vacía"; return r; }

            var thumb = Scale(good, cw, ch, ThumbWidth, ThumbHeight);
            var src = BitmapSource.Create(ThumbWidth, ThumbHeight, 96, 96, PixelFormats.Bgra32, null, thumb, ThumbWidth * 4);
            src.Freeze();
            Directory.CreateDirectory(Folder);
            var path = FileFor(relativeKey);
            var tmp = path + ".tmp";
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using (var fs = File.Create(tmp)) enc.Save(fs);
            File.Move(tmp, path, true);
            Forget(relativeKey);
            r.Saved = true;
        }
        catch (Exception ex)
        {
            r.Detail += "error: " + ex.Message;
        }
        return r;
    }

    private static byte[]? Grab(IntPtr hwnd, int cw, int ch, uint mode)
    {
        var hdcWnd = GetDC(hwnd);
        if (hdcWnd == IntPtr.Zero) return null;
        var hdcMem = CreateCompatibleDC(hdcWnd);
        var hbm = CreateCompatibleBitmap(hdcWnd, cw, ch);
        var old = SelectObject(hdcMem, hbm);
        try
        {
            bool ok;
            if (mode == 99u) ok = BitBlt(hdcMem, 0, 0, cw, ch, hdcWnd, 0, 0, 0x00CC0020);
            else ok = PrintWindow(hwnd, hdcMem, mode);
            SelectObject(hdcMem, old);
            old = IntPtr.Zero;
            if (!ok) return null;
            var info = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = cw,
                biHeight = -ch,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            var buf = new byte[cw * ch * 4];
            if (GetDIBits(hdcMem, hbm, 0, (uint)ch, buf, ref info, 0) == 0) return null;
            for (var i = 3; i < buf.Length; i += 4) buf[i] = 255;
            return buf;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(hdcMem, old);
            DeleteObject(hbm);
            DeleteDC(hdcMem);
            ReleaseDC(hwnd, hdcWnd);
        }
    }

    /// <summary>Luminancia media y desviación aproximada (muestreo).</summary>
    private static (double Mean, double Spread) Stats(byte[] px)
    {
        long n = 0; double sum = 0, sum2 = 0;
        var step = Math.Max(4, (px.Length / 4 / 4000) * 4);
        for (var i = 0; i + 3 < px.Length; i += step)
        {
            var l = 0.114 * px[i] + 0.587 * px[i + 1] + 0.299 * px[i + 2];
            sum += l; sum2 += l * l; n++;
        }
        if (n == 0) return (0, 0);
        var mean = sum / n;
        var varc = Math.Max(0, sum2 / n - mean * mean);
        return (mean, Math.Sqrt(varc));
    }

    private static byte[] Scale(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (var y = 0; y < dh; y++)
        {
            var y0 = y * sh / dh; var y1 = Math.Max(y0 + 1, (y + 1) * sh / dh);
            for (var x = 0; x < dw; x++)
            {
                var x0 = x * sw / dw; var x1 = Math.Max(x0 + 1, (x + 1) * sw / dw);
                long b = 0, g = 0, rr = 0, n = 0;
                var ys = Math.Max(1, (y1 - y0) / 4);
                var xs = Math.Max(1, (x1 - x0) / 4);
                for (var sy = y0; sy < y1 && sy < sh; sy += ys)
                for (var sx = x0; sx < x1 && sx < sw; sx += xs)
                {
                    var si = (sy * sw + sx) * 4;
                    b += src[si]; g += src[si + 1]; rr += src[si + 2]; n++;
                }
                var di = (y * dw + x) * 4;
                if (n == 0) n = 1;
                dst[di] = (byte)(b / n); dst[di + 1] = (byte)(g / n); dst[di + 2] = (byte)(rr / n); dst[di + 3] = 255;
            }
        }
        return dst;
    }

    #region GDI
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int x, int y, int w, int h, IntPtr hdcSrc, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, byte[] lpvBits, ref BITMAPINFOHEADER lpbi, uint uUsage);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public short biPlanes; public short biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }
    #endregion
}
