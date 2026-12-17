using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t114: gestión de las 8 hojas (Scene 1–8). Clic derecho en una pestaña: renombrar, vaciar, borrar, mover,
/// guardar en el archivo y cargar desde el archivo. Siempre hay 8 hojas; las que sobran viven en el archivo.
/// </summary>
public partial class MainWindow
{
    private void SheetTab_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        e.Handled = true;
        var idx = _playlists.Sheets.FindIndex(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        var sh = _playlists.Sheets[idx];
        var n = idx + 1;

        var menu = new ContextMenu();
        MenuItem Item(string header, Action act, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) =>
            {
                try { act(); }
                catch (Exception ex) { StatusText.Text = "Hojas: " + ex.Message; }
            };
            return mi;
        }

        menu.Items.Add(Item($"Activar hoja {n}", () => SelectSheetById(sh.Id, "")));
        menu.Items.Add(Item("Renombrar…", () =>
        {
            var name = SheetNameDialog.Ask(this, "Renombrar hoja", sh.Name, $"Nuevo nombre para la hoja {n}:");
            if (string.IsNullOrWhiteSpace(name)) return;
            sh.Name = name.Trim();
            SheetsChanged($"Hoja {n} renombrada: {sh.Name}");
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("◀ Mover a la izquierda", () => SwapSheets(idx, idx - 1), idx > 0));
        menu.Items.Add(Item("Mover a la derecha ▶", () => SwapSheets(idx, idx + 1), idx < _playlists.Sheets.Count - 1));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Guardar una copia en el archivo", () =>
        {
            _playlists.ArchivedSheets.Add(CloneSheet(sh, sh.Name));
            SheetsChanged($"Copia de «{sh.Name}» guardada en el archivo ({_playlists.ArchivedSheets.Count} hojas guardadas).");
        }, !sh.IsEmpty));
        menu.Items.Add(Item("Sacar al archivo (deja la hoja vacía)", () =>
        {
            _playlists.ArchivedSheets.Add(sh);
            ReplaceSheetAt(idx, new PlaylistSheet { Name = "Hoja " + n });
            SheetsChanged($"«{sh.Name}» guardada en el archivo; la hoja {n} queda vacía.");
        }, !sh.IsEmpty));

        // Cargar desde el archivo
        var load = new MenuItem { Header = "Cargar aquí una hoja del archivo", IsEnabled = _playlists.ArchivedSheets.Count > 0 };
        foreach (var arch in _playlists.ArchivedSheets.ToList())
        {
            var milks = arch.Slots.Count(k => !string.IsNullOrWhiteSpace(k));
            var bars = arch.BarPresets?.Count(x => x is not null) ?? 0;
            load.Items.Add(Item($"{arch.Name}  ({milks} .milk, {bars} barras)", () =>
            {
                _playlists.ArchivedSheets.Remove(arch);
                if (!sh.IsEmpty) _playlists.ArchivedSheets.Add(sh); // la que estaba no se pierde
                ReplaceSheetAt(idx, arch);
                _playlists.ActiveSheetId = arch.Id;
                SheetsChanged($"Hoja {n} ← «{arch.Name}» del archivo" + (sh.IsEmpty ? "." : $" («{sh.Name}» pasó al archivo)."));
            }));
        }
        menu.Items.Add(load);

        var del = new MenuItem { Header = "Borrar del archivo", IsEnabled = _playlists.ArchivedSheets.Count > 0 };
        foreach (var arch in _playlists.ArchivedSheets.ToList())
        {
            del.Items.Add(Item(arch.Name, () =>
            {
                if (MessageBox.Show($"¿Borrar «{arch.Name}» del archivo? No se puede deshacer.", "Borrar hoja guardada",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                _playlists.ArchivedSheets.Remove(arch);
                SheetsChanged($"«{arch.Name}» borrada del archivo.");
            }));
        }
        menu.Items.Add(del);

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Vaciar las .milk", () =>
        {
            if (MessageBox.Show($"¿Vaciar las .milk de la hoja {n} «{sh.Name}»? Los presets de barras se quedan.", "Vaciar hoja",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            for (var i = 0; i < sh.Slots.Count; i++) { sh.Slots[i] = null; sh.Colors[i] = null; }
            SheetsChanged($"Hoja {n}: .milk vaciadas.");
        }, sh.Slots.Any(k => !string.IsNullOrWhiteSpace(k))));
        menu.Items.Add(Item("Borrar la hoja", () =>
        {
            if (MessageBox.Show($"¿Borrar la hoja {n} «{sh.Name}» (sus .milk y sus presets de barras)? No se puede deshacer.\n" +
                                "Si la quieres guardar, usa antes «Sacar al archivo».", "Borrar hoja",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            ReplaceSheetAt(idx, new PlaylistSheet { Name = "Hoja " + n });
            SheetsChanged($"Hoja {n} borrada (queda vacía).");
        }, !sh.IsEmpty));

        menu.PlacementTarget = b;
        menu.IsOpen = true;
    }

    /// <summary>Pone otra hoja en la posición idx; si la que estaba era la activa, la activa pasa a ser la nueva.</summary>
    private void ReplaceSheetAt(int idx, PlaylistSheet sheet)
    {
        var wasActive = _playlists.Sheets[idx].Id.Equals(_playlists.ActiveSheetId ?? "", StringComparison.OrdinalIgnoreCase);
        _playlists.Sheets[idx] = sheet;
        if (wasActive) _playlists.ActiveSheetId = sheet.Id;
    }

    private void SwapSheets(int a, int b)
    {
        if (a < 0 || b < 0 || a >= _playlists.Sheets.Count || b >= _playlists.Sheets.Count) return;
        (_playlists.Sheets[a], _playlists.Sheets[b]) = (_playlists.Sheets[b], _playlists.Sheets[a]);
        SheetsChanged($"Hojas {a + 1} y {b + 1} intercambiadas (Scene {a + 1} ↔ Scene {b + 1}).");
    }

    private static PlaylistSheet CloneSheet(PlaylistSheet src, string name) => new()
    {
        Name = name,
        Slots = src.Slots.ToList(),
        Colors = src.Colors.ToList(),
        BarPresets = (src.BarPresets ?? new List<BarPreset?>()).ToList(),
        Pairs = (src.Pairs ?? new List<SheetPair?>()).ToList(), // t127
        Pack = src.Pack
    };

    private void SheetsChanged(string status)
    {
        ScheduleSavePlaylists();
        RebuildSheetTabs();
        try { RefreshMandoLeds(); } catch { }
        StatusText.Text = status;
        try { MilkillaLog.Write("hojas: " + status); } catch { }
    }
}
