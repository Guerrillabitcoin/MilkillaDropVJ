using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MilkillaDropVJ;

/// <summary>Diálogo mínimo para nombrar una hoja (sin dependencia de InputBox).</summary>
internal static class SheetNameDialog
{
    public static string? Ask(Window owner, string title, string defaultName, string prompt)
    {
        var dlg = new Window
        {
            Title = title,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x25)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
            ShowInTaskbar = false,
            Topmost = true
        };

        var root = new StackPanel { Margin = new Thickness(16), Width = 360 };
        root.Children.Add(new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xDC))
        });

        var box = new TextBox
        {
            Text = defaultName ?? "",
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 13,
            Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x36)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C))
        };
        root.Children.Add(box);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var ok = new Button
        {
            Content = "Crear",
            IsDefault = true,
            Padding = new Thickness(14, 4, 14, 4),
            Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x2E, 0x6B, 0x45)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0xC7, 0x6A))
        };
        var cancel = new Button
        {
            Content = "Cancelar",
            IsCancel = true,
            Padding = new Thickness(14, 4, 14, 4),
            Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x36)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C))
        };
        string? result = null;
        ok.Click += (_, _) =>
        {
            result = (box.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(result))
            {
                box.Focus();
                return;
            }
            dlg.DialogResult = true;
            dlg.Close();
        };
        cancel.Click += (_, _) =>
        {
            dlg.DialogResult = false;
            dlg.Close();
        };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        root.Children.Add(row);
        dlg.Content = root;
        dlg.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        dlg.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { dlg.DialogResult = false; dlg.Close(); }
        };

        var okResult = dlg.ShowDialog() == true;
        return okResult ? result : null;
    }
}
