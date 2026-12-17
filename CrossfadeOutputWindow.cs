using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// Ventana de salida: fundido normal (opacidad) entre las ventanas de deck 1 y deck 2
/// vía DWM Thumbnail. Crossfade 0 = solo deck 1, 127 = solo deck 2.
/// No requiere Spout para recibir; BeatDrop puede seguir mandando Spout a otras apps.
/// </summary>
public sealed class CrossfadeOutputWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(IntPtr thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(IntPtr hThumb, ref DwmThumbProps props);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmThumbProps
    {
        public uint dwFlags;
        public Rect rcDestination;
        public Rect rcSource;
        public byte opacity;
        public bool fVisible;
        public bool fSourceClientAreaOnly;
    }

    private const uint DwmTnpRectDestination = 0x1;
    private const uint DwmTnpOpacity = 0x4;
    private const uint DwmTnpVisible = 0x8;
    private const uint DwmTnpSourceClientAreaOnly = 0x10;

    private readonly DualDeckService _decks;
    private IntPtr _thumb1 = IntPtr.Zero;
    private IntPtr _thumb2 = IntPtr.Zero;
    private int _crossfadeCc;

    // t106: modos de fusión. En Normal se ve el fundido directo de Windows (DWM, a la velocidad de los decks).
    // En los demás modos se muestra la mezcla del panel (captura ~30 fps) y se ocultan las miniaturas.
    private int _blendMode;
    private readonly Image _mixImage = new() { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private WriteableBitmap? _mixBitmap;

    // t107: mezcla en la GPU (Spout de los decks → Direct3D 11). Si funciona, sustituye a DWM y a la mezcla de la CPU.
    private readonly MixHost _mixHost = new() { Visibility = Visibility.Collapsed };
    private GpuMixer? _gpu;
    private IntPtr _gpuHwnd;
    private bool _gpuActive;

    /// <summary>true cuando la salida se dibuja en la GPU (los dos modos y el fundido normal).</summary>
    public bool GpuActive => _gpuActive;
    /// <summary>t113: fotogramas por segundo de la mezcla en la GPU (0 si no está activa). Para el registro de rendimiento.</summary>
    public double GpuFps => _gpuActive && _gpu is not null ? _gpu.Fps : 0;
    public event Action<bool>? GpuActiveChanged;

    private void EnsureGpu()
    {
        var h = _mixHost.ChildHwnd;
        if (h == IntPtr.Zero || h == _gpuHwnd) return;
        try { _gpu?.Dispose(); } catch { }
        _gpuHwnd = h;
        _gpu = new GpuMixer(h);
        _gpu.SetMode(_blendMode);
        _gpu.SetCrossfadeCc(_crossfadeCc);
        _gpu.ActiveChanged += a => Dispatcher.BeginInvoke(new Action(() => OnGpuActive(a)));
        _gpu.Start();
    }

    private void OnGpuActive(bool active)
    {
        if (active == _gpuActive) return;
        _gpuActive = active;
        _mixHost.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ApplyOpacities();
        SetCrossfadeCc(_crossfadeCc);
        try { GpuActiveChanged?.Invoke(active); } catch { }
    }

    public void SetBlendMode(int mode)
    {
        _blendMode = Math.Clamp(mode, 0, MilkillaSpoutService.BlendNames.Length - 1);
        _gpu?.SetMode(_blendMode);
        ApplyOpacities();
        SetCrossfadeCc(_crossfadeCc);
    }

    /// <summary>t106: muestra un fotograma de la mezcla del panel (BGRA). Copia el búfer al momento.</summary>
    public void PushMixFrame(byte[] bgra, int w, int h)
    {
        if (_blendMode == 0 || w < 2 || h < 2 || bgra.Length < w * h * 4) return;
        if (_mixBitmap is null || _mixBitmap.PixelWidth != w || _mixBitmap.PixelHeight != h)
        {
            _mixBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            _mixImage.Source = _mixBitmap;
        }
        _mixBitmap.WritePixels(new Int32Rect(0, 0, w, h), bgra, w * 4, 0);
    }
    private readonly DispatcherTimer _refreshTimer;
    private readonly TextBlock _status;
    private readonly TextBlock _title1;
    private readonly TextBlock _title2;
    private readonly CheckBox _textsCheck;
    private readonly Border _topBar;
    private IntPtr _src1 = IntPtr.Zero;
    private IntPtr _src2 = IntPtr.Zero;
    private readonly Grid _splash;

    /// <summary>Se dispara cuando el usuario cambia «Textos BeatDrop» en esta ventana. true = ocultar.</summary>
    public event Action<bool>? BeatDropTextsHideChanged;
    private bool _syncingCheck;

    public CrossfadeOutputWindow(DualDeckService decks)
    {
        _decks = decks;
        Title = "Milkilla";
        var icon = Brand.WindowIcon();
        if (icon is not null) Icon = icon;
        Width = 960;
        Height = 540;
        Background = Brushes.Black;
        WindowStyle = WindowStyle.SingleBorderWindow;
        // Barra superior propia: título pequeño D1 a la izquierda, estado/fundido en el centro, título pequeño D2 a la derecha.
        // Las miniaturas DWM se colocan DEBAJO de esta barra (DWM dibuja encima del contenido WPF).
        var root = new DockPanel { LastChildFill = true };
        _topBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x12)),
            Padding = new Thickness(8, 3, 8, 3),
            MinHeight = 24
        };
        DockPanel.SetDock(_topBar, Dock.Top);
        var bar = new Grid();
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _title1 = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD0, 0x80)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "D1: —"
        };
        var center = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _status = new TextBlock
        {
            Text = "Fundido",
            Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xBC)),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 10, 0)
        };
        _textsCheck = new CheckBox
        {
            Content = "Textos del visualizador",
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xDC)),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Marcado = se ven los textos del visualizador (info de preset, F1…). Desmarcado = ocultos (por defecto)."
        };
        _textsCheck.Checked += (_, _) => { if (!_syncingCheck) BeatDropTextsHideChanged?.Invoke(false); };
        _textsCheck.Unchecked += (_, _) => { if (!_syncingCheck) BeatDropTextsHideChanged?.Invoke(true); };
        center.Children.Add(_status);
        center.Children.Add(_textsCheck);
        Grid.SetColumn(center, 1);

        _title2 = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x81, 0xD4, 0xFA)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "D2: —"
        };
        Grid.SetColumn(_title2, 2);

        bar.Children.Add(_title1);
        bar.Children.Add(center);
        bar.Children.Add(_title2);
        _topBar.Child = bar;
        root.Children.Add(_topBar);
        // t97: pantalla de espera con el logo cuando no hay ningún deck (las miniaturas DWM la tapan en cuanto hay uno).
        var stage = new Grid { Background = Brushes.Black };
        _splash = new Grid
        {
            Background = new RadialGradientBrush(Color.FromRgb(0x2A, 0x0F, 0x3D), Color.FromRgb(0x0B, 0x0B, 0x10)) { RadiusX = 0.75, RadiusY = 0.75 },
            IsHitTestVisible = false
        };
        _splash.Children.Add(new Viewbox
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(40),
            MaxHeight = 900,
            Child = Brand.BuildLogo(vertical: true, markHeight: 190, wordSize: 72)
        });
        stage.Children.Add(_splash);
        stage.Children.Add(_mixImage);
        stage.Children.Add(_mixHost);
        root.Children.Add(stage);
        Content = root;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _refreshTimer.Tick += (_, _) =>
        {
            RebuildThumbsIfNeeded();
            EnsureGpu(); // t107: también si el HWND cambió (pantalla completa)
            if (_gpuActive && _gpu is not null) _status.ToolTip = _gpu.Status;
            if (_gpuActive) SetCrossfadeCc(_crossfadeCc);
        };
        Loaded += (_, _) =>
        {
            RebuildThumbsIfNeeded();
            _refreshTimer.Start();
            Dispatcher.BeginInvoke(new Action(EnsureGpu), DispatcherPriority.Loaded);
        };
        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            UnregisterAll();
            try { _gpu?.Dispose(); } catch { }
            _gpu = null;
        };
        SizeChanged += (_, _) => ApplyOpacities();
        StateChanged += (_, _) => Dispatcher.BeginInvoke(new Action(ApplyOpacities), DispatcherPriority.Loaded);
        SourceInitialized += (_, _) =>
        {
            // t101: lo que no tape una miniatura se ve negro, nunca blanco
            try
            {
                if (PresentationSource.FromVisual(this) is HwndSource src && src.CompositionTarget is not null)
                    src.CompositionTarget.BackgroundColor = Colors.Black;
            }
            catch { }
        };
        Focusable = true;
        PreviewKeyDown += Output_PreviewKeyDown;
        MouseDoubleClick += (_, _) => SetFullscreen(!_fullscreen);
    }

    // ---------- t85: salida sin letras y a pantalla completa ----------

    private bool _fullscreen;
    private bool _hideLabels;
    private WindowStyle _prevStyle = WindowStyle.SingleBorderWindow;
    private WindowState _prevState = WindowState.Normal;
    private ResizeMode _prevResize = ResizeMode.CanResize;
    private bool _prevTopmost;
    private double _prevLeft, _prevTop, _prevWidth, _prevHeight;
    private bool _havePrevBounds;

    public bool IsOutputFullscreen => _fullscreen;
    public bool HideOutputLabels => _hideLabels;

    /// <summary>El usuario cambió pantalla completa desde la propia ventana (F11, Esc o doble clic).</summary>
    public event Action<bool>? FullscreenChanged;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public int dwFlags;
    }

    private void Output_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F11)
        {
            SetFullscreen(!_fullscreen);
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Escape && _fullscreen)
        {
            SetFullscreen(false);
            e.Handled = true;
        }
    }

    /// <summary>Oculta la barra de arriba (D1, fundido, textos, D2) y, en pantalla completa, también el marco de Windows.</summary>
    public void SetLabelsVisible(bool visible)
    {
        _hideLabels = !visible;
        ApplyLabelVisibility();
    }

    private void ApplyLabelVisibility()
    {
        if (_topBar is null) return;
        _topBar.Visibility = (_hideLabels || _fullscreen) ? Visibility.Collapsed : Visibility.Visible;
        ApplyOpacities();
    }

    /// <summary>
    /// Pantalla completa sin bordes en el monitor donde está la ventana.
    /// Al entrar se ocultan las letras de la barra superior. Al salir se restaura el tamaño anterior.
    /// </summary>
    public void SetFullscreen(bool on)
    {
        if (on == _fullscreen)
        {
            ApplyLabelVisibility();
            return;
        }

        var hwnd = DestHwnd;
        if (on)
        {
            _prevStyle = WindowStyle;
            _prevState = WindowState;
            _prevResize = ResizeMode;
            _prevTopmost = Topmost;
            if (WindowState == WindowState.Normal)
            {
                _prevLeft = Left;
                _prevTop = Top;
                _prevWidth = Width;
                _prevHeight = Height;
                _havePrevBounds = true;
            }

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            // t101: antes se redimensionaba con SetWindowPos y WPF podía quedarse con el tamaño viejo
            // (visual solo arriba y el resto en blanco). Maximizado sin bordes lo calcula WPF en el monitor actual.
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;

            _fullscreen = true;
            ApplyLabelVisibility();
        }
        else
        {
            _fullscreen = false;
            Topmost = _prevTopmost;
            WindowStyle = _prevStyle == WindowStyle.None ? WindowStyle.SingleBorderWindow : _prevStyle;
            ResizeMode = _prevResize == ResizeMode.NoResize ? ResizeMode.CanResize : _prevResize;
            WindowState = WindowState.Normal;
            if (_havePrevBounds && _prevWidth > 100 && _prevHeight > 80)
            {
                Left = _prevLeft;
                Top = _prevTop;
                Width = _prevWidth;
                Height = _prevHeight;
            }
            ApplyLabelVisibility();
        }

        // Cambiar WindowStyle puede recrear el HWND: las miniaturas DWM quedan atadas al anterior.
        UnregisterAll();
        _src1 = IntPtr.Zero;
        _src2 = IntPtr.Zero;
        RebuildThumbsIfNeeded();

        try { FullscreenChanged?.Invoke(_fullscreen); } catch { }
        try { Activate(); Focus(); } catch { }
    }

    private void CoverCurrentMonitor(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var mon = MonitorFromWindow(hwnd, 2);
        if (mon == IntPtr.Zero) return;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return;
        var x = mi.rcMonitor.Left;
        var y = mi.rcMonitor.Top;
        var w = mi.rcMonitor.Right - mi.rcMonitor.Left;
        var h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
        if (w < 2 || h < 2) return;
        const uint SWP_SHOWWINDOW = 0x0040;
        SetWindowPos(hwnd, new IntPtr(-1), x, y, w, h, SWP_SHOWWINDOW); // HWND_TOPMOST
    }

    public void SetCrossfadeCc(int cc)
    {
        _crossfadeCc = Math.Clamp(cc, 0, 127);
        _gpu?.SetCrossfadeCc(_crossfadeCc);
        ApplyOpacities();
        var t = _crossfadeCc / 127.0;
        var gpu = _gpuActive && _gpu is not null ? $" · GPU {_gpu.Fps:0} fps" : " · DWM";
        _status.Text = (_blendMode == 0
            ? $"Normal · fundido {_crossfadeCc}/127 · D1 {(1 - t):P0} · D2 {t:P0}"
            : $"{MilkillaSpoutService.BlendNames[_blendMode]} · crossfade {_crossfadeCc}/127 (centro = mezcla completa)") + gpu;
        RefreshTitles();
    }

    /// <summary>Títulos pequeños: deck 1 a la izquierda, deck 2 a la derecha.</summary>
    public void RefreshTitles()
    {
        var n1 = _decks.PresetName1;
        var n2 = _decks.PresetName2;
        _title1.Text = "D1: " + (string.IsNullOrWhiteSpace(n1) ? "—" : CleanName(n1!));
        _title2.Text = "D2: " + (string.IsNullOrWhiteSpace(n2) ? "—" : CleanName(n2!));
        _title1.ToolTip = n1;
        _title2.ToolTip = n2;
    }

    private static string CleanName(string n) =>
        n.EndsWith(".milk", StringComparison.OrdinalIgnoreCase) ? n[..^5] : n;

    /// <summary>Sincroniza la casilla «Textos BeatDrop» (marcada = visibles).</summary>
    public void SetBeatDropTextsVisible(bool visible)
    {
        _syncingCheck = true;
        try { _textsCheck.IsChecked = visible; }
        finally { _syncingCheck = false; }
    }

    private IntPtr DestHwnd => new WindowInteropHelper(this).Handle;

    private void RebuildThumbsIfNeeded()
    {
        _decks.RefreshFromRunning();
        var dest = DestHwnd;
        if (dest == IntPtr.Zero) return;

        // Si la ventana fuente cambió (deck cerrado y reabierto), recrear la miniatura
        if (_thumb1 != IntPtr.Zero && _src1 != _decks.Hwnd1)
        {
            try { DwmUnregisterThumbnail(_thumb1); } catch { }
            _thumb1 = IntPtr.Zero;
        }
        if (_thumb2 != IntPtr.Zero && _src2 != _decks.Hwnd2)
        {
            try { DwmUnregisterThumbnail(_thumb2); } catch { }
            _thumb2 = IntPtr.Zero;
        }
        var registered1 = false;
        if (_thumb1 == IntPtr.Zero && _decks.Hwnd1 != IntPtr.Zero)
        {
            if (DwmRegisterThumbnail(dest, _decks.Hwnd1, out _thumb1) != 0) _thumb1 = IntPtr.Zero;
            _src1 = _decks.Hwnd1;
            registered1 = _thumb1 != IntPtr.Zero;
        }
        // Si se (re)registró el deck 1, hay que volver a registrar el 2 encima (orden DWM = z-order).
        if (registered1 && _thumb2 != IntPtr.Zero)
        {
            try { DwmUnregisterThumbnail(_thumb2); } catch { }
            _thumb2 = IntPtr.Zero;
        }
        if (_thumb2 == IntPtr.Zero && _decks.Hwnd2 != IntPtr.Zero)
        {
            if (DwmRegisterThumbnail(dest, _decks.Hwnd2, out _thumb2) != 0) _thumb2 = IntPtr.Zero;
            _src2 = _decks.Hwnd2;
        }

        ApplyOpacities();
        RefreshTitles();
    }

    private void UnregisterAll()
    {
        if (_thumb1 != IntPtr.Zero) { try { DwmUnregisterThumbnail(_thumb1); } catch { } _thumb1 = IntPtr.Zero; }
        if (_thumb2 != IntPtr.Zero) { try { DwmUnregisterThumbnail(_thumb2); } catch { } _thumb2 = IntPtr.Zero; }
    }

    private void ApplyOpacities()
    {
        var dest = DestHwnd;
        if (dest == IntPtr.Zero) return;

        // Área cliente real en píxeles (t101: no fiarse de ActualWidth/Height, que puede ir atrasado)
        var dpi = VisualTreeHelper.GetDpi(this);
        int w, h;
        if (GetClientRect(dest, out var cr) && cr.Right - cr.Left > 4 && cr.Bottom - cr.Top > 4)
        {
            w = cr.Right - cr.Left;
            h = cr.Bottom - cr.Top;
        }
        else
        {
            w = (int)(ActualWidth * dpi.DpiScaleX);
            h = (int)(ActualHeight * dpi.DpiScaleY);
        }
        // Dejar libre la barra superior con los títulos
        var top = (int)Math.Ceiling((_topBar?.ActualHeight ?? 0) * dpi.DpiScaleY);
        if (w < 4 || h - top < 4) return;

        // Restar un poco arriba si queremos dejar la barra de estado visible:
        // los thumbs van a pantalla completa del cliente; el TextBlock queda encima en WPF
        // pero DWM dibuja ENCIMA del contenido WPF. Así que status puede taparse.
        // Solución: thumbs en todo el cliente; status se ve poco. OK para VJ.

        // Fundido lineal por capas: deck 1 a opacidad 255 debajo; deck 2 encima con t·255.
        // (Antes ambas opacidades (1-t) y t oscurecían el centro.)
        double t = _crossfadeCc / 127.0;
        byte op1 = 255;
        byte op2 = (byte)Math.Clamp((int)Math.Round(t * 255), 0, 255);

        // Si solo hay un deck, a full
        if (_thumb1 != IntPtr.Zero && _thumb2 == IntPtr.Zero) { op1 = 255; op2 = 0; }
        if (_thumb2 != IntPtr.Zero && _thumb1 == IntPtr.Zero) { op1 = 0; op2 = 255; }

        _splash.Visibility = (_thumb1 == IntPtr.Zero && _thumb2 == IntPtr.Zero) ? Visibility.Visible : Visibility.Collapsed;
        // t107: con la GPU activa se ve su mezcla; sin ella, en modos ≠ Normal, la mezcla de la CPU (_mixImage).
        if (_gpuActive || _blendMode != 0) { op1 = 0; op2 = 0; }
        _mixImage.Visibility = !_gpuActive && _blendMode != 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_gpuActive) _splash.Visibility = Visibility.Collapsed;
        UpdateThumb(_thumb1, w, top, h, op1);
        UpdateThumb(_thumb2, w, top, h, op2);
    }

    private static void UpdateThumb(IntPtr thumb, int w, int top, int h, byte opacity)
    {
        if (thumb == IntPtr.Zero) return;
        var props = new DwmThumbProps
        {
            dwFlags = DwmTnpRectDestination | DwmTnpOpacity | DwmTnpVisible | DwmTnpSourceClientAreaOnly,
            // fSourceClientAreaOnly = true → solo el área cliente de BeatDrop (sin barra de título de Windows)
            rcDestination = new Rect { Left = 0, Top = top, Right = w, Bottom = h },
            opacity = opacity,
            fVisible = opacity > 0,
            fSourceClientAreaOnly = true
        };
        DwmUpdateThumbnailProperties(thumb, ref props);
    }
}
