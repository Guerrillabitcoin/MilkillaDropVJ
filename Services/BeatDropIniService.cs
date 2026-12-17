using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Lee/escribe claves de beatdrop.ini (transición y tiempo entre presets).
/// BeatDrop suele leer el .ini al arrancar: los cambios de tiempo de blend / slideshow
/// pueden requerir reiniciar el visualizador para aplicarse del todo.
/// El bloqueo en vivo se hace con Scroll Lock (ver BeatDropHotkeys.TogglePresetLock).
/// </summary>
public static class BeatDropIniService
{
    public sealed record ApplyResult(bool Ok, string Message, string? IniPath);

    public static string? FindIniPath(AppSettingsState settings)
    {
        try
        {
            var exe = settings.BeatDropPath;
            if (string.IsNullOrWhiteSpace(exe)) return null;
            var dir = Path.GetDirectoryName(exe);
            if (dir is null) return null;
            var ini = Path.Combine(dir, "beatdrop.ini");
            return File.Exists(ini) ? ini : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Ajusta el slideshow interno del visualizador.
    /// seconds == 0 → deja el tiempo enorme (casi no rota solo) y rand=0.
    /// seconds &gt; 0 → fTimeBetweenPresets = seconds, rand = 0 (el panel controla la cola).
    /// </summary>
    public static ApplyResult ApplyChangeInterval(AppSettingsState settings, double seconds)
    {
        var ini = FindIniPath(settings);
        if (ini is null)
            return new ApplyResult(false, "No encontré beatdrop.ini junto al exe del visualizador.", null);

        seconds = Math.Clamp(seconds, 0, 300);
        // BeatDrop: tiempo base + aleatorio. Ponemos rand=0 y base enorme o el valor pedido.
        var baseTime = seconds <= 0 ? 99999.0 : seconds;
        var rand = 0.0;
        try
        {
            // Solo escribe si cambia algo (BeatDrop reescribe el ini al cerrarse; no pisar bPresetLockOnAtStartup).
            SetKeyIfDifferent(ini, "fTimeBetweenPresets", F(baseTime));
            SetKeyIfDifferent(ini, "fTimeBetweenPresetsRand", F(rand));
            return new ApplyResult(true,
                seconds <= 0
                    ? "beatdrop.ini: slideshow del visualizador a 99999 s (~28 h), casi parado. Si el visualizador ya estaba abierto, usa también Scroll Lock o reinícialo."
                    : $"beatdrop.ini: fTimeBetweenPresets={F(seconds)} s (rand=0). Si ya estaba abierto, puede hacer falta reiniciar el visualizador; el panel también rota su cola.",
                ini);
        }
        catch (Exception ex)
        {
            return new ApplyResult(false, "No pude escribir beatdrop.ini: " + ex.Message, ini);
        }
    }

    /// <summary>Escribe fBlendTimeUser (y Auto) en segundos 1–60.</summary>
    public static ApplyResult ApplyBlendTime(AppSettingsState settings, double seconds)
    {
        var ini = FindIniPath(settings);
        if (ini is null)
            return new ApplyResult(false, "No encontré beatdrop.ini junto al exe del visualizador.", null);

        seconds = Math.Clamp(seconds, 1, 60);
        try
        {
            SetKey(ini, "fBlendTimeUser", F(seconds));
            SetKey(ini, "fBlendTimeAuto", F(seconds));
            return new ApplyResult(true,
                $"beatdrop.ini: blend {F(seconds)} s (fBlendTimeUser/Auto). El visualizador suele leerlo al arrancar.",
                ini);
        }
        catch (Exception ex)
        {
            return new ApplyResult(false, "No pude escribir blend en beatdrop.ini: " + ex.Message, ini);
        }
    }

    public static double? TryReadBlendTime(AppSettingsState settings)
    {
        var ini = FindIniPath(settings);
        if (ini is null) return null;
        try
        {
            var v = ReadKey(ini, "fBlendTimeUser");
            if (v is null) return null;
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return Math.Clamp(d, 1, 60);
        }
        catch { }
        return null;
    }

    /// <summary>Lee una clave 0/1 del ini. null si no existe.</summary>
    public static bool? ReadBool(AppSettingsState settings, string key)
    {
        var ini = FindIniPath(settings);
        if (ini is null) return null;
        try
        {
            var v = ReadKey(ini, key);
            if (v is null) return null;
            return v.Trim() != "0";
        }
        catch { return null; }
    }

    /// <summary>Escribe una clave 0/1 solo si cambia. Devuelve el valor anterior (null si no existía) o lanza si falla.</summary>
    public static bool? SetBool(AppSettingsState settings, string key, bool value)
    {
        var ini = FindIniPath(settings);
        if (ini is null) return null;
        var cur = ReadBool(settings, key);
        if (cur != value) SetKeyIfDifferent(ini, key, value ? "1" : "0");
        return cur;
    }

    private static string F(double v) => v.ToString("0.000000", CultureInfo.InvariantCulture);

    private static string? ReadKey(string iniPath, string key)
    {
        foreach (var line in File.ReadAllLines(iniPath))
        {
            var t = line.Trim();
            if (t.StartsWith("//") || t.StartsWith(";") || t.Length == 0) continue;
            var eq = t.IndexOf('=');
            if (eq <= 0) continue;
            if (t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return t[(eq + 1)..].Trim();
        }
        return null;
    }

    private static void SetKeyIfDifferent(string iniPath, string key, string value)
    {
        var cur = ReadKey(iniPath, key);
        if (cur is not null &&
            double.TryParse(cur, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) &&
            Math.Abs(a - b) < 1e-6) return;
        if (cur is not null && cur == value) return;
        SetKey(iniPath, key, value);
    }

    private static void SetKey(string iniPath, string key, string value)
    {
        var lines = File.ReadAllLines(iniPath, Encoding.UTF8).ToList();
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=", RegexOptions.IgnoreCase);
        var found = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!re.IsMatch(lines[i])) continue;
            lines[i] = key + "=" + value;
            found = true;
            break;
        }
        if (!found)
        {
            // Insertar en sección TRANSITION si existe el comentario, si no al final
            var insertAt = lines.FindIndex(l => l.Contains("TRANSITION SETTINGS", StringComparison.OrdinalIgnoreCase));
            if (insertAt >= 0) lines.Insert(insertAt + 1, key + "=" + value);
            else lines.Add(key + "=" + value);
        }
        var tmp = iniPath + ".tmp";
        File.WriteAllLines(tmp, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, iniPath, overwrite: true);
    }
}
