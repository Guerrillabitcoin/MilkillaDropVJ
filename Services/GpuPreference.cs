using System.IO;
using Microsoft.Win32;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t120: en un portátil con dos gráficas, Windows puede arrancar el panel o las decks en la integrada.
/// Esto deja escrita la misma preferencia que pone Configuración → Pantalla → Gráficos → «Alto rendimiento»
/// para el panel y los ejecutables de BeatDrop. No toca nada que ya esté elegido a mano en Windows.
/// Se aplica la próxima vez que se abra cada programa. Con una sola gráfica no cambia nada.
/// </summary>
public static class GpuPreference
{
    private const string Key = @"Software\Microsoft\DirectX\UserGpuPreferences";

    public static void EnsureHighPerformance(string? beatDropExe)
    {
        try
        {
            var paths = new List<string>();
            var self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self)) paths.Add(self);
            if (!string.IsNullOrWhiteSpace(beatDropExe))
            {
                paths.Add(beatDropExe);
                var dir = Path.GetDirectoryName(beatDropExe);
                if (!string.IsNullOrEmpty(dir))
                {
                    paths.Add(Path.Combine(dir, "BeatDrop_x64.exe"));
                    paths.Add(Path.Combine(dir, DualDeckService.RatesExeName));
                }
            }
            using var k = Registry.CurrentUser.CreateSubKey(Key, true);
            if (k is null) return;
            var set = new List<string>();
            foreach (var p in paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(p)) continue;
                if (k.GetValue(p) is string cur && cur.Length > 0) continue; // ya elegido en Windows: respetarlo
                k.SetValue(p, "GpuPreference=2;", RegistryValueKind.String);
                set.Add(Path.GetFileName(p));
            }
            MilkillaLog.Write(set.Count > 0
                ? "GPU: alto rendimiento fijado para " + string.Join(", ", set) + " (vale al volver a abrirlos)"
                : "GPU: preferencias de gráfica ya puestas en Windows");
        }
        catch (Exception ex)
        {
            try { MilkillaLog.Write("GPU: no se pudo fijar la preferencia de gráfica: " + ex.Message); } catch { }
        }
    }
}
