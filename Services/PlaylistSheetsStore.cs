using System.IO;
using System.Text.Json;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Hojas de matriz (.milk en A–D y presets de barras en E–H, t114; siempre 8 hojas) + cola de rotación + tiempo de cambio.
/// Persistencia: %APPDATA%\MilkillaDropVJ\playlist-sheets.json (no toca midi-map.json).
/// </summary>
public static class PlaylistSheetsStore
{
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ");

    public static string FilePath => Path.Combine(Folder, "playlist-sheets.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>true si la última carga falló. Save() no escribe mientras sea true.</summary>
    public static bool LoadFailed { get; private set; }
    public static string? LoadError { get; private set; }

    public static PlaylistSheetsState LoadOrDefault()
    {
        LoadFailed = false;
        LoadError = null;
        var s = JsonPersist.TryLoad<PlaylistSheetsState>(FilePath, JsonOpts, out var failed, out var err);
        if (failed)
        {
            LoadFailed = true;
            LoadError = err;
            return FreshDefault();
        }
        if (s is not null)
        {
            Normalize(s);
            return s;
        }

        return FreshDefault();
    }

    private static PlaylistSheetsState FreshDefault()
    {
        var fresh = new PlaylistSheetsState
        {
            ChangeIntervalSeconds = 0,
            TransitionSeconds = 2.5,
            Sheets =
            {
                new PlaylistSheet { Name = "Hoja 1" }
            }
        };
        fresh.ActiveSheetId = fresh.Sheets[0].Id;
        return fresh;
    }

    /// <summary>false si LoadFailed o error de escritura. No pisa el fichero si la carga falló.</summary>
    public static bool Save(PlaylistSheetsState state)
    {
        if (LoadFailed) return false;
        try
        {
            Normalize(state);
            state.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            JsonPersist.SaveAtomic(FilePath, JsonSerializer.Serialize(state, JsonOpts));
            return true;
        }
        catch { return false; }
    }

    public static void Normalize(PlaylistSheetsState s)
    {
        s.ChangeIntervalSeconds = Math.Clamp(s.ChangeIntervalSeconds, 0, 300);
        s.TransitionSeconds = Math.Clamp(s.TransitionSeconds, 1, 60);
        s.RotationQueue ??= new List<string>();
        s.Sheets ??= new List<PlaylistSheet>();
        if (s.Sheets.Count == 0)
            s.Sheets.Add(new PlaylistSheet { Name = "Hoja 1" });
        foreach (var sh in s.Sheets)
        {
            sh.Slots ??= new List<string?>();
            while (sh.Slots.Count < 64) sh.Slots.Add(null);
            if (sh.Slots.Count > 64) sh.Slots = sh.Slots.Take(64).ToList();
            sh.Colors ??= new List<string?>();
            while (sh.Colors.Count < 64) sh.Colors.Add(null);
            if (sh.Colors.Count > 64) sh.Colors = sh.Colors.Take(64).ToList();
            if (string.IsNullOrWhiteSpace(sh.Id)) sh.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(sh.Name)) sh.Name = "Hoja";
            sh.BarPresets ??= new List<BarPreset?>();
            while (sh.BarPresets.Count < PlaylistSheet.BarPresetCount) sh.BarPresets.Add(null);
            if (sh.BarPresets.Count > PlaylistSheet.BarPresetCount) sh.BarPresets = sh.BarPresets.Take(PlaylistSheet.BarPresetCount).ToList();
        }
        // t114: .milk en las columnas A–D; presets de barras en E–H. Lo que hubiera en E–H se recoloca en A–D
        // (o en una hoja nueva si no cabe). Y el «Cambio» antiguo (rotación de la cola) pasa a ser el auto del deck 1.
        if (s.Version < 3)
        {
            MigrateToLeftHalf(s);
            foreach (var sh in s.Sheets)
                for (var i = 0; i < sh.BarPresets.Count; i++) sh.BarPresets[i] = null; // ningún preset de barras guardado aún con el reparto viejo
            if (s.ChangeIntervalSeconds > 0 && s.AutoBars1 <= 0 && s.AutoSeconds1 <= 0)
                s.AutoSeconds1 = s.ChangeIntervalSeconds;
            s.ChangeIntervalSeconds = 0;
            s.Version = 3;
        }
        // t114: siempre 8 hojas (Scene 1–8). Las que sobren van al archivo; si faltan, hojas vacías.
        s.ArchivedSheets ??= new List<PlaylistSheet>();
        while (s.Sheets.Count > PlaylistSheetsState.SheetSlots)
        {
            var extra = s.Sheets[PlaylistSheetsState.SheetSlots];
            s.Sheets.RemoveAt(PlaylistSheetsState.SheetSlots);
            if (!extra.IsEmpty) s.ArchivedSheets.Add(extra);
        }
        while (s.Sheets.Count < PlaylistSheetsState.SheetSlots)
            s.Sheets.Add(new PlaylistSheet { Name = "Hoja " + (s.Sheets.Count + 1) });
        foreach (var sh in s.Sheets) FixPairs(sh); // t127
        foreach (var sh in s.ArchivedSheets)
        {
            sh.Slots ??= new List<string?>();
            while (sh.Slots.Count < 64) sh.Slots.Add(null);
            sh.Colors ??= new List<string?>();
            while (sh.Colors.Count < 64) sh.Colors.Add(null);
            sh.BarPresets ??= new List<BarPreset?>();
            while (sh.BarPresets.Count < PlaylistSheet.BarPresetCount) sh.BarPresets.Add(null);
            FixPairs(sh);
        }
        s.PacksMade ??= new List<string>();
        s.AutoBars1 = Math.Clamp(s.AutoBars1, 0, 256);
        s.AutoBars2 = Math.Clamp(s.AutoBars2, 0, 256);
        s.AutoSeconds1 = Math.Clamp(s.AutoSeconds1, 0, 3600);
        s.AutoSeconds2 = Math.Clamp(s.AutoSeconds2, 0, 3600);
        if (string.IsNullOrWhiteSpace(s.ActiveSheetId) ||
            s.Sheets.All(x => !x.Id.Equals(s.ActiveSheetId, StringComparison.OrdinalIgnoreCase)))
            s.ActiveSheetId = s.Sheets[0].Id;
        if (s.RotationIndex >= s.RotationQueue.Count) s.RotationIndex = s.RotationQueue.Count - 1;
        if (s.RotationQueue.Count == 0) s.RotationIndex = -1;
    }

    private static void FixPairs(PlaylistSheet sh)
    {
        sh.Pairs ??= new List<SheetPair?>();
        while (sh.Pairs.Count < PlaylistSheet.PairCount) sh.Pairs.Add(null);
        if (sh.Pairs.Count > PlaylistSheet.PairCount) sh.Pairs = sh.Pairs.Take(PlaylistSheet.PairCount).ToList();
    }

    /// <summary>
    /// t114: las .milk de las columnas E–H pasan a A–D: primero a la misma fila, luego a la fila ±4, luego al primer
    /// hueco libre de A–D. Lo que no quepa va a una hoja nueva «nombre · 2» justo detrás, en las mismas posiciones.
    /// </summary>
    private static void MigrateToLeftHalf(PlaylistSheetsState s)
    {
        for (var i = 0; i < s.Sheets.Count; i++)
        {
            var sh = s.Sheets[i];
            PlaylistSheet? overflow = null;
            for (var col = PlaylistSheet.MilkCols; col < 8; col++)
            for (var row = 0; row < 8; row++)
            {
                var from = PlaylistSheet.IndexOf(col, row);
                var key = sh.Slots[from];
                var color = sh.Colors[from];
                sh.Slots[from] = null;
                sh.Colors[from] = null;
                if (string.IsNullOrWhiteSpace(key)) continue;
                var lc = col - PlaylistSheet.MilkCols;
                var target = -1;
                foreach (var r in new[] { row, (row + 4) % 8 })
                {
                    var t = PlaylistSheet.IndexOf(lc, r);
                    if (string.IsNullOrWhiteSpace(sh.Slots[t])) { target = t; break; }
                }
                if (target < 0) target = FindFirstFreeSlot(sh);
                if (target < 0)
                {
                    overflow ??= new PlaylistSheet { Name = sh.Name + " · 2" };
                    target = PlaylistSheet.IndexOf(lc, row);
                    overflow.Slots[target] = key;
                    overflow.Colors[target] = color;
                    continue;
                }
                sh.Slots[target] = key;
                sh.Colors[target] = color;
            }
            if (overflow is not null)
            {
                s.Sheets.Insert(i + 1, overflow);
                i++;
            }
        }
    }

    /// <summary>t114: pone una hoja nueva en el primer hueco vacío de las 8; si no hay, en el de la hoja activa
    /// (la que estaba pasa al archivo). Devuelve la posición (0–7).</summary>
    public static int PlaceSheet(PlaylistSheetsState s, PlaylistSheet sheet)
    {
        var idx = s.Sheets.FindIndex(x => x.IsEmpty);
        if (idx < 0)
        {
            idx = Math.Max(0, s.Sheets.FindIndex(x => x.Id.Equals(s.ActiveSheetId ?? "", StringComparison.OrdinalIgnoreCase)));
            s.ArchivedSheets.Add(s.Sheets[idx]);
        }
        s.Sheets[idx] = sheet;
        s.ActiveSheetId = sheet.Id;
        return idx;
    }

    public static PlaylistSheet? FindSheet(PlaylistSheetsState s, string? id) =>
        s.Sheets.FirstOrDefault(x => x.Id.Equals(id ?? "", StringComparison.OrdinalIgnoreCase));

    public static PlaylistSheet? ActiveSheet(PlaylistSheetsState s) => FindSheet(s, s.ActiveSheetId);

    /// <summary>Primer hueco libre en orden column-major (col 0 arriba→abajo, luego col 1…).</summary>
    public static int FindFirstFreeSlot(PlaylistSheet sheet)
    {
        // t114: solo las columnas A–D son de .milk
        for (var col = 0; col < PlaylistSheet.MilkCols; col++)
        for (var row = 0; row < 8; row++)
        {
            var i = PlaylistSheet.IndexOf(col, row);
            if (string.IsNullOrWhiteSpace(sheet.Slots[i])) return i;
        }
        return -1;
    }

    /// <summary>Añade RelativeKey al primer hueco libre. Devuelve el índice o -1 si llena.</summary>
    public static int AddToFirstFree(PlaylistSheet sheet, string relativeKey)
    {
        var i = FindFirstFreeSlot(sheet);
        if (i < 0) return -1;
        sheet.Slots[i] = relativeKey;
        return i;
    }

    /// <summary>Toggle en la cola ordinal: si ya está, lo quita y renumera; si no, lo añade al final.</summary>
    public static void ToggleQueue(PlaylistSheetsState s, string relativeKey)
    {
        var idx = s.RotationQueue.FindIndex(k => k.Equals(relativeKey, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            s.RotationQueue.RemoveAt(idx);
            if (s.RotationIndex >= s.RotationQueue.Count) s.RotationIndex = s.RotationQueue.Count - 1;
            if (s.RotationIndex > idx) s.RotationIndex--;
            else if (s.RotationIndex == idx)
                s.RotationIndex = s.RotationQueue.Count == 0 ? -1 : Math.Min(idx, s.RotationQueue.Count - 1);
        }
        else
        {
            s.RotationQueue.Add(relativeKey);
        }
    }

    public static int? QueueOrdinal(PlaylistSheetsState s, string relativeKey)
    {
        var idx = s.RotationQueue.FindIndex(k => k.Equals(relativeKey, StringComparison.OrdinalIgnoreCase));
        return idx < 0 ? null : idx + 1;
    }

    /// <summary>Avanza la cola y devuelve el RelativeKey siguiente (cíclico), o null si vacía.</summary>
    public static string? AdvanceQueue(PlaylistSheetsState s)
    {
        if (s.RotationQueue.Count == 0) return null;
        s.RotationIndex = (s.RotationIndex + 1) % s.RotationQueue.Count;
        return s.RotationQueue[s.RotationIndex];
    }
}
