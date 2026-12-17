using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MilkillaDropVJ.Services;

/// <summary>Un color de la paleta indexada del mando. <see cref="Value"/> es el valor MIDI (velocity de Note On o valor de CC).</summary>
public sealed class MandoLedColor
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Valor MIDI 0–127 que produce este color (modo Indexed del mando).</summary>
    public int Value { get; set; }
    /// <summary>RGB aproximado solo para la UI del panel (#RRGGBB).</summary>
    public string Rgb { get; set; } = "#808080";

    public override string ToString() => Name;
}

public sealed class MandoLedPaletteFile
{
    public int Version { get; set; } = 1;
    public string? Source { get; set; }
    public List<MandoLedColor> Colors { get; set; } = new();
}

/// <summary>
/// Paleta de colores de LED del mando en modo MIDI (el programa del mando → Color Mode = Indexed,
/// LED On = For MIDI In). Tabla del manual del mando, modo indexado:
/// los 2 bits bajos del valor eligen el estado (0 tenue, 1 tenue parpadeo, 2 brillante, 3 parpadeo)
/// y los bits altos el color (color = valor / 4): 0 negro, 1 rojo, 2 naranja … 16 fucsia, 17 blanco.
/// Editable en %APPDATA%\MilkillaDropVJ\mando-led-palette.json (se crea con los valores por defecto si no existe).
/// </summary>
public sealed class MandoLedPalette
{
    public static string FilePath => Path.Combine(MidiLearnService.Folder, "mando-led-palette.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Colores base (índice de color del mando) con el valor "brillante" = índice*4 + 2.</summary>
    private static readonly (string Id, string Name, int ColorIndex, string Rgb)[] BaseColors =
    {
        ("red", "Rojo", 1, "#FF2020"),
        ("orange", "Naranja", 2, "#FF7A00"),
        ("lightorange", "Naranja claro", 3, "#FFA040"),
        ("warmyellow", "Amarillo cálido", 4, "#FFC23C"),
        ("yellow", "Amarillo", 5, "#FFE600"),
        ("lime", "Lima", 6, "#A8FF00"),
        ("green", "Verde", 7, "#20D020"),
        ("mint", "Menta", 8, "#30FFA0"),
        ("cyan", "Cian", 9, "#20F0F0"),
        ("turquoise", "Turquesa", 10, "#20C0D0"),
        ("blue", "Azul", 11, "#2060FF"),
        ("plum", "Ciruela", 12, "#7040C0"),
        ("violet", "Violeta", 13, "#9050FF"),
        ("purple", "Púrpura", 14, "#B030E0"),
        ("magenta", "Magenta", 15, "#FF30C0"),
        ("fuchsia", "Fucsia", 16, "#FF6090"),
        ("white", "Blanco", 17, "#FFFFFF"),
    };

    /// <summary>Colores por defecto de los favoritos 1–8: rojo, naranja, … siguiendo la paleta.</summary>
    public static readonly string[] DefaultFavoriteColorIds =
        { "red", "orange", "lightorange", "warmyellow", "yellow", "lime", "green", "mint" };

    /// <summary>Color por defecto para barras de rates mapeadas a una nota (si las hubiera).</summary>
    public const string DefaultRateNoteColorId = "cyan-dim";

    private List<MandoLedColor> _colors = new();
    public IReadOnlyList<MandoLedColor> Colors => _colors;
    public string? LoadWarning { get; private set; }

    public static List<MandoLedColor> BuildDefaults()
    {
        var list = new List<MandoLedColor>
        {
            new() { Id = "off", Name = "Apagado", Value = 0, Rgb = "#1A1A22" }
        };
        foreach (var (id, name, idx, rgb) in BaseColors)
        {
            list.Add(new MandoLedColor { Id = id, Name = name, Value = idx * 4 + 2, Rgb = rgb });
            list.Add(new MandoLedColor { Id = id + "-dim", Name = name + " (tenue)", Value = idx * 4, Rgb = Dim(rgb) });
        }
        return list;
    }

    private static string Dim(string rgb)
    {
        try
        {
            var r = Convert.ToInt32(rgb.Substring(1, 2), 16) * 45 / 100;
            var g = Convert.ToInt32(rgb.Substring(3, 2), 16) * 45 / 100;
            var b = Convert.ToInt32(rgb.Substring(5, 2), 16) * 45 / 100;
            return $"#{r:X2}{g:X2}{b:X2}";
        }
        catch { return rgb; }
    }

    public MandoLedColor? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : _colors.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Valor MIDI del color; si no existe el id, usa el fallback (y si tampoco, 0 = apagado).</summary>
    public int ValueOf(string? id, string? fallbackId = null)
    {
        var c = Find(id) ?? Find(fallbackId);
        return c is null ? 0 : Math.Clamp(c.Value, 0, 127);
    }

    public void LoadOrCreate()
    {
        LoadWarning = null;
        _colors = BuildDefaults();
        try
        {
            if (!File.Exists(FilePath))
            {
                SaveDefaults();
                return;
            }
            var parsed = JsonSerializer.Deserialize<MandoLedPaletteFile>(File.ReadAllText(FilePath), JsonOpts);
            if (parsed?.Colors is { Count: > 0 })
            {
                var clean = parsed.Colors
                    .Where(c => !string.IsNullOrWhiteSpace(c.Id))
                    .Select(c => new MandoLedColor
                    {
                        Id = c.Id.Trim(),
                        Name = string.IsNullOrWhiteSpace(c.Name) ? c.Id.Trim() : c.Name.Trim(),
                        Value = Math.Clamp(c.Value, 0, 127),
                        Rgb = IsRgb(c.Rgb) ? c.Rgb : "#808080"
                    })
                    .ToList();
                if (clean.Count > 0) _colors = clean;
            }
        }
        catch (Exception ex)
        {
            LoadWarning = "mando-led-palette.json no válido, usando paleta por defecto: " + ex.Message;
            _colors = BuildDefaults();
        }
    }

    private static bool IsRgb(string? s) =>
        s is { Length: 7 } && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);

    private static void SaveDefaults()
    {
        Directory.CreateDirectory(MidiLearnService.Folder);
        var payload = new MandoLedPaletteFile
        {
            Version = 1,
            Source = "Manual del mando, modo indexado: valor = color*4 + estado (0 tenue, 1 tenue parpadeo, 2 brillante, 3 parpadeo). " +
                     "Colores: 0 negro, 1 rojo, 2 naranja, 3 naranja claro, 4 amarillo calido, 5 amarillo, 6 lima, 7 verde, 8 menta, " +
                     "9 cian, 10 turquesa, 11 azul, 12 ciruela, 13 violeta, 14 purpura, 15 magenta, 16 fucsia, 17 blanco.",
            Colors = BuildDefaults()
        };
        JsonPersist.SaveAtomic(FilePath, JsonSerializer.Serialize(payload, JsonOpts));
    }
}
