using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
#if SPOUT_NETCORE
using Spout.Interop;
#endif

namespace MilkillaDropVJ.Services;

/// <summary>
/// Captura los decks (PrintWindow) a resolución fija y publica Spout:
/// «Milkilla1 Deck», «Milkilla2 Deck» y la mezcla «Milkilla».
/// Requiere Spout.NETCore + Spout.dll x64 (define SPOUT_NETCORE en el csproj).
/// t87: la captura (PrintWindow) va en un hilo aparte por deck. PrintWindow espera a que el deck
/// responda: si un deck se atascaba compilando shaders, congelaba el panel entero. Los SpoutSender
/// siguen en el DispatcherTimer de UI (Spout.NETCore no documenta afinidad de hilo).
/// Si un deck no responde se reenvía su último fotograma bueno.
/// </summary>
public sealed class MilkillaSpoutService : IDisposable
{
    public const string SenderMix = "Milkilla";
    public const string SenderDeck1 = DualDeckService.TitleDeck1;
    public const string SenderDeck2 = DualDeckService.TitleDeck2;

    private readonly DualDeckService _decks;
    private readonly DispatcherTimer _timer;
    private int _width = 1920;
    private int _height = 1080;
    private int _crossfadeCc;
    private bool _enabled;
    private string _status = "Spout Milkilla: parado";
#if SPOUT_NETCORE
    private SpoutSender? _mix, _d1, _d2;
    private int _mixW, _mixH, _d1W, _d1H, _d2W, _d2H;
#endif

    /// <summary>Estado de captura de un deck. El worker escribe solo en Work; la UI lee Ready.</summary>
    private sealed class DeckCapture
    {
        public Task? Task;
        public long TaskStartTicks;
        public byte[]? Work;
        public byte[]? Ready;
        public int ReadyW, ReadyH;
        public bool ReadyOk;
        public bool Busy;
        /// <summary>t94: sube con cada fotograma nuevo (para no reenviar ni re-mezclar lo mismo).</summary>
        public long FrameSeq;
        public long SentSeq = -1;
        // scratch del worker
        public byte[]? CapBuf;
        public int CapBufLen;
        public byte[]? ScaleBuf;
        public int ScaleBufLen;
    }

    private readonly object _capLock = new();
    private int _lastMixXf = -1;
    private bool _lastMixOk1, _lastMixOk2, _mixMustSend = true;
    private readonly DeckCapture _c1 = new();
    private readonly DeckCapture _c2 = new();

    // Buffers reutilizados en el hilo de UI (evita new byte[] en cada tick)
    private byte[]? _blendBuf;
    private int _blendBufLen;

    // ---------- t106: modos de fusión entre decks ----------
    /// <summary>0 Normal, 1 Suma, 2 Multiplicar, 3 Pantalla, 4 Diferencia, 5 Recorte por luminancia.</summary>
    public static readonly string[] BlendNames = { "Normal", "Recorte D1", "Desplazar", "Contornos", "Diferencia+", "Recorte luma" };
    private int _blendMode;
    private bool _mixNeeded;
    // t120: con la mezcla en la GPU activa, la captura por PrintWindow sobra (copia las dos decks a la CPU ~30 veces
    // por segundo y obliga a DWM a redibujarlas). Se pausa; las decks ya mandan su imagen por Spout (MilkillaDeck1/2).
    private bool _gpuMixActive;
    public bool Paused => _gpuMixActive && !_mixNeeded;
    private const string PausedStatus = "Spout «Milkilla»: sale desde la GPU (captura del panel en pausa; las decks siguen en MilkillaDeck1/2)";

    public void SetGpuMixActive(bool on)
    {
        if (on == _gpuMixActive) return;
        _gpuMixActive = on;
        if (on) ReleaseSenders();
        UpdateTimer();
        if (on) SetStatus(PausedStatus);
        else if (_enabled) SetStatus("Spout Milkilla activo " + _width + "×" + _height);
        try { MilkillaLog.Write(on ? "Spout: «Milkilla» pasa a la GPU, captura del panel en pausa" : "Spout: «Milkilla» vuelve a la captura del panel (sin mezcla GPU)"); } catch { }
    }

    /// <summary>Modo de fusión activo. Con el crossfade: 0 = solo deck 1, centro = mezcla completa, 127 = solo deck 2.</summary>
    public int BlendMode => _blendMode;

    public void SetBlendMode(int mode)
    {
        mode = Math.Clamp(mode, 0, BlendNames.Length - 1);
        if (mode == _blendMode) return;
        _blendMode = mode;
        _lastMixXf = -1; // recalcular la mezcla aunque no haya fotogramas nuevos
    }

    /// <summary>La ventana de salida necesita la mezcla (modo distinto de Normal) aunque Spout esté apagado.</summary>
    public void SetMixNeeded(bool needed)
    {
        _mixNeeded = needed;
        _lastMixXf = -1;
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        if ((_enabled && !_gpuMixActive) || _mixNeeded) { if (!_timer.IsEnabled) _timer.Start(); }
        else _timer.Stop();
    }

    /// <summary>t106: mezcla nueva (BGRA, ancho, alto), en el hilo de UI. El búfer se reutiliza: copiarlo en el momento.</summary>
    public event Action<byte[], int, int>? MixReady;

    public event Action<string>? StatusChanged;
    public string Status => _status;
    public int Width => _width;
    public int Height => _height;

    public MilkillaSpoutService(DualDeckService decks)
    {
        _decks = decks;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Tick();
    }

    public void SetResolution(int w, int h)
    {
        _width = Math.Clamp(w, 640, 3840);
        _height = Math.Clamp(h, 360, 2160);
        ReleaseSenders();
        SetStatus("Spout Milkilla: resolución " + _width + "×" + _height);
    }

    public void SetCrossfadeCc(int cc) => _crossfadeCc = Math.Clamp(cc, 0, 127);

    public void SetEnabled(bool on)
    {
        _enabled = on;
        UpdateTimer();
        if (on && _gpuMixActive) SetStatus(PausedStatus);
        else if (on)
        {
#if SPOUT_NETCORE
            SetStatus("Spout Milkilla activo " + _width + "×" + _height);
#else
            SetStatus("Spout Milkilla: panel sin SPOUT_NETCORE (solo captura/DWM). Añade Spout.NETCore al csproj.");
#endif
        }
        else
        {
            ReleaseSenders();
            SetStatus(_mixNeeded ? "Spout Milkilla: parado (la mezcla sigue para la salida)" : "Spout Milkilla: parado");
        }
    }

    public void Start() => SetEnabled(true);
    public void Stop() => SetEnabled(false);

    private void Tick()
    {
        if ((!_enabled || _gpuMixActive) && !_mixNeeded) return;
        try
        {
            // RefreshFromRunning cachea ~1 s dentro de DualDeckService
            _decks.RefreshFromRunning();
            var h1 = _decks.Hwnd1;
            var h2 = _decks.Hwnd2;

            // 1) Consumir los últimos fotogramas listos (los workers no tocan Ready).
            byte[]? f1, f2;
            bool busy1, busy2;
            long seq1, seq2;
            lock (_capLock)
            {
                f1 = TakeReady(_c1, h1);
                f2 = TakeReady(_c2, h2);
                busy1 = _c1.Busy || IsStuck(_c1);
                busy2 = _c2.Busy || IsStuck(_c2);
                seq1 = _c1.FrameSeq;
                seq2 = _c2.FrameSeq;
            }
            var ok1 = f1 is not null;
            var ok2 = f2 is not null;
            // t94: solo se trabaja con fotogramas nuevos. Un receptor Spout conserva el último fotograma,
            // así que no reenviar lo mismo no cambia lo que se ve y ahorra copias de 8 MB por deck.
            var new1 = ok1 && seq1 != _c1.SentSeq;
            var new2 = ok2 && seq2 != _c2.SentSeq;
            var xf = _crossfadeCc;
            var mixDirty = new1 || new2 || xf != _lastMixXf || ok1 != _lastMixOk1 || ok2 != _lastMixOk2 || _mixMustSend;
            byte[]? mix = null;
            if (mixDirty)
            {
                mix = BlendInto(f1, f2, xf / 127.0, _width, _height);
                _lastMixXf = xf; _lastMixOk1 = ok1; _lastMixOk2 = ok2;
                if (mix is not null && _mixNeeded)
                {
                    try { MixReady?.Invoke(mix, _width, _height); } catch { }
                }
            }
            if (!_enabled || _gpuMixActive)
            {
                SetStatus("Mezcla " + BlendNames[_blendMode] + " para la salida (Spout apagado) · D1=" + DeckLabel(ok1, busy1) + " D2=" + DeckLabel(ok2, busy2));
                StartCapture(_c1, h1);
                StartCapture(_c2, h2);
                return;
            }
#if SPOUT_NETCORE
            var fail = false;
            if (new1) { fail |= !Send(ref _d1, ref _d1W, ref _d1H, SenderDeck1, f1!); _c1.SentSeq = seq1; }
            if (new2) { fail |= !Send(ref _d2, ref _d2W, ref _d2H, SenderDeck2, f2!); _c2.SentSeq = seq2; }
            if (mix is not null) _mixMustSend = !Send(ref _mix, ref _mixW, ref _mixH, SenderMix, mix);
            fail |= _mixMustSend;
            SetStatus((fail ? "Spout error parcial · " : "Spout «Milkilla» ") + _width + "×" + _height +
                      " · " + BlendNames[_blendMode] + " · xf " + _crossfadeCc + "/127 · D1=" + DeckLabel(ok1, busy1) + " D2=" + DeckLabel(ok2, busy2));
#else
            SetStatus("Captura " + _width + "×" + _height + " (Spout desactivado en build)");
#endif

            // 2) Lanzar la siguiente captura de cada deck (solo si la anterior terminó).
            StartCapture(_c1, h1);
            StartCapture(_c2, h2);
        }
        catch (Exception ex)
        {
            SetStatus("Spout error: " + ex.Message);
        }
    }

    private static string DeckLabel(bool ok, bool busy) => busy ? (ok ? "ocupado" : "no responde") : (ok ? "ok" : "—");

    /// <summary>Llamar con _capLock. Devuelve el último fotograma bueno del deck si es del tamaño actual.</summary>
    private byte[]? TakeReady(DeckCapture c, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) { c.ReadyOk = false; return null; }
        if (!c.ReadyOk || c.Ready is null) return null;
        if (c.ReadyW != _width || c.ReadyH != _height) return null;
        return c.Ready;
    }

    /// <summary>Captura colgada más de 1 s (el deck dejó de responder a mitad de PrintWindow).</summary>
    private static bool IsStuck(DeckCapture c) =>
        c.Task is not null && !c.Task.IsCompleted && Environment.TickCount64 - c.TaskStartTicks > 1000;

    private void StartCapture(DeckCapture c, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (c.Task is not null && !c.Task.IsCompleted) return; // sigue la anterior: no apilar
        var w = _width;
        var h = _height;
        c.TaskStartTicks = Environment.TickCount64;
        c.Task = Task.Run(() =>
        {
            // Si el deck está ocupado (p. ej. compilando shaders de un preset), no le pedimos nada:
            // así PrintWindow no se queda esperando y se reenvía el último fotograma.
            if (!WindowSafe.IsResponsive(hwnd, 40))
            {
                lock (_capLock) c.Busy = true;
                return;
            }
            var ok = CaptureHwndInto(hwnd, w, h, c);
            lock (_capLock)
            {
                c.Busy = false;
                if (!ok) return;
                (c.Ready, c.Work) = (c.Work, c.Ready);
                c.ReadyW = w;
                c.ReadyH = h;
                c.ReadyOk = true;
                c.FrameSeq++;
            }
        });
    }

#if SPOUT_NETCORE
    /// <summary>t94: manda BGRA tal cual (GL_BGRA_EXT): el alfa ya viene a 255 desde la captura, sin conversión a RGBA.</summary>
    private bool Send(ref SpoutSender? sender, ref int sw, ref int sh, string name, byte[] bgra)
    {
        try
        {
            if (sender is null || sw != _width || sh != _height)
            {
                try { sender?.ReleaseSender(); } catch { }
                sender = new SpoutSender();
                // CreateSender no expone bool en todas las bindings; si lanza, lo capturamos.
                sender.CreateSender(name, (uint)_width, (uint)_height, 0);
                sw = _width; sh = _height;
            }
            var gch = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                unsafe
                {
                    sender.SendImage((byte*)gch.AddrOfPinnedObject(), (uint)_width, (uint)_height, (uint)0x80E1 /* GL_BGRA_EXT */, false, 0);
                }
            }
            finally { gch.Free(); }
            return true;
        }
        catch
        {
            try { sender?.ReleaseSender(); } catch { }
            sender = null;
            return false;
        }
    }
#endif

    private void ReleaseSenders()
    {
#if SPOUT_NETCORE
        try { _mix?.ReleaseSender(); } catch { } _mix = null;
        try { _d1?.ReleaseSender(); } catch { } _d1 = null;
        try { _d2?.ReleaseSender(); } catch { } _d2 = null;
#endif
    }

    /// <summary>Corre en un worker. Escribe solo en c.Work y en el scratch de c.</summary>
    private static bool CaptureHwndInto(IntPtr hwnd, int w, int h, DeckCapture c)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!GetClientRect(hwnd, out var rc)) return false;
        var cw = rc.Right - rc.Left;
        var ch = rc.Bottom - rc.Top;
        if (cw < 2 || ch < 2) return false;

        var hdcWnd = GetDC(hwnd);
        if (hdcWnd == IntPtr.Zero) return false;
        var hdcMem = CreateCompatibleDC(hdcWnd);
        var hbm = CreateCompatibleBitmap(hdcWnd, cw, ch);
        var old = SelectObject(hdcMem, hbm);
        try
        {
            if (!PrintWindow(hwnd, hdcMem, 3)) // t107: PW_CLIENTONLY | PW_RENDERFULLCONTENT (sin barra de título)
                BitBlt(hdcMem, 0, 0, cw, ch, hdcWnd, 0, 0, 0x00CC0020);

            // Importante: GetDIBits con el bitmap NO seleccionado en el DC.
            SelectObject(hdcMem, old);
            old = IntPtr.Zero;

            var info = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = cw,
                biHeight = -ch,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            var need = cw * ch * 4;
            var src = EnsureBuf(ref c.CapBuf, ref c.CapBufLen, need);
            var got = GetDIBits(hdcMem, hbm, 0, (uint)ch, src, ref info, 0);
            if (got == 0) return false;

            if (cw == w && ch == h)
            {
                var dest = EnsureOwned(ref c.Work, need);
                Buffer.BlockCopy(src, 0, dest, 0, need);
                ForceOpaque(dest, need);
                return true;
            }

            var n = w * h * 4;
            var scaled = EnsureBuf(ref c.ScaleBuf, ref c.ScaleBufLen, n);
            ScaleBgraInto(src, cw, ch, w, h, scaled);
            var dest2 = EnsureOwned(ref c.Work, n);
            Buffer.BlockCopy(scaled, 0, dest2, 0, n);
            return true; // ScaleBgraInto ya pone alfa 255
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(hdcMem, old);
            DeleteObject(hbm);
            DeleteDC(hdcMem);
            ReleaseDC(hwnd, hdcWnd);
        }
    }

    private static byte[] EnsureBuf(ref byte[]? buf, ref int len, int need)
    {
        if (buf is null || len < need)
        {
            buf = new byte[need];
            len = need;
        }
        return buf;
    }

    private static byte[] EnsureOwned(ref byte[]? buf, int need)
    {
        if (buf is null || buf.Length != need) buf = new byte[need];
        return buf;
    }

    /// <summary>t94: alfa a 255 (PrintWindow suele dejarlo a 0) con SIMD, en el hilo de captura.</summary>
    private static void ForceOpaque(byte[] bgra, int len)
    {
        var px = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan(0, len));
        var vecs = MemoryMarshal.Cast<uint, Vector<uint>>(px);
        var mask = new Vector<uint>(0xFF000000u);
        for (var i = 0; i < vecs.Length; i++) vecs[i] |= mask;
        for (var i = vecs.Length * Vector<uint>.Count; i < px.Length; i++) px[i] |= 0xFF000000u;
    }

    /// <summary>
    /// Mezcla de crossfade. t94: en los extremos (0 o 127) no mezcla, devuelve el deck tal cual;
    /// en medio usa SIMD con enteros: out = (a·(256−w) + b·w) >> 8.
    /// </summary>
    private byte[]? BlendInto(byte[]? a, byte[]? b, double t, int w, int h)
    {
        var n = w * h * 4;
        if (a is not null && a.Length != n) a = null;
        if (b is not null && b.Length != n) b = null;
        if (a is null && b is null)
        {
            var empty = EnsureBuf(ref _blendBuf, ref _blendBufLen, n);
            Array.Clear(empty, 0, n);
            return empty;
        }
        if (a is null) return b;
        if (b is null) return a;
        t = Math.Clamp(t, 0, 1);
        if (_blendMode != 0) return BlendModeInto(a, b, t, n);
        var wgt = (int)Math.Round(t * 256);
        if (wgt <= 0) return a;
        if (wgt >= 256) return b;

        var outp = EnsureBuf(ref _blendBuf, ref _blendBufLen, n);
        var wv = new Vector<ushort>((ushort)wgt);
        var iv = new Vector<ushort>((ushort)(256 - wgt));
        var step = Vector<byte>.Count;
        var i = 0;
        for (; i <= n - step; i += step)
        {
            Vector.Widen(new Vector<byte>(a, i), out var al, out var ah);
            Vector.Widen(new Vector<byte>(b, i), out var bl, out var bh);
            var rl = Vector.ShiftRightLogical(al * iv + bl * wv, 8);
            var rh = Vector.ShiftRightLogical(ah * iv + bh * wv, 8);
            Vector.Narrow(rl, rh).CopyTo(outp, i);
        }
        for (; i < n; i++)
            outp[i] = (byte)((a[i] * (256 - wgt) + b[i] * wgt) >> 8);
        return outp;
    }

    /// <summary>
    /// t106: modos de fusión. El crossfade recorre tres puntos: 0 = deck 1, centro = deck 1 «modo» deck 2, 127 = deck 2.
    /// SIMD con enteros de 16 bits; el recorte por luminancia va por filas en paralelo.
    /// </summary>
    private byte[] BlendModeInto(byte[] a, byte[] b, double t, int n)
    {
        if (t <= 0) return a;
        if (t >= 1) return b;
        var outp = EnsureBuf(ref _blendBuf, ref _blendBufLen, n);
        var firstHalf = t <= 0.5;
        var wgt = (int)Math.Round((firstHalf ? t * 2 : t * 2 - 1) * 256);
        wgt = Math.Clamp(wgt, 0, 256);
        var mode = _blendMode;
        // t125: la mezcla de reserva por CPU no sabe desplazar ni sacar contornos: usa el recorte (2, 3) o su inverso (1).
        if (mode is 2 or 3) mode = 5;
        if (mode == 1)
        {
            var inv = BlendModeLumaTop(b, a, n);
            for (var q = 0; q < n; q++)
                outp[q] = (byte)(firstHalf ? (a[q] * (256 - wgt) + inv[q] * wgt) >> 8 : (inv[q] * (256 - wgt) + b[q] * wgt) >> 8);
            return outp;
        }

        if (mode == 5)
        {
            // Recorte por luminancia: el deck 2 se pone encima del deck 1 salvo donde es oscuro (umbral suave).
            var rows = Math.Max(1, n / 4 / Math.Max(1, _width));
            var rowBytes = n / rows;
            Parallel.For(0, rows, y =>
            {
                var o = y * rowBytes;
                var end = o + rowBytes;
                for (var i = o; i < end; i += 4)
                {
                    int mx = Math.Max(b[i], Math.Max(b[i + 1], b[i + 2]));
                    var k = Math.Clamp((mx - 24) * 6, 0, 256);
                    for (var c = 0; c < 3; c++)
                    {
                        var f = (a[i + c] * (256 - k) + b[i + c] * k) >> 8;
                        outp[i + c] = (byte)(firstHalf
                            ? (a[i + c] * (256 - wgt) + f * wgt) >> 8
                            : (f * (256 - wgt) + b[i + c] * wgt) >> 8);
                    }
                    outp[i + 3] = 255;
                }
            });
            return outp;
        }

        var wv = new Vector<ushort>((ushort)wgt);
        var iv = new Vector<ushort>((ushort)(256 - wgt));
        var v255 = new Vector<ushort>(255);
        var v128 = new Vector<ushort>(128);
        Vector<ushort> Mul(Vector<ushort> x, Vector<ushort> y)
        {
            var p = x * y + v128;                       // ≤ 65153
            return Vector.ShiftRightLogical(p + Vector.ShiftRightLogical(p, 8), 8); // ≈ x·y/255
        }
        Vector<ushort> Op(Vector<ushort> x, Vector<ushort> y) => mode switch
        {
            1 => Vector.Min(x + y, v255),
            2 => Mul(x, y),
            3 => v255 - Mul(v255 - x, v255 - y),
            _ => Vector.Max(x, y) - Vector.Min(x, y)
        };
        Vector<ushort> Mix(Vector<ushort> x, Vector<ushort> y) => Vector.ShiftRightLogical(x * iv + y * wv, 8);

        var step = Vector<byte>.Count;
        var i2 = 0;
        for (; i2 <= n - step; i2 += step)
        {
            Vector.Widen(new Vector<byte>(a, i2), out var al, out var ah);
            Vector.Widen(new Vector<byte>(b, i2), out var bl, out var bh);
            var fl = Op(al, bl);
            var fh = Op(ah, bh);
            var rl = firstHalf ? Mix(al, fl) : Mix(fl, bl);
            var rh = firstHalf ? Mix(ah, fh) : Mix(fh, bh);
            Vector.Narrow(rl, rh).CopyTo(outp, i2);
        }
        for (; i2 < n; i2++)
        {
            int x = a[i2], y = b[i2];
            int f = mode switch
            {
                1 => Math.Min(x + y, 255),
                2 => x * y / 255,
                3 => 255 - (255 - x) * (255 - y) / 255,
                _ => Math.Abs(x - y)
            };
            outp[i2] = (byte)(firstHalf ? (x * (256 - wgt) + f * wgt) >> 8 : (f * (256 - wgt) + y * wgt) >> 8);
        }
        ForceOpaque(outp, n); // la diferencia deja el alfa a 0
        return outp;
    }

    private byte[]? _lumaTopBuf;
    private int _lumaTopLen;

    /// <summary>t125: «top» encima de «under» salvo donde es oscuro.</summary>
    private byte[] BlendModeLumaTop(byte[] under, byte[] top, int n)
    {
        var o = EnsureBuf(ref _lumaTopBuf, ref _lumaTopLen, n);
        for (var i = 0; i + 3 < n; i += 4)
        {
            int mx = Math.Max(top[i], Math.Max(top[i + 1], top[i + 2]));
            var k = Math.Clamp((mx - 24) * 6, 0, 256);
            for (var c = 0; c < 3; c++) o[i + c] = (byte)((under[i + c] * (256 - k) + top[i + c] * k) >> 8);
            o[i + 3] = 255;
        }
        return o;
    }

    private static void ScaleBgraInto(byte[] src, int sw, int sh, int dw, int dh, byte[] dst)
    {
        for (var y = 0; y < dh; y++)
        {
            var sy = y * sh / dh;
            for (var x = 0; x < dw; x++)
            {
                var sx = x * sw / dw;
                var si = (sy * sw + sx) * 4;
                var di = (y * dw + x) * 4;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = 255; // alfa opaco en senders
            }
        }
    }

    private void SetStatus(string s)
    {
        if (s == _status) return;
        _status = s;
        StatusChanged?.Invoke(s);
    }

    public void Dispose()
    {
        _timer.Stop();
        ReleaseSenders();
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
