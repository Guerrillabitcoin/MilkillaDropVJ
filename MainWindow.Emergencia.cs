using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t127: emergencia a ritmo. Lo que se ve no funciona → REC (o LEVEL); cada pulsación seguida cambia más que la anterior:
///  · 1.ª pulsación: «no me gusta» y otra fusión (o medio giro de color si solo se ve un deck).
///  · 2.ª pulsación: fuera todas las barras y hojas MIX, en un golpe, y medio giro de color en el deck que más se ve.
///  · 3.ª pulsación: se queda solo el deck que más se ve y en el otro entra un momento con nota alta.
///  · mientras pulsas: cada pulsación corta entre lo viejo y lo nuevo (antes de que cargue, un golpe oscuro).
///  · al parar: en el siguiente golpe cae lo nuevo y detrás se monta el momento entero (presets, barras, fusión y crossfade).
///  · REC mantenido (0,7 s) después de una emergencia = derrota: no ha funcionado. Se apunta, ese momento sale menos
///    y la pantalla se va apagando hasta que sueltas.
/// No usa la cuantización ni deja actuar al cambio automático mientras dura. Tocar el crossfade la cancela.
/// </summary>
public partial class MainWindow
{
    private const int EmergencyHits = 3;
    private const int EmWaitLoadMs = 8000;
    private int _emDeck;            // deck donde entra lo nuevo; 0 = no hay emergencia
    private bool _emReady;
    private Momento? _emMomento;
    private int _emTaps;
    private long _emStart, _emTapTick;
    private double _emGap = 500;    // separación entre tus pulsaciones
    private DispatcherTimer? _emTimer;
    private readonly List<int> _emRecent = new();

    /// <summary>Pulsaciones 1 y 2: arreglar lo que hay sin cambiar los presets.</summary>
    private void EmergencyStep(int n, string src)
    {
        var xf = _stripModes.CrossfadeCc;
        var main = xf < 64 ? 1 : 2;
        var beat = Math.Clamp(BarMs(out _) / 4, 200, 800);
        string what;
        if (n == 1) NoteUndo(main);
        if (n == 1 && xf is > 20 and < 107)
        {
            SetBlendMode(_blendMode == 5 ? 4 : 5, "Emergencia → "); // Recorte luma ↔ Diferencia+: las dos que más usa
            what = "fusión " + MilkillaSpoutService.BlendNames[_blendMode];
        }
        else
        {
            if (n >= 2) ResetDecksGlide(new[] { 1, 2 }, beat, "Emergencia");
            what = n >= 2 ? "imagen limpia y otro color" : "otro color";
            if (FxSlot(main, 3) is { } hue)
            {
                var cur = _stripModes.GetPanelValue(hue.Page, hue.Strip);
                GlideFx(hue.Page, hue.Strip, (cur is > 40 and < 90) ? 0 : 64, beat);
                StartGlides();
            }
        }
        ScheduleStripModesSave();
        _emLast = new EmDone(0, what, n, Environment.TickCount64);
        _rec?.Write("emergencia", new() { ["what"] = "step", ["n"] = n, ["did"] = what, ["src"] = src });
        StatusText.Text = $"{src} → no me gusta: {what}. " + (n == 1 ? "Otra = limpiar; tres = cambiar de visual." : "Una más = cambiar de visual.");
    }

    private void EmergencyTap(string src)
    {
        var now = Environment.TickCount64;
        if (_emDeck == 0)
        {
            // t131: ya ha caído y sigues con la misma tanda: es la inercia de la mano, no otro «no»
            var late = Math.Max(_emLandTick, _emLateTick);
            if (_emLandTick != 0 && now - late < EmBeat() * 2 && now - _emLandTick < 4000) { _emLateTick = now; GpuMixer.NoteTap(false); return; }
            StartEmergency(src, now);
            return;
        }
        _emTaps++;
        _emGap = Math.Clamp(now - _emTapTick, 150, 1200);
        _emTapTick = now;
        _emLand = 0;
        if (_emReady) EmergencyCut(_stripModes.CrossfadeCc < 64 ? 2 : 1);
        else GpuMixer.NoteTap(true);
        ArmEmergency(EmergencyWait());
    }

    private double EmBeat() => Math.Clamp(BarMs(out _) / 4, 300, 800);
    // t131: nunca menos de beat y medio. A 120 BPM, entre pulsación y pulsación pasan 500 ms y caía a la tercera con la mano aún en el aire.
    private double EmergencyWait() => Math.Clamp(Math.Max(_emGap * 1.6, EmBeat() * 1.5), 450, 1500);
    private long _emLandTick, _emLateTick;

    private void StartEmergency(string src, long now)
    {
        var target = _stripModes.CrossfadeCc < 64 ? 2 : 1; // el que menos se ve
        if (PickEmergency(target) is not { } m || _library.FindByRelative(m.Side(target).Key) is not { } item)
        {
            GpuMixer.NoteTap(true);
            StatusText.Text = "Emergencia: no hay momentos con nota 4 o más para entrar.";
            return;
        }
        JudgeRescue(); // t128
        _emDeck = target;
        _emMomento = m;
        _emReady = false;
        _emTaps = EmergencyHits;
        _emStart = _emTapTick = now;
        _emGap = EmBeat();
        _emRecent.Add(m.Id);
        if (_emRecent.Count > 4) _emRecent.RemoveAt(0);
        _momentoLoading = null;
        StopPair();
        DisarmGolpe(null);
        EmergencyCut(3 - target);
        GpuMixer.NoteTap(true);
        _rec?.Write("emergencia", new() { ["what"] = "start", ["id"] = m.Id, ["name"] = m.Name, ["deck"] = target, ["src"] = src });
        MilkillaLog.Write($"emergencia: entra «{m.Name}» por el deck {target} ← {src}");
        LoadPresetItemIntoBeatDrop(item, "Emergencia → ", target);
        StatusText.Text = $"Emergencia: sigue a ritmo; al parar cae «{m.Name}»." + GpuNote();
        ArmEmergency(EmergencyWait());
    }

    private Momento? PickEmergency(int target)
    {
        bool Ok(MomentoSide s) => s.Key.Length > 0 && _library.FindByRelative(s.Key) is not null && _autoLearn?.IsBanned(s.Key) != true;
        var a = BareName(_decks.PresetKey1);
        var b = BareName(_decks.PresetKey2);
        bool Now(MomentoSide s) => BareName(s.Key) is var n && (n.Equals(a, StringComparison.OrdinalIgnoreCase) || n.Equals(b, StringComparison.OrdinalIgnoreCase));
        var all = Momentos().Where(m => m.ForDrop && m.Nota >= 4 && Ok(m.Side1) && Ok(m.Side2) &&
                                        (target == 2 ? m.Crossfade > 20 : m.Crossfade < 107)).ToList(); // que lo nuevo siga a la vista al final
        var list = all.Where(m => !Now(m.Side1) && !Now(m.Side2) && !_emRecent.Contains(m.Id)).ToList();
        if (list.Count == 0) list = all.Where(m => !Now(m.Side(target))).ToList();
        if (list.Count == 0) return null;
        var r = Random.Shared.NextDouble() * list.Sum(m => MomentoWeight(m)); // más a menudo los que ya han salvado la situación
        foreach (var m in list) { r -= MomentoWeight(m); if (r <= 0) return m; }
        return list[^1];
    }

    private double MomentoWeight(Momento m) => m.Nota * (_autoLearn?.EmergencyTrust(m.Id) ?? 0.5) * TempoFit(m.Bpm);

    /// <summary>t131: los momentos guardados con música de tempo parecido salen más (1 = igual, 0,35 = nada que ver).</summary>
    private double TempoFit(double bpm)
    {
        var st = _clock?.State ?? default;
        if (bpm < 60 || !st.HasTempo || st.Confidence < 0.3 || st.Bpm < 60) return 1;
        var d = Math.Log2(st.Bpm / bpm) / 0.12;
        return 0.35 + 0.65 * Math.Exp(-0.5 * d * d);
    }

    // ------------------------------------------------------------------ derrota: REC mantenido

    /// <summary>Lo último que hizo la emergencia. Id = momento que cayó; 0 = solo un retoque.</summary>
    private sealed record EmDone(int Id, string What, int N, long Tick);
    private EmDone? _emLast, _emJudged;
    private DispatcherTimer? _defeatTimer;
    private const int DefeatHoldMs = 700, DefeatMaxMs = 4000, DefeatWindowMs = 120000;
    private (int Blend, StripSlotDef? Hue, int HueCc)? _emUndo;

    private void NoteUndo(int deck)
    {
        var hue = FxSlot(deck, 3);
        _emUndo = (_blendMode, hue, hue is null ? 0 : _stripModes.GetPanelValue(hue.Page, hue.Strip));
    }

    private void BeginDefeatHold()
    {
        var last = _emLast;
        if (last is not null && Environment.TickCount64 - last.Tick > DefeatWindowMs) last = null;
        if (last is not null && last.Id > 0 && _momentoActive != last.Id && _momentoLoading?.Id != last.Id) last = null; // ya has puesto otra cosa
        _emJudged = last;
        if (_defeatTimer is null)
        {
            _defeatTimer = new DispatcherTimer(DispatcherPriority.Input);
            _defeatTimer.Tick += (_, _) =>
            {
                _defeatTimer!.Stop();
                if (GpuMixer.HoldDark) { EndDefeatHold(); return; } // tope, por si no llega el aviso de soltar
                try { DeclareDefeat(); } catch (Exception ex) { MilkillaLog.Write("derrota: " + ex.Message); }
            };
        }
        _defeatTimer.Stop();
        _defeatTimer.Interval = TimeSpan.FromMilliseconds(DefeatHoldMs);
        _defeatTimer.Start();
    }

    private void EndDefeatHold()
    {
        _defeatTimer?.Stop();
        if (!GpuMixer.HoldDark) return;
        GpuMixer.HoldDark = false;
        StatusText.Text = "Derrota apuntada. Tres golpes de REC = probar otro visual.";
    }

    private void DeclareDefeat()
    {
        if (_emDeck != 0) return; // aún no ha caído: no se puede juzgar
        if (_emJudged is not { } e)
        {
            StatusText.Text = "REC mantenido = la emergencia no ha funcionado. Ahora no hay ninguna reciente.";
            return;
        }
        _emJudged = null;
        if (_voteCount == 1 && _emUndo is { } u) // esta pulsación era para mantener: se deshace el cambio que hizo al bajar
        {
            if (_blendMode != u.Blend) SetBlendMode(u.Blend, "Derrota → ");
            if (u.Hue is { } hue) { GlideFx(hue.Page, hue.Strip, u.HueCc, 150); StartGlides(); }
        }
        _emUndo = null;
        _emLast = null; // una derrota por emergencia
        GpuMixer.HoldDark = true;
        _autoLearn?.AddEmergency(e.Id, fail: true);
        var d = SnapOf("derrota");
        d["id"] = e.Id;
        d["did"] = e.What;
        d["n"] = e.N;
        d["afterMs"] = Environment.TickCount64 - e.Tick;
        _rec?.Write("derrota", d);
        MilkillaLog.Write($"emergencia: derrota de «{e.What}»");
        StatusText.Text = $"Derrota: «{e.What}» no ha funcionado. Apuntado." + GpuNote();
        _defeatTimer!.Interval = TimeSpan.FromMilliseconds(DefeatMaxMs);
        _defeatTimer.Start();
    }

    /// <summary>Corte seco a un deck.</summary>
    private void EmergencyCut(int deck)
    {
        _transitionHide = 0;
        _fxGlides.RemoveAll(g => g.Strip == StripModesService.CrossfadeStrip);
        GlideFx(_stripModes.ActivePage, StripModesService.CrossfadeStrip, deck == 2 ? 127 : 0, 30);
        StartGlides();
    }

    private void ArmEmergency(double ms)
    {
        if (_emTimer is null)
        {
            _emTimer = new DispatcherTimer(DispatcherPriority.Send);
            _emTimer.Tick += (_, _) =>
            {
                _emTimer!.Stop();
                try { EmergencyTick(); }
                catch (Exception ex) { MilkillaLog.Write("emergencia: " + ex.Message); CancelEmergency("error"); }
            };
        }
        _emTimer.Stop();
        _emTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(10, ms));
        _emTimer.Start();
    }

    private void EmergencyTick()
    {
        if (_emDeck == 0) return;
        if (!_emReady)
        {
            // has parado antes de que cargue: cae en cuanto esté
            if (Environment.TickCount64 - _emStart > EmWaitLoadMs) { CancelEmergency("el preset no ha cargado"); return; }
            ArmEmergency(100);
            return;
        }
        if (_emLand == 0)
        {
            _emLand = 1;
            var st = _clock?.State;
            var wait = st is { HasTempo: true } s ? s.MsUntilNext(ClockUnit.Beat, BeatClockAnalyzer.NowMs()) : 0;
            if (wait > 30) { ArmEmergency(wait - 20); return; }
        }
        LandEmergency();
    }

    private int _emLand;

    /// <summary>La llama cada carga correcta.</summary>
    private void EmergencyDeckReady(int deck, string key)
    {
        if (_emDeck == 0 || deck != _emDeck || _emReady || _emMomento is null) return;
        if (!string.Equals(key, _emMomento.Side(deck).Key, StringComparison.OrdinalIgnoreCase)) return;
        ApplySide(deck, _emMomento.Side(deck), 60); // sin las barras que hubiera en ese deck
        StartGlides();
        _emLand = 0;
        _emReady = true;
    }

    private void LandEmergency()
    {
        var m = _emMomento;
        var deck = _emDeck;
        _emDeck = 0;
        _emMomento = null;
        _emLand = 0;
        if (m is null) return;
        _emLandTick = Environment.TickCount64;
        EmergencyCut(deck);
        GpuMixer.NoteTap(false);
        _rec?.Write("emergencia", new() { ["what"] = "drop", ["id"] = m.Id, ["name"] = m.Name, ["deck"] = deck, ["taps"] = _emTaps });
        _autoLearn?.AddEmergency(m.Id, fail: false);
        _emLast = new EmDone(m.Id, m.Name, _emTaps, Environment.TickCount64);
        LoadMomento(m, "Emergencia → ", "emergencia"); // el otro deck, ya oculto, recibe su mitad y se montan fusión y crossfade
    }

    private void CancelEmergency(string why)
    {
        if (_emDeck == 0) return;
        _emDeck = 0;
        _emMomento = null;
        _emLand = 0;
        _emTimer?.Stop();
        StatusText.Text = $"Emergencia cancelada: {why}.";
        _rec?.Write("emergencia", new() { ["what"] = "cancel", ["why"] = why });
        MilkillaLog.Write("emergencia cancelada: " + why);
    }
}
