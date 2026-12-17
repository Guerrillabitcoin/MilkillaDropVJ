using System.Diagnostics;

namespace MilkillaDropVJ.Services;

/// <summary>Unidades de cuantización / reloj.</summary>
public enum ClockUnit { Beat = 1, Bar = 2, Phrase = 3 }

/// <summary>Un beat ya evaluado (con presencia de bombo y energías medias del beat).</summary>
public sealed record BeatInfo(
    double TimeMs, int BeatInBar, int BarInPhrase, long PhraseCount, bool PhraseStart, bool AutoDownbeat,
    double Bpm, double Confidence, bool Kick, float LowDb, float MidDb, float HighDb, float Onset)
{
    /// <summary>t128: cuánto se mueven los medios (octavas por segundo). Sin calibrar: solo se apunta.</summary>
    public float Acid { get; init; }
}

/// <summary>Foto del reloj para la UI, el strobe a tempo y la cuantización.</summary>
public readonly record struct ClockState(
    bool Signal, double Bpm, double Confidence, bool Locked, bool BarsAligned,
    int BeatInBar, int BarInPhrase, long PhraseCount, int PhraseBars,
    double LastBeatMs, double PeriodMs, bool Kick)
{
    public bool HasTempo => Bpm > 0 && PeriodMs > 0;

    /// <summary>Fase dentro del beat actual (0..1) en el instante nowMs.</summary>
    public double BeatPhase(double nowMs)
    {
        if (!HasTempo) return 0;
        var p = (nowMs - LastBeatMs) / PeriodMs;
        return p - Math.Floor(p);
    }

    /// <summary>Beats transcurridos (enteros) desde el último beat contado hasta nowMs.</summary>
    private int BeatsSinceLast(double nowMs) => !HasTempo ? 0 : Math.Max(0, (int)Math.Floor((nowMs - LastBeatMs) / PeriodMs));

    /// <summary>Fase dentro del compás (0..1).</summary>
    public double BarPhase(double nowMs)
    {
        if (!HasTempo) return 0;
        var beats = (BeatInBar + BeatsSinceLast(nowMs)) % 4 + BeatPhase(nowMs);
        return beats / 4.0;
    }

    /// <summary>Milisegundos hasta el siguiente beat / compás / frase.</summary>
    public double MsUntilNext(ClockUnit unit, double nowMs)
    {
        if (!HasTempo) return 0;
        var since = BeatsSinceLast(nowMs);
        var frac = BeatPhase(nowMs);
        var toNextBeat = (1 - frac) * PeriodMs;
        if (unit == ClockUnit.Beat) return toNextBeat;
        var beatIdx = (BeatInBar + since) % 4;           // beat en el que estamos
        if (unit == ClockUnit.Bar)
            return toNextBeat + (3 - beatIdx) * PeriodMs;
        long pos = (long)BarInPhrase * 4 + BeatInBar + since;  // beat dentro de la frase
        var total = Math.Max(1, PhraseBars) * 4L;
        var idx = pos % total;
        return toNextBeat + (total - 1 - idx) * PeriodMs;
    }
}

/// <summary>
/// t100: núcleo del reloj musical de Milkilla VJ (sin audio ni WPF, se puede probar con audio sintético).
/// Entra audio mono; sale BPM, fase del beat, compases (de 4) y frases (de 8/16/32 compases).
///  · Bandas: bombo (&lt;120 Hz), medios (200–2000 Hz), agudos (&gt;6 kHz). Una trama cada ~5 ms.
///  · Onsets: subida de energía (log) en cada banda, con el bombo pesando más.
///  · Tempo: autocorrelación de los onsets de los últimos 8 s + armónicos + preferencia por 140 BPM.
///  · Fase: rejilla de beats corregida con los 8 beats anteriores (PLL suave).
///  · Compases: el «1» se fija a mano (botón) o solo cuando vuelve el bombo tras ≥2 compases sin él (drop).
/// </summary>
public sealed class BeatClockAnalyzer
{
    private readonly object _gate = new();
    private readonly int _sr;
    private readonly int _hop;
    private readonly double _fps;

    private readonly Biquad _lp1, _lp2, _mHp, _mLp, _hHp;
    private double _accLow, _accMid, _accHigh, _accFull;
    // t128: barrido de los medios
    private readonly AcidMeter _acid;
    /// <summary>Movimiento de los medios, en bruto.</summary>
    public float AcidNow => _acid.Value;
    private int _accN;

    private readonly int _ringLen;
    private readonly float[] _odf;
    private readonly float[] _odfS;
    private readonly float[] _bodf;     // onsets del bombo (para la fase)
    private readonly float[] _bodfS;
    private readonly float[] _lowDb;    // nivel de graves por trama
    private long _signalStartFrame = -1;    // primera trama con señal tras un silencio
    private bool _alignFromStart = true;    // al coger tempo, contar compases desde la entrada de la música
    private double _kickDbRef = double.NaN, _kickFluxRef = double.NaN;
    private double _lastKickDbRef = double.NaN;
    /// <summary>Compensación fija del retraso del detector (ms) medida con la prueba sintética.</summary>
    public double DetectorLatencyMs { get; set; } = 7;
    private long _frame = -1;           // última trama completa
    private double _lastFrameMs;
    private double _logLow1, _logLow2, _logMid1, _logMid2, _logHigh1, _logHigh2;
    private int _silentFrames = 100000;

    // tempo
    private double _periodFrames;       // 0 = sin tempo
    private double _bpm;
    private double _conf;
    private int _sinceTempo;
    private double _candBpm;
    private int _candCount;
    private double _holdUntilMs;        // tap: tempo restringido ±4 % hasta este instante
    private double _holdBpm;
    private readonly double[] _ac;

    // fase
    private double _nextBeatFrame = -1;
    private double _lastBeatMs;
    private int _beatInBar = 3;
    private int _barInPhrase = -1;
    private long _phraseCount;
    private bool _barsAligned;
    private int _noKickRun;
    private int _beatsSinceAuto = 1000;
    private bool _lastKick;
    private double _silenceSinceMs = -1;
    private bool _wasSilent = true;

    // energías del beat en curso
    private double _bLow, _bMid, _bHigh, _bOnset;
    private int _bN;

    // beats emitidos pendientes de evaluar el bombo (≈ 4 tramas después)
    private readonly Queue<(double frame, BeatInfo info)> _pending = new();

    public int PhraseBars { get; set; } = 16;
    public bool TempoLocked { get; set; }
    public double MinBpm { get; set; } = 85;
    public double MaxBpm { get; set; } = 185;
    public double PreferredBpm { get; set; } = 140;

    /// <summary>Se dispara (en el hilo que llama a Process) con cada beat ya evaluado.</summary>
    public event Action<BeatInfo>? BeatDetected;

    // t126: golpes de hi-hat y caja para las luces (amplitud de cada banda frente a su media reciente)
    private double _aHi, _hiSlow, _miSlow, _hitMidPeak;
    private double _hatMs = -1e9, _snareMs = -1e9;
    private int _hitWait = -1; // tramas que faltan para decidir si el golpe de agudos era una caja
    /// <summary>Hi-hat (false) o caja (true). Se llama en el hilo de audio: el que escucha debe ser muy rápido.</summary>
    public event Action<bool>? Hit;

    /// <summary>Graves y agudos (0..1) respecto a su pico reciente, unas 187 veces por segundo. Hilo de audio.</summary>
    public event Action<float, float>? Levels;
    private double _loPk, _hiPk, _loEnv, _hiEnv;

    private void TrackLevels(double eLow, double eHigh, bool on)
    {
        var lo = on ? Math.Sqrt(eLow) : 0;
        var hi = on ? Math.Sqrt(eHigh) : 0;
        _loPk = Math.Max(Math.Max(lo, _loPk * 0.9996), 0.01);  // el pico baja a la mitad en unos 9 s
        _hiPk = Math.Max(Math.Max(hi, _hiPk * 0.9996), 0.003);
        var l = lo / _loPk;
        var h = hi / _hiPk;
        _loEnv = l > _loEnv ? l : _loEnv * 0.955;              // baja en unos 100 ms
        _hiEnv = h > _hiEnv ? h : _hiEnv * 0.94;
        Levels?.Invoke((float)(_loEnv * _loEnv), (float)(_hiEnv * _hiEnv));
    }

    private void DetectHits(double eMid, double eHigh, bool on, double ms)
    {
        var hi = Math.Sqrt(eHigh);
        var mi = Math.Sqrt(eMid);
        if (on && hi > 0.002 && hi > _aHi * 1.25 && hi > _hiSlow * 1.6 && ms - _hatMs > 95)
        {
            _hatMs = ms;
            _hitWait = 2;
            _hitMidPeak = 0;
            Hit?.Invoke(false);
        }
        if (_hitWait >= 0)
        {
            // caja o palmada: con los agudos saltan también los medios (se mira unos 10 ms)
            _hitMidPeak = Math.Max(_hitMidPeak, mi / (_miSlow + 1e-6));
            if (_hitWait-- == 0 && _hitMidPeak > 2.1 && ms - _snareMs > 220)
            {
                _snareMs = ms;
                Hit?.Invoke(true);
            }
        }
        _aHi += (hi - _aHi) * 0.5;
        _hiSlow += (hi - _hiSlow) * 0.015; // ≈ 0,35 s
        _miSlow += (mi - _miSlow) * 0.015;
    }

    public BeatClockAnalyzer(int sampleRate)
    {
        _sr = Math.Max(8000, sampleRate);
        _hop = Math.Max(64, (int)Math.Round(_sr / 187.5));
        _fps = _sr / (double)_hop;
        _ringLen = (int)(_fps * 12);
        _odf = new float[_ringLen];
        _odfS = new float[_ringLen];
        _bodf = new float[_ringLen];
        _bodfS = new float[_ringLen];
        _lowDb = new float[_ringLen];
        _ac = new double[(int)(4 * _fps * 60 / 60.0) + 8];
        _lp1 = Biquad.LowPass(_sr, 120, 0.707);
        _lp2 = Biquad.LowPass(_sr, 120, 0.707);
        _mHp = Biquad.HighPass(_sr, 200, 0.707);
        _mLp = Biquad.LowPass(_sr, 2000, 0.707);
        _hHp = Biquad.HighPass(_sr, 6000, 0.707);
        _acid = new AcidMeter(_sr, _hop);
    }

    public double FramesPerSecond => _fps;
    public int SampleRate => _sr;

    // ------------------------------------------------------------------ entrada

    /// <summary>Procesa audio mono. endTimeMs = instante (ms, reloj monotónico) de la última muestra.</summary>
    public void Process(ReadOnlySpan<float> mono, double endTimeMs)
    {
        List<BeatInfo>? fired = null;
        lock (_gate)
        {
            for (var i = 0; i < mono.Length; i++)
            {
                var x = mono[i];
                if (float.IsNaN(x) || float.IsInfinity(x)) x = 0f;
                var lo = _lp2.Process(_lp1.Process(x));
                var mi = _mLp.Process(_mHp.Process(x));
                var hi = _hHp.Process(x);
                _accLow += lo * lo;
                _accMid += mi * mi;
                _accHigh += hi * hi;
                _acid.Sample(x);
                _accFull += x * x;
                if (++_accN < _hop) continue;
                var remaining = mono.Length - 1 - i;
                var frameMs = endTimeMs - remaining * 1000.0 / _sr;
                Frame(_accLow / _hop, _accMid / _hop, _accHigh / _hop, _accFull / _hop, frameMs, ref fired);
                _accLow = _accMid = _accHigh = _accFull = 0;
                _accN = 0;
            }
        }
        if (fired is null) return;
        foreach (var b in fired)
        {
            try { BeatDetected?.Invoke(b); } catch { }
        }
    }

    private void Frame(double eLow, double eMid, double eHigh, double eFull, double frameMs, ref List<BeatInfo>? fired)
    {
        _frame++;
        _lastFrameMs = frameMs;
        const double eps = 1e-7; // ≈ -70 dB: el ruido de fondo no genera onsets
        var logLow = Math.Log(eLow + eps);
        var logMid = Math.Log(eMid + eps);
        var logHigh = Math.Log(eHigh + eps);

        var lowFlux = Math.Max(0, logLow - _logLow2);
        var midFlux = Math.Max(0, logMid - _logMid2);
        var highFlux = Math.Max(0, logHigh - _logHigh2);
        _logLow2 = _logLow1; _logLow1 = logLow;
        _logMid2 = _logMid1; _logMid1 = logMid;
        _logHigh2 = _logHigh1; _logHigh1 = logHigh;

        var silent = eFull < 2e-7; // ≈ -67 dBFS
        _silentFrames = silent ? _silentFrames + 1 : 0;
        var signal = _silentFrames < _fps * 1.5;

        // ignorar el ruido de fondo: sin señal no hay onsets
        var on = signal && !silent;
        var odf = on ? (float)(lowFlux + 0.35 * midFlux + 0.2 * highFlux) : 0f;
        var bodf = on ? (float)(lowFlux + 0.1 * midFlux) : 0f;
        _odf[Idx(_frame)] = odf;
        _bodf[Idx(_frame)] = bodf;
        _lowDb[Idx(_frame)] = (float)(10 * Math.Log10(eLow + 1e-12));
        if (_frame >= 2)
        {
            _odfS[Idx(_frame - 1)] = 0.25f * _odf[Idx(_frame - 2)] + 0.5f * _odf[Idx(_frame - 1)] + 0.25f * odf;
            _bodfS[Idx(_frame - 1)] = 0.25f * _bodf[Idx(_frame - 2)] + 0.5f * _bodf[Idx(_frame - 1)] + 0.25f * bodf;
        }
        if (on && _signalStartFrame < 0) _signalStartFrame = _frame;
        DetectHits(eMid, eHigh, on, frameMs); // t126
        TrackLevels(eLow, eHigh, on);

        // energías del beat en curso
        _bLow += eLow; _bMid += eMid; _bHigh += eHigh; _bOnset += odf; _bN++;

        if (!signal)
        {
            if (!_wasSilent) _silenceSinceMs = frameMs;
            _wasSilent = true;
            _signalStartFrame = -1;
            _alignFromStart = true;
            _conf = Math.Max(0, _conf - 1.0 / (_fps * 2));
        }

        // tempo cada ~0,5 s
        if (++_sinceTempo >= (int)(_fps / 2))
        {
            _sinceTempo = 0;
            if (signal) EstimateTempo(frameMs);
        }

        // rejilla de beats
        if (_periodFrames > 0 && _nextBeatFrame > 0)
        {
            while (_frame >= _nextBeatFrame)
                EmitGridBeat(signal);
        }

        // evaluar el bombo de los beats emitidos hace ≥4 tramas
        while (_pending.Count > 0 && _frame >= _pending.Peek().frame + 4)
        {
            var (bf, info) = _pending.Dequeue();
            var done = EvaluateBeat(bf, info, signal) with { Acid = _acid.Value };
            (fired ??= new List<BeatInfo>()).Add(done);
        }

        if (signal && _wasSilent)
            _wasSilent = false;
    }

    private int Idx(long f) => (int)(((f % _ringLen) + _ringLen) % _ringLen);

    private bool Valid(long f) => f >= 0 && f <= _frame - 1 && f > _frame - _ringLen + 2;

    private float OdfS(double f)
    {
        var f0 = (long)Math.Floor(f);
        var t = (float)(f - f0);
        var a = Valid(f0) ? _odfS[Idx(f0)] : 0f;
        var b = Valid(f0 + 1) ? _odfS[Idx(f0 + 1)] : 0f;
        return a + (b - a) * t;
    }

    private float BodfS(double f)
    {
        var f0 = (long)Math.Floor(f);
        var t = (float)(f - f0);
        var a = Valid(f0) ? _bodfS[Idx(f0)] : 0f;
        var b = Valid(f0 + 1) ? _bodfS[Idx(f0 + 1)] : 0f;
        return a + (b - a) * t;
    }

    // ------------------------------------------------------------------ tempo

    private void EstimateTempo(double nowMs)
    {
        var end = _frame - 1;
        var avail = _signalStartFrame >= 0 ? end - _signalStartFrame : 0;
        var w = (int)Math.Min(_fps * 8, avail);
        if (w < _fps * 3 || end - w < 0) return;
        var maxLag = Math.Min(_ac.Length - 1, (int)(4 * _fps * 60 / MinBpm) + 4);
        maxLag = Math.Min(maxLag, w - 10);

        // media
        double mean = 0;
        for (var i = 0; i < w; i++) mean += _odfS[Idx(end - i)];
        mean /= w;
        var buf = new double[w];
        double energy = 0;
        for (var i = 0; i < w; i++)
        {
            var v = _odfS[Idx(end - w + 1 + i)] - mean;
            buf[i] = v;
            energy += v * v;
        }
        if (energy < 1e-6) return;
        for (var lag = 1; lag <= maxLag; lag++)
        {
            double s = 0;
            for (var i = lag; i < w; i++) s += buf[i] * buf[i - lag];
            _ac[lag] = s / (w - lag) / (energy / w);
        }

        double AcAt(double lag)
        {
            if (lag < 1 || lag >= maxLag) return 0;
            var l0 = (int)lag;
            var t = lag - l0;
            return _ac[l0] * (1 - t) + _ac[l0 + 1] * t;
        }

        var lo = MinBpm;
        var hi = MaxBpm;
        var holding = nowMs < _holdUntilMs && _holdBpm > 0;
        if (holding) { lo = _holdBpm * 0.96; hi = _holdBpm * 1.04; }
        if (TempoLocked && _bpm > 0) { lo = _bpm * 0.985; hi = _bpm * 1.015; }

        double best = double.MinValue, bestBpm = 0, sum = 0, sum2 = 0;
        var n = 0;
        for (var b = lo; b <= hi + 1e-9; b += 0.1)
        {
            var L = _fps * 60 / b;
            var s = AcAt(L) + AcAt(2 * L) / 2 + AcAt(3 * L) / 3 + AcAt(4 * L) / 4;
            s = Math.Max(0, s);
            var oct = Math.Log2(b / PreferredBpm) / 0.7;
            s *= Math.Exp(-0.5 * oct * oct);
            sum += s; sum2 += s * s; n++;
            if (s > best) { best = s; bestBpm = b; }
        }
        if (n < 3 || bestBpm <= 0) return;
        var m = sum / n;
        var sd = Math.Sqrt(Math.Max(1e-12, sum2 / n - m * m));
        var z = (best - m) / sd;
        var conf = Math.Clamp((z - 1.5) / 3.0, 0, 1);
        if (best <= 0.02) conf = 0;

        if (_periodFrames <= 0)
        {
            if (conf < 0.15) return;
            SetTempo(bestBpm, reacquirePhase: true);
            _conf = conf;
            return;
        }

        _conf = _conf * 0.7 + conf * 0.3;
        TrackHome();
        // Sin bombo (breakdown / build-up) el tempo no cambia: redobles y risers engañan a la autocorrelación.
        if (_noKickRun >= 8) { _candCount = 0; return; }
        var rel = Math.Abs(bestBpm - _bpm) / _bpm;
        if (rel < 0.04)
        {
            // el PLL ya afina el periodo; solo empujar despacio hacia la estimación
            _candCount = 0;
            var target = _fps * 60 / bestBpm;
            _periodFrames += (target - _periodFrames) * 0.05;
            _bpm = _fps * 60 / _periodFrames;
            return;
        }
        if (TempoLocked) return;
        // cambio de tempo: exigir varias estimaciones seguidas (más si es el doble / la mitad)
        if (_candBpm > 0 && Math.Abs(bestBpm - _candBpm) / _candBpm < 0.02) _candCount++;
        else { _candBpm = bestBpm; _candCount = 1; }
        var ratio = bestBpm / _bpm;
        var octave = Math.Abs(ratio - 2) < 0.08 || Math.Abs(ratio - 0.5) < 0.04 ||
                     Math.Abs(ratio - 1.5) < 0.06 || Math.Abs(ratio - 2.0 / 3.0) < 0.03;
        var need = octave ? 10 : 4;
        if (_homeScore >= 24)
        {
            if (Math.Abs(_candBpm - _homeBpm) / _homeBpm < 0.04) need = 3; // vuelve a casa
            else if (FalseRatios.Any(q => Math.Abs(_candBpm / _homeBpm - q) / q < 0.03)) need = 70; // 35 s
        }
        if (_candCount >= need && conf >= 0.25)
        {
            SetTempo(_candBpm, reacquirePhase: true);
            _candCount = 0;
        }
    }

    // t131: el tempo de casa, el que ha mandado hasta ahora. En un breakdown, los arpegios a tresillo o con puntillo
    // parecen otro tempo (122 → 163 = 4/3): para irse ahí hacen falta muchas pruebas; para volver, pocas.
    private double _homeBpm;
    private int _homeScore;
    private static readonly double[] FalseRatios = { 4.0 / 3, 3.0 / 4, 3.0 / 2, 2.0 / 3, 5.0 / 4, 4.0 / 5 };

    private void TrackHome()
    {
        if (_homeBpm > 0 && Math.Abs(_bpm - _homeBpm) / _homeBpm < 0.04) { _homeScore = Math.Min(160, _homeScore + 1); _homeBpm += (_bpm - _homeBpm) * 0.1; }
        else if (_homeBpm <= 0 || (_homeScore -= 2) <= 0) { _homeBpm = _bpm; _homeScore = 4; }
    }

    private void SetTempo(double bpm, bool reacquirePhase)
    {
        _bpm = Math.Clamp(bpm, 40, 220);
        _periodFrames = _fps * 60 / _bpm;
        if (reacquirePhase) AcquirePhase();
    }

    /// <summary>Busca en qué fase caen los onsets de los últimos 16 beats.</summary>
    private void AcquirePhase()
    {
        var P = _periodFrames;
        var end = _frame - 1;
        var steps = Math.Max(8, (int)Math.Round(P));
        double best = -1;
        var bestO = 0.0;
        for (var k = 0; k < steps; k++)
        {
            var o = k * P / steps;
            double s = 0;
            for (var j = 0; j < 16; j++) s += BodfS(end - o - j * P) + 0.3f * OdfS(end - o - j * P);
            if (s > best) { best = s; bestO = o; }
        }
        var lastBeat = end - bestO;
        var next = lastBeat + P;
        while (next <= _frame) next += P;
        _nextBeatFrame = next;

        // Si la música acaba de entrar tras un silencio, su primer golpe es el «1» de una frase.
        if (_alignFromStart && _signalStartFrame >= 0)
        {
            _alignFromStart = false;
            var n = (long)Math.Round((next - _signalStartFrame) / P);   // índice del próximo beat desde la entrada
            if (n >= 0) SetCountersForNextBeat(n);
        }
    }

    /// <summary>Deja los contadores para que el próximo beat emitido sea el número n (0 = el «1» de la frase).</summary>
    private void SetCountersForNextBeat(long n)
    {
        var pb = Math.Max(1, PhraseBars);
        var prev = n - 1;
        if (prev < 0) { _beatInBar = 3; _barInPhrase = pb - 1; }
        else { _beatInBar = (int)(prev % 4); _barInPhrase = (int)((prev / 4) % pb); }
        _barsAligned = true;
    }

    // ------------------------------------------------------------------ beats

    private void EmitGridBeat(bool signal)
    {
        var tb = _nextBeatFrame;
        var P = _periodFrames;

        // Corrección de fase con los 8 beats anteriores (no con el actual: su bombo aún no se ha visto entero)
        if (signal)
        {
            var w = Math.Max(2, (int)Math.Round(0.12 * P));
            double best = double.MinValue, sum = 0;
            var bestO = 0;
            for (var o = -w; o <= w; o++)
            {
                double s = 0;
                for (var k = 1; k <= 8; k++) s += BodfS(tb - k * P + o);
                sum += s;
                if (s > best) { best = s; bestO = o; }
            }
            var avg = sum / (2 * w + 1);
            if (best > 1.25 * avg && best > 2.0)
            {
                _nextBeatFrame = tb + P + 0.3 * bestO;
                var np = P + 0.03 * bestO;
                var nominal = _fps * 60 / _bpm;
                _periodFrames = Math.Clamp(np, nominal * 0.97, nominal * 1.03);
            }
            else _nextBeatFrame = tb + P;
        }
        else _nextBeatFrame = tb + P;
        _bpm = _fps * 60 / _periodFrames;

        // contadores
        _beatInBar++;
        if (_beatInBar >= 4)
        {
            _beatInBar = 0;
            _barInPhrase++;
            if (_barInPhrase >= Math.Max(1, PhraseBars)) { _barInPhrase = 0; _phraseCount++; }
        }
        _lastBeatMs = TimeOfFrame(tb) - DetectorLatencyMs;

        var nb = Math.Max(1, _bN);
        var info = new BeatInfo(_lastBeatMs, _beatInBar, _barInPhrase, _phraseCount,
            _beatInBar == 0 && _barInPhrase == 0, false, Math.Round(_bpm, 2), Math.Round(_conf, 3), false,
            Db(_bLow / nb), Db(_bMid / nb), Db(_bHigh / nb), (float)(_bOnset / nb));
        _bLow = _bMid = _bHigh = _bOnset = 0; _bN = 0;
        _pending.Enqueue((tb, info));
    }

    private static float Db(double e) => (float)Math.Round(10 * Math.Log10(e + 1e-12), 1);

    private BeatInfo EvaluateBeat(double tb, BeatInfo info, bool signal)
    {
        // Bombo = golpe en graves (subida de energía) + nivel de graves cerca del de los bombos anteriores.
        // Tras ≥2 compases sin bombo la rejilla puede venir algo desplazada: buscar el golpe en ±25 % de beat.
        var wide = _noKickRun >= 8;
        var win = wide ? Math.Max(3, (int)Math.Round(_periodFrames * 0.25)) : 3;
        float flux = 0, peakDb = -200;
        long fluxAt = (long)Math.Round(tb);
        for (var f = (long)Math.Floor(tb) - win; f <= (long)Math.Ceiling(tb) + win; f++)
            if (Valid(f) && _bodfS[Idx(f)] > flux) { flux = _bodfS[Idx(f)]; fluxAt = f; }
        for (var f = fluxAt - 2; f <= fluxAt + 8; f++)
            if (f >= 0 && f <= _frame && f > _frame - _ringLen + 2) peakDb = Math.Max(peakDb, _lowDb[Idx(f)]);

        bool kick;
        if (double.IsNaN(_kickDbRef))
            kick = signal && flux > 2.0f && peakDb > -40;
        else
            kick = signal && flux > 0.45 * _kickFluxRef && flux > 1.2f && peakDb > _kickDbRef - 9;
        if (kick)
        {
            _kickDbRef = double.IsNaN(_kickDbRef) ? peakDb : _kickDbRef * 0.9 + peakDb * 0.1;
            _kickFluxRef = double.IsNaN(_kickFluxRef) ? flux : _kickFluxRef * 0.9 + flux * 0.1;
            _lastKickDbRef = _kickDbRef;
        }
        else if (!double.IsNaN(_kickDbRef) && _noKickRun > 64)
        {
            // tema nuevo más flojo: la referencia baja despacio, como mucho 15 dB
            _kickDbRef = Math.Max(_lastKickDbRef - 15, _kickDbRef - 0.1);
            _kickFluxRef = Math.Max(1.5, _kickFluxRef * 0.995);
        }

        // Reenganche: si el bombo vuelve desplazado, mover la rejilla a él de golpe.
        if (kick && wide && Math.Abs(fluxAt - tb) > 1.5)
        {
            var shift = fluxAt - tb;
            _nextBeatFrame += shift;
            var shiftMs = shift * 1000.0 / _fps;
            _lastBeatMs += shiftMs;
            info = info with { TimeMs = info.TimeMs + shiftMs };
        }

        var auto = false;
        if (kick && _noKickRun >= 8 && _beatsSinceAuto >= 16)
        {
            // vuelve el bombo tras ≥2 compases sin él (o tras silencio): este beat es el «1» de una frase
            SetCurrentBeatAsOne(countsAsThisBeat: tb);
            auto = true;
            _silenceSinceMs = -1;
        }
        _noKickRun = kick ? 0 : _noKickRun + 1;
        _beatsSinceAuto = auto ? 0 : _beatsSinceAuto + 1;
        _lastKick = kick;

        if (auto)
            info = info with { BeatInBar = 0, BarInPhrase = 0, PhraseCount = _phraseCount, PhraseStart = true };
        return info with { Kick = kick, AutoDownbeat = auto, Confidence = Math.Round(_conf, 3) };
    }

    /// <summary>Hace que el beat de la trama tb sea el 1 del compás 1 de una frase nueva.</summary>
    private void SetCurrentBeatAsOne(double countsAsThisBeat)
    {
        // ¿cuántos beats de rejilla se han emitido después de tb? (normalmente 0)
        var after = 0;
        foreach (var p in _pending) if (p.frame > countsAsThisBeat + 0.5) after++;
        _beatInBar = after % 4;
        _barInPhrase = after / 4;
        _phraseCount++;
        _barsAligned = true;
    }

    private double TimeOfFrame(double f) => _lastFrameMs - (_frame - f) * 1000.0 / _fps;
    private double FrameOfTime(double ms) => _frame - (_lastFrameMs - ms) * _fps / 1000.0;

    // ------------------------------------------------------------------ mandos

    private readonly List<double> _taps = new();

    /// <summary>Tap tempo: con 4 golpes o más fija el tempo y la fase (el último golpe cae en beat).</summary>
    public void Tap(double nowMs)
    {
        lock (_gate)
        {
            if (_taps.Count > 0 && nowMs - _taps[^1] > 2000) _taps.Clear();
            _taps.Add(nowMs);
            if (_taps.Count > 8) _taps.RemoveAt(0);
            if (_taps.Count < 4) return;
            var iv = new List<double>();
            for (var i = 1; i < _taps.Count; i++) iv.Add(_taps[i] - _taps[i - 1]);
            iv.Sort();
            var med = iv[iv.Count / 2];
            if (med < 250 || med > 1200) return;
            var bpm = 60000.0 / med;
            // t126: tu tap también dice en qué rango estamos (hitech a 190–210, downtempo a 75). Sin esto, pasados los 30 s
            // de margen volvía a contar a la mitad. Vale hasta el siguiente tap o hasta cerrar el panel.
            PreferredBpm = bpm;
            MaxBpm = bpm > 175 ? 230 : 185;
            MinBpm = Math.Clamp(bpm * 0.8, 60, 85);
            SetTempo(bpm, reacquirePhase: false);
            _holdBpm = bpm;
            _holdUntilMs = nowMs + 30000;
            var tf = FrameOfTime(nowMs);
            var next = tf + _periodFrames;
            while (next <= _frame) next += _periodFrames;
            _nextBeatFrame = next;
            _conf = Math.Max(_conf, 0.5);
        }
    }

    /// <summary>«Este es el 1»: el beat más cercano a nowMs pasa a ser el 1 del compás 1 de una frase.</summary>
    public void SetDownbeat(double nowMs)
    {
        lock (_gate)
        {
            if (_periodFrames <= 0) return;
            var periodMs = _periodFrames * 1000 / _fps;
            if (nowMs - _lastBeatMs < periodMs * 0.5)
            {
                // el último beat es el 1
                _beatInBar = 0;
                _barInPhrase = 0;
                _phraseCount++;
            }
            else
            {
                // el siguiente beat será el 1
                _beatInBar = 3;
                _barInPhrase = Math.Max(1, PhraseBars) - 1;
            }
            _barsAligned = true;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _homeBpm = 0; _homeScore = 0; _periodFrames = 0; _bpm = 0; _conf = 0; _nextBeatFrame = -1;
            _beatInBar = 3; _barInPhrase = -1; _barsAligned = false; _candCount = 0;
            _pending.Clear();
        }
    }

    public ClockState GetState()
    {
        lock (_gate)
        {
            var signal = _silentFrames < _fps * 1.5;
            var periodMs = _periodFrames > 0 ? _periodFrames * 1000 / _fps : 0;
            return new ClockState(signal, _periodFrames > 0 ? _bpm : 0, _conf, TempoLocked, _barsAligned,
                Math.Max(0, _beatInBar), Math.Max(0, _barInPhrase), _phraseCount, Math.Max(1, PhraseBars),
                _lastBeatMs, periodMs, _lastKick);
        }
    }

    /// <summary>Reloj monotónico en ms (QueryPerformanceCounter): el mismo que usa el visualizador.</summary>
    public static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    // ------------------------------------------------------------------ filtro

    private sealed class Biquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _z1, _z2;

        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = (float)(b0 / a0); _b1 = (float)(b1 / a0); _b2 = (float)(b2 / a0);
            _a1 = (float)(a1 / a0); _a2 = (float)(a2 / a0);
        }

        public static Biquad LowPass(int sr, double f, double q)
        {
            var w = 2 * Math.PI * f / sr;
            var c = Math.Cos(w);
            var a = Math.Sin(w) / (2 * q);
            return new Biquad((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + a, -2 * c, 1 - a);
        }

        public static Biquad HighPass(int sr, double f, double q)
        {
            var w = 2 * Math.PI * f / sr;
            var c = Math.Cos(w);
            var a = Math.Sin(w) / (2 * q);
            return new Biquad((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + a, -2 * c, 1 - a);
        }

        public float Process(float x)
        {
            var y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            if (float.IsNaN(y) || float.IsInfinity(y)) { _z1 = _z2 = 0; return 0; }
            return y;
        }
    }
}
