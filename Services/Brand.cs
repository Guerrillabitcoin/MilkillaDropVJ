using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t97: logo Milkilla VJ (gota con ojo + MILKILLA en Monoton + VJ rosa).
/// La fuente Monoton (OFL) se carga de Assets\Monoton-Regular.ttf junto al exe si existe;
/// si no, se usa una fuente del sistema y el logo sigue funcionando.
/// </summary>
public static class Brand
{
    public static readonly Color Pink = Color.FromRgb(0xFF, 0x3D, 0xCB);
    public static readonly Color Cream = Color.FromRgb(0xF5, 0xF1, 0xE8);
    public static readonly Color Ink = Color.FromRgb(0x0B, 0x0B, 0x10);

    public const string MarkUri = "pack://application:,,,/Assets/milkilla-mark.png";
    public const string IconUri = "pack://application:,,,/Assets/milkilla.ico";

    private static FontFamily? _wordmark;

    public static string AssetsDir => Path.Combine(AppContext.BaseDirectory, "Assets");
    public static string IconFilePath => Path.Combine(AssetsDir, "milkilla.ico");
    public static bool HasMonoton => File.Exists(Path.Combine(AssetsDir, "Monoton-Regular.ttf"));

    public static FontFamily WordmarkFont
    {
        get
        {
            if (_wordmark is not null) return _wordmark;
            try
            {
                _wordmark = HasMonoton
                    ? new FontFamily(new Uri(AssetsDir.TrimEnd('\\') + "\\"), "./#Monoton, Segoe UI Light")
                    : new FontFamily("Segoe UI Light");
            }
            catch
            {
                _wordmark = new FontFamily("Segoe UI Light");
            }
            return _wordmark;
        }
    }

    public static ImageSource? Mark()
    {
        try { return new BitmapImage(new Uri(MarkUri)); } catch { return null; }
    }

    public static ImageSource? WindowIcon()
    {
        try { return BitmapFrame.Create(new Uri(IconUri)); } catch { return null; }
    }

    /// <summary>Logo completo (vertical u horizontal). height = alto del icono en DIPs.</summary>
    public static FrameworkElement BuildLogo(bool vertical, double markHeight, double wordSize)
    {
        var panel = new StackPanel
        {
            Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var mark = Mark();
        if (mark is not null)
        {
            panel.Children.Add(new Image
            {
                Source = mark,
                Height = markHeight,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = vertical ? new Thickness(0, 0, 0, wordSize * 0.3) : new Thickness(0, 0, wordSize * 0.35, 0)
            });
        }
        panel.Children.Add(Wordmark(wordSize, HorizontalAlignment.Center));
        var vj = VjTag(wordSize * (vertical ? 0.3 : 0.42), vertical);
        vj.Margin = vertical ? new Thickness(0, wordSize * 0.25, 0, 0) : new Thickness(wordSize * 0.3, 0, 0, 0);
        panel.Children.Add(vj);
        return panel;
    }

    public static TextBlock Wordmark(double size, HorizontalAlignment align)
    {
        return new TextBlock
        {
            Text = "MILKILLA",
            FontFamily = WordmarkFont,
            FontSize = size,
            Foreground = new SolidColorBrush(Cream),
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect { Color = Pink, BlurRadius = Math.Max(8, size * 0.45), ShadowDepth = 0, Opacity = 0.85 }
        };
    }

    /// <summary>vertical = «V J» espaciado en rosa; horizontal = etiqueta rosa.</summary>
    public static FrameworkElement VjTag(double size, bool spaced)
    {
        if (spaced)
        {
            return new TextBlock
            {
                Text = "V   J",
                FontSize = size,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Pink),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        return new Border
        {
            Background = new SolidColorBrush(Pink),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(size * 0.35, size * 0.05, size * 0.35, size * 0.05),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "VJ",
                FontSize = size,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Ink)
            }
        };
    }
}
