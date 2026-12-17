using System.Text.Json;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t128: cómo suena la música ahora, en cinco números: tempo, bombo, graves, agudos y barrido ácido.
/// Sirve para que un voto valga sobre todo para música parecida: lo que gusta en techno no tiene por qué gustar en rap.
/// </summary>
public readonly record struct MusicPrint(double Bpm, double Kick, double Low, double High, double Acid, bool Ok)
{
    /// <summary>0 = nada que ver, 1 = igual. Low y High van en dB respecto a los medios, así no depende del volumen.</summary>
    public double Like(in MusicPrint o)
    {
        if (!Ok || !o.Ok) return 0;
        var a = Math.Log2(Math.Max(40, Bpm) / Math.Max(40, o.Bpm)) * 3.2;
        var b = (Kick - o.Kick) * 1.2;   // en el mismo tema hay partes sin bombo: pesa poco
        var c = (Low - o.Low) / 9;
        var d = (High - o.High) / 11;
        return Math.Exp(-0.5 * (a * a + b * b + c * c + d * d) / (0.85 * 0.85));
    }

    public Dictionary<string, object?> ToDict() => new()
    {
        ["bpm"] = Math.Round(Bpm, 1), ["kick"] = Math.Round(Kick, 2), ["low"] = Math.Round(Low, 1),
        ["high"] = Math.Round(High, 1), ["acid"] = Math.Round(Acid, 2)
    };
}

/// <summary>Sigue la música beat a beat (media de unos 8 compases). Lo escribe el hilo de audio y lo lee la interfaz.</summary>
public sealed class MusicTracker
{
    private readonly object _lock = new();
    private double _bpm, _kick, _lo, _mi, _hi, _acid;
    private int _n;

    public void Beat(BeatInfo b) => Beat(b.Bpm, b.Kick, b.LowDb, b.MidDb, b.HighDb, b.Acid, 1.0 / 32);

    public void Beat(double bpm, bool kick, double lo, double mi, double hi, double acid, double rate)
    {
        if (lo < -100 && mi < -100) return; // silencio
        lock (_lock)
        {
            _n++;
            var k = Math.Max(rate, 1.0 / _n);
            _bpm += (bpm - _bpm) * k;
            _kick += ((kick ? 1 : 0) - _kick) * k;
            _lo += (lo - _lo) * k; _mi += (mi - _mi) * k; _hi += (hi - _hi) * k;
            _acid += (acid - _acid) * Math.Max(k, 1.0 / 12); // el ácido se mira más de cerca
        }
    }

    public MusicPrint Print
    {
        get { lock (_lock) return new MusicPrint(_bpm, _kick, _lo - _mi, _hi - _mi, _acid, _n >= 4 && _bpm > 40); }
    }

    /// <summary>Canción nueva: lo anterior cuenta poco.</summary>
    public void NewSong() { lock (_lock) _n = Math.Min(_n, 4); }

    public static MusicPrint From(JsonElement e)
    {
        double D(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        return new MusicPrint(D("bpm"), D("kick"), D("low"), D("high"), D("acid"), D("bpm") > 40);
    }
}

/// <summary>t128: ¿hay alguien mirando? Se deduce de cuánto hace que no tocas nada.</summary>
public static class Attention
{
    public const double FullSeconds = 90, GoneSeconds = 300;
    /// <summary>1 = seguro que miras, 0 = seguramente no. Entre 90 s y 5 min baja poco a poco.</summary>
    public static double Of(double secondsSinceHands) =>
        secondsSinceHands <= FullSeconds ? 1 : secondsSinceHands >= GoneSeconds ? 0
        : 1 - (secondsSinceHands - FullSeconds) / (GoneSeconds - FullSeconds);

    /// <summary>Segundos «vistos» de un tramo, sabiendo cuándo fue el último toque (todo en ms).</summary>
    public static double Seen(double fromMs, double toMs, double handsMs)
    {
        double s = 0;
        for (var t = fromMs; t < toMs; t += 5000)
        {
            var end = Math.Min(t + 5000, toMs);
            s += (end - t) / 1000 * Of(((t + end) / 2 - handsMs) / 1000);
        }
        return s;
    }
}
