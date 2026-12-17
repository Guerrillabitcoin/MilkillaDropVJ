using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t121: lo que el cambio automático aprende de cómo pinchas.
/// Lee las sesiones grabadas (milkilla\sesiones\*.jsonl) y sigue aprendiendo en directo:
///   · elegidos  → presets que cargas tú (pads, IN 1, auriculares, hoja), por rango de BPM.
///   · quitados  → presets que puso el automático y cambiaste tú en menos de 12 s.
///   · caídas    → preset que había en el deck justo antes de que se relanzara tras caerse.
///   · packs     → qué pack eliges con cada rango de BPM.
/// Las sesiones en las que no tocaste nada (solo audio de fondo) no cuentan.
/// Solo números y nombres de preset; no guarda nada nuevo en disco.
/// </summary>
public sealed class AutoLearnService
{
    public const int Bands = 4;
    private const double RejectWindowMs = 12000;

    public sealed class Stat
    {
        public int Picks;
        public readonly int[] PicksBand = new int[Bands];
        public int Rejects;
        public int Crashes;
        /// <summary>t126: tus votos (MACRO / LEVEL).</summary>
        public double Votes;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Stat> _stats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int>[] _packBand = { new(), new(), new(), new() };
    private readonly int[] _bandTotal = new int[Bands];
    private readonly Feeder _live;

    public int SessionsUsed { get; private set; }
    public int SessionsSkipped { get; private set; }

    public AutoLearnService() { _live = new Feeder(this); }

    /// <summary>Rango de BPM: 0 = &lt;120 · 1 = 120–135 · 2 = 135–150 · 3 = 150+ · -1 = sin tempo.</summary>
    public static int BandOf(double bpm) =>
        bpm < 60 ? -1 : bpm < 120 ? 0 : bpm < 135 ? 1 : bpm < 150 ? 2 : 3;

    public static string BandLabel(int band) => band switch
    {
        0 => "<120", 1 => "120–135", 2 => "135–150", 3 => "150+", _ => "sin tempo"
    };

    public static string PackOf(string name)
    {
        var n = Path.GetFileNameWithoutExtension(name ?? "");
        var i = n.IndexOf(" - ", StringComparison.Ordinal);
        return i > 0 ? n[..i] : n;
    }

    /// <summary>t126: sin carpeta, sin extensión y sin «SENS»: lo aprendido con una SENS vale para su versión normal.</summary>
    private static string NameOf(string keyOrName)
    {
        var n = (keyOrName ?? "").Replace('/', '\\').Split('\\')[^1];
        if (n.EndsWith(".milk", StringComparison.OrdinalIgnoreCase)) n = n[..^5];
        return n.EndsWith(" SENS", StringComparison.Ordinal) ? n[..^5] : n;
    }

    // ------------------------------------------------------------------ t126: parejas, votos y barras MIX

    private sealed class Pair { public double Seconds; public double Votes; }
    private readonly Dictionary<string, Pair> _pairs = new(StringComparer.OrdinalIgnoreCase);
    private readonly int[] _duoUse = new int[24];

    private static string PairKey(string a, string b) =>
        string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? a + "|" + b : b + "|" + a;

    private Pair PairOf(string a, string b)
    {
        var k = PairKey(a, b);
        if (!_pairs.TryGetValue(k, out var p)) _pairs[k] = p = new Pair();
        return p;
    }

    /// <summary>Dos presets que se ven a la vez (crossfade por el medio) durante unos segundos.</summary>
    public void AddPair(string a, string b, double seconds)
    {
        a = NameOf(a);
        b = NameOf(b);
        if (a.Length == 0 || b.Length == 0 || seconds <= 0) return;
        lock (_lock) PairOf(a, b).Seconds += Math.Min(seconds, 120);
    }

    /// <summary>Voto a lo que se ve. Nombre vacío = ese deck no se veía.</summary>
    public void AddVote(string a, string b, double v, MusicPrint music = default)
    {
        AddMusicVote(a, b, v, music);
        a = NameOf(a);
        b = NameOf(b);
        lock (_lock)
        {
            if (a.Length > 0 && b.Length > 0) PairOf(a, b).Votes += v; // con los dos a la vista, el voto es de la pareja
            else if (a.Length > 0) Get(a).Votes += v;
            else if (b.Length > 0) Get(b).Votes += v;
        }
    }

    // ------------------------------------------------------------------ t128: votos según la música

    /// <summary>PLAY a ritmo es tocar, no votar: cuenta la mitad. Un toque suelto, MACRO, REC y los reportes cuentan enteros.</summary>
    public static double VoteWeight(int sign, string src, int n) => sign > 0 && n >= 4 && src == "PLAY" ? 0.5
        : sign < 0 && n == 1 && src == "REC" ? 0.4 : 1; // t131: un REC suelto cambia la fusión: la queja es sobre todo de la fusión

    private readonly Dictionary<string, List<(MusicPrint M, double V)>> _musicVotes = new(StringComparer.OrdinalIgnoreCase);
    public int MusicVotes { get; private set; }

    /// <summary>Voto que solo vale para música parecida. Con dos visuales a la vista, medio para cada uno.</summary>
    public void AddMusicVote(string a, string b, double v, MusicPrint music)
    {
        if (!music.Ok || v == 0) return;
        a = NameOf(a);
        b = NameOf(b);
        var share = a.Length > 0 && b.Length > 0 ? 0.5 : 1;
        lock (_lock)
        {
            MusicVotes++;
            foreach (var n in new[] { a, b })
            {
                if (n.Length == 0) continue;
                if (!_musicVotes.TryGetValue(n, out var l)) _musicVotes[n] = l = new();
                l.Add((music, v * share));
                if (l.Count > 200) l.RemoveAt(0);
            }
        }
    }

    /// <summary>Cuánto ha gustado este visual con música como la de ahora (≈ -1,6 a 1,6).</summary>
    public double MusicScore(string key, MusicPrint now)
    {
        if (!now.Ok) return 0;
        lock (_lock)
        {
            if (!_musicVotes.TryGetValue(NameOf(key), out var l)) return 0;
            double s = 0;
            foreach (var (m, v) in l) s += v * m.Like(now);
            return 1.6 * Math.Tanh(s / 1.5);
        }
    }

    // t127: emergencias (REC a ritmo): cuántas veces entró cada momento y cuántas no funcionó (REC mantenido)
    private readonly Dictionary<int, (int Tries, int Fails)> _emergency = new();

    public void AddEmergency(int id, bool fail)
    {
        if (id <= 0) return;
        lock (_lock)
        {
            var e = _emergency.GetValueOrDefault(id);
            _emergency[id] = fail ? (e.Tries, e.Fails + 1) : (e.Tries + 1, e.Fails);
        }
    }

    /// <summary>0–1: lo fiable que es un momento como rescate. 0,5 = sin probar.</summary>
    public double EmergencyTrust(int id)
    {
        lock (_lock)
        {
            var (tries, fails) = _emergency.GetValueOrDefault(id);
            tries = Math.Max(tries, fails);
            return (tries - fails + 1.0) / (tries + 2.0);
        }
    }

    public int DuoUse(int id) { lock (_lock) return id >= 0 && id < _duoUse.Length ? _duoUse[id] : 0; }

    /// <summary>Cuánto te gusta esta pareja: el tiempo que la has tenido puesta y, sobre todo, tus votos.</summary>
    public double PairScore(string a, string? b)
    {
        if (string.IsNullOrEmpty(b)) return 0;
        lock (_lock)
        {
            if (!_pairs.TryGetValue(PairKey(NameOf(a), NameOf(b)), out var p)) return 0;
            return Math.Min(1.2, 0.35 * Math.Log(1 + p.Seconds / 20)) + 1.2 * Math.Clamp(p.Votes, -3, 3);
        }
    }

    /// <summary>t130: parejas que has visto o votado, con puntuación positiva, de mejor a peor (nombres sin carpeta ni extensión).</summary>
    public List<(string A, string B, double Score)> GoodPairs(double min = 0.3)
    {
        lock (_lock)
            return _pairs.Select(p => (K: p.Key.Split('|'), S: Math.Min(1.2, 0.35 * Math.Log(1 + p.Value.Seconds / 20)) + 1.2 * Math.Clamp(p.Value.Votes, -3, 3)))
                         .Where(x => x.K.Length == 2 && x.S >= min).Select(x => (x.K[0], x.K[1], x.S)).OrderByDescending(x => x.S).ToList();
    }

    private static bool IsAutoSrc(string src) =>
        src.StartsWith("Cambio", StringComparison.Ordinal) || src.StartsWith("Auto", StringComparison.Ordinal) ||
        src.StartsWith("Rotación", StringComparison.Ordinal) ||
        src.StartsWith("Emergencia", StringComparison.Ordinal); // t127: no lo elige él

    private static bool IsCrashSrc(string src) => src.Contains("relanzada", StringComparison.OrdinalIgnoreCase);

    private static bool IsManualSrc(string src) =>
        src.Length > 0 && !IsAutoSrc(src) && !IsCrashSrc(src);

    // ------------------------------------------------------------------ aprendizaje (archivos y directo)

    /// <summary>Sigue las cargas de una sesión (una por archivo, otra para el directo).</summary>
    private sealed class Feeder
    {
        private readonly AutoLearnService _o;
        private readonly (string? name, bool auto, double t)[] _last = new (string?, bool, double)[3];
        /// <summary>t125: elección a mano que aún no se sabe si se queda. Los redobles de presets (varios por segundo) no son gustos.</summary>
        private readonly (string name, double bpm, double t)?[] _pending = new (string, double, double)?[3];
        private const double KeepMs = 8000;
        public Feeder(AutoLearnService o) { _o = o; }

        private void Commit(int deck, double untilMs)
        {
            var p = _pending[deck];
            _pending[deck] = null;
            if (p is null || untilMs - p.Value.t < KeepMs) return;
            var (name, bpm, _) = p.Value;
            var s = _o.Get(name);
            s.Picks++;
            var band = BandOf(bpm);
            if (band < 0) return;
            s.PicksBand[band]++;
            var pack = PackOf(name);
            _o._packBand[band][pack] = _o._packBand[band].GetValueOrDefault(pack) + 1;
            _o._bandTotal[band]++;
        }

        /// <summary>Fin de la sesión: lo que estaba puesto cuenta como elegido.</summary>
        public void Flush()
        {
            lock (_o._lock) { Commit(1, double.MaxValue); Commit(2, double.MaxValue); }
        }

        public void Load(int deck, string keyOrName, string src, double bpm, double tMs)
        {
            if (deck is not (1 or 2)) return;
            var name = NameOf(keyOrName);
            if (name.Length == 0) return;
            src = (src ?? "").Trim();
            var prev = _last[deck];
            lock (_o._lock)
            {
                Commit(deck, tMs);
                if (IsCrashSrc(src))
                {
                    if (prev.name is not null) _o.Get(prev.name).Crashes++;
                }
                else if (IsManualSrc(src))
                {
                    if (prev.name is not null && prev.auto && tMs - prev.t >= 0 && tMs - prev.t < RejectWindowMs &&
                        !prev.name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        _o.Get(prev.name).Rejects++;
                    _pending[deck] = (name, bpm, tMs); // t125: cuenta cuando lleve 8 s puesto
                }
            }
            _last[deck] = (name, IsAutoSrc(src), tMs);
        }
    }

    private Stat Get(string name)
    {
        if (!_stats.TryGetValue(name, out var s)) _stats[name] = s = new Stat();
        return s;
    }

    /// <summary>Carga en directo (la llama el panel tras cada carga correcta o relanzamiento).</summary>
    public void FeedLive(int deck, string key, string src, double bpm) =>
        _live.Load(deck, key, src, bpm, Environment.TickCount64);

    /// <summary>Lee las últimas sesiones (como mucho 120 archivos de los últimos 120 días). Hilo aparte.</summary>
    public static AutoLearnService LoadFrom(string folder, string? skipFile)
    {
        var svc = new AutoLearnService();
        try
        {
            if (!Directory.Exists(folder)) return svc;
            var files = new DirectoryInfo(folder).GetFiles("sesion-*.jsonl")
                .Where(f => f.LastWriteTime > DateTime.Now.AddDays(-120) &&
                            (skipFile is null || !f.FullName.Equals(skipFile, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Take(120)
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var f in files)
            {
                try { svc.ReadSession(f.FullName); }
                catch (Exception ex) { MilkillaLog.Write($"auto aprende: no pude leer {f.Name}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { MilkillaLog.Write("auto aprende: " + ex.Message); }
        return svc;
    }

    /// <summary>Votos que no valen de una sesión (tramo en ms y signo). Lo traen los archivos «-notas», que se leen antes que su sesión.</summary>
    private readonly Dictionary<string, (double From, double To, int V)> _ignore = new(StringComparer.OrdinalIgnoreCase);

    private void ReadSession(string path)
    {
        var noFit = new List<(string A, string B, MusicPrint M)>();
        var loads = new List<(int deck, string key, string src, double bpm, double ms)>();
        var pairs = new List<(string A, string B, double Sec)>();
        var votes = new List<(string A, string B, double V, MusicPrint M)>();
        // t128: cómo sonaba la música, cuándo tocaste por última vez y correcciones de tramos
        var tracker = new MusicTracker();
        double hands = 0;
        var skip = _ignore.GetValueOrDefault(Path.GetFileName(path));
        var rescues = new List<(int Id, bool Fail)>();
        var duo = new int[24];
        var touches = 0;
        // t126: qué parejas se vieron juntas y cuánto
        var shown = new string[] { "", "", "" };
        double xf = 64, since = -1;
        void Segment(double ms)
        {
            if (since >= 0 && ms > since && xf is > 20 and < 107) pairs.Add((shown[1], shown[2], Attention.Seen(since, ms, hands)));
            since = ms;
        }
        MusicPrint PrintOf(JsonElement e) => e.TryGetProperty("music", out var mu) && mu.ValueKind == JsonValueKind.Object ? MusicTracker.From(mu) : tracker.Print;
        static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static double Dbl(JsonElement e, string k, double def) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : def;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs))
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                // Los beats son el 90 % de las líneas: basta con uno por compás para saber cómo sonaba.
                if (line.Length < 8 || line.StartsWith("{\"k\":\"beat\"", StringComparison.Ordinal) && !line.Contains("\"b\":0,", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    var k = r.TryGetProperty("k", out var kv) ? kv.GetString() : null;
                    var at = Dbl(r, "ms", 0);
                    if (k is "strip" or "macro" or "like" or "ritmo" or "pareja" or "strobe" or "blackout" or "both" or "duoinvert" or "duoboost"
                            or "transition" or "pagereset" or "emergencia" or "page" or "reporte" ||
                        k == "load" && IsManualSrc(Str(r, "src").Trim()))
                    {
                        Segment(at); // lo de antes de este toque se cuenta con el toque anterior
                        hands = at;
                    }
                    switch (k)
                    {
                        case "beat":
                            tracker.Beat(Dbl(r, "bpm", 0), Dbl(r, "kick", 0) > 0, Dbl(r, "lo", -120), Dbl(r, "mi", -120), Dbl(r, "hi", -120), Dbl(r, "ac", 0), 1.0 / 8);
                            break;
                        case "ignora":
                            _ignore[Str(r, "sesion")] = (Dbl(r, "desde", 0), Dbl(r, "hasta", double.MaxValue), (int)Dbl(r, "v", 0));
                            touches++;
                            break;
                        case "visto":
                            pairs.Add((Str(r, "a"), Str(r, "b"), Dbl(r, "sec", 0)));
                            touches++;
                            break;
                        case "reporte":
                            touches++;
                            if (Str(r, "what") == "no_pega") noFit.Add((Str(r, "a"), Str(r, "b"), PrintOf(r)));
                            break;
                        case "strip":
                            touches++;
                            if (Str(r, "label") == "Crossfade") { Segment(Dbl(r, "ms", since)); xf = Dbl(r, "v", xf); }
                            else if (Str(r, "page") is ['M', >= '1' and <= '4'] mp && (int)Dbl(r, "strip", 0) is >= 1 and <= 6 and var ms1)
                                duo[(mp[1] - '1') * 6 + ms1 - 1]++;
                            break;
                        case "snap":
                            Segment(Dbl(r, "ms", since));
                            xf = Dbl(r, "xf", xf);
                            break;
                        case "golpe":
                            Segment(Dbl(r, "ms", since));
                            xf = Dbl(r, "to", 1) >= 2 ? 127 : 0;
                            break;
                        case "like":
                            touches++;
                        {
                            var sign = (int)Dbl(r, "v", 0);
                            if (skip.V != 0 && sign == skip.V && at >= skip.From && at <= skip.To) break;
                            votes.Add((Str(r, "a"), Str(r, "b"), sign * VoteWeight(sign, Str(r, "src"), (int)Dbl(r, "n", 1)), PrintOf(r)));
                        }
                            break;
                        case "emergencia":
                            if (Str(r, "what") == "drop") rescues.Add(((int)Dbl(r, "id", 0), false));
                            break;
                        case "derrota":
                            if (Str(r, "why") == "quitado enseguida" && Dbl(r, "afterMs", 9999) < 1000) break; // t131: era la misma tanda de REC
                            rescues.Add(((int)Dbl(r, "id", 0), true));
                            break;
                        case "pagereset":
                        case "allreset":
                        case "colorreset":
                        case "blend":
                            touches++;
                            break;
                        case "load":
                            if (r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False) break;
                            var deck = r.TryGetProperty("deck", out var d) && d.TryGetInt32(out var di) ? di : 0;
                            var key = r.TryGetProperty("key", out var kk) ? kk.GetString() ?? "" : "";
                            if (key.Length == 0 && r.TryGetProperty("preset", out var pp)) key = pp.GetString() ?? "";
                            var src = r.TryGetProperty("src", out var ss) ? ss.GetString() ?? "" : "";
                            var bpm = r.TryGetProperty("bpm", out var bb) && bb.TryGetDouble(out var bd) ? bd : 0;
                            var ms = r.TryGetProperty("ms", out var mm) && mm.TryGetDouble(out var md) ? md : 0;
                            loads.Add((deck, key, src, bpm, ms));
                            Segment(ms);
                            if (deck is 1 or 2) shown[deck] = key;
                            if (IsManualSrc(src.Trim())) touches++;
                            break;
                    }
                }
                catch { /* línea cortada al cerrar: se ignora */ }
            }
        }
        if (touches == 0)
        {
            SessionsSkipped++;
            return;
        }
        SessionsUsed++;
        var feeder = new Feeder(this);
        foreach (var l in loads) feeder.Load(l.deck, l.key, l.src, l.bpm, l.ms);
        feeder.Flush();
        foreach (var p in pairs) AddPair(p.A, p.B, p.Sec);
        foreach (var v in votes) AddVote(v.A, v.B, v.V, v.M);
        foreach (var v in noFit) AddMusicVote(v.A, v.B, -1.5, v.M);
        foreach (var e in rescues) AddEmergency(e.Id, e.Fail);
        lock (_lock) for (var i = 0; i < duo.Length; i++) _duoUse[i] += duo[i];
    }

    // ------------------------------------------------------------------ consulta

    /// <summary>Presets que se caen a menudo: fuera del automático (salvo que no quede otra cosa).</summary>
    public bool IsBanned(string keyOrName)
    {
        lock (_lock)
        {
            if (!_stats.TryGetValue(NameOf(keyOrName), out var s)) return false;
            if (s.Crashes >= 3 && s.Crashes * 3 >= s.Picks) return true;
            return s.Rejects >= 3 && s.Picks == 0;
        }
    }

    /// <summary>Puntuación (≈0–3) de un preset para el BPM que suena. Más = más tuyo.</summary>
    public double Score(string keyOrName, double bpm)
    {
        var name = NameOf(keyOrName);
        var band = BandOf(bpm);
        lock (_lock)
        {
            var score = 1.0;
            if (_stats.TryGetValue(name, out var s))
            {
                if (band >= 0) score += 0.35 * Math.Log(1 + s.PicksBand[band]);
                score += 0.15 * Math.Log(1 + s.Picks);
                score -= 0.6 * Math.Min(3, s.Rejects);
                score += 0.8 * Math.Clamp(s.Votes, -3, 3);
                score -= 1.2 * Math.Min(3, s.Crashes);
            }
            if (band >= 0 && _bandTotal[band] >= 5)
                score += 0.8 * _packBand[band].GetValueOrDefault(PackOf(name)) / (double)_bandTotal[band];
            return score;
        }
    }

    public string Summary()
    {
        lock (_lock)
        {
            var banned = _stats.Where(kv => kv.Value.Crashes >= 3 && kv.Value.Crashes * 3 >= kv.Value.Picks ||
                                            kv.Value.Rejects >= 3 && kv.Value.Picks == 0)
                .Select(kv => Path.GetFileNameWithoutExtension(kv.Key)).Take(8).ToList();
            var packs = new List<string>();
            for (var b = 0; b < Bands; b++)
            {
                if (_bandTotal[b] < 5) continue;
                var top = _packBand[b].OrderByDescending(kv => kv.Value).Take(2).Select(kv => kv.Key.Replace("Guerrilla ", ""));
                packs.Add($"{BandLabel(b)}: {string.Join(", ", top)}");
            }
            return $"{SessionsUsed} sesiones con toques ({SessionsSkipped} sin tocar, ignoradas), {_stats.Count} presets, {_pairs.Count(p => p.Value.Seconds >= 20)} parejas de más de 20 s, {_pairs.Sum(p => Math.Abs(p.Value.Votes)) + _stats.Sum(s => Math.Abs(s.Value.Votes)):0} votos ({MusicVotes} con su música)" +
                   (packs.Count > 0 ? " · packs por BPM → " + string.Join(" · ", packs) : "") +
                   (banned.Count > 0 ? " · fuera por caerse o quitarlos: " + string.Join(", ", banned) : "");
        }
    }
}
