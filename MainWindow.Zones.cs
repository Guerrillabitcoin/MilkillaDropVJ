using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t112: zonas del panel Principal que se pueden sacar a su propia ventana (otra pantalla, maximizada, con zoom)
/// y volver a meter: Pantallas (D1 · Mezcla · D2), Navegación de presets, Hoja de presets y Barras.
/// Lo que queda en el panel se reparte el sitio libre. La posición, el tamaño y el zoom se recuerdan.
/// </summary>
public partial class MainWindow
{
    private sealed class ZoneInfo
    {
        public string Key = "";
        public string Title = "";
        public string Short = "";
        public Border Host = null!;
        public ZoneWindow? Window;
        public Button? Button;
        public bool Detached => Window is not null;
    }

    private readonly Dictionary<string, ZoneInfo> _zones = new();
    private readonly DispatcherTimer _zoneSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _zonesShuttingDown;

    private const string ZonePantallas = "pantallas";
    private const string ZoneNavegacion = "navegacion";
    private const string ZoneHoja = "hoja";
    private const string ZoneBarras = "barras";

    private void InitZones()
    {
        try
        {
            _settings.Zones ??= new Dictionary<string, ZoneWindowState>();
            AddZone(ZonePantallas, "Pantallas (D1 · Mezcla · D2)", "Pantallas", EmbedStripHost);
            AddZone(ZoneNavegacion, "Navegación de presets", "Navegación", NavZoneHost);
            AddZone(ZoneHoja, "Hoja de presets", "Hoja", SheetZoneHost);
            AddZone(ZoneBarras, "Barras", "Barras", BarsZoneHost);
            _zoneSaveTimer.Tick += (_, _) => { _zoneSaveTimer.Stop(); SaveZoneStates(); };
            if (_embedPanel is not null) _embedPanel.LayoutChanged = ApplyPrincipalLayout;
            if (EmbedRowSplitter is not null)
                EmbedRowSplitter.DragCompleted += (_, _) =>
                {
                    try
                    {
                        var hgt = EmbedPreviewRow.ActualHeight;
                        if (hgt > 60)
                        {
                            _settings.EmbedStripHeight = Math.Round(hgt);
                            AppSettingsStore.Save(_settings);
                        }
                    }
                    catch { }
                };
            ApplyPrincipalLayout();
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreDetachedZones), DispatcherPriority.ApplicationIdle);
        }
        catch (Exception ex)
        {
            try { StatusText.Text = "Zonas sueltas: " + ex.Message; } catch { }
        }
    }

    private void AddZone(string key, string title, string shortName, Border? host)
    {
        if (host is null) return;
        var z = new ZoneInfo { Key = key, Title = title, Short = shortName, Host = host };
        var b = new Button
        {
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(3, 0, 0, 0),
            FontSize = 10,
            Focusable = false
        };
        if (TryFindResource("DarkButton") is Style st) b.Style = st;
        b.Click += (_, _) => ToggleZone(key);
        z.Button = b;
        ZoneButtonsPanel?.Children.Add(b);
        _zones[key] = z;
        UpdateZoneButton(z);
    }

    private void UpdateZoneButton(ZoneInfo z)
    {
        if (z.Button is null) return;
        z.Button.Content = (z.Detached ? "↩ " : "⧉ ") + z.Short;
        z.Button.ToolTip = z.Detached
            ? $"{z.Title}: está en su propia ventana. Pulsa para devolverla al panel."
            : $"{z.Title}: sacarla a su propia ventana (llévala a otra pantalla, maximízala y usa Ajustar o Ctrl+rueda para el tamaño).";
        z.Button.Foreground = z.Detached
            ? new SolidColorBrush(Color.FromRgb(0xF0, 0x8A, 0xD0))
            : new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0));
    }

    private ZoneWindowState ZoneState(string key)
    {
        _settings.Zones ??= new Dictionary<string, ZoneWindowState>();
        if (!_settings.Zones.TryGetValue(key, out var st) || st is null)
        {
            st = new ZoneWindowState();
            _settings.Zones[key] = st;
        }
        return st;
    }

    private void ToggleZone(string key)
    {
        if (!_zones.TryGetValue(key, out var z)) return;
        if (z.Detached) DockZone(key);
        else DetachZone(key, restoring: false);
    }

    private void DetachZone(string key, bool restoring)
    {
        if (!_zones.TryGetValue(key, out var z)) return;
        if (z.Window is not null) { try { z.Window.Activate(); } catch { } return; }
        var content = z.Host.Child;
        if (content is null) return;
        var st = ZoneState(key);
        try
        {
            // tamaño que tenía en el panel: base para el ajuste automático del zoom
            double bw = z.Host.ActualWidth, bh = z.Host.ActualHeight;
            if (restoring || bw < 80 || bh < 60)
            {
                bw = st.BaseWidth > 80 ? st.BaseWidth : (bw >= 80 ? bw : 420);
                bh = st.BaseHeight > 60 ? st.BaseHeight : (bh >= 60 ? bh : 320);
            }

            z.Host.Child = null;
            var w = new ZoneWindow(key, "Milkilla VJ · " + z.Title, Resources)
            {
                BaseWidth = bw,
                BaseHeight = bh
            };
            w.SetContent(content);
            w.DockRequested += win => DockZone(win.ZoneKey);
            w.StateDirty += _ => { _zoneSaveTimer.Stop(); _zoneSaveTimer.Start(); };
            w.ZoomChanged += win => { if (win.ZoneKey == ZonePantallas) _embedPanel?.Relayout(); };
            w.KeyForward = (down, e) =>
            {
                try
                {
                    if (down) Window_PreviewKeyDown(this, e);
                    else Window_PreviewKeyUp(this, e);
                }
                catch { }
            };
            w.LocationChanged += (_, _) => { if (key == ZonePantallas) _embedPanel?.Relayout(); };
            w.Place(st, this);
            z.Window = w;
            w.Show();
            if (st.Maximized) w.WindowState = WindowState.Maximized;
            st.Detached = true;
            UpdateZoneButton(z);
            ApplyPrincipalLayout();
            if (key == ZonePantallas) _embedPanel?.Relayout();
            SaveZoneStates();
            if (!restoring)
                StatusText.Text = $"{z.Title} en su propia ventana. Llévala a otra pantalla; ↩ o cerrarla la devuelve al panel.";
        }
        catch (Exception ex)
        {
            // si algo falla, la zona vuelve a su sitio
            try
            {
                if (z.Window is not null) { var c = z.Window.TakeContent(); z.Window.ManagedClose = true; z.Window.Close(); z.Window = null; if (c is not null) z.Host.Child = c; }
                else if (z.Host.Child is null) z.Host.Child = content;
            }
            catch { }
            UpdateZoneButton(z);
            ApplyPrincipalLayout();
            try { StatusText.Text = $"No se pudo sacar {z.Short}: {ex.Message}"; } catch { }
            try { MilkillaLog.Write("t112 DetachZone " + key + ": " + ex); } catch { }
        }
    }

    private void DockZone(string key)
    {
        if (!_zones.TryGetValue(key, out var z) || z.Window is null) return;
        if (_zonesShuttingDown) return;
        var w = z.Window;
        var st = ZoneState(key);
        try { w.CaptureInto(st); } catch { }
        st.Detached = false;
        z.Window = null;
        var content = w.TakeContent();
        if (!w.ManagedClose)
        {
            w.ManagedClose = true;
            // si viene del cierre de la propia ventana, Close() aquí no hace nada malo
            try { Dispatcher.BeginInvoke(new Action(() => { try { w.Close(); } catch { } })); } catch { }
        }
        if (content is not null) z.Host.Child = content;
        UpdateZoneButton(z);
        ApplyPrincipalLayout();
        if (key == ZonePantallas) _embedPanel?.Relayout();
        SaveZoneStates();
        try { StatusText.Text = $"{z.Title} de vuelta en el panel."; } catch { }
    }

    private void RestoreDetachedZones()
    {
        try
        {
            if (_settings.Zones is null) return;
            foreach (var key in new[] { ZonePantallas, ZoneNavegacion, ZoneHoja, ZoneBarras })
                if (_settings.Zones.TryGetValue(key, out var st) && st is not null && st.Detached)
                    DetachZone(key, restoring: true);
        }
        catch { }
    }

    private void SaveZoneStates()
    {
        try
        {
            foreach (var z in _zones.Values)
            {
                var st = ZoneState(z.Key);
                if (z.Window is not null)
                {
                    z.Window.CaptureInto(st);
                    st.Detached = true;
                }
            }
            AppSettingsStore.Save(_settings);
        }
        catch { }
    }

    /// <summary>Al cerrar el panel: guardar qué zonas estaban fuera (se vuelven a abrir así) y cerrar sus ventanas.</summary>
    private void CloseZonesForShutdown()
    {
        _zoneSaveTimer.Stop();
        SaveZoneStates();
        _zonesShuttingDown = true;
        foreach (var z in _zones.Values)
        {
            var w = z.Window;
            if (w is null) continue;
            try
            {
                var c = w.TakeContent();
                w.ManagedClose = true;
                w.Close();
                if (c is not null) z.Host.Child = c;
            }
            catch { }
            z.Window = null;
        }
    }

    /// <summary>
    /// Reparte el panel Principal según lo que siga dentro: columnas Navegación | Hoja | Barras y la franja de Pantallas arriba.
    /// </summary>
    private void ApplyPrincipalLayout()
    {
        try
        {
            if (_zones.Count == 0) return;
            bool D(string k) => _zones.TryGetValue(k, out var z) && !z.Detached;
            var emb = D(ZonePantallas);
            var nav = D(ZoneNavegacion);
            var sheet = D(ZoneHoja);
            var bars = D(ZoneBarras);
            var anyCol = nav || sheet || bars;

            // ---- columnas ----
            NavZoneHost.Visibility = nav ? Visibility.Visible : Visibility.Collapsed;
            SheetZoneHost.Visibility = sheet ? Visibility.Visible : Visibility.Collapsed;
            BarsZoneHost.Visibility = bars ? Visibility.Visible : Visibility.Collapsed;

            NavColumn.MinWidth = 0;
            NavColumn.Width = !nav ? new GridLength(0) : sheet ? new GridLength(250) : new GridLength(1, GridUnitType.Star);
            NavColumn.MinWidth = nav ? 210 : 0;

            SheetColumn.MinWidth = 0;
            SheetColumn.Width = sheet ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            SheetColumn.MinWidth = sheet ? 300 : 0;

            BarsColumn.MinWidth = 0;
            if (!bars)
            {
                BarsColumn.MaxWidth = double.PositiveInfinity;
                BarsColumn.Width = new GridLength(0);
            }
            else if (sheet)
            {
                BarsColumn.MaxWidth = 400;
                BarsColumn.Width = new GridLength(372);
                BarsColumn.MinWidth = 330;
            }
            else
            {
                // sin la hoja, las barras se quedan con el sitio (letras más grandes)
                BarsColumn.MaxWidth = double.PositiveInfinity;
                BarsColumn.Width = new GridLength(nav ? 1.4 : 1, GridUnitType.Star);
                BarsColumn.MinWidth = 330;
            }

            var sp1 = nav && sheet;
            NavSplitterColumn.Width = new GridLength(sp1 ? 4 : 0);
            NavSplitter.Visibility = sp1 ? Visibility.Visible : Visibility.Collapsed;
            var sp2 = sheet && bars;
            BarsSplitterColumn.Width = new GridLength(sp2 ? 4 : 0);
            BarsSplitter.Visibility = sp2 ? Visibility.Visible : Visibility.Collapsed;

            // ---- filas: Pantallas arriba / columnas abajo ----
            var amp = _embedPanel?.IsAmplified == true && emb;
            if (!emb)
            {
                EmbedStripHost.Visibility = Visibility.Collapsed;
                EmbedPreviewRow.Height = new GridLength(0);
                EmbedSplitterRow.Height = new GridLength(0);
                EmbedRowSplitter.Visibility = Visibility.Collapsed;
                PrincipalContentRow.Height = new GridLength(1, GridUnitType.Star);
            }
            else if (amp || !anyCol)
            {
                EmbedStripHost.Visibility = Visibility.Visible;
                EmbedPreviewRow.Height = new GridLength(1, GridUnitType.Star);
                EmbedSplitterRow.Height = new GridLength(0);
                EmbedRowSplitter.Visibility = Visibility.Collapsed;
                PrincipalContentRow.Height = new GridLength(0);
            }
            else
            {
                EmbedStripHost.Visibility = Visibility.Visible;
                var hgt = _settings.EmbedStripHeight > 0 ? _settings.EmbedStripHeight : 240;
                EmbedPreviewRow.Height = new GridLength(Math.Clamp(hgt, 110, 900));
                EmbedSplitterRow.Height = new GridLength(5);
                EmbedRowSplitter.Visibility = Visibility.Visible;
                PrincipalContentRow.Height = new GridLength(1, GridUnitType.Star);
            }
            _embedPanel?.Relayout();
        }
        catch (Exception ex)
        {
            try { MilkillaLog.Write("t112 ApplyPrincipalLayout: " + ex.Message); } catch { }
        }
    }
}
