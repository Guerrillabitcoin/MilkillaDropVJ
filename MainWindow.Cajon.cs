using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t127: cajón de packs. Debajo de las 8 hojas salen todas las guardadas (una por pack y las tuyas). Se arrastran:
///   · del cajón a una pestaña (o a la matriz) = entra ahí; la que estaba pasa al cajón.
///   · una pestaña sobre otra = se intercambian (Scene del mando incluida).
///   · una pestaña al cajón = se guarda y la hoja queda vacía.
/// </summary>
public partial class MainWindow
{
    private const string DragFormatSheet = "MilkillaSheetId";
    private Point? _sheetDragStart;
    private string? _sheetDragId;

    /// <summary>Al arrancar: crea las hojas de los packs que falten.</summary>
    private void InitPackSheets()
    {
        try
        {
            if (PackDrawerPanel is null || PlaylistSheetsStore.LoadFailed) return;
            var first = _playlists.PacksMade.Count == 0;
            ArchiveForeignSheets(); // t130
            var made = PackSheets.MakeMissing(_playlists, _library.All.Select(p => p.RelativeKey));
            if (first)
            {
                // la hoja «Momentos» que ya existía lleva en sus pads los momentos 1–8
                var mo = _playlists.ArchivedSheets.Concat(_playlists.Sheets).FirstOrDefault(s => s.Name == "Momentos");
                if (mo is not null) mo.Pack = PackSheets.MomentosPack;
                // el strip H no hacía nada útil: sale de donde quedó y empieza en un tiempo razonable
                _playlists.TransitionSeconds = 8;
                _stripModes.TransitionSeconds = 8;
                ScheduleStripModesSave();
            }
            if (made > 0 || first)
            {
                ScheduleSavePlaylists();
                MilkillaLog.Write($"hojas: {made} packs nuevos en el cajón");
            }
        }
        catch (Exception ex) { MilkillaLog.Write("cajón de packs: " + ex); }
        RebuildPackDrawer();
        try { RefreshStripModeUi(); } catch { }
    }

    /// <summary>t130: las hojas con presets ajenos salen del panel y quedan en _presets-fuera\hojas-fuera-….json. Si no se puede guardar la copia, no se quita nada.</summary>
    private void ArchiveForeignSheets()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(_playlists);
        var trial = System.Text.Json.JsonSerializer.Deserialize<PlaylistSheetsState>(json)!;
        var gone = PackSheets.TakeForeign(trial);
        if (gone.Count == 0) return;
        var dir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SessionRecorder.Folder) ?? SessionRecorder.Folder, "_presets-fuera");
        JsonPersist.SaveAtomic(System.IO.Path.Combine(dir, $"hojas-fuera-{DateTime.Now:yyyyMMdd-HHmmss}.json"),
            System.Text.Json.JsonSerializer.Serialize(gone, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        PackSheets.TakeForeign(_playlists);
        ScheduleSavePlaylists();
        MilkillaLog.Write($"hojas: {gone.Count} con presets ajenos archivadas fuera; quedan {_playlists.Sheets.Count} puestas y {_playlists.ArchivedSheets.Count} en el cajón");
    }

    private void RebuildPackDrawer()
    {
        if (PackDrawerPanel is null) return;
        PackDrawerPanel.Children.Clear();
        var list = _playlists.ArchivedSheets
            .OrderBy(s => IsMomentosSheet(s) ? 0 : s.Pack is not null ? 1 : 2)
            .ThenBy(s => s.Pack is null ? "" : s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var sh in list)
        {
            var milks = sh.Slots.Count(k => !string.IsNullOrWhiteSpace(k));
            var own = sh.Pack is null ? 0 : sh.Slots.Count(k => !string.IsNullOrWhiteSpace(k) && PackSheets.PackOf(k!).Equals(sh.Pack, StringComparison.OrdinalIgnoreCase));
            var b = new Button
            {
                Content = (IsMomentosSheet(sh) ? "★ " : "") + sh.Name,
                Tag = sh.Id,
                Style = (Style)FindResource("DarkButton"),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 3, 3),
                FontSize = 10,
                Cursor = Cursors.Hand,
                ToolTip = $"«{sh.Name}» · {milks} presets" + (own > 0 ? $" ({own} del pack" + (milks > own ? $" y {milks - own} de packs que le van bien)" : ")") : "") +
                          "\nArrástrala a una de las 8 hojas. Doble clic = ponerla en la hoja activa. Clic derecho = más."
            };
            if (sh.Pack is null) b.Opacity = 0.65;
            b.PreviewMouseLeftButtonDown += SheetDrag_Down;
            b.PreviewMouseMove += SheetDrag_Move;
            b.MouseDoubleClick += (_, e) => { e.Handled = true; DropSheetAt(sh.Id, ActiveSheetIndex()); };
            b.MouseRightButtonUp += (_, e) => { e.Handled = true; DrawerMenu(b, sh); };
            PackDrawerPanel.Children.Add(b);
        }
        if (PackDrawerToggle is not null) PackDrawerToggle.Content = $"Packs ({list.Count})";
    }

    private void DrawerMenu(Button b, PlaylistSheet sh)
    {
        var menu = new ContextMenu { PlacementTarget = b };
        for (var i = 0; i < _playlists.Sheets.Count; i++)
        {
            var at = i;
            var mi = new MenuItem { Header = $"Poner en la hoja {i + 1} («{_playlists.Sheets[i].Name}» pasa al cajón)" };
            mi.Click += (_, _) => DropSheetAt(sh.Id, at);
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var del = new MenuItem { Header = "Borrar del cajón" };
        del.Click += (_, _) =>
        {
            if (MessageBox.Show($"¿Borrar «{sh.Name}» del cajón? Los presets no se borran, solo esta hoja.", "Borrar hoja guardada",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _playlists.ArchivedSheets.Remove(sh);
            SheetsChanged($"«{sh.Name}» borrada del cajón.");
        };
        menu.Items.Add(del);
        menu.IsOpen = true;
    }

    private int ActiveSheetIndex() =>
        Math.Max(0, _playlists.Sheets.FindIndex(s => s.Id.Equals(_playlists.ActiveSheetId ?? "", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Suelta una hoja (del cajón o de las 8) en la posición idx.</summary>
    private void DropSheetAt(string id, int idx)
    {
        if (idx < 0 || idx >= _playlists.Sheets.Count) return;
        var from = _playlists.Sheets.FindIndex(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (from >= 0)
        {
            if (from != idx) SwapSheets(from, idx);
            return;
        }
        var at = _playlists.ArchivedSheets.FindIndex(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return;
        var sheet = _playlists.ArchivedSheets[at];
        var old = _playlists.Sheets[idx];
        _playlists.ArchivedSheets.RemoveAt(at);
        if (!old.IsEmpty) _playlists.ArchivedSheets.Insert(at, old); // no se pierde nada
        ReplaceSheetAt(idx, sheet);
        SheetsChanged($"Hoja {idx + 1} ← «{sheet.Name}»" + (old.IsEmpty ? "." : $". «{old.Name}» está en el cajón."));
    }

    // ------------------------------------------------------------------ arrastrar

    private void WireSheetTab(Button b)
    {
        b.AllowDrop = true;
        b.PreviewMouseLeftButtonDown += SheetDrag_Down;
        b.PreviewMouseMove += SheetDrag_Move;
        b.DragOver += SheetDrag_Over;
        b.Drop += (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData(DragFormatSheet) is not string id || b.Tag is not string target) return;
            DropSheetAt(id, _playlists.Sheets.FindIndex(s => s.Id.Equals(target, StringComparison.OrdinalIgnoreCase)));
        };
    }

    private void SheetDrag_Down(object sender, MouseButtonEventArgs e)
    {
        _sheetDragStart = e.GetPosition(null);
        _sheetDragId = (sender as Button)?.Tag as string;
    }

    private void SheetDrag_Move(object sender, MouseEventArgs e)
    {
        if (_sheetDragStart is not Point start || e.LeftButton != MouseButtonState.Pressed || _sheetDragId is not { } id) return;
        if (!MovedEnough(start, e.GetPosition(null))) return;
        _sheetDragStart = null;
        _sheetDragId = null;
        var data = new DataObject();
        data.SetData(DragFormatSheet, id);
        DragDrop.DoDragDrop((Button)sender, data, DragDropEffects.Move);
    }

    private void SheetDrag_Over(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragFormatSheet) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PackDrawer_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DragFormatSheet) is not string id) return;
        var idx = _playlists.Sheets.FindIndex(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return; // ya estaba en el cajón
        var sh = _playlists.Sheets[idx];
        if (sh.IsEmpty) return;
        _playlists.ArchivedSheets.Add(sh);
        ReplaceSheetAt(idx, new PlaylistSheet { Name = "Hoja " + (idx + 1) });
        SheetsChanged($"«{sh.Name}» guardada en el cajón; la hoja {idx + 1} queda vacía.");
    }

    private void PackDrawerToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (PackDrawerScroll is not null)
            PackDrawerScroll.Visibility = PackDrawerToggle?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
}
