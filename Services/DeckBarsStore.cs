using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Carga/guarda las barras en %APPDATA%\MilkillaDropVJ\deck-bars.json
/// y lee los valores por defecto de barras (Settings_Deck1) si existe el perfil.
/// No toca settings.json (BeatDropPath, etc.).
/// </summary>
public static class DeckBarsStore
{
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ");

    public static string FilePath => Path.Combine(Folder, "deck-bars.json");

    // internal legacy: carpeta del perfil antiguo en disco.
    public static string LegacyProfilePath =>
        Path.GetFullPath(Path.Combine(new PresetLibraryService().PresetsRoot, "..", "..", "..", "DefaultUserProfile.xml"));

    // Valores por defecto de barras Deck1 copiados a mano (por si el XML no se puede leer).
    public static readonly DeckBarsState HardcodedDeck1Defaults = new()
    {
        Deck = 1,
        AnimSpeed = 0.992248062015504,
        ZoomSpeed = 1.18553459119497,
        ZoomExp = 1.0,
        RotationSpeed = 1.00943396226415,
        WrapSpeed = 2.0,
        StretchSpeed = 1.00943396226415
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Lee Settings_Deck1 del perfil antiguo. Devuelve null si falla.</summary>
    public static DeckBarsState? TryReadDeck1Defaults(string? path = null)
    {
        try
        {
            path ??= LegacyProfilePath;
            if (!File.Exists(path)) return null;

            var doc = XDocument.Load(path);
            var deck = doc.Descendants("Settings_Deck1").FirstOrDefault();
            if (deck is null) return null;

            var fallback = HardcodedDeck1Defaults;
            double Read(string name, double fb)
            {
                var attr = deck.Element(name)?.Attribute("Value")?.Value;
                return attr is not null &&
                       double.TryParse(attr, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                    ? v
                    : fb;
            }

            return new DeckBarsState
            {
                Deck = 1,
                AnimSpeed = Read("AnimSpeed", fallback.AnimSpeed),
                ZoomSpeed = Read("ZoomSpeed", fallback.ZoomSpeed),
                ZoomExp = Read("ZoomExp", fallback.ZoomExp),
                RotationSpeed = Read("RotationSpeed", fallback.RotationSpeed),
                WrapSpeed = Read("WrapSpeed", fallback.WrapSpeed),
                StretchSpeed = Read("StretchSpeed", fallback.StretchSpeed)
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Lee deck-bars.json. Devuelve null si no existe o está corrupto.</summary>
    public static DeckBarsState? TryLoadSaved()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<DeckBarsState>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(DeckBarsState state)
    {
        Directory.CreateDirectory(Folder);
        state.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        state.Deck = 1;
        var json = JsonSerializer.Serialize(state, JsonOpts);
        // Escritura atómica: primero temporal, luego reemplazar.
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, FilePath, overwrite: true);
    }

    // t73: rates propias del deck 2 (deck-bars2.json, junto a deck-bars.json del deck 1).
    public static string FilePathDeck2 => Path.Combine(Folder, "deck-bars2.json");

    public static DeckBarsState? TryLoadSavedDeck2()
    {
        try
        {
            if (!File.Exists(FilePathDeck2)) return null;
            return JsonSerializer.Deserialize<DeckBarsState>(File.ReadAllText(FilePathDeck2), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveDeck2(DeckBarsState state)
    {
        Directory.CreateDirectory(Folder);
        state.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        state.Deck = 2;
        var json = JsonSerializer.Serialize(state, JsonOpts);
        var tmp = FilePathDeck2 + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, FilePathDeck2, overwrite: true);
    }
}
