using System.IO;
using System.Text;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t95: registro para depurar el directo. Escribe en  Desktop\milkilla\logs\panel.log
/// (la misma carpeta dondel visualizador escribe beatdrop.log y sus volcados crash-*.dmp).
/// Si el panel no está en la carpeta milkilla, usa %APPDATA%\MilkillaDropVJ\logs.
/// Líneas: fecha hora [panel] texto. Rota a panel.old.log a partir de 4 MB. Nunca lanza excepciones.
/// </summary>
public static class MilkillaLog
{
    private static readonly object Gate = new();
    private static string? _dir;

    public static string Dir
    {
        get
        {
            if (_dir is not null) return _dir;
            try
            {
                // ...\milkilla\MilkillaDropVJ-bars\bin\Release\net8.0-windows\ → ...\milkilla\logs
                var baseDir = AppContext.BaseDirectory;
                var milkilla = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
                _dir = File.Exists(Path.Combine(milkilla, "Milkilla-Suite.bat"))
                    ? Path.Combine(milkilla, "logs")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ", "logs");
                Directory.CreateDirectory(_dir);
            }
            catch
            {
                _dir = Path.GetTempPath();
            }
            return _dir;
        }
    }

    public static string FilePath => Path.Combine(Dir, "panel.log");

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                var path = FilePath;
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 4L * 1024 * 1024)
                    File.Move(path, Path.Combine(Dir, "panel.old.log"), overwrite: true);
                var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                           " [panel pid " + Environment.ProcessId + "] " + text + Environment.NewLine;
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // el registro nunca debe romper el directo
        }
    }
}
