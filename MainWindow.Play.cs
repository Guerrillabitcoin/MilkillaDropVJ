using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t128: PLAY (y MACRO) como instrumento. Lo que hace depende de cómo tocas y de cómo va la canción:
///  · un toque      → golpe de zoom y color al momento (antes el primero no hacía nada)
///  · a ritmo       → cada toque seguido empuja más y sube el brillo
///  · dos muy rápidos (menos de 220 ms) → distorsión fuerte de 2 compases
///  · redoble       → la distorsión crece con cada toque y, al parar, se suelta en el «1»
///  · en un drop    → todo con más fuerza
///  · t132: a ritmo, además, un efecto que va entrando y que elige la música: onda, caleido, infinito, mosaico o rebanadas.
///    Cada 8 toques cambia a otro que también pegue. Al parar, se va en un compás.
/// Con toques rápidos no se sube el brillo: serían destellos. Ahí el efecto es de forma.
/// </summary>
public partial class MainWindow
{
    private const int PlayFastMs = 220;
    /// <summary>Por debajo de esto serían más de tres destellos por segundo: sin brillo.</summary>
    private const int PlayLightMs = 340;
    private const int DropBoostBars = 8;
    private long _playLast;
    private int _playRun, _playFast;
    private string _playWhat = "ritmo a mano";
    private long _dropTick;
    private readonly Racha _racha = new(); // t129

    private bool InDrop => _dropTick != 0 && Environment.TickCount64 - _dropTick < DropBoostBars * BarMs(out _);

    private void PlayHit()
    {
        var now = Environment.TickCount64;
        var gap = now - _playLast;
        _playLast = now;
        var bar = BarMs(out _);
        if (gap > Math.Max(VoteGapMs, bar * 0.6)) { _playRun = 0; _playFast = 0; if (gap > 2 * bar) CierraRacha(); }
        _playRun++;
        _playFast = gap < PlayFastMs ? _playFast + 1 : 0;
        // t129: tocar a tiempo sube la fuerza; perder el ritmo la devuelve a su sitio
        var st0 = _clock?.State ?? default;
        if (st0.HasTempo && st0.Signal && st0.Confidence >= 0.5)
        {
            var before = _racha.Ahora;
            _racha.Toque(st0.BeatPhase(BeatClockAnalyzer.NowMs()));
            if (_racha.Ahora < before && before >= 8) ApuntaRacha(before);
        }
        var k = (InDrop ? 1.4 : 1.0) * (1 + Math.Min(_racha.Ahora, 16) * 0.025);
        var calm = _autoQuietBars >= AutoHoldQuietBars; // tramo sin bombo: en vez de golpe, un resplandor largo

        if (_playFast == 0)
        {
            var hit = Math.Min(1, (0.50 + 0.07 * (_playRun - 1)) * k);
            var light = _playRun > 1 && gap < PlayLightMs ? 0 : Math.Min(1, (0.25 + 0.10 * (_playRun - 1)) * k);
            GpuMixer.NoteTap(false, (float)Math.Min(1, calm ? hit * 0.6 : hit), (float)light, calm ? 900 : 260);
            if (_playRun >= 2) PlayTramo(k, bar, calm);
            _playWhat = (_playRun >= 2 ? PlayNames[_playFx] : calm ? "resplandor" : _playRun == 1 ? "golpe" : "a ritmo, cada vez más") + (_racha.Ahora >= 4 ? $" · racha ×{_racha.Ahora}" : "");
            return;
        }
        GpuMixer.NoteTap(false, (float)Math.Min(1, 0.5 * k), 0f);
        if (_playFast == 1)
        {
            // t132: el doble no siempre es la distorsión líquida: en calma, infinito; con muchos agudos, rebanadas
            var m = _musicNow.Print;
            var alt = calm ? 3 : m.Ok && m.High > PlayBright ? 5 : 0;
            if (alt != 0 && _playLastDouble != alt)
            {
                _playLastDouble = alt;
                _playFx = alt;
                GpuMixer.PlayFx(alt, (float)Math.Min(1, 0.85 * k), alt == 5 ? 9 : 6, bar / 4, 2 * bar);
                _playWhat = "doble: " + PlayNames[alt];
                _rec?.Write("playfx", new() { ["fx"] = PlayNames[alt], ["por"] = "doble", ["bass"] = Math.Round(m.Low, 1), ["high"] = Math.Round(m.High, 1) });
                return;
            }
            _playLastDouble = 0;
            GpuMixer.PlayFxOff(); // que no se sumen dos deformaciones
            GpuMixer.Distort((float)Math.Min(1, 0.62 * k), 2 * bar);
            _playWhat = "doble: distorsión";
            return;
        }
        GpuMixer.PlayFxOff();
        // redoble: crece; si paras, acaba en el próximo «1» (o en un compás si no hay reloj)
        var st = _clock?.State ?? default;
        var toOne = st.HasTempo && st.Signal ? st.MsUntilNext(ClockUnit.Bar, BeatClockAnalyzer.NowMs()) : bar;
        if (toOne < 250) toOne += bar;
        GpuMixer.Distort((float)Math.Min(1, (0.55 + 0.06 * _playFast) * k), toOne);
        _playWhat = "redoble: la distorsión crece";
    }

    // ------------------------------------------------------------------ t132: qué efecto pega con lo que suena

    private static readonly string[] PlayNames = { "", "onda", "caleido", "infinito", "mosaico", "rebanadas" };
    /// <summary>Agudos y graves respecto a los medios (dB). Medido en sus sesiones: techno −9 y +9; Ben Böhmer −14 y +7; psytrance −11 y +4.</summary>
    private const double PlayBright = -9.5, PlayBassy = 6;
    private const int PlayFxTaps = 8;
    private int _playFx, _playLastDouble;
    private readonly List<int> _playRecent = new();

    private static int[] PlayFamily(bool calm, bool drop, in MusicPrint m, out string why)
    {
        if (calm) { why = "calma"; return new[] { 3, 2 }; }
        if (drop) { why = "drop"; return new[] { 1, 5, 4 }; }
        if (m.Ok && m.High > PlayBright) { why = "agudos"; return new[] { 5, 4, 2 }; }
        if (m.Ok && m.Low > PlayBassy) { why = "graves"; return new[] { 1, 3, 4 }; }
        why = "melodía";
        return new[] { 2, 4, 1, 3 };
    }

    /// <summary>Tocando a ritmo: elige el efecto al empezar y cada 8 toques; el que haga más que no sale. La cantidad crece con los toques.</summary>
    private void PlayTramo(double k, double bar, bool calm)
    {
        var step = (_playRun - 2) % PlayFxTaps;
        if (step == 0 || _playFx == 0)
        {
            var m = _musicNow.Print;
            var fam = PlayFamily(calm, InDrop, m, out var why);
            _playFx = fam.OrderBy(f => _playRecent.LastIndexOf(f)).First();
            _playRecent.Add(_playFx);
            if (_playRecent.Count > 12) _playRecent.RemoveAt(0);
            _rec?.Write("playfx", new() { ["fx"] = PlayNames[_playFx], ["por"] = why, ["n"] = _playRun, ["bass"] = Math.Round(m.Low, 1), ["high"] = Math.Round(m.High, 1) });
        }
        var amount = Math.Min(1, (0.35 + 0.09 * step) * k);
        var n = _playFx switch { 2 => 4 + 2 * (_playRun / PlayFxTaps % 3), 4 => step >= 4 ? 3 : 2, _ => 9 };
        GpuMixer.PlayFx(_playFx, (float)amount, n, bar / 4, Math.Max(VoteGapMs, bar * 0.6));
    }

    private void CierraRacha() { if (_racha.Ahora >= 8) ApuntaRacha(_racha.Ahora); _racha.Corta(); }
    private void ApuntaRacha(int n) => _rec?.Write("racha", new() { ["n"] = n, ["mejor"] = _racha.Mejor });

    /// <summary>Vuelve el bombo tras un tramo sin él: distorsión que se apaga sola en 8 compases.
    /// El medidor de «ácido» aún no distingue bien un 303, así que solo se apunta («ac», «acid»); la fuerza es fija.</summary>
    private void DropHit(int quietBars)
    {
        var acid = _musicNow.Print.Acid;
        var real = quietBars >= AutoDropQuietBars;
        if (real) _dropTick = Environment.TickCount64;
        var amount = real ? 0.45 : 0.18;
        GpuMixer.DistortDrop((float)amount, (real ? DropBoostBars : 2) * BarMs(out _));
        _rec?.Write("drophit", new() { ["quiet"] = quietBars, ["acid"] = Math.Round(acid, 2), ["amount"] = Math.Round(amount, 2) });
    }
}
