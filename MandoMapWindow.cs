using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace MilkillaDropVJ;

/// <summary>Un botón o control del mando en la chuleta: nombre impreso, qué hace ahora y si está activo.</summary>
public sealed record MandoMapItem(string Section, string Name, int Cc, string Function, bool Active = false, bool IsNote = false);

/// <summary>
/// t108: chuleta del mando. Muestra qué hace cada botón con la configuración actual de Milkilla
/// (banco, hoja, modo de fusión, mapa MIDI) y resalta el botón que pulsas.
/// </summary>
public sealed class MandoMapWindow : Window
{
    private readonly Func<IReadOnlyList<MandoMapItem>> _build;
    private readonly WrapPanel _root = new() { Margin = new Thickness(8) };
    private readonly Dictionary<(bool, int), Border> _tiles = new();
    private readonly Dictionary<Border, DateTime> _flash = new();
    private readonly DispatcherTimer _timer;
    private string _lastKey = "";

    private static readonly Brush TileBg = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x26));
    private static readonly Brush TileBorder = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C));
    private static readonly Brush ActiveBorder = new SolidColorBrush(Color.FromRgb(0xD0, 0x80, 0xFF));
    private static readonly Brush ActiveBg = new SolidColorBrush(Color.FromRgb(0x3A, 0x1E, 0x52));
    private static readonly Brush FlashBg = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0));

    public MandoMapWindow(Func<IReadOnlyList<MandoMapItem>> build)
    {
        _build = build;
        Title = "Milkilla VJ · Mapa del mando";
        Width = 1180;
        Height = 760;
        Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x0E, 0x14));
        Content = new ScrollViewer { Content = _root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>Resalta un momento el botón que acaba de mandar MIDI.</summary>
    public void Flash(bool isNote, int number)
    {
        if (!_tiles.TryGetValue((isNote, number), out var b)) return;
        _flash[b] = DateTime.UtcNow;
        b.Background = FlashBg;
        if (b.Child is StackPanel sp) foreach (var t in sp.Children.OfType<TextBlock>()) t.Foreground = Brushes.Black;
    }

    private void Refresh()
    {
        IReadOnlyList<MandoMapItem> items;
        try { items = _build(); } catch { return; }
        var key = string.Join("|", items.Select(i => i.Section + i.Name + i.Function + i.Active));
        if (key != _lastKey)
        {
            _lastKey = key;
            Rebuild(items);
        }
        // apagar los destellos pasados 300 ms
        foreach (var (b, t) in _flash.ToList())
        {
            if ((DateTime.UtcNow - t).TotalMilliseconds < 300) continue;
            _flash.Remove(b);
            var active = b.Tag is true;
            b.Background = active ? ActiveBg : TileBg;
            if (b.Child is StackPanel sp)
            {
                var texts = sp.Children.OfType<TextBlock>().ToList();
                if (texts.Count > 0) texts[0].Foreground = Brushes.White;
                for (var i = 1; i < texts.Count; i++) texts[i].Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xCC));
            }
        }
    }

    private void Rebuild(IReadOnlyList<MandoMapItem> items)
    {
        _root.Children.Clear();
        _tiles.Clear();
        _flash.Clear();
        foreach (var group in items.GroupBy(i => i.Section))
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 14, 14) };
            panel.Children.Add(new TextBlock
            {
                Text = group.Key,
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD0, 0x80)),
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                Margin = new Thickness(0, 0, 0, 4)
            });
            var count = group.Count();
            var grid = new UniformGrid { Columns = count <= 4 ? count : count <= 8 ? 4 : 8 };
            foreach (var it in group)
            {
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Text = it.Name, Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 12 });
                sp.Children.Add(new TextBlock
                {
                    Text = it.Function,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xCC)),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                });
                var b = new Border
                {
                    Child = sp,
                    Tag = it.Active,
                    Background = it.Active ? ActiveBg : TileBg,
                    BorderBrush = it.Active ? ActiveBorder : TileBorder,
                    BorderThickness = new Thickness(it.Active ? 2 : 1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(2),
                    Width = 128,
                    MinHeight = 52
                };
                if (it.Cc >= 0) _tiles[(it.IsNote, it.Cc)] = b;
                grid.Children.Add(b);
            }
            panel.Children.Add(grid);
            _root.Children.Add(panel);
        }
    }
}
