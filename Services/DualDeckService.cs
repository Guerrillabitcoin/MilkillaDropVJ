using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Dos instancias del visualizador: «Milkilla1 Deck» y «Milkilla2 Deck».
/// Identidad por PID (nunca por orden Z). Filtra por nombre de proceso BeatDrop_x64*.
/// </summary>
public sealed class DualDeckService
{
    public const string TitleDeck1 = "Milkilla1 Deck";
    public const string TitleDeck2 = "Milkilla2 Deck";

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AdjustWindowRectExForDpi(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    // t102: mantener el área de dibujo de los decks dentro de un monitor
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; }

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpAsyncWindowPos = 0x4000;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int WsCaption = 0x00C00000;

    public int? Pid1 { get; private set; }
    public int? Pid2 { get; private set; }
    public IntPtr Hwnd1 { get; private set; }
    public IntPtr Hwnd2 { get; private set; }

    public HashSet<int> StartedByPanelPids { get; } = new();

    public string? PresetKey1 { get; set; }
    public string? PresetName1 { get; set; }
    public string? PresetKey2 { get; set; }
    public string? PresetName2 { get; set; }

    /// <summary>Aviso si ApplyRenderSize no alcanzó el client size pedido (p. ej. pantalla completa).</summary>
    public string? LastRenderSizeWarning { get; private set; }

    public bool Deck1Alive => Pid1 is int p && IsProcessAlive(p) && Hwnd1 != IntPtr.Zero && IsWindow(Hwnd1);
    public bool Deck2Alive => Pid2 is int p && IsProcessAlive(p) && Hwnd2 != IntPtr.Zero && IsWindow(Hwnd2);

    private List<BeatWin>? _winsCache;
    private long _winsCacheTicks;
    private static readonly long WinsCacheMs = 1000;

    private static bool IsProcessAlive(int pid)
    {
        try { var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    public static bool IsBeatDropProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.StartsWith("BeatDrop_x64", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("BeatDrop_x86", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Arranque síncrono (compat). Preferir <see cref="EnsureDecksAsync"/> desde la UI.</summary>
    public string EnsureDecks(string beatDropExe, bool startMissing = true, int renderW = 1920, int renderH = 1080)
        => EnsureDecksAsync(beatDropExe, startMissing, renderW, renderH).GetAwaiter().GetResult();

    public const string RatesExeName = "BeatDrop_x64_MilkillaRates.exe";

    /// <summary>
    /// t89: si junto al exe configurado está el build con rates (BeatDrop_x64_MilkillaRates.exe), usar ese.
    /// El BeatDrop_x64.exe normal no lee las barras: con él las rates no hacen nada en directo.
    /// </summary>
    public static string PreferRatesExe(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return exe ?? "";
        try
        {
            if (Path.GetFileName(exe).Equals(RatesExeName, StringComparison.OrdinalIgnoreCase)) return exe;
            var dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir)) return exe;
            var rates = Path.Combine(dir, RatesExeName);
            return File.Exists(rates) ? rates : exe;
        }
        catch { return exe; }
    }

    /// <summary>t89: aviso si un deck corre el BeatDrop normal (sin rates) existiendo el build con rates.</summary>
    public string? RatesExeWarning(string? configuredExe)
    {
        var ratesExe = PreferRatesExe(configuredExe);
        if (!Path.GetFileName(ratesExe).Equals(RatesExeName, StringComparison.OrdinalIgnoreCase)) return null;
        var plain = new List<string>();
        if (IsPlainBeatDrop(Pid1)) plain.Add("Milkilla1");
        if (IsPlainBeatDrop(Pid2)) plain.Add("Milkilla2");
        if (plain.Count == 0) return null;
        return string.Join(" y ", plain) + " va con el visualizador sin rates: las barras no le llegan. Ciérralo y pulsa «Arrancar 2 decks».";
    }

    private static bool IsPlainBeatDrop(int? pid)
    {
        if (pid is not int p) return false;
        try
        {
            using var proc = Process.GetProcessById(p);
            return !proc.ProcessName.StartsWith("BeatDrop_x64_MilkillaRates", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ---------- t95: vigilante de caídas ----------
    // Guarda un handle a cada proceso de deck para poder leer su código de salida cuando muere.
    // Código 0 = cerrado a mano (no se relanza); otro código = caída (excepción, matado…).
    private readonly Dictionary<int, Process> _watched = new();
    private readonly Dictionary<int, List<long>> _restartTicks = new() { [1] = new(), [2] = new() };

    public sealed record DeckCrash(int Deck, int Pid, int ExitCode);

    /// <summary>Llamar cada ~2 s desde la UI. Devuelve las decks que se han caído desde la última llamada.</summary>
    public List<DeckCrash> PollCrashes()
    {
        var crashes = new List<DeckCrash>();
        foreach (var deck in new[] { 1, 2 })
        {
            var pid = deck == 1 ? Pid1 : Pid2;
            if (pid is int p && (!_watched.TryGetValue(deck, out var w) || SafePid(w) != p))
            {
                try { _watched[deck] = Process.GetProcessById(p); } catch { }
            }
            if (_watched.TryGetValue(deck, out var proc))
            {
                bool exited;
                try { exited = proc.HasExited; } catch { exited = false; }
                if (!exited) continue;
                int code;
                try { code = proc.ExitCode; } catch { code = -1; }
                var deadPid = SafePid(proc);
                try { proc.Dispose(); } catch { }
                _watched.Remove(deck);
                if (code != 0) crashes.Add(new DeckCrash(deck, deadPid, code));
            }
        }
        return crashes;
    }

    private static int SafePid(Process p)
    {
        try { return p.Id; } catch { return -1; }
    }

    /// <summary>Máximo 3 relanzamientos por deck y minuto (si se cae en bucle, se deja de relanzar).</summary>
    public bool AllowRestart(int deck)
    {
        var now = Environment.TickCount64;
        var list = _restartTicks[deck == 2 ? 2 : 1];
        list.RemoveAll(t => now - t > 60_000);
        if (list.Count >= 3) return false;
        list.Add(now);
        return true;
    }

    public async Task<string> EnsureDecksAsync(string beatDropExe, bool startMissing = true, int renderW = 1920, int renderH = 1080)
    {
        beatDropExe = PreferRatesExe(beatDropExe);
        RefreshFromRunning();
        if (string.IsNullOrWhiteSpace(beatDropExe) || !File.Exists(beatDropExe))
            return "Ruta del visualizador no válida.";

        var dir = Path.GetDirectoryName(beatDropExe)!;
        var msg = new StringBuilder();

        if (!Deck1Alive && startMissing)
        {
            try
            {
                var p = StartDeckProcess(beatDropExe, dir, deck: 1);
                if (p is not null)
                {
                    StartedByPanelPids.Add(p.Id);
                    Pid1 = p.Id;
                    msg.Append("Milkilla1 Deck arrancado (pid " + p.Id + "). ");
                    await WaitForHwndAsync(1, 8000).ConfigureAwait(true);
                }
            }
            catch (Exception ex) { msg.Append("Milkilla1: " + ex.Message + ". "); }
        }

        RefreshFromRunning(force: true);

        if (!Deck2Alive && startMissing)
        {
            try
            {
                var p = StartDeckProcess(beatDropExe, dir, deck: 2);
                if (p is not null)
                {
                    StartedByPanelPids.Add(p.Id);
                    Pid2 = p.Id;
                    msg.Append("Milkilla2 Deck arrancado (pid " + p.Id + "). ");
                    await WaitForHwndAsync(2, 8000).ConfigureAwait(true);
                }
            }
            catch (Exception ex) { msg.Append("Milkilla2: " + ex.Message + ". "); }
        }

        RefreshFromRunning(force: true);
        ApplyMilkillaTitles();
        ApplyRenderSize(renderW, renderH);
        if (!string.IsNullOrWhiteSpace(LastRenderSizeWarning))
            msg.Append(LastRenderSizeWarning).Append(' ');

        if (Deck1Alive) msg.Append("Milkilla1 Deck ok. ");
        else msg.Append("Milkilla1 sin ventana. ");
        if (Deck2Alive) msg.Append("Milkilla2 Deck ok.");
        else msg.Append("Milkilla2 sin ventana.");
        var ratesWarn = RatesExeWarning(beatDropExe);
        if (ratesWarn is not null) msg.Append(" ⚠ ").Append(ratesWarn);
        return msg.ToString().Trim();
    }

    private static Process? StartDeckProcess(string beatDropExe, string dir, int deck)
    {
        // UseShellExecute=false para poder pasar MILKILLA_DECK (el motor aún puede ignorarla).
        var psi = new ProcessStartInfo
        {
            FileName = beatDropExe,
            WorkingDirectory = dir,
            UseShellExecute = false
        };
        psi.Environment["MILKILLA_DECK"] = deck.ToString();
        return Process.Start(psi);
    }

    public void ApplyMilkillaTitles()
    {
        // t87: SetWindowText espera al deck; si está compilando/colgado bloqueaba el panel.
        SetTitleSafe(Hwnd1, TitleDeck1);
        SetTitleSafe(Hwnd2, TitleDeck2);
        SetMilkillaIcon(Hwnd1);
        SetMilkillaIcon(Hwnd2);
    }

    // ---------- t97: icono Milkilla VJ en las ventanas de los decks (barra de tareas / Alt+Tab) ----------
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageIcon(IntPtr hInst, string name, uint type, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessageIcon(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static IntPtr _iconBig, _iconSmall;
    private static bool _iconsTried;
    private readonly HashSet<IntPtr> _iconApplied = new();

    private void SetMilkillaIcon(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _iconApplied.Contains(hwnd)) return;
        try
        {
            if (!_iconsTried)
            {
                _iconsTried = true;
                var path = Brand.IconFilePath;
                if (File.Exists(path))
                {
                    const uint ImageIcon = 1, LrLoadFromFile = 0x10;
                    _iconBig = LoadImageIcon(IntPtr.Zero, path, ImageIcon, 32, 32, LrLoadFromFile);
                    _iconSmall = LoadImageIcon(IntPtr.Zero, path, ImageIcon, 16, 16, LrLoadFromFile);
                }
            }
            if (_iconBig == IntPtr.Zero && _iconSmall == IntPtr.Zero) return;
            const uint WmSetIcon = 0x0080;
            // PostMessage: no espera al deck (aunque esté compilando shaders o colgado).
            if (_iconSmall != IntPtr.Zero) PostMessageIcon(hwnd, WmSetIcon, IntPtr.Zero, _iconSmall);
            if (_iconBig != IntPtr.Zero) PostMessageIcon(hwnd, WmSetIcon, new IntPtr(1), _iconBig);
            _iconApplied.Add(hwnd);
        }
        catch { }
    }

    private static void SetTitleSafe(IntPtr hwnd, string title)
    {
        if (hwnd == IntPtr.Zero) return;
        // GetWindowText de otro proceso no envía mensajes: no bloquea. Si ya tiene el título, nada que hacer.
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        if (sb.ToString().Equals(title, StringComparison.Ordinal)) return;
        WindowSafe.TrySetText(hwnd, title);
    }

    /// <summary>
    /// Fuerza tamaño de ventana ≈ renderW×renderH. No toca ventanas a pantalla completa.
    /// Bordes con AdjustWindowRectExForDpi (no +16/+39 fijos).
    /// </summary>
    /// <summary>
    /// t122: escala de render de las decks en % (100, 85, 75, 66). Las decks dibujan más pequeño y el mezclador de la GPU
    /// las sube a la resolución de salida con nitidez. Los presets fractales gastan según los píxeles: 75 % ≈ 44 % menos.
    /// </summary>
    public static volatile int RenderScalePercent = 100;

    public void ApplyRenderSize(int renderW, int renderH)
    {
        LastRenderSizeWarning = null;
        var scale = Math.Clamp(RenderScalePercent, 50, 100);
        if (scale != 100)
        {
            renderW = (int)Math.Round(renderW * scale / 200.0) * 2;
            renderH = (int)Math.Round(renderH * scale / 200.0) * 2;
        }
        if (renderW < 320) renderW = 320;
        if (renderH < 240) renderH = 240;
        const uint SwpNoMove = 0x0002;
        var warn = new StringBuilder();
        ResizeOrRecover(Hwnd1, renderW, renderH, 40, 40, SwpNoMove, warn, "Milkilla1");
        ResizeOrRecover(Hwnd2, renderW, renderH, 80, 80, SwpNoMove, warn, "Milkilla2");
        if (warn.Length > 0) LastRenderSizeWarning = warn.ToString().Trim();
        _keepW = renderW;
        _keepH = renderH;
    }

    private int _keepW, _keepH;

    /// <summary>
    /// t102: el visualizador solo pinta la parte de su ventana que cae dentro de la pantalla; lo de fuera sale en
    /// blanco también en la salida «Milkilla» (que copia la ventana del deck). Si el área de dibujo de un deck se sale
    /// de su monitor, la recoloca (centrada en ese monitor; el borde y la barra de título pueden quedar fuera).
    /// Barato: se puede llamar cada 2 s. No toca decks que no responden, minimizados o a pantalla completa.
    /// </summary>
    /// <param name="keep1">false = deck sacado (el usuario lo mueve a mano; no recolocar).</param>
    /// <param name="keep2">false = deck 2 sacado.</param>
    public string? KeepDecksOnScreen(bool keep1 = true, bool keep2 = true)
    {
        var moved = new StringBuilder();
        // t93: si el deck está sacado del panel, no pelear con el arrastre del usuario.
        if (keep1) KeepOnScreen(Hwnd1, "Milkilla1", moved);
        if (keep2) KeepOnScreen(Hwnd2, "Milkilla2", moved);
        return moved.Length > 0 ? moved.ToString().Trim() : null;
    }

    private void KeepOnScreen(IntPtr hwnd, string label, StringBuilder moved)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || IsIconic(hwnd)) return;
            if (!GetWindowRect(hwnd, out var wr) || !GetClientRect(hwnd, out var cr)) return;
            var cw = cr.Right - cr.Left;
            var ch = cr.Bottom - cr.Top;
            if (cw < 50 || ch < 50) return;
            var p = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(hwnd, ref p)) return;
            // t91: el deck puede ser más ancho que un monitor y aun así caber en el escritorio virtual.
            // Exigir que quepa en UN monitor hacía que las dos decks se movieran en bucle
            // (una a 765,116 y la otra a 1920,8) y no se pudieran colocar a mano.
            // Solo se recoloca si el área de dibujo se sale del escritorio virtual, que es cuando deja de pintarse.
            var vx = GetSystemMetrics(76);
            var vy = GetSystemMetrics(77);
            var vw = GetSystemMetrics(78);
            var vh = GetSystemMetrics(79);
            if (vw <= 0 || vh <= 0) return;
            var inVirtual = p.X >= vx && p.Y >= vy && p.X + cw <= vx + vw && p.Y + ch <= vy + vh;
            if (inVirtual) return;
            if (!WindowSafe.IsResponsive(hwnd, 100)) return;
            // Solo se respeta la pantalla completa de verdad (sin barra de título); una ventana normal
            // de 1920×1080 + bordes es más grande que el monitor y NO es pantalla completa.
            if ((GetWindowLong(hwnd, GwlStyle) & WsCaption) == 0) return;
            int targetX, targetY;
            if (cw <= vw)
            {
                targetX = p.X;
                if (targetX < vx) targetX = vx;
                if (targetX + cw > vx + vw) targetX = vx + vw - cw;
            }
            else targetX = vx;
            if (ch <= vh)
            {
                targetY = p.Y;
                if (targetY < vy) targetY = vy;
                if (targetY + ch > vy + vh) targetY = vy + vh - ch;
            }
            else targetY = vy;
            var dx = targetX - p.X;
            var dy = targetY - p.Y;
            const uint SwpNoSize = 0x0001;
            SetWindowPos(hwnd, IntPtr.Zero, wr.Left + dx, wr.Top + dy, 0, 0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpAsyncWindowPos);
            moved.Append(label).Append(" recolocado dentro de la pantalla. ");
            MilkillaLog.Write($"{label}: área de dibujo fuera de la pantalla ({p.X},{p.Y} {cw}x{ch}); la muevo a {targetX},{targetY}");
        }
        catch { }
    }

    private void ResizeOrRecover(IntPtr hwnd, int renderW, int renderH, int recoverX, int recoverY, uint swpNoMove, StringBuilder warn, string label)
    {
        if (hwnd == IntPtr.Zero) return;
        // t87: no redimensionar un deck que no responde (SetWindowPos esperaría por él).
        if (!WindowSafe.IsResponsive(hwnd, 100))
        {
            warn.Append(label).Append(": no responde, no se redimensiona. ");
            return;
        }
        if (BeatDropLoader.LooksFullscreen(hwnd))
        {
            warn.Append(label).Append(": pantalla completa, no se redimensiona. ");
            return;
        }

        var (winW, winH) = OuterSizeForClient(hwnd, renderW, renderH);
        var hasRect = GetWindowRect(hwnd, out var wr);
        var ww = hasRect ? wr.Right - wr.Left : 0;
        var hh = hasRect ? wr.Bottom - wr.Top : 0;
        var bad = !hasRect || ww < 50 || hh < 50
                  || wr.Left < -5000 || wr.Top < -5000 || wr.Left > 10000 || wr.Top > 10000;
        // SWP_ASYNCWINDOWPOS: el deck aplica el cambio en su hilo; el panel no espera.
        if (bad)
            SetWindowPos(hwnd, IntPtr.Zero, recoverX, recoverY, winW, winH, SwpNoZOrder | SwpNoActivate | SwpShowWindow | SwpAsyncWindowPos);
        else
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, winW, winH, swpNoMove | SwpNoZOrder | SwpNoActivate | SwpShowWindow | SwpAsyncWindowPos);

        // Con SWP_ASYNCWINDOWPOS el tamaño aún no está aplicado aquí: la comprobación client < render
        // daría falsos avisos, así que ya no se hace en este punto.
    }

    private static (int W, int H) OuterSizeForClient(IntPtr hwnd, int clientW, int clientH)
    {
        try
        {
            var style = (uint)GetWindowLong(hwnd, GwlStyle);
            var ex = (uint)GetWindowLong(hwnd, GwlExStyle);
            uint dpi = 96;
            try { dpi = GetDpiForWindow(hwnd); if (dpi == 0) dpi = 96; } catch { dpi = 96; }
            var rc = new RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
            if (AdjustWindowRectExForDpi(ref rc, style, false, ex, dpi))
                return (Math.Max(clientW, rc.Right - rc.Left), Math.Max(clientH, rc.Bottom - rc.Top));
        }
        catch { /* fallback */ }
        return (clientW + 16, clientH + 39);
    }

    public (int W, int H) ClientSize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var r)) return (0, 0);
        return (Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));
    }

    public void RefreshFromRunning(bool force = false)
    {
        var wins = ListDeckWindowsCached(force);

        // 1) Si el PID guardado sigue vivo, conservar / refrescar su hwnd.
        if (Pid1 is int p1 && IsProcessAlive(p1))
        {
            var w = wins.FirstOrDefault(x => x.Pid == p1);
            if (w is not null) Hwnd1 = w.Hwnd;
            else if (Hwnd1 != IntPtr.Zero && (!IsWindow(Hwnd1) || PidOfHwnd(Hwnd1) != p1))
                Hwnd1 = IntPtr.Zero;
        }
        else if (Pid1 is int)
        {
            Hwnd1 = IntPtr.Zero;
            Pid1 = null;
        }

        if (Pid2 is int p2 && IsProcessAlive(p2))
        {
            var w = wins.FirstOrDefault(x => x.Pid == p2);
            if (w is not null) Hwnd2 = w.Hwnd;
            else if (Hwnd2 != IntPtr.Zero && (!IsWindow(Hwnd2) || PidOfHwnd(Hwnd2) != p2))
                Hwnd2 = IntPtr.Zero;
        }
        else if (Pid2 is int)
        {
            Hwnd2 = IntPtr.Zero;
            Pid2 = null;
        }

        // 2) Asignar ventanas libres por título Milkilla / BeatDrop (solo procesos BeatDrop_x64*).
        var used = new HashSet<IntPtr>();
        if (Hwnd1 != IntPtr.Zero) used.Add(Hwnd1);
        if (Hwnd2 != IntPtr.Zero) used.Add(Hwnd2);

        if (Hwnd1 == IntPtr.Zero)
        {
            var d1 = wins.FirstOrDefault(w =>
                !used.Contains(w.Hwnd) &&
                (w.Title.Equals(TitleDeck1, StringComparison.OrdinalIgnoreCase) ||
                 w.Title.Equals("BeatDrop Music Visualizer", StringComparison.OrdinalIgnoreCase)));
            d1 ??= wins.Where(w => !used.Contains(w.Hwnd)).OrderBy(w => w.Pid).FirstOrDefault();
            if (d1 is not null)
            {
                Hwnd1 = d1.Hwnd;
                Pid1 = d1.Pid;
                used.Add(d1.Hwnd);
            }
        }

        if (Hwnd2 == IntPtr.Zero)
        {
            var d2 = wins.FirstOrDefault(w =>
                !used.Contains(w.Hwnd) &&
                (w.Title.Equals(TitleDeck2, StringComparison.OrdinalIgnoreCase) ||
                 w.Title.IndexOf("(2)", StringComparison.OrdinalIgnoreCase) >= 0));
            d2 ??= wins.Where(w => !used.Contains(w.Hwnd)).OrderBy(w => w.Pid).FirstOrDefault();
            if (d2 is not null)
            {
                Hwnd2 = d2.Hwnd;
                Pid2 = d2.Pid;
            }
        }

        if (Hwnd1 != IntPtr.Zero && Hwnd2 != IntPtr.Zero && Hwnd1 == Hwnd2)
            Hwnd2 = IntPtr.Zero;
    }

    private List<BeatWin> ListDeckWindowsCached(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && _winsCache is not null && now - _winsCacheTicks < WinsCacheMs)
            return _winsCache;
        _winsCache = ListDeckWindows();
        _winsCacheTicks = now;
        return _winsCache;
    }

    private async Task WaitForHwndAsync(int deck, int waitMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            await Task.Delay(250).ConfigureAwait(true);
            RefreshFromRunning(force: true);
            if (deck == 1 && Hwnd1 != IntPtr.Zero) return;
            if (deck == 2 && Hwnd2 != IntPtr.Zero) return;
        }
    }

    public IntPtr HwndFor(int deck)
    {
        RefreshFromRunning();
        return deck == 2 ? Hwnd2 : Hwnd1;
    }

    public int PidOfHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    public sealed record BeatWin(IntPtr Hwnd, int Pid, string Title);

    public static List<BeatWin> ListDeckWindows()
    {
        var list = new List<BeatWin>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            if (title.IndexOf("Milkilla VJ", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (title.Equals("Milkilla", StringComparison.OrdinalIgnoreCase)) return true;
            if (title.StartsWith("Milkilla ·", StringComparison.OrdinalIgnoreCase)) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            string? procName = null;
            try { procName = Process.GetProcessById((int)pid).ProcessName; } catch { }
            if (!IsBeatDropProcessName(procName)) return true;

            var isDeck =
                title.IndexOf("BeatDrop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                title.Equals(TitleDeck1, StringComparison.OrdinalIgnoreCase) ||
                title.Equals(TitleDeck2, StringComparison.OrdinalIgnoreCase) ||
                (title.StartsWith("Milkilla", StringComparison.OrdinalIgnoreCase) &&
                 title.IndexOf("Deck", StringComparison.OrdinalIgnoreCase) >= 0);
            if (!isDeck) return true;

            list.Add(new BeatWin(hwnd, (int)pid, title));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static List<BeatWin> ListBeatDropWindows() => ListDeckWindows();
}
