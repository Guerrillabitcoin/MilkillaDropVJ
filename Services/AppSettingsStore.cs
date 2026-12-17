using System.IO;
using System.Text.Json;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

public static class AppSettingsStore
{
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ");

    public static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>true si la última carga falló (JSON dañado). Save() no escribe mientras sea true.</summary>
    public static bool LoadFailed { get; private set; }
    public static string? LoadError { get; private set; }

    public static AppSettingsState LoadOrDefault()
    {
        LoadFailed = false;
        LoadError = null;
        var s = JsonPersist.TryLoad<AppSettingsState>(FilePath, JsonOpts, out var failed, out var err);
        if (failed)
        {
            LoadFailed = true;
            LoadError = err;
            return DefaultState();
        }
        if (s is not null) return s;
        return DefaultState();
    }

    private static AppSettingsState DefaultState() => new()
    {
        BeatDropPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "milkilla", "BeatDrop", "BeatDrop Music Visualizer v1.5", "BeatDrop_x64.exe")
    };

    /// <summary>false si LoadFailed o si no se pudo escribir.</summary>
    public static bool Save(AppSettingsState state)
    {
        if (LoadFailed) return false;
        try
        {
            JsonPersist.SaveAtomic(FilePath, JsonSerializer.Serialize(state, JsonOpts));
            return true;
        }
        catch { return false; }
    }
}
