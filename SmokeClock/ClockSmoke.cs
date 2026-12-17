using System.Globalization;
using System.Text;
using MilkillaDropVJ.Services;

// t100: prueba del reloj con audio sintético (no necesita tarjeta de sonido).
internal static class ClockSmoke
{
    const int SR = 48000;
    static readonly StringBuilder Out = new();
    static int _fails;

    static void P(string s) { Out.AppendLine(s); Console.WriteLine(s); }

    static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        RunPsy();
        RunTechno();
        RunTempoChange();
        RunSilenceStart();
        P(_fails == 0 ? "RESULTADO: OK" : $"RESULTADO: {_fails} comprobaciones fallidas");
        try { File.WriteAllText(args.Length > 0 ? args[0] : "clock-smoke.txt", Out.ToString()); } catch { }
        return _fails == 0 ? 0 : 1;
    }

    static void Check(bool ok, string what) { P((ok ? "  ok   " : "  FALLO ") + what); if (!ok) _fails++; }

    // ---------------------------------------------------------------- síntesis
    sealed class Track
    {
        public readonly float[] S;
        public readonly List<double> Beats = new(); // segundos
        readonly Random _r = new(7);
        public Track(double seconds) { S = new float[(int)(seconds * SR)]; }

        public void Kick(double t, float amp = 0.9f)
        {
            int i0 = (int)(t * SR);
            double ph = 0;
            for (int i = 0; i < SR * 0.3 && i0 + i < S.Length; i++)
            {
                double tt = i / (double)SR;
                double f = 45 + 110 * Math.Exp(-tt / 0.03);
                ph += 2 * Math.PI * f / SR;
                S[i0 + i] += (float)(amp * Math.Sin(ph) * Math.Exp(-tt / 0.12));
            }
        }
        public void Bass(double t, double len, float amp = 0.45f, double f = 55)
        {
            int i0 = (int)(t * SR);
            for (int i = 0; i < SR * len && i0 + i < S.Length; i++)
            {
                double tt = i / (double)SR;
                double env = Math.Min(1, tt / 0.004) * Math.Exp(-tt / 0.06);
                double x = Math.Sin(2 * Math.PI * f * tt) + 0.4 * Math.Sin(4 * Math.PI * f * tt) + 0.2 * Math.Sin(6 * Math.PI * f * tt);
                S[i0 + i] += (float)(amp * env * x);
            }
        }
        public void Noise(double t, double len, float amp, double decay)
        {
            int i0 = (int)(t * SR);
            float prev = 0;
            for (int i = 0; i < SR * len && i0 + i < S.Length; i++)
            {
                double tt = i / (double)SR;
                float w = (float)(_r.NextDouble() * 2 - 1);
                float hp = w - prev; prev = w; // agudos
                S[i0 + i] += (float)(amp * hp * Math.Exp(-tt / decay));
            }
        }
        public void Pad(double t0, double t1, float amp = 0.15f)
        {
            for (int i = (int)(t0 * SR); i < (int)(t1 * SR) && i < S.Length; i++)
            {
                double tt = i / (double)SR;
                S[i] += (float)(amp * (Math.Sin(2 * Math.PI * 220 * tt) + Math.Sin(2 * Math.PI * 277 * tt) + Math.Sin(2 * Math.PI * 330 * tt)) / 3);
            }
        }
        public void Riser(double t0, double t1, float amp = 0.25f)
        {
            float prev = 0;
            for (int i = (int)(t0 * SR); i < (int)(t1 * SR) && i < S.Length; i++)
            {
                double k = (i / (double)SR - t0) / (t1 - t0);
                float w = (float)(_r.NextDouble() * 2 - 1);
                float hp = w - prev; prev = w;
                S[i] += (float)(amp * k * hp);
            }
        }
        public void Floor(float amp = 0.002f)
        {
            for (int i = 0; i < S.Length; i++) S[i] += (float)(amp * (_r.NextDouble() * 2 - 1));
        }
    }

    // ---------------------------------------------------------------- análisis
    sealed record Res(List<BeatInfo> Beats, BeatClockAnalyzer A);

    static Res Analyze(Track tr, Action<BeatClockAnalyzer, double>? atTime = null, double atSec = -1)
    {
        var a = new BeatClockAnalyzer(SR);
        var beats = new List<BeatInfo>();
        a.BeatDetected += b => beats.Add(b);
        const int chunk = 480;
        bool did = false;
        for (int i = 0; i < tr.S.Length; i += chunk)
        {
            int n = Math.Min(chunk, tr.S.Length - i);
            double endMs = (i + n - 1) * 1000.0 / SR;
            a.Process(new ReadOnlySpan<float>(tr.S, i, n), endMs);
            if (!did && atTime is not null && endMs / 1000.0 >= atSec) { did = true; atTime(a, endMs); }
        }
        return new Res(beats, a);
    }

    static (int idx, double errMs) Nearest(List<double> truth, double ms)
    {
        int bi = -1; double be = double.MaxValue;
        for (int i = 0; i < truth.Count; i++)
        {
            var e = ms - truth[i] * 1000;
            if (Math.Abs(e) < Math.Abs(be)) { be = e; bi = i; }
        }
        return (bi, be);
    }

    static void PhaseReport(string name, Res r, List<double> truth, double fromSec, double toSec, double maxMeanAbs = 15)
    {
        var errs = new List<double>();
        foreach (var b in r.Beats)
        {
            if (b.TimeMs < fromSec * 1000 || b.TimeMs > toSec * 1000) continue;
            var (_, e) = Nearest(truth, b.TimeMs);
            errs.Add(e);
        }
        if (errs.Count == 0) { Check(false, $"{name}: sin beats entre {fromSec}s y {toSec}s"); return; }
        var abs = errs.Select(Math.Abs).OrderBy(x => x).ToList();
        var mean = errs.Average();
        var mae = abs.Average();
        var p95 = abs[(int)(abs.Count * 0.95)];
        var within = abs.Count(x => x <= 20) / (double)abs.Count;
        var expected = truth.Count(t => t >= fromSec && t <= toSec);
        P($"  {name}: beats {errs.Count}/{expected}, error medio {mean:F1} ms, |error| medio {mae:F1} ms, p95 {p95:F1} ms, ≤20 ms {within:P0}");
        Check(Math.Abs(errs.Count - expected) <= Math.Max(2, expected / 50), $"{name}: número de beats correcto");
        Check(mae <= maxMeanAbs && within >= 0.9, $"{name}: fase precisa (|error| medio ≤ {maxMeanAbs} ms y ≥90 % a ≤20 ms)");
    }

    static double BpmAt(Res r, double sec)
    {
        BeatInfo? last = null;
        foreach (var b in r.Beats) { if (b.TimeMs <= sec * 1000) last = b; }
        return last?.Bpm ?? 0;
    }

    // ---------------------------------------------------------------- escenarios
    static void RunPsy()
    {
        P("== Psytrance 145 BPM: 32 compases + breakdown 16 + build-up 8 + drop 32 ==");
        const double bpm = 145; var beat = 60 / bpm; const double t0 = 0.5;
        int bars = 32 + 16 + 8 + 32;
        var tr = new Track(t0 + bars * 4 * beat + 1);
        for (int k = 0; k < bars * 4; k++)
        {
            double t = t0 + k * beat; tr.Beats.Add(t);
            int bar = k / 4;
            bool groove = bar < 32 || bar >= 56;
            bool brk = bar >= 32 && bar < 48;
            bool build = bar >= 48 && bar < 56;
            if (groove)
            {
                tr.Kick(t);
                for (int s = 1; s < 4; s++) tr.Bass(t + s * beat / 4, beat / 4 * 0.9);
                tr.Noise(t + beat / 2, 0.05, 0.12f, 0.02);
                tr.Noise(t + beat / 4, 0.03, 0.05f, 0.01);
            }
            if (brk) tr.Noise(t + beat / 2, 0.05, 0.08f, 0.02);
            if (build)
            {
                int sub = bar < 52 ? 4 : 8;
                for (int s = 0; s < sub; s++) tr.Noise(t + s * beat / sub, 0.04, 0.15f + 0.02f * (bar - 48), 0.015);
            }
        }
        tr.Pad(t0 + 32 * 4 * beat, t0 + 56 * 4 * beat);
        tr.Riser(t0 + 48 * 4 * beat, t0 + 56 * 4 * beat);
        tr.Floor();
        var r = Analyze(tr);
        var bpmEnd = BpmAt(r, t0 + bars * 4 * beat - 1);
        P($"  BPM al final: {bpmEnd:F2} (real {bpm})");
        Check(Math.Abs(bpmEnd - bpm) < 0.5, "psy: BPM correcto (±0,5)");
        PhaseReport("psy groove 1", r, tr.Beats, t0 + 12, t0 + 32 * 4 * beat);
        PhaseReport("psy después del drop", r, tr.Beats, t0 + 56 * 4 * beat + 4 * beat, t0 + bars * 4 * beat - 0.5);
        // el drop: primer beat del compás 57 (índice 224)
        double dropT = tr.Beats[56 * 4];
        foreach (var b in r.Beats.Where(b => b.TimeMs > (dropT - 3 * beat) * 1000 && b.TimeMs < (dropT + 12 * beat) * 1000))
        {
            var (ni, ne) = Nearest(tr.Beats, b.TimeMs);
            P($"    beat {b.TimeMs / 1000:F3}s real#{ni} err {ne:F1}ms b{b.BeatInBar} bar{b.BarInPhrase} kick{(b.Kick ? 1 : 0)} auto{(b.AutoDownbeat ? 1 : 0)}");
        }
        var autos = r.Beats.Where(b => b.AutoDownbeat).ToList();
        foreach (var b in autos) P($"  «1» automático en {b.TimeMs / 1000:F3} s (beat real más cercano #{Nearest(tr.Beats, b.TimeMs).idx})");
        Check(autos.Any(b => Math.Abs(b.TimeMs / 1000 - dropT) < beat * 0.3), $"psy: el drop ({dropT:F3} s) se marca como «1» de frase");
        // tras el drop, los compases deben estar alineados: beats con BeatInBar 0 caen en múltiplos de 4 del drop
        var after = r.Beats.Where(b => b.TimeMs > dropT * 1000 + 500 && b.TimeMs < (dropT + 16 * 4 * beat) * 1000).ToList();
        int good = after.Count(b => { var (i, _) = Nearest(tr.Beats, b.TimeMs); return ((i - 224) % 4 + 4) % 4 == b.BeatInBar; });
        Check(after.Count > 0 && good == after.Count, $"psy: compases alineados tras el drop ({good}/{after.Count})");
        // cuantización: ms hasta el próximo compás en un instante arbitrario tras el drop
        var st = r.A.GetState();
        P($"  estado final: compás {st.BarInPhrase + 1}/{st.PhraseBars}, beat {st.BeatInBar + 1}, frase {st.PhraseCount}, conf {st.Confidence:F2}");
        int kicksBreak = r.Beats.Count(b => b.TimeMs > (t0 + 33 * 4 * beat) * 1000 && b.TimeMs < (t0 + 47 * 4 * beat) * 1000 && b.Kick);
        Check(kicksBreak <= 2, $"psy: en el breakdown no ve bombo ({kicksBreak} falsos)");
    }

    static void RunTechno()
    {
        P("== Techno 128 BPM, empieza desfasado 0,37 s, 64 compases ==");
        const double bpm = 128; var beat = 60 / bpm; const double t0 = 0.37;
        var tr = new Track(t0 + 64 * 4 * beat + 1);
        for (int k = 0; k < 64 * 4; k++)
        {
            double t = t0 + k * beat; tr.Beats.Add(t);
            tr.Kick(t, 0.8f);
            tr.Bass(t + beat / 2, beat / 2 * 0.8, 0.35f, 45);
            tr.Noise(t + beat / 2, 0.12, 0.10f, 0.06);
            if (k % 2 == 1) tr.Noise(t, 0.15, 0.25f, 0.05);
        }
        tr.Floor();
        var r = Analyze(tr);
        var bpmEnd = BpmAt(r, t0 + 64 * 4 * beat - 1);
        P($"  BPM al final: {bpmEnd:F2} (real {bpm})");
        Check(Math.Abs(bpmEnd - bpm) < 0.5, "techno: BPM correcto (±0,5)");
        PhaseReport("techno", r, tr.Beats, t0 + 12, t0 + 64 * 4 * beat - 0.5);

        // «Este es el 1» manual a los 20 s justo en un beat real múltiplo de 4
        int idx = (int)Math.Ceiling((20 - t0) / beat / 4) * 4;
        double tDown = tr.Beats[idx] + 0.03;
        var r2 = Analyze(tr, (a, ms) => a.SetDownbeat(tDown * 1000), tDown);
        var after = r2.Beats.Where(b => b.TimeMs > (tDown + 1) * 1000 && b.TimeMs < (tDown + 20) * 1000).ToList();
        int good = after.Count(b => { var (i, _) = Nearest(tr.Beats, b.TimeMs); return ((i - idx) % 4 + 4) % 4 == b.BeatInBar; });
        Check(after.Count > 0 && good == after.Count, $"techno: «este es el 1» manual alinea los compases ({good}/{after.Count})");

        // cuantización: en t = 30,1 s, ms hasta el siguiente compás
        double tq = 30.1;
        double? q = null;
        Analyze(tr, (a, ms) => { var st = a.GetState(); q = st.MsUntilNext(ClockUnit.Bar, ms); }, tq);
        // con el 1 manual no aplicado aquí, solo comprobamos que el resultado cae en un beat real
        if (q is double qq)
        {
            var (_, e) = Nearest(tr.Beats, tq * 1000 + qq);
            P($"  próximo compás desde {tq} s: +{qq:F0} ms (cae a {e:F1} ms de un beat real)");
            Check(Math.Abs(e) < 25 && qq <= 4 * beat * 1000 + 5, "techno: la espera al compás cae en un beat");
        }
    }

    static void RunTempoChange()
    {
        P("== Cambio de tempo: 140 → 132 BPM ==");
        double t = 0.2; var tr = new Track(32 * 4 * 60 / 140.0 + 32 * 4 * 60 / 132.0 + 1.5);
        for (int k = 0; k < 32 * 4; k++) { tr.Beats.Add(t); tr.Kick(t); tr.Noise(t + 30 / 140.0, 0.05, 0.1f, 0.02); t += 60 / 140.0; }
        double change = t;
        for (int k = 0; k < 32 * 4; k++) { tr.Beats.Add(t); tr.Kick(t); tr.Noise(t + 30 / 132.0, 0.05, 0.1f, 0.02); t += 60 / 132.0; }
        tr.Floor();
        var r = Analyze(tr);
        P($"  BPM antes {BpmAt(r, change - 1):F2}, 10 s después {BpmAt(r, change + 10):F2}, al final {BpmAt(r, t - 1):F2}");
        Check(Math.Abs(BpmAt(r, t - 1) - 132) < 0.5, "cambio de tempo: termina en 132 (±0,5)");
        PhaseReport("tras el cambio", r, tr.Beats, change + 12, t - 0.5);
    }

    static void RunSilenceStart()
    {
        P("== Silencio 3 s y entra la música en 3,21 s (140 BPM) ==");
        const double bpm = 140; var beat = 60 / bpm; const double t0 = 3.21;
        var tr = new Track(t0 + 24 * 4 * beat + 1);
        for (int k = 0; k < 24 * 4; k++) { double t = t0 + k * beat; tr.Beats.Add(t); tr.Kick(t); tr.Noise(t + beat / 2, 0.05, 0.1f, 0.02); }
        var r = Analyze(tr);
        var first = r.Beats.FirstOrDefault(b => b.Kick);
        P($"  primer beat con bombo: {(first is null ? "ninguno" : (first.TimeMs / 1000).ToString("F3"))} s");
        PhaseReport("tras silencio", r, tr.Beats, t0 + 10, t0 + 24 * 4 * beat - 0.5);
        var st = r.A.GetState();
        Check(st.BarsAligned, "tras silencio: el primer bombo fija el «1»");
    }
}
