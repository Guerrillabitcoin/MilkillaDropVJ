using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Arranca BeatDrop si hace falta y carga un .milk con WM_DROPFILES (drag-drop simulado).
/// BeatDrop acepta .milk por drag-drop; no hay API pública documentada.
/// Importante: NO llamar ShowWindow(SW_RESTORE): saca el visualizador de pantalla completa.
/// </summary>
public static class BeatDropLoader
{
    private const uint WM_DROPFILES = 0x0233;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;
    private const uint GMEM_DDESHARE = 0x2000;
    private const int GWL_STYLE = -16;
    private const int WS_CAPTION = 0x00C00000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DROPFILES
    {
        public int pFiles;
        public int ptX;
        public int ptY;
        public int fNC;
        public int fWide;
    }

    public sealed record LoadResult(bool Ok, string Message, bool ProcessStarted);

    /// <summary>
    /// true si la ventana cubre casi todo el monitor (pantalla completa / borderless típico de BeatDrop).
    /// </summary>
    public static bool LooksFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!GetWindowRect(hwnd, out var wr)) return false;
            var mon = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            if (mon == IntPtr.Zero) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return false;
            var ww = wr.Right - wr.Left;
            var wh = wr.Bottom - wr.Top;
            var mw = mi.rcMonitor.Right - mi.rcMonitor.Left;
            var mh = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            if (mw <= 0 || mh <= 0) return false;
            if (ww < mw * 0.95 || wh < mh * 0.95) return false;
            var style = GetWindowLong(hwnd, GWL_STYLE);
            if ((style & WS_CAPTION) == 0) return true;
            return ww >= mw - 4 && wh >= mh - 4;
        }
        catch { return false; }
    }

    /// <param name="targetHwnd">Si no es Zero, carga en esa ventana (deck concreto). Si Zero, usa la primera BeatDrop.</param>
    public static LoadResult LoadMilk(string milkFullPath, AppSettingsState settings, int waitMs = 8000, IntPtr targetHwnd = default)
    {
        if (!File.Exists(milkFullPath))
            return new LoadResult(false, "No existe el archivo: " + milkFullPath, false);

        var exe = DualDeckService.PreferRatesExe(settings.BeatDropPath); // t89: build con rates
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return new LoadResult(false, "Ruta del visualizador no válida en settings.json (BeatDropPath).", false);

        bool started = false;
        var hwnd = targetHwnd;
        if (hwnd == IntPtr.Zero)
            hwnd = FindBeatDropHwnd();
        if (hwnd == IntPtr.Zero)
        {
            try
            {
                var dir = Path.GetDirectoryName(exe)!;
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = dir,
                    UseShellExecute = true
                };
                Process.Start(psi);
                started = true;
            }
            catch (Exception ex)
            {
                return new LoadResult(false, "No se pudo arrancar el visualizador: " + ex.Message, false);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs)
            {
                Thread.Sleep(250);
                hwnd = FindBeatDropHwnd();
                if (hwnd != IntPtr.Zero) break;
            }
        }

        if (hwnd == IntPtr.Zero)
            return new LoadResult(false, "El visualizador arrancó (o debería) pero no encontré la ventana. Arrastra el .milk a mano.", started);

        var wasFs = LooksFullscreen(hwnd);

        // Nunca SW_RESTORE: eso saca BeatDrop de pantalla completa / maximizado.
        // En ventana normal sí intentamos primer plano para que acepte el drop.
        // En fullscreen evitamos SetForegroundWindow (a veces también lo saca).
        // No robamos el foco: WM_DROPFILES por PostMessage no lo necesita.
        _ = wasFs;

        if (!PostDropFiles(hwnd, milkFullPath))
        {
            return new LoadResult(false,
                "Falló WM_DROPFILES. Fallback: arrastra el .milk a la ventana del deck a mano. " +
                "(Si está a pantalla completa y la carga no llega, prueba Alt+Tab al visualizador o carga en modo ventana.)",
                started);
        }

        var msg = "Preset enviado al visualizador: " + Path.GetFileName(milkFullPath);
        if (wasFs) msg += "  (pantalla completa: no se ha restaurado la ventana)";
        return new LoadResult(true, msg, started);
    }

    /// <summary>Carga en un deck concreto (1 o 2). Si la ventana del deck no existe, falla con mensaje claro.</summary>
    public static LoadResult LoadMilkToDeck(string milkFullPath, AppSettingsState settings, DualDeckService decks, int deck, int waitMs = 8000)
    {
        if (deck is not (1 or 2)) deck = 1;
        decks.RefreshFromRunning();
        var hwnd = decks.HwndFor(deck);
        if (hwnd == IntPtr.Zero)
        {
            // Intentar arrancar los decks y reintentar
            decks.EnsureDecks(settings.BeatDropPath, startMissing: true);
            hwnd = decks.HwndFor(deck);
        }
        if (hwnd == IntPtr.Zero)
            return new LoadResult(false, $"No hay ventana del deck {deck}. Pulsa «Arrancar 2 decks».", false);

        var r = LoadMilk(milkFullPath, settings, waitMs, hwnd);
        if (r.Ok)
        {
            // mensaje con número de deck
            return new LoadResult(true, $"Deck {deck}: " + r.Message, r.ProcessStarted);
        }
        return r;
    }


    public static async Task<LoadResult> LoadMilkAsync(string milkFullPath, AppSettingsState settings, int waitMs = 8000, IntPtr targetHwnd = default)
    {
        if (!File.Exists(milkFullPath))
            return new LoadResult(false, "No existe el archivo: " + milkFullPath, false);

        var exe = DualDeckService.PreferRatesExe(settings.BeatDropPath); // t89: build con rates
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return new LoadResult(false, "Ruta del visualizador no válida en settings.json (BeatDropPath).", false);

        bool started = false;
        var hwnd = targetHwnd;
        if (hwnd == IntPtr.Zero)
            hwnd = FindBeatDropHwnd();
        if (hwnd == IntPtr.Zero)
        {
            try
            {
                var dir = Path.GetDirectoryName(exe)!;
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = dir,
                    UseShellExecute = false
                };
                psi.Environment["MILKILLA_DECK"] = "1";
                Process.Start(psi);
                started = true;
            }
            catch (Exception ex)
            {
                return new LoadResult(false, "No se pudo arrancar el visualizador: " + ex.Message, false);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs)
            {
                await Task.Delay(250).ConfigureAwait(true);
                hwnd = FindBeatDropHwnd();
                if (hwnd != IntPtr.Zero) break;
            }
        }

        if (hwnd == IntPtr.Zero)
            return new LoadResult(false, "El visualizador arrancó (o debería) pero no encontré la ventana. Arrastra el .milk a mano.", started);

        var wasFs = LooksFullscreen(hwnd);
        // No SetForegroundWindow: PostMessage del drop no necesita foco.
        if (!PostDropFiles(hwnd, milkFullPath))
        {
            return new LoadResult(false,
                "Falló WM_DROPFILES. Fallback: arrastra el .milk a la ventana del deck a mano.",
                started);
        }

        var msg = "Preset enviado al visualizador: " + Path.GetFileName(milkFullPath);
        if (wasFs) msg += "  (pantalla completa: no se ha restaurado la ventana)";
        return new LoadResult(true, msg, started);
    }

    public static async Task<LoadResult> LoadMilkToDeckAsync(string milkFullPath, AppSettingsState settings, DualDeckService decks, int deck, int waitMs = 8000)
    {
        if (deck is not (1 or 2)) deck = 1;
        decks.RefreshFromRunning();
        var hwnd = decks.HwndFor(deck);
        if (hwnd == IntPtr.Zero)
        {
            await decks.EnsureDecksAsync(settings.BeatDropPath, startMissing: true).ConfigureAwait(true);
            hwnd = decks.HwndFor(deck);
        }
        if (hwnd == IntPtr.Zero)
            return new LoadResult(false, $"No hay ventana del deck {deck}. Pulsa «Arrancar 2 decks».", false);

        var r = await LoadMilkAsync(milkFullPath, settings, waitMs, hwnd).ConfigureAwait(true);
        if (r.Ok)
            return new LoadResult(true, $"Deck {deck}: " + r.Message, r.ProcessStarted);
        return r;
    }

    public static IntPtr FindBeatDropHwnd()
    {
        // Preferir ventanas cuyo proceso sea BeatDrop_x64* (evita Explorer o el navegador con «BeatDrop» en el título).
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            string? procName = null;
            try { procName = Process.GetProcessById((int)pid).ProcessName; } catch { }
            if (!DualDeckService.IsBeatDropProcessName(procName)) return true;

            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (title.IndexOf("Milkilla VJ", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (title.Equals("Milkilla", StringComparison.OrdinalIgnoreCase)) return true;

            if (title.IndexOf("BeatDrop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                title.Equals(DualDeckService.TitleDeck1, StringComparison.OrdinalIgnoreCase) ||
                title.Equals(DualDeckService.TitleDeck2, StringComparison.OrdinalIgnoreCase) ||
                (title.StartsWith("Milkilla", StringComparison.OrdinalIgnoreCase) &&
                 title.IndexOf("Deck", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool PostDropFiles(IntPtr hwnd, string filePath)
    {
        // DROPFILES + ruta Unicode terminada en dos NUL
        var pathBytes = Encoding.Unicode.GetBytes(filePath + "\0\0");
        var headerSize = Marshal.SizeOf<DROPFILES>();
        var total = (uint)(headerSize + pathBytes.Length);

        var hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT | GMEM_DDESHARE, (UIntPtr)total);
        if (hGlobal == IntPtr.Zero) return false;

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            var df = new DROPFILES
            {
                pFiles = headerSize,
                ptX = 10,
                ptY = 10,
                fNC = 0,
                fWide = 1
            };
            Marshal.StructureToPtr(df, ptr, false);
            Marshal.Copy(pathBytes, 0, IntPtr.Add(ptr, headerSize), pathBytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        var ok = PostMessage(hwnd, WM_DROPFILES, hGlobal, IntPtr.Zero);
        if (!ok)
        {
            GlobalFree(hGlobal);
            return false;
        }
        return true;
    }
}
