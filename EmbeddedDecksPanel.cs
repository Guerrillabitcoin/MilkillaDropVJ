using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t90: embebe Milkilla1 Deck, Milkilla2 Deck y la mezcla dentro del panel vía DWM Thumbnail.
/// Las ventanas reales del visualizador siguen en pantalla (se mandan al fondo si están embebidas)
/// para que no se congelen en negro. Ampliar / Sacar como ventana / Volver a embeber por slot.
/// DWM dibuja encima del contenido WPF: hay que ocultar las miniaturas al salir de la pestaña Principal.
/// </summary>
public sealed class EmbeddedDecksPanel : Border
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(IntPtr thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(IntPtr hThumb, ref DwmThumbProps props);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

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
    private const uint DwmTnpRectSource = 0x2;
    private const uint DwmTnpOpacity = 0x4;
    private const uint DwmTnpVisible = 0x8;
    private const uint DwmTnpSourceClientAreaOnly = 0x10;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpAsyncWindowPos = 0x4000;
    private static readonly IntPtr HwndBottom = new(1);
    private static readonly IntPtr HwndTop = new(0);
    private const int SwRestore = 9;
    private const int SwShowNoActivate = 4;
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x00000002;

    private readonly DualDeckService _decks;
    private readonly Func<int> _getCrossfadeCc;
    private readonly Window _host;
    private readonly DispatcherTimer _timer;

    private readonly Border _stage1;
    private readonly Border _stage2;
    private readonly Border _stageMix;
    private readonly Border _cell1;
    private readonly Border _cell2;
    private readonly Border _cellMix;
    private readonly Button _btnFloat1;
    private readonly Button _btnFloat2;
    private readonly Button _btnFloatMix;
    private readonly Button _btnAmp1;
    private readonly Button _btnAmp2;
    private readonly Button _btnAmpMix;
    private readonly TextBlock _title1;
    private readonly TextBlock _title2;
    private readonly TextBlock _titleMix;

    private IntPtr _thumb1 = IntPtr.Zero;
    private IntPtr _thumb2 = IntPtr.Zero;
    private IntPtr _thumbMix1 = IntPtr.Zero;
    private IntPtr _thumbMix2 = IntPtr.Zero;
    private IntPtr _src1 = IntPtr.Zero;
    private IntPtr _src2 = IntPtr.Zero;
    private IntPtr _srcMix1 = IntPtr.Zero;
    private IntPtr _srcMix2 = IntPtr.Zero;

    private readonly Dictionary<IntPtr, int> _savedExStyle = new();

    private bool _embed1 = true;
    private bool _embed2 = true;
    private bool _showMix = true;
    private int _amplified; // 0=none, 1=D1, 2=D2, 3=Mix
    private bool _visibleOnTab = true;
    private bool _disposed;
    private RowDefinition? _previewRow;
    private RowDefinition? _contentRow;
    private Window? _boundHost;
    private int _viewMode; // t112: 0 = 4:3 (recorte), 1 = imagen completa, 2 = estirar (antiguo)
    private readonly Button _btnView;
    private static readonly string[] ViewNames = { "4:3", "Completa", "Estirar" };

    /// <summary>t112: la ventana donde está ahora el panel (la principal o una ventana suelta de «Pantallas»).</summary>
    private Window HostWindow => Window.GetWindow(this) ?? _host;
    /// <summary>t112: el panel está fuera de la ventana principal (en su propia ventana).</summary>
    public bool IsDetached => !ReferenceEquals(HostWindow, _host);
    private bool EffVisible => _visibleOnTab || IsDetached;
    /// <summary>t112: la ventana principal recoloca filas al ampliar (en vez de BindLayoutRows).</summary>
    public Action? LayoutChanged;
    public bool IsAmplified => _amplified != 0;
    public int ViewMode => _viewMode;

    /// <summary>El usuario quiere la ventana suelta de salida «Milkilla» (mezcla).</summary>
    public event Action? OpenMixWindowRequested;
    public event Action? StateChanged;
    /// <summary>true = la mezcla está embebida y la ventana suelta debe ocultarse.</summary>
    public Action<bool>? ApplyMixWindowVisibility;

    public EmbeddedDecksPanel(Window host, DualDeckService decks, Func<int> getCrossfadeCc)
    {
        _host = host;
        _decks = decks;
        _getCrossfadeCc = getCrossfadeCc;

        Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x1A));
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(4);
        Margin = new Thickness(0, 0, 0, 2);
        MinHeight = 100;

        var root = new DockPanel { LastChildFill = true };
        var head = new DockPanel { LastChildFill = true, Margin = new Thickness(2, 0, 2, 3) };
        _btnView = new Button
        {
            Content = "Vista: 4:3",
            Padding = new Thickness(6, 0, 6, 0),
            FontSize = 10,
            Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x36)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C)),
            ToolTip = "Cómo se ven las decks aquí (no cambia su resolución ni la mezcla, que va a 1080):\n" +
                      "4:3 = cuadro 4:3 relleno (recorta los lados)\nCompleta = imagen entera sin deformar\nEstirar = ocupa todo el hueco (deforma)"
        };
        _btnView.Click += (_, _) => SetViewMode((_viewMode + 1) % ViewNames.Length, notify: true);
        DockPanel.SetDock(_btnView, Dock.Right);
        head.Children.Add(_btnView);
        var tip = new TextBlock
        {
            Text = "Vistas de las decks. Mientras están aquí, las ventanas reales no se ven en el escritorio. Sacar las muestra como ventana.",
            FontSize = 9,
            Foreground = new SolidColorBrush(Color.FromRgb(0x7F, 0x7F, 0x95)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        head.Children.Add(tip);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var slots = new Grid();
        slots.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        slots.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        slots.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        slots.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        slots.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _cell1 = BuildSlot("D1 · Milkilla1", Color.FromRgb(0xFF, 0xD0, 0x80), out _stage1, out _btnAmp1, out _btnFloat1, out _title1,
            () => ToggleAmplify(1), () => ToggleFloat(1));
        _cellMix = BuildSlot("Mezcla · Milkilla", Color.FromRgb(0xA8, 0xF0, 0xC0), out _stageMix, out _btnAmpMix, out _btnFloatMix, out _titleMix,
            () => ToggleAmplify(3), () => ToggleFloatMix());
        _cell2 = BuildSlot("D2 · Milkilla2", Color.FromRgb(0x81, 0xD4, 0xFA), out _stage2, out _btnAmp2, out _btnFloat2, out _title2,
            () => ToggleAmplify(2), () => ToggleFloat(2));

        Grid.SetColumn(_cell1, 0);
        Grid.SetColumn(_cellMix, 2);
        Grid.SetColumn(_cell2, 4);
        slots.Children.Add(_cell1);
        slots.Children.Add(_cellMix);
        slots.Children.Add(_cell2);
        root.Children.Add(slots);
        Child = root;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) =>
        {
            AttachHost();
            _timer.Start();
            Tick();
        };
        Unloaded += (_, _) =>
        {
            _timer.Stop();
            UnregisterAll();
        };
        SizeChanged += (_, _) => ApplyThumbs();
        LayoutUpdated += (_, _) => { if (_layoutDirty) { _layoutDirty = false; ApplyThumbs(); } };
        AttachHost();
    }

    private bool _layoutDirty;

    /// <summary>
    /// t112: las miniaturas DWM van pegadas a una ventana. Si el panel pasa a otra ventana (Pantallas suelta)
    /// o vuelve a la principal, se quitan las de la ventana vieja y se registran en la nueva.
    /// </summary>
    private void AttachHost()
    {
        var h = HostWindow;
        if (ReferenceEquals(h, _boundHost)) return;
        if (_boundHost is not null)
        {
            _boundHost.LocationChanged -= OnHostMoved;
            _boundHost.SizeChanged -= OnHostSized;
            _boundHost.StateChanged -= OnHostState;
        }
        UnregisterAll();
        _boundHost = h;
        h.LocationChanged += OnHostMoved;
        h.SizeChanged += OnHostSized;
        h.StateChanged += OnHostState;
        try
        {
            if (PresentationSource.FromVisual(h) is HwndSource src && src.CompositionTarget is not null)
                src.CompositionTarget.BackgroundColor = Colors.Black;
        }
        catch { }
        _layoutDirty = true;
    }

    private void OnHostMoved(object? sender, EventArgs e) => ApplyThumbs();
    private void OnHostSized(object sender, SizeChangedEventArgs e) => ApplyThumbs();
    private void OnHostState(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(ApplyThumbs), DispatcherPriority.Loaded);

    /// <summary>t112: 0 = 4:3, 1 = completa, 2 = estirar.</summary>
    public void SetViewMode(int mode, bool notify = false)
    {
        _viewMode = Math.Clamp(mode, 0, ViewNames.Length - 1);
        _btnView.Content = "Vista: " + ViewNames[_viewMode];
        ApplyThumbs();
        if (notify) { try { StateChanged?.Invoke(); } catch { } }
    }

    /// <summary>t112: tras mover el panel a otra ventana o cambiar el zoom, recolocar las miniaturas.</summary>
    public void Relayout()
    {
        AttachHost();
        _layoutDirty = true;
        Dispatcher.BeginInvoke(new Action(() => { AttachHost(); ApplyThumbs(); }), DispatcherPriority.Loaded);
    }

    public void BindLayoutRows(RowDefinition previewRow, RowDefinition contentRow)
    {
        _previewRow = previewRow;
        _contentRow = contentRow;
    }

    public void LoadState(bool embed1, bool embed2, bool showMix)
    {
        _embed1 = embed1;
        _embed2 = embed2;
        _showMix = showMix;
        ApplySlotVisibility();
        UpdateFloatButtons();
        ApplyZOrder();
        try { ApplyMixWindowVisibility?.Invoke(_showMix); } catch { }
        ApplyThumbs();
    }

    public (bool Embed1, bool Embed2, bool ShowMix) CaptureState() => (_embed1, _embed2, _showMix);

    public void SetTabVisible(bool visible)
    {
        _visibleOnTab = visible;
        if (!EffVisible) HideAllThumbs();
        else ApplyThumbs();
    }

    public void NotifyCrossfadeChanged() => ApplyThumbs();

    public void DisposePanel()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        UnregisterAll();
        RestoreDesktopWindow(_decks.Hwnd1);
        RestoreDesktopWindow(_decks.Hwnd2);
    }

    private Border BuildSlot(string title, Color accent, out Border stage, out Button ampBtn, out Button floatBtn, out TextBlock titleTb,
        Action onAmp, Action onFloat)
    {
        var cell = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x25)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x36)),
            BorderThickness = new Thickness(1)
        };
        var g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 3), LastChildFill = true };
        floatBtn = new Button
        {
            Content = "Sacar",
            Padding = new Thickness(6, 1, 6, 1),
            FontSize = 10,
            Margin = new Thickness(3, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x36)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C)),
            ToolTip = "Mostrar este deck como ventana independiente (y poder volver a embeberlo)."
        };
        floatBtn.Click += (_, _) => onFloat();
        DockPanel.SetDock(floatBtn, Dock.Right);
        ampBtn = new Button
        {
            Content = "Ampliar",
            Padding = new Thickness(6, 1, 6, 1),
            FontSize = 10,
            Margin = new Thickness(3, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x36)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C)),
            ToolTip = "Agrandar esta vista dentro del panel. Pulsa otra vez para tamaño normal."
        };
        ampBtn.Click += (_, _) => onAmp();
        DockPanel.SetDock(ampBtn, Dock.Right);
        titleTb = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        bar.Children.Add(floatBtn);
        bar.Children.Add(ampBtn);
        bar.Children.Add(titleTb);
        Grid.SetRow(bar, 0);
        g.Children.Add(bar);

        stage = new Border
        {
            Background = Brushes.Black,
            CornerRadius = new CornerRadius(4),
            MinHeight = 60,
            ClipToBounds = true
        };
        stage.Child = new TextBlock
        {
            Text = "Sin deck",
            Foreground = new SolidColorBrush(Color.FromRgb(0x6A, 0x6A, 0x80)),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Grid.SetRow(stage, 1);
        g.Children.Add(stage);
        cell.Child = g;
        return cell;
    }

    private void ToggleAmplify(int slot)
    {
        _amplified = _amplified == slot ? 0 : slot;
        ApplySlotVisibility();
        ApplyLayoutRows();
        UpdateAmpButtons();
        ApplyThumbs();
    }

    private void ToggleFloat(int deck)
    {
        if (deck == 1)
        {
            _embed1 = !_embed1;
            if (!_embed1) { RestoreDeckToDesktop(1); BringDeckFront(1); }
            else HideDeckFromDesktop(1);
        }
        else
        {
            _embed2 = !_embed2;
            if (!_embed2) { RestoreDeckToDesktop(2); BringDeckFront(2); }
            else HideDeckFromDesktop(2);
        }
        UpdateFloatButtons();
        ApplyThumbs();
        try { StateChanged?.Invoke(); } catch { }
    }

    private void ToggleFloatMix()
    {
        if (_showMix)
        {
            _showMix = false;
            try { OpenMixWindowRequested?.Invoke(); } catch { }
        }
        else
        {
            _showMix = true;
        }
        ApplySlotVisibility();
        UpdateFloatButtons();
        ApplyThumbs();
        try { StateChanged?.Invoke(); } catch { }
    }

    private void ApplyLayoutRows()
    {
        if (LayoutChanged is not null)
        {
            // t112: la ventana principal decide las filas (también con zonas sueltas)
            MinHeight = _amplified != 0 ? 160 : 100;
            try { LayoutChanged(); } catch { }
            return;
        }
        if (_previewRow is null || _contentRow is null) return;
        if (_amplified != 0)
        {
            _previewRow.Height = new GridLength(1, GridUnitType.Star);
            _contentRow.Height = new GridLength(0);
            MinHeight = 220;
        }
        else
        {
            _previewRow.Height = GridLength.Auto;
            _contentRow.Height = new GridLength(1, GridUnitType.Star);
            MinHeight = 148;
            Height = double.NaN;
        }
    }

    private void ApplySlotVisibility()
    {
        if (_amplified == 1)
        {
            _cell1.Visibility = Visibility.Visible;
            _cell2.Visibility = Visibility.Collapsed;
            _cellMix.Visibility = Visibility.Collapsed;
        }
        else if (_amplified == 2)
        {
            _cell1.Visibility = Visibility.Collapsed;
            _cell2.Visibility = Visibility.Visible;
            _cellMix.Visibility = Visibility.Collapsed;
        }
        else if (_amplified == 3)
        {
            _cell1.Visibility = Visibility.Collapsed;
            _cell2.Visibility = Visibility.Collapsed;
            _cellMix.Visibility = Visibility.Visible;
        }
        else
        {
            _cell1.Visibility = Visibility.Visible;
            _cell2.Visibility = Visibility.Visible;
            // Si la mezcla se saca, el hueco se queda con el botón Embeber en vez de dejar la columna vacía.
            _cellMix.Visibility = Visibility.Visible;
        }
    }

    private void UpdateAmpButtons()
    {
        _btnAmp1.Content = _amplified == 1 ? "Normal" : "Ampliar";
        _btnAmp2.Content = _amplified == 2 ? "Normal" : "Ampliar";
        _btnAmpMix.Content = _amplified == 3 ? "Normal" : "Ampliar";
    }

    private void UpdateFloatButtons()
    {
        _btnFloat1.Content = _embed1 ? "Sacar" : "Embeber";
        _btnFloat2.Content = _embed2 ? "Sacar" : "Embeber";
        _btnFloatMix.Content = _showMix ? "Sacar" : "Embeber";
        _btnFloat1.ToolTip = _embed1
            ? "Sacar Milkilla1 Deck como ventana independiente."
            : "Volver a embeber Milkilla1 Deck en el panel.";
        _btnFloat2.ToolTip = _embed2
            ? "Sacar Milkilla2 Deck como ventana independiente."
            : "Volver a embeber Milkilla2 Deck en el panel.";
        _btnFloatMix.ToolTip = _showMix
            ? "Abrir la salida Milkilla como ventana y ocultar la mezcla embebida."
            : "Volver a mostrar la mezcla embebida en el panel.";
    }

    private void Tick()
    {
        if (_disposed || !EffVisible) return;
        try { _decks.RefreshFromRunning(); } catch { }
        ApplyZOrder();
        try { ApplyMixWindowVisibility?.Invoke(_showMix); } catch { }
        RebuildIfNeeded();
        ApplyThumbs();
        UpdateTitles();
    }

    private void UpdateTitles()
    {
        var n1 = string.IsNullOrWhiteSpace(_decks.PresetName1) ? "—" : _decks.PresetName1!;
        var n2 = string.IsNullOrWhiteSpace(_decks.PresetName2) ? "—" : _decks.PresetName2!;
        _title1.Text = "D1 · " + Trunc(n1, 42);
        _title2.Text = "D2 · " + Trunc(n2, 42);
        var cc = SafeCc();
        _titleMix.Text = "Mezcla · " + (cc <= 0 ? "D1" : cc >= 127 ? "D2" : ("fundido " + cc));
        SetPlaceholder(_stage1, _decks.Deck1Alive ? null : "Milkilla1 Deck no arrancado");
        SetPlaceholder(_stage2, _decks.Deck2Alive ? null : "Milkilla2 Deck no arrancado");
        if (!_showMix && _amplified != 3)
            SetPlaceholder(_stageMix, "Mezcla fuera del panel · pulsa Embeber");
        else
            SetPlaceholder(_stageMix, (_decks.Deck1Alive || _decks.Deck2Alive) ? null : "Sin decks — pulsa Arrancar Milkilla1/2");
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 1) + "…";

    private static void SetPlaceholder(Border stage, string? text)
    {
        if (text is null)
        {
            if (stage.Child is TextBlock) stage.Child = null;
            return;
        }
        if (stage.Child is TextBlock tb) { tb.Text = text; return; }
        stage.Child = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6A, 0x6A, 0x80)),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8),
            IsHitTestVisible = false
        };
    }

    private void ApplyZOrder()
    {
        if (_decks.Deck1Alive)
        {
            if (_embed1) HideDeckFromDesktop(1);
            else RestoreDeckToDesktop(1);
        }
        if (_decks.Deck2Alive)
        {
            if (_embed2) HideDeckFromDesktop(2);
            else RestoreDeckToDesktop(2);
        }
    }

    /// <summary>La mezcla está dentro del panel: su ventana suelta no debe verse.</summary>
    public bool MixEmbedded => _showMix;

    private void HideDeckFromDesktop(int deck)
    {
        var hwnd = deck == 2 ? _decks.Hwnd2 : _decks.Hwnd1;
        HideDesktopWindow(hwnd);
        SendDeckBack(deck);
    }

    private void RestoreDeckToDesktop(int deck)
    {
        var hwnd = deck == 2 ? _decks.Hwnd2 : _decks.Hwnd1;
        RestoreDesktopWindow(hwnd);
    }

    // Alpha 0: la ventana deja de verse y de recibir clics, pero sigue dibujando.
    // La miniatura DWM del panel y PrintWindow (Spout) siguen mostrando la imagen.
    private void HideDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        try
        {
            var ex = GetWindowLong(hwnd, GwlExStyle);
            if (!_savedExStyle.ContainsKey(hwnd))
                _savedExStyle[hwnd] = ex & ~WsExLayered & ~WsExTransparent;
            var want = ex | WsExLayered | WsExTransparent;
            if (ex != want) SetWindowLong(hwnd, GwlExStyle, want);
            SetLayeredWindowAttributes(hwnd, 0, 0, LwaAlpha);
        }
        catch { }
    }

    private void RestoreDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        try
        {
            // t93: NUNCA salir sin quitar layered/transparent. Si no hay estilo guardado
            // (hwnd nuevo, hide falló, etc.), limpiar el actual: si no, la ventana queda
            // con alpha 0 y WS_EX_TRANSPARENT y no se puede mover ni hacer clic.
            var ex = GetWindowLong(hwnd, GwlExStyle);
            int restored;
            if (_savedExStyle.TryGetValue(hwnd, out var saved))
            {
                restored = saved & ~WsExLayered & ~WsExTransparent;
                _savedExStyle.Remove(hwnd);
            }
            else
            {
                restored = ex & ~WsExLayered & ~WsExTransparent;
            }
            if ((ex & WsExLayered) != 0)
                SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha);
            SetWindowLong(hwnd, GwlExStyle, restored);
            // Por si SetWindowLong dejó restos: forzar otra vez sin layered/transparent.
            var after = GetWindowLong(hwnd, GwlExStyle);
            if ((after & (WsExLayered | WsExTransparent)) != 0)
                SetWindowLong(hwnd, GwlExStyle, after & ~WsExLayered & ~WsExTransparent);
        }
        catch { }
    }

    private void SendDeckBack(int deck)
    {
        var hwnd = deck == 2 ? _decks.Hwnd2 : _decks.Hwnd1;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        if (IsIconic(hwnd))
        {
            try { ShowWindow(hwnd, SwShowNoActivate); } catch { }
        }
        try
        {
            SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpAsyncWindowPos);
        }
        catch { }
    }

    private void BringDeckFront(int deck)
    {
        var hwnd = deck == 2 ? _decks.Hwnd2 : _decks.Hwnd1;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        try
        {
            // Por si Restore no corrió o falló a medias: la ventana tiene que ser clicable.
            RestoreDesktopWindow(hwnd);
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            SetWindowPos(hwnd, HwndTop, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpShowWindow | SwpAsyncWindowPos);
            try { SetForegroundWindow(hwnd); } catch { }
        }
        catch { }
    }

    private IntPtr DestHwnd
    {
        get
        {
            try
            {
                var src = PresentationSource.FromVisual(HostWindow) as HwndSource;
                return src?.Handle ?? IntPtr.Zero;
            }
            catch { return IntPtr.Zero; }
        }
    }

    private void RebuildIfNeeded()
    {
        AttachHost();
        var dest = DestHwnd;
        if (dest == IntPtr.Zero) return;

        var h1 = _decks.Deck1Alive ? _decks.Hwnd1 : IntPtr.Zero;
        var h2 = _decks.Deck2Alive ? _decks.Hwnd2 : IntPtr.Zero;

        if (!_embed1 || h1 == IntPtr.Zero)
        {
            Unreg(ref _thumb1); _src1 = IntPtr.Zero;
        }
        else if (_thumb1 == IntPtr.Zero || _src1 != h1)
        {
            Unreg(ref _thumb1);
            if (DwmRegisterThumbnail(dest, h1, out _thumb1) != 0) _thumb1 = IntPtr.Zero;
            _src1 = h1;
        }

        if (!_embed2 || h2 == IntPtr.Zero)
        {
            Unreg(ref _thumb2); _src2 = IntPtr.Zero;
        }
        else if (_thumb2 == IntPtr.Zero || _src2 != h2)
        {
            Unreg(ref _thumb2);
            if (DwmRegisterThumbnail(dest, h2, out _thumb2) != 0) _thumb2 = IntPtr.Zero;
            _src2 = h2;
        }

        var wantMix = _showMix || _amplified == 3;
        if (!wantMix)
        {
            Unreg(ref _thumbMix1); Unreg(ref _thumbMix2);
            _srcMix1 = _srcMix2 = IntPtr.Zero;
        }
        else
        {
            if (h1 == IntPtr.Zero) { Unreg(ref _thumbMix1); _srcMix1 = IntPtr.Zero; }
            else if (_thumbMix1 == IntPtr.Zero || _srcMix1 != h1)
            {
                Unreg(ref _thumbMix1);
                if (DwmRegisterThumbnail(dest, h1, out _thumbMix1) != 0) _thumbMix1 = IntPtr.Zero;
                _srcMix1 = h1;
            }
            if (h2 == IntPtr.Zero) { Unreg(ref _thumbMix2); _srcMix2 = IntPtr.Zero; }
            else if (_thumbMix2 == IntPtr.Zero || _srcMix2 != h2)
            {
                Unreg(ref _thumbMix2);
                if (DwmRegisterThumbnail(dest, h2, out _thumbMix2) != 0) _thumbMix2 = IntPtr.Zero;
                _srcMix2 = h2;
            }
        }
    }

    private void ApplyThumbs()
    {
        if (_disposed || !EffVisible)
        {
            HideAllThumbs();
            return;
        }
        RebuildIfNeeded();

        if (_embed1 && _cell1.IsVisible && _thumb1 != IntPtr.Zero)
            UpdateThumb(_thumb1, _stage1, 255, _src1);
        else
            HideThumb(_thumb1);

        if (_embed2 && _cell2.IsVisible && _thumb2 != IntPtr.Zero)
            UpdateThumb(_thumb2, _stage2, 255, _src2);
        else
            HideThumb(_thumb2);

        var wantMix = (_showMix || _amplified == 3) && _cellMix.IsVisible;
        if (wantMix)
        {
            var cc = SafeCc();
            byte op1 = (byte)Math.Clamp(255 - (cc * 255 / 127), 0, 255);
            byte op2 = (byte)Math.Clamp(cc * 255 / 127, 0, 255);
            if (_thumbMix1 != IntPtr.Zero && _thumbMix2 == IntPtr.Zero) { op1 = 255; op2 = 0; }
            if (_thumbMix2 != IntPtr.Zero && _thumbMix1 == IntPtr.Zero) { op1 = 0; op2 = 255; }
            UpdateThumb(_thumbMix1, _stageMix, op1, _srcMix1);
            UpdateThumb(_thumbMix2, _stageMix, op2, _srcMix2);
        }
        else
        {
            HideThumb(_thumbMix1);
            HideThumb(_thumbMix2);
        }
    }

    private int SafeCc()
    {
        try { return Math.Clamp(_getCrossfadeCc(), 0, 127); }
        catch { return 0; }
    }

    private void HideAllThumbs()
    {
        HideThumb(_thumb1);
        HideThumb(_thumb2);
        HideThumb(_thumbMix1);
        HideThumb(_thumbMix2);
    }

    private static void HideThumb(IntPtr thumb)
    {
        if (thumb == IntPtr.Zero) return;
        var props = new DwmThumbProps
        {
            dwFlags = DwmTnpVisible | DwmTnpOpacity,
            opacity = 0,
            fVisible = false,
            fSourceClientAreaOnly = true
        };
        try { DwmUpdateThumbnailProperties(thumb, ref props); } catch { }
    }

    private void UpdateThumb(IntPtr thumb, FrameworkElement stage, byte opacity, IntPtr srcHwnd)
    {
        if (thumb == IntPtr.Zero || stage is null) return;
        if (!EffVisible || !stage.IsVisible || opacity == 0)
        {
            HideThumb(thumb);
            return;
        }
        try
        {
            var host = HostWindow;
            var tf = stage.TransformToAncestor(host);
            var tl = tf.Transform(new Point(0, 0));
            var br = tf.Transform(new Point(stage.ActualWidth, stage.ActualHeight));
            var dpi = VisualTreeHelper.GetDpi(host);
            var l = (int)Math.Round(tl.X * dpi.DpiScaleX);
            var t = (int)Math.Round(tl.Y * dpi.DpiScaleY);
            var r = (int)Math.Round(br.X * dpi.DpiScaleX);
            var b = (int)Math.Round(br.Y * dpi.DpiScaleY);
            if (r - l < 4 || b - t < 4) { HideThumb(thumb); return; }

            // t112: tamaño real de la deck (puede no ser 1920×1080)
            int sw = 0, sh = 0;
            if (srcHwnd != IntPtr.Zero && GetClientRect(srcHwnd, out var sr))
            {
                sw = sr.Right - sr.Left;
                sh = sr.Bottom - sr.Top;
            }
            var dest = new Rect { Left = l, Top = t, Right = r, Bottom = b };
            var source = new Rect { Left = 0, Top = 0, Right = sw, Bottom = sh };
            var haveSrc = sw > 8 && sh > 8;
            if (_viewMode == 0)
            {
                // cuadro 4:3 centrado, relleno con el centro de la imagen
                dest = Fit(dest, 4.0 / 3.0);
                if (haveSrc) source = Crop(source, 4.0 / 3.0);
            }
            else if (_viewMode == 1 && haveSrc)
            {
                // imagen entera con su proporción, bandas negras donde sobre
                dest = Fit(dest, (double)sw / sh);
            }
            if (dest.Right - dest.Left < 4 || dest.Bottom - dest.Top < 4) { HideThumb(thumb); return; }

            var props = new DwmThumbProps
            {
                dwFlags = DwmTnpRectDestination | DwmTnpOpacity | DwmTnpVisible | DwmTnpSourceClientAreaOnly
                          | (haveSrc ? DwmTnpRectSource : 0),
                rcDestination = dest,
                rcSource = source,
                opacity = opacity,
                fVisible = true,
                fSourceClientAreaOnly = true
            };
            DwmUpdateThumbnailProperties(thumb, ref props);
        }
        catch { }
    }

    /// <summary>t112: el mayor rectángulo con proporción <paramref name="aspect"/> centrado dentro de r.</summary>
    private static Rect Fit(Rect r, double aspect)
    {
        double w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0 || aspect <= 0) return r;
        double fw = w, fh = w / aspect;
        if (fh > h) { fh = h; fw = h * aspect; }
        var x = r.Left + (int)Math.Round((w - fw) / 2);
        var y = r.Top + (int)Math.Round((h - fh) / 2);
        return new Rect { Left = x, Top = y, Right = x + (int)Math.Round(fw), Bottom = y + (int)Math.Round(fh) };
    }

    /// <summary>t112: recorte central de la imagen de la deck con proporción <paramref name="aspect"/>.</summary>
    private static Rect Crop(Rect r, double aspect) => Fit(r, aspect);

    private static void Unreg(ref IntPtr thumb)
    {
        if (thumb == IntPtr.Zero) return;
        try { DwmUnregisterThumbnail(thumb); } catch { }
        thumb = IntPtr.Zero;
    }

    private void UnregisterAll()
    {
        Unreg(ref _thumb1);
        Unreg(ref _thumb2);
        Unreg(ref _thumbMix1);
        Unreg(ref _thumbMix2);
        _src1 = _src2 = _srcMix1 = _srcMix2 = IntPtr.Zero;
    }
}
