using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MilkillaDropVJ.Services;

/// <summary>Un punto de una frase: en el tiempo T (en beats, desde el «1»), la barra Fx del deck D vale V. D = 0 es el crossfade. V = -1: suelta, vuelve a su sitio.</summary>
public readonly record struct FraseNota(double T, int D, int Fx, int V);

/// <summary>
/// t129: una frase es lo que has tocado con los faders, guardado en beats y no en segundos: se puede repetir a otro tempo,
/// con otros visuales y en otra sesión.
/// </summary>
public sealed class Frase
{
    public int Id;
    public string Nombre = "", Origen = "", Fecha = "";
    public double Beats = 4;
    public double Puntos;
    public int Veces;
    public MusicPrint Music;
    public List<FraseNota> Notas = new();

    public IEnumerable<(int D, int Fx)> Pistas => Notas.Select(n => (n.D, n.Fx)).Distinct();

    /// <summary>t130: en vez de una barra, un pad de preset (V = pad 0-63). Se guarda la posición y no el preset: suena con la hoja que tengas puesta.</summary>
    public const int PadFx = -2;
    public bool TienePads => Notas.Any(n => n.Fx == PadFx);
    public bool TieneFaders => Notas.Any(n => n.Fx != PadFx && n.D != 0);

    /// <summary>Pads que tocan entre dos posiciones (la segunda incluida). Da la vuelta si la frase se repite.</summary>
    public IEnumerable<FraseNota> PadsEntre(double de, double a)
    {
        if (a <= de) yield break;
        foreach (var n in Notas)
        {
            if (n.Fx != PadFx) continue;
            var t = n.T;
            while (t <= de) t += Beats;
            if (t <= a) yield return n;
        }
    }

    /// <summary>Valor de una pista en ese instante. null = en su sitio (aún no ha entrado o la has soltado).</summary>
    public double? Valor((int D, int Fx) pista, double pos)
    {
        FraseNota? a = null, b = null;
        foreach (var n in Notas)
        {
            if (n.D != pista.D || n.Fx != pista.Fx) continue;
            if (n.T <= pos) a = n;
            else { b = n; break; }
        }
        if (a is not { } p || p.V < 0) return null;
        if (b is { V: >= 0 } q && q.T - p.T is > 0 and <= 0.5) return p.V + (q.V - p.V) * (pos - p.T) / (q.T - p.T); // el dedo se deslizaba
        return p.V; // el dedo estaba quieto
    }
}

/// <summary>Apunta lo que tocas y lo convierte en una frase de 1, 2, 4 u 8 compases.</summary>
public sealed class FraseGrabadora
{
    public const double MaxBeats = 32;
    private readonly List<FraseNota> _n = new();
    private readonly Dictionary<(int, int), (double T, int V)> _last = new();
    private double _pos, _tick;
    private bool _on;

    public int Cuenta => _n.Count(x => x.V >= 0);
    public int Pistas => _last.Count;
    /// <summary>t130: melodía de pads: 8 golpes o más con 3 pads distintos.</summary>
    public bool Melodia => _n.Count(x => x.Fx == Frase.PadFx) >= 8 && _n.Where(x => x.Fx == Frase.PadFx).Select(x => x.V).Distinct().Count() >= 3;
    public bool Grabando => _on;
    public double Dura => _n.Count < 2 ? 0 : _n[^1].T - _n[0].T;

    public void Empieza(double beatInBar, double nowMs) { _n.Clear(); _last.Clear(); _pos = beatInBar; _tick = nowMs; _on = true; }
    public void Olvida() { _on = false; _n.Clear(); _last.Clear(); }

    /// <param name="beatMs">lo que dura un beat ahora</param>
    public void Nota(int deck, int fx, int v, double nowMs, double beatMs)
    {
        if (!_on) return;
        _pos += (nowMs - _tick) / beatMs;
        _tick = nowMs;
        if (_pos > MaxBeats) return;
        var k = (deck, fx);
        if (fx != Frase.PadFx && _last.TryGetValue(k, out var l) && v >= 0 && l.V >= 0 && (Math.Abs(v - l.V) < 2 && _pos - l.T < 0.25 || Math.Abs(v - l.V) < 5 && _pos - l.T < 0.08)) return; // temblor del dedo
        _last[k] = (_pos, v);
        _n.Add(new(Math.Round(_pos, 3), deck, fx, v));
    }

    public Frase? Termina(string origen, MusicPrint music)
    {
        _on = false;
        if (_n.Count == 0) return null;
        var end = _n[^1].T + 0.25;
        double beats = end <= 4 ? 4 : end <= 8 ? 8 : end <= 16 ? 16 : 32;
        return new Frase { Origen = origen, Beats = beats, Music = music, Notas = _n.OrderBy(x => x.T).ToList() };
    }
}

/// <summary>milkilla\frases\frases.json. Si el archivo no se entiende no se toca.</summary>
public sealed class FrasesStore
{
    public const int Max = 200;
    public readonly List<Frase> Todas = new();
    private readonly string _path;
    private bool _broken;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    public FrasesStore(string path) { _path = path; Load(); }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? throw new FormatException("no es una lista de frases");
            foreach (var o in (root["frases"] as JsonArray ?? new()).OfType<JsonObject>())
            {
                double D(string k) => o[k] is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0;
                var f = new Frase
                {
                    Id = (int)D("id"), Nombre = o["nombre"]?.ToString() ?? "", Origen = o["origen"]?.ToString() ?? "", Fecha = o["fecha"]?.ToString() ?? "",
                    Beats = Math.Clamp(D("beats"), 4, FraseGrabadora.MaxBeats), Puntos = D("puntos"), Veces = (int)D("veces")
                };
                if (o["music"] is JsonObject m) using (var doc = JsonDocument.Parse(m.ToJsonString())) f.Music = MusicTracker.From(doc.RootElement);
                foreach (var n in (o["notas"] as JsonArray ?? new()).OfType<JsonArray>())
                    if (n.Count == 4) f.Notas.Add(new((double)n[0]!, (int)(double)n[1]!, (int)(double)n[2]!, (int)(double)n[3]!));
                if (f.Notas.Count > 0) Todas.Add(f);
            }
        }
        catch (Exception ex) { _broken = true; Todas.Clear(); MilkillaLog.Write("frases: no entiendo el archivo y no lo toco: " + ex.Message); }
    }

    public void Add(Frase f)
    {
        f.Id = Todas.Count == 0 ? 1 : Todas.Max(x => x.Id) + 1;
        f.Fecha = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Todas.Add(f);
        // t131: cada origen tiene su cupo; si no, lo que tocas sin querer echa a lo bueno
        foreach (var (o, cupo) in new[] { ("suelta", 50), ("piano", 80) })
            while (Todas.Count(x => x.Origen == o) > cupo)
            {
                var l = Todas.Where(x => x.Origen == o).ToList();
                Todas.Remove(l.Take(l.Count - 8).OrderBy(x => x.Puntos).ThenBy(x => x.Id).First());
            }
        while (Todas.Count > Max) Todas.Remove(Todas.Take(Todas.Count - 20).OrderBy(x => x.Puntos).ThenBy(x => x.Id).First()); // las 20 últimas no se tocan
        Save();
    }

    public void Save()
    {
        if (_broken) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var arr = new JsonArray();
            foreach (var f in Todas)
            {
                var notas = new JsonArray();
                foreach (var n in f.Notas) notas.Add(new JsonArray(n.T, (double)n.D, (double)n.Fx, (double)n.V));
                arr.Add(new JsonObject
                {
                    ["id"] = f.Id, ["nombre"] = f.Nombre, ["origen"] = f.Origen, ["fecha"] = f.Fecha, ["beats"] = f.Beats, ["puntos"] = f.Puntos, ["veces"] = f.Veces,
                    ["music"] = JsonNode.Parse(JsonSerializer.Serialize(f.Music.ToDict(), Json)), ["notas"] = notas
                });
            }
            var root = new JsonObject
            {
                ["version"] = 1, ["leyenda"] = "notas = [beat desde el 1, deck (0 = crossfade), barra (-2 = pad de preset), valor 0-127 (-1 = suelta) o número de pad]", ["frases"] = arr
            };
            JsonPersist.SaveAtomic(_path, root.ToJsonString(Json));
        }
        catch (Exception ex) { MilkillaLog.Write("frases: no se pudo guardar: " + ex.Message); }
    }

    /// <summary>Para el automático: una que te gustó con música parecida. Nunca una con puntos negativos, y pocas veces la última que salió.</summary>
    public Frase? Elige(MusicPrint now, int last, Func<double> azar)
    {
        var l = Todas.Where(f => f.TieneFaders && f.Puntos >= 0 && f.Id != last)
                     .Select(f => (F: f, W: (f.Origen == "piano" ? 1.0 : 0.35) * (1 + f.Puntos) * (0.15 + f.Music.Like(now)))).ToList();
        var sum = l.Sum(x => x.W);
        if (sum <= 0) return null;
        var r = azar() * sum;
        foreach (var (f, w) in l) { r -= w; if (r <= 0) return f; }
        return l[^1].F;
    }
}

/// <summary>t129: racha de toques a tiempo. Aprende cuánto te retrasas tú (auriculares, reflejos) y mide respecto a eso.</summary>
public sealed class Racha
{
    private double _c = Math.Cos(2 * Math.PI * 0.4), _s = Math.Sin(2 * Math.PI * 0.4); // medio retraso típico suyo: 0,2 beats
    private int _n;
    public int Ahora { get; private set; }
    public int Mejor { get; private set; }

    /// <param name="phase">fase dentro del beat, 0..1. Vale tocar en el golpe o justo en medio.</param>
    /// <returns>desvío en beats (0 = clavado)</returns>
    public double Toque(double phase)
    {
        var p = phase * 2 % 1;
        var off = Math.Atan2(_s, _c) / (2 * Math.PI);
        var d = p - off;
        d -= Math.Round(d);
        var dev = d / 2;
        if (Math.Abs(dev) <= 0.11) Ahora++;
        else if (Math.Abs(dev) > 0.17) Ahora = 0;
        Mejor = Math.Max(Mejor, Ahora);
        var k = Math.Max(0.06, 1.0 / (++_n + 3));
        _c += (Math.Cos(2 * Math.PI * p) - _c) * k;
        _s += (Math.Sin(2 * Math.PI * p) - _s) * k;
        return dev;
    }

    public void Corta() => Ahora = 0;
}
