using System.IO;
using System.Text.Json;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Lectura/escritura JSON segura: si la carga falla, no se debe sobrescribir el fichero del usuario.
/// Guardado atómico con .bak vía File.Replace.
/// </summary>
public static class JsonPersist
{
    public static T? TryLoad<T>(string path, JsonSerializerOptions opts, out bool failed, out string? error)
    {
        failed = false;
        error = null;
        if (!File.Exists(path)) return default;
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, opts);
        }
        catch (Exception ex)
        {
            failed = true;
            error = ex.Message;
            try
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
                File.Copy(path, path + ".corrupt-" + stamp, overwrite: false);
            }
            catch { /* ignore */ }
            return default;
        }
    }

    public static void SaveAtomic(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(path))
            File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tmp, path);
    }
}
