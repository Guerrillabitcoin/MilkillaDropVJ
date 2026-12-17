using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t100: base de aprendizaje. Graba cada sesión en  milkilla\sesiones\sesion-AAAAMMDD-HHMMSS.jsonl
/// (una línea JSON por evento; sin audio ni vídeo, solo números). Tipos de línea («k»):
///   start  · versión, BPM inicial, presets en uso
///   beat   · bpm, conf, b (beat 0-3), bar (compás en la frase), ph (frase), kick, lo/mi/hi (dB), on (onsets), auto («1» automático)
///   load   · deck, preset, key, src (de dónde vino: Mando, ratón, hoja…)
///   strip  · página (A–H), strip (0-7), etiqueta, valor
///   mark   · what (drop / breakdown / buildup / otro) + estado del reloj
///   clock  · what (tap / downbeat / lock / quantize / strobe…) + valor
///   fxreset, page, stop
/// t126: snap (foto completa cada 30 s), like (voto), song (tema que suena), video (grabaciones y su desfase),
///   momento, momentosave, golpe, blackout, strobe, both, duoauto, duoinvert, duoboost; hojas MIX = strip con página M1–M5.
/// t128: atencion (mirando / quizá / sin nadie), reporte (what, note, a, b, music), drophit; like lleva «music»; beat lleva «ac» (ácido).
///   Los archivos «-notas» que acompañan a una sesión traen correcciones: ignora (votos de un tramo) y visto (parejas aprobadas).
/// Escribe en segundo plano (cola + hilo propio): nunca bloquea la UI ni el audio.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private readonly BlockingCollection<string> _q = new(new ConcurrentQueue<string>(), 20000);
    private readonly Thread _thread;
    private readonly double _t0 = BeatClockAnalyzer.NowMs();
    private volatile bool _stopping;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string FilePath { get; }
    /// <summary>t126: hora de inicio, para cuadrar la sesión con los vídeos.</summary>
    public DateTime StartedAt { get; } = DateTime.Now;

    public static string Folder
    {
        get
        {
            try
            {
                var logs = MilkillaLog.Dir.TrimEnd('\\', '/');
                var parent = Path.GetDirectoryName(logs);
                var dir = Path.GetFileName(logs).Equals("logs", StringComparison.OrdinalIgnoreCase) && parent is not null
                    ? Path.Combine(parent, "sesiones")
                    : Path.Combine(logs, "sesiones");
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch
            {
                return Path.GetTempPath();
            }
        }
    }

    public SessionRecorder()
    {
        FilePath = Path.Combine(Folder, "sesion-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".jsonl");
        _thread = new Thread(Loop) { IsBackground = true, Name = "Milkilla sesión", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void Loop()
    {
        try
        {
            using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var w = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = false };
            var lastFlush = Environment.TickCount64;
            while (!_stopping || _q.Count > 0)
            {
                if (_q.TryTake(out var line, 500)) w.WriteLine(line);
                if (Environment.TickCount64 - lastFlush > 1000) { w.Flush(); lastFlush = Environment.TickCount64; }
            }
            w.Flush();
        }
        catch (Exception ex)
        {
            MilkillaLog.Write("sesión: no pude escribir " + FilePath + ": " + ex.Message);
        }
    }

    /// <summary>Añade un evento. Thread-safe y no bloqueante (si la cola se llena, se descarta).</summary>
    public void Write(string kind, Dictionary<string, object?>? data = null)
    {
        if (_stopping) return;
        try
        {
            var d = new Dictionary<string, object?>
            {
                ["k"] = kind,
                ["ms"] = Math.Round(BeatClockAnalyzer.NowMs() - _t0, 1),
                ["ts"] = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
            };
            if (data is not null) foreach (var kv in data) d[kv.Key] = kv.Value;
            _q.TryAdd(JsonSerializer.Serialize(d, Json));
        }
        catch { }
    }

    public void Beat(BeatInfo b)
    {
        Write("beat", new Dictionary<string, object?>
        {
            ["bpm"] = Math.Round(b.Bpm, 2),
            ["conf"] = Math.Round(b.Confidence, 2),
            ["b"] = b.BeatInBar,
            ["bar"] = b.BarInPhrase,
            ["ph"] = b.PhraseCount,
            ["kick"] = b.Kick ? 1 : 0,
            ["lo"] = b.LowDb,
            ["mi"] = b.MidDb,
            ["hi"] = b.HighDb,
            ["on"] = Math.Round(b.Onset, 2),
            ["ac"] = Math.Round(b.Acid, 2),
            ["auto"] = b.AutoDownbeat ? 1 : 0
        });
    }

    public void Dispose()
    {
        Write("stop");
        _stopping = true;
        try { _q.CompleteAdding(); } catch { }
        try { _thread.Join(2000); } catch { }
    }
}
