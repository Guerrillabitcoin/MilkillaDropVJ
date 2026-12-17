using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ;

/// <summary>
/// t112: ventana suelta para una zona del panel (Pantallas, Navegación, Hoja, Barras).
/// Se puede llevar a otra pantalla, maximizar allí y reescalar (zoom) para verla de lejos.
/// Cerrarla devuelve la zona al panel principal.
/// </summary>
public sealed class ZoneWindow : Window
{
    public string ZoneKey { get; }

    private readonly Border _area;
    private readonly Border _scaled;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TextBlock _zoomText;
    private readonly Button _btnAuto;
    private readonly Button _btnMax;
    private double _zoom = 1.0;
    private bool _auto = true;

    /// <summary>Tamaño (DIP) que tenía la zona dentro del panel: el «Ajustar» la escala a partir de él.</summary>
    public double BaseWidth { get; set; } = 400;
    public double BaseHeight { get; set; } = 300;

    /// <summary>true cuando la cierra el panel (volver al panel o salir): no hay que volver a acoplarla.</summary>
    public bool ManagedClose { get; set; }

    /// <summary>El usuario quiere devolver la zona al panel (botón o cerrar la ventana).</summary>
    public event Action<ZoneWindow>? DockRequested;
    /// <summary>Cambió posición, tamaño, estado o zoom (para guardarlo).</summary>
    public event Action<ZoneWindow>? StateDirty;
    /// <summary>Cambió el zoom (las miniaturas DWM de Pantallas tienen que recolocarse).</summary>
    public event Action<ZoneWindow>? ZoomChanged;
    /// <summary>Teclas (Shift / Ctrl) para la ventana principal.</summary>
    public Action<bool, KeyEventArgs>? KeyForward;

    public ZoneWindow(string key, string title, ResourceDictionary mainResources)
    {
        ZoneKey = key;
        Title = title;
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/milkilla.ico")); } catch { }
        Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x1A));
        Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0));
        FontFamily = new FontFamily("Segoe UI");
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = true;
        MinWidth = 220;
        MinHeight = 160;

        // Mismos estilos que la ventana principal (botones oscuros, faders, lista…)
        try
        {
            foreach (var k in mainResources.Keys)
                if (!Resources.Contains(k)) Resources[k] = mainResources[k];
        }
        catch { }

        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(6) };

        var bar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        var btnDock = MakeButton("↩ Volver al panel", "Devolver esta zona a la ventana principal (también al cerrar esta ventana).");
        btnDock.Click += (_, _) => DockRequested?.Invoke(this);
        _btnMax = MakeButton("Maximizar", "Ocupar toda la pantalla donde está esta ventana (F11).");
        _btnMax.Click += (_, _) => ToggleMax();
        _btnAuto = MakeButton("Ajustar", "Escalar la zona para que llene la ventana (Ctrl+0). Ctrl+rueda para zoom a mano.");
        _btnAuto.Click += (_, _) => SetAuto(true);
        var btnPlus = MakeButton("A+", "Más grande (Ctrl+rueda arriba)");
        btnPlus.Click += (_, _) => SetZoom(_zoom * 1.15);
        var btnMinus = MakeButton("A−", "Más pequeño (Ctrl+rueda abajo)");
        btnMinus.Click += (_, _) => SetZoom(_zoom / 1.15);
        _zoomText = new TextBlock
        {
            Text = "100 %",
            Width = 44,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xBC))
        };
        foreach (var el in new UIElement[] { btnDock, _btnMax, _btnAuto, btnPlus, _zoomText, btnMinus })
        {
            DockPanel.SetDock(el, Dock.Right);
            bar.Children.Add(el);
        }
        bar.Children.Add(new TextBlock
        {
            Text = title.Replace("Milkilla VJ · ", ""),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0x8A, 0xD0)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        _scaled = new Border
        {
            LayoutTransform = _scale,
            Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x25)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(5)
        };
        _area = new Border { ClipToBounds = true, Child = _scaled };
        root.Children.Add(_area);
        Content = root;

        _area.SizeChanged += (_, _) => { if (_auto) ApplyAuto(); };
        PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            SetZoom(e.Delta > 0 ? _zoom * 1.1 : _zoom / 1.1);
            e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F11) { ToggleMax(); e.Handled = true; return; }
            if ((e.Key == Key.D0 || e.Key == Key.NumPad0) && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { SetAuto(true); e.Handled = true; return; }
            try { KeyForward?.Invoke(true, e); } catch { }
        };
        PreviewKeyUp += (_, e) => { try { KeyForward?.Invoke(false, e); } catch { } };
        LocationChanged += (_, _) => StateDirty?.Invoke(this);
        SizeChanged += (_, _) => StateDirty?.Invoke(this);
        StateChanged += (_, _) =>
        {
            _btnMax.Content = WindowState == WindowState.Maximized ? "Restaurar" : "Maximizar";
            StateDirty?.Invoke(this);
        };
        Closing += (_, _) =>
        {
            if (!ManagedClose) DockRequested?.Invoke(this);
        };
    }

    private Button MakeButton(string text, string tip)
    {
        var b = new Button
        {
            Content = text,
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(3, 0, 0, 0),
            FontSize = 11,
            ToolTip = tip,
            Focusable = false
        };
        if (TryFindResource("DarkButton") is Style st) b.Style = st;
        return b;
    }

    public double Zoom => _zoom;
    public bool AutoZoom => _auto;

    public void SetContent(UIElement content) => _scaled.Child = content;

    public UIElement? TakeContent()
    {
        var c = _scaled.Child;
        _scaled.Child = null;
        return c;
    }

    public void SetZoom(double z, bool fromAuto = false)
    {
        z = Math.Clamp(z, 0.4, 5.0);
        if (!fromAuto) _auto = false;
        _zoom = z;
        _scale.ScaleX = z;
        _scale.ScaleY = z;
        _zoomText.Text = Math.Round(z * 100) + " %";
        _btnAuto.FontWeight = _auto ? FontWeights.Bold : FontWeights.Normal;
        ZoomChanged?.Invoke(this);
        StateDirty?.Invoke(this);
    }

    public void SetAuto(bool on)
    {
        _auto = on;
        _btnAuto.FontWeight = _auto ? FontWeights.Bold : FontWeights.Normal;
        if (on) ApplyAuto();
        StateDirty?.Invoke(this);
    }

    /// <summary>Escala para que la zona, con la forma que tenía en el panel, llene la ventana.</summary>
    private void ApplyAuto()
    {
        double w = _area.ActualWidth, h = _area.ActualHeight;
        if (w < 20 || h < 20) return;
        var bw = Math.Max(120, BaseWidth);
        var bh = Math.Max(80, BaseHeight);
        var z = Math.Min(w / bw, h / bh);
        if (Math.Abs(z - _zoom) < 0.01) return;
        SetZoom(z, fromAuto: true);
    }

    private void ToggleMax() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>Coloca la ventana con lo guardado; si quedaba fuera de las pantallas actuales, la pone junto a la principal.</summary>
    public void Place(ZoneWindowState st, Window main)
    {
        double w = st.Width > 150 ? st.Width : Math.Clamp(BaseWidth * 1.2 + 20, 360, 1400);
        double h = st.Height > 120 ? st.Height : Math.Clamp(BaseHeight * 1.2 + 50, 260, 1000);
        double l = st.Left, t = st.Top;
        var vl = SystemParameters.VirtualScreenLeft;
        var vt = SystemParameters.VirtualScreenTop;
        var vw = SystemParameters.VirtualScreenWidth;
        var vh = SystemParameters.VirtualScreenHeight;
        var visible = st.HasBounds
                      && l + w - 100 > vl && l + 100 < vl + vw
                      && t + 40 > vt && t + 40 < vt + vh;
        if (!visible)
        {
            l = main.Left + 60;
            t = main.Top + 60;
        }
        Left = l;
        Top = t;
        Width = w;
        Height = h;
        _auto = st.AutoZoom;
        if (st.Zoom > 0.1) SetZoom(st.Zoom, fromAuto: _auto);
        _btnAuto.FontWeight = _auto ? FontWeights.Bold : FontWeights.Normal;
    }

    public void CaptureInto(ZoneWindowState st)
    {
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!r.IsEmpty && r.Width > 50 && r.Height > 50)
        {
            st.Left = r.Left;
            st.Top = r.Top;
            st.Width = r.Width;
            st.Height = r.Height;
            st.HasBounds = true;
        }
        st.Maximized = WindowState == WindowState.Maximized;
        st.Zoom = _zoom;
        st.AutoZoom = _auto;
        st.BaseWidth = BaseWidth;
        st.BaseHeight = BaseHeight;
    }
}
