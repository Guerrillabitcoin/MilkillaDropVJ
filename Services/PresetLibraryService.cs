using System.IO;
using System.Text.Json;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

public enum PresetFilter
{
    All,
    Favorites,
    Unmarked,
    Discarded
}

/// <summary>
/// Escanea los presets .milk de la biblioteca y lee/escribe milkilla-filter/preset-marks.json.
/// </summary>
public sealed class PresetLibraryService
{
    public string MilkDropRoot { get; }
    public string PresetsRoot { get; }
    public string MarksPath { get; }
    public string TrashRoot { get; }

    private PresetMarksFile _file = new();
    private List<PresetItem> _all = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public PresetLibraryService(string? milkDropRoot = null)
    {
        MilkDropRoot = milkDropRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "milkilla", "MilkDrop 3.31");
        PresetsRoot = FindPresetsRoot(MilkDropRoot);
        MarksPath = Path.Combine(MilkDropRoot, "milkilla-filter", "preset-marks.json");
        TrashRoot = Path.Combine(MilkDropRoot, "milkilla-filter", "papelera");
    }

    /// <summary>
    /// Carpeta «Plugins\Milkdrop2\Presets»: en la raíz o dentro de una de sus subcarpetas (la que haya, por orden alfabético).
    /// </summary>
    public static string FindPresetsRoot(string root)
    {
        var tail = Path.Combine("Plugins", "Milkdrop2", "Presets");
        var direct = Path.Combine(root, tail);
        try
        {
            if (Directory.Exists(direct) || !Directory.Exists(root)) return direct;
            foreach (var d in Directory.GetDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                if (Directory.Exists(Path.Combine(d, tail))) return Path.Combine(d, tail);
        }
        catch { }
        return direct;
    }

    public IReadOnlyList<PresetItem> All => _all;
    public string? LastLoadedRelative => _file.LastLoaded;

    public (int Favorites, int Discarded, int Unmarked, int Total) Stats()
    {
        int fav = 0, disc = 0, un = 0;
        foreach (var p in _all)
        {
            if (p.IsFavorite) fav++;
            else if (p.IsDiscard) disc++;
            else un++;
        }
        return (fav, disc, un, _all.Count);
    }

    public void Reload()
    {
        LoadMarks();
        ScanPresets();
    }

    private void LoadMarks()
    {
        _file = new PresetMarksFile { Root = MilkDropRoot, Marks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
        try
        {
            if (!File.Exists(MarksPath)) return;
            var json = File.ReadAllText(MarksPath);
            var parsed = JsonSerializer.Deserialize<PresetMarksFile>(json, JsonOpts);
            if (parsed is null) return;
            _file.Root = string.IsNullOrWhiteSpace(parsed.Root) ? MilkDropRoot : parsed.Root;
            _file.Updated = parsed.Updated;
            _file.LastLoaded = parsed.LastLoaded;
            _file.Marks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in parsed.Marks ?? new())
                _file.Marks[NormalizeKey(kv.Key)] = kv.Value;
            _file.Notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in parsed.Notes ?? new())
                _file.Notes[NormalizeKey(kv.Key)] = kv.Value;
            _file.Extra = parsed.Extra;
        }
        catch
        {
        }
    }

    private void ScanPresets()
    {
        _all = new List<PresetItem>();
        if (!Directory.Exists(PresetsRoot)) return;

        foreach (var path in Directory.EnumerateFiles(PresetsRoot, "*.milk", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(MilkDropRoot, path);
            var key = NormalizeKey(rel);
            string? mark = null;
            if (_file.Marks.TryGetValue(key, out var m) && (m == "favorite" || m == "discard"))
                mark = m;

            var underPresets = Path.GetRelativePath(PresetsRoot, path);
            var dir = Path.GetDirectoryName(underPresets) ?? "";
            var cat = dir.Replace("/", "\\");

            _all.Add(new PresetItem
            {
                FullPath = path,
                RelativeKey = key,
                Name = Path.GetFileName(path),
                Category = cat,
                Mark = mark
            });
        }

        _all.Sort((a, b) =>
        {
            var c = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    public IEnumerable<PresetItem> Query(PresetFilter filter, string? search)
    {
        IEnumerable<PresetItem> q = _all;
        q = filter switch
        {
            PresetFilter.Favorites => q.Where(p => p.IsFavorite),
            PresetFilter.Discarded => q.Where(p => p.IsDiscard),
            PresetFilter.Unmarked => q.Where(p => p.Mark is null),
            _ => q
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(p =>
                p.Name.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                p.Category.Contains(s, StringComparison.OrdinalIgnoreCase));
        }
        return q;
    }

    public void SetMark(PresetItem item, string? mark)
    {
        item.Mark = mark;
        var key = NormalizeKey(item.RelativeKey);
        if (mark is null)
            _file.Marks.Remove(key);
        else
            _file.Marks[key] = mark;
        SaveMarks();
    }

    public string GetNote(string relativeKey)
    {
        var key = NormalizeKey(relativeKey);
        return _file.Notes.TryGetValue(key, out var n) ? n ?? "" : "";
    }

    public int NotesCount => _file.Notes.Count;

    /// <summary>Guarda la nota del preset. Texto vacío = se borra la entrada de notes (marks intacto).</summary>
    public void SetNote(string relativeKey, string? text)
    {
        var key = NormalizeKey(relativeKey);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!_file.Notes.Remove(key)) return;
        }
        else
        {
            if (_file.Notes.TryGetValue(key, out var old) && old == text) return;
            _file.Notes[key] = text;
        }
        SaveMarks();
    }

    public sealed record TrashResult(bool Ok, string Destination, string Message);

    /// <summary>
    /// Mueve (NO borra) el .milk a milkilla-filter\papelera, conservando la subcarpeta relativa
    /// a la carpeta Presets para poder restaurarlo. Si el destino existe, añade sufijo.
    /// La marca y la nota se conservan en preset-marks.json (por si se restaura).
    /// </summary>
    public TrashResult MoveToTrash(PresetItem item)
    {
        try
        {
            if (!File.Exists(item.FullPath))
                return new TrashResult(false, "", "No existe el archivo: " + item.FullPath);

            var rel = Path.GetRelativePath(PresetsRoot, item.FullPath);
            if (rel.StartsWith("..", StringComparison.Ordinal))
                rel = Path.GetFileName(item.FullPath);

            var dest = Path.Combine(TrashRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            dest = UniquePath(dest);
            File.Move(item.FullPath, dest);
            _all.Remove(item);
            return new TrashResult(true, dest, "Movido a Papelera Milkilla: " + dest);
        }
        catch (Exception ex)
        {
            return new TrashResult(false, "", "No se pudo mover a la papelera: " + ex.Message);
        }
    }

    private static string UniquePath(string dest)
    {
        if (!File.Exists(dest)) return dest;
        var dir = Path.GetDirectoryName(dest)!;
        var name = Path.GetFileNameWithoutExtension(dest);
        var ext = Path.GetExtension(dest);
        for (var i = 1; ; i++)
        {
            var c = Path.Combine(dir, name + " (" + i + ")" + ext);
            if (!File.Exists(c)) return c;
        }
    }

    public void SetLastLoaded(PresetItem item)
    {
        _file.LastLoaded = NormalizeKey(item.RelativeKey);
        SaveMarks();
    }

    public PresetItem? FindByRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var key = NormalizeKey(relative);
        return _all.FirstOrDefault(p => p.RelativeKey.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    private void SaveMarks()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MarksPath)!);
        _file.Root = MilkDropRoot;
        _file.Updated = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
        var payload = new PresetMarksFile
        {
            Root = _file.Root,
            Updated = _file.Updated,
            LastLoaded = _file.LastLoaded,
            Marks = new Dictionary<string, string>(_file.Marks, StringComparer.OrdinalIgnoreCase),
            Notes = new Dictionary<string, string>(_file.Notes, StringComparer.OrdinalIgnoreCase),
            Extra = _file.Extra
        };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        var tmp = MarksPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, MarksPath, overwrite: true);
    }

    private static string NormalizeKey(string key)
    {
        key = key.Replace("/", "\\");
        return key.TrimStart('\\');
    }
}

