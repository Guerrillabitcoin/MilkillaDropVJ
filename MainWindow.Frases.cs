using System.IO;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t129: tocar los faders como un piano y guardar lo tocado.
///  · PLAY mantenido + faders = piano: cada fader vuelve solo a su sitio al soltarlo, y todo queda grabado en beats.
///    Al soltar PLAY, la frase se repite 4 veces desde el siguiente «1».
///  · PLAY mantenido sin tocar faders = para la frase que suena; si no suena ninguna, repite la última.
///  · t130: con los pads de presets, igual: PLAY mantenido + pads graba la melodía y la repite con la hoja que tengas puesta.
///  · Sin PLAY, lo que tocas con dos o más faders también se guarda (origen «suelta»), sin cambiar nada de cómo funcionan.
///  · Un «me gusta» en los 8 s siguientes la puntúa; un «eso no» la para y le quita puntos.
///  · El automático las toca a veces, en los drops y al empezar frase, si no estás tocando tú.
/// Se guardan por barra y no por visual, así que valen para cualquiera. Strobe y Temblor no se graban.
/// </summary>
public partial class MainWindow
{
    private const int PianoSpringMs = 170;   // sin tocar un fader este rato = lo has soltado
    private const int PlayHoldMs = 600;
    private const int PlayHoldMaxMs = 30000; // por si no llega el aviso de soltar
    private const int LooseGapMs = 1300;
    private const int FraseVotoMs = 8000;

    private FrasesStore? _frases;
    private FrasesStore Frases => _frases ??= new FrasesStore(Path.Combine(Path.GetDirectoryName(SessionRecorder.Folder) ?? SessionRecorder.Folder, "frases", "frases.json"));

    private bool _playDown;
    private long _playDownTick;
    private readonly FraseGrabadora _piano = new(), _loose = new();
    private readonly Dictionary<(int Page, int Strip), int> _pianoBase = new();
    private readonly Dictionary<(int Page, int Strip), long> _pianoTouched = new();
    private long _looseTick;
    private Frase? _lastFrase;
    private long _lastFraseTick;
    private DispatcherTimer? _fraseTimer;

    private double BeatMsNow() => BarMs(out _) / 4;
    private double BeatInBarNow()
    {
        var st = _clock?.State ?? default;
        return st.HasTempo && st.Signal ? st.BarPhase(BeatClockAnalyzer.NowMs()) * 4 : 0;
    }

    private void EnsureFraseTimer()
    {
        if (_fraseTimer is null)
        {
            _fraseTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(20) };
            _fraseTimer.Tick += (_, _) =>
            {
                try { FraseTick(); }
                catch (Exception ex) { MilkillaLog.Write("frase: " + ex); _run = null; _piano.Olvida(); _playDown = false; _pianoTouched.Clear(); _fraseTimer!.Stop(); }
            };
        }
        if (!_fraseTimer.IsEnabled) { _runTick = Environment.TickCount64; _fraseTimer.Start(); }
    }

    // ------------------------------------------------------------------ PLAY mantenido

    private void PlayDown()
    {
        if (_playDown) PlayUp(); // se perdió el aviso de soltar
        _playDown = true;
        _playDownTick = Environment.TickCount64;
        _pianoBase.Clear();
        _pianoTouched.Clear();
        foreach (var d in new[] { 1, 2 })
            foreach (var s in StripModesService.FxSlotsOfDeck(d)) _pianoBase[(s.Page, s.Strip)] = _stripModes.GetPanelValue(s.Page, s.Strip);
        _pianoBase[(0, StripModesService.CrossfadeStrip)] = _stripModes.CrossfadeCc;
        _piano.Empieza(BeatInBarNow(), Environment.TickCount64);
        EnsureFraseTimer();
    }

    private void PlayUp()
    {
        if (!_playDown) return;
        _playDown = false;
        var held = Environment.TickCount64 - _playDownTick;
        if (held >= PlayHoldMs) foreach (var k in _pianoTouched.Keys.ToList()) PianoSuelta(k); // t131: PLAY y fader a la vez, de golpe, no es piano: el fader se queda
        _pianoTouched.Clear();
        if (held >= PlayHoldMs && _piano.Cuenta >= (_bothDecks && !_piano.Melodia ? 6 : 3))
        {
            CancelVote(); // era para tocar, no para votar
            var f = _piano.Termina("piano", _musicNow.Print)!;
            GuardaFrase(f);
            TocaFrase(f, Vueltas(f), 1, "PLAY");
            return;
        }
        _piano.Olvida();
        if (held < PlayHoldMs) return; // un toque normal
        CancelVote();
        if (_run is not null) { ParaFrase("PLAY mantenido"); return; }
        var last = _lastFrase ?? Frases.Todas.LastOrDefault(x => x.Origen == "piano") ?? Frases.Todas.LastOrDefault();
        if (last is null) { StatusText.Text = "Aún no hay frases: mantén PLAY y toca los faders."; return; }
        TocaFrase(last, Vueltas(last), 1, "PLAY");
    }

    /// <summary>Cortas, 4 vueltas; largas (4 u 8 compases), 2.</summary>
    private static int Vueltas(Frase f) => f.Beats >= 16 ? 2 : 4;

    /// <summary>La pulsación que abre el piano no es un voto.</summary>
    private void CancelVote()
    {
        if (_voteSnap is null || _voteSign < 0 || _voteCount > 1) return;
        _voteTimer?.Stop();
        _voteSnap = null;
    }

    private static bool SeGraba(StripSlotDef s) =>
        s.Kind == StripSlotKind.Crossfade || s.Kind == StripSlotKind.Fx && s.FxIndex is not (FxStrobeIndex or FxShakeIndex);

    /// <summary>Has movido un fader del mando (ya está aplicado).</summary>
    private void OnMandoStripPlayed(int page, StripSlotDef slot, int cc)
    {
        // t132: al dejar el Giro en el centro, la imagen se endereza sola en vez de quedarse torcida
        if (slot.Kind == StripSlotKind.Fx && slot.FxIndex == FxSpinIndex && Math.Abs(cc - 64) <= 3) RequestStraighten(StripModesService.DeckOfPage(page), 400);
        if (!SeGraba(slot)) return;
        var now = Environment.TickCount64;
        var xf = slot.Kind == StripSlotKind.Crossfade;
        var deck = xf ? 0 : StripModesService.DeckOfPage(page);
        var fx = xf ? 0 : slot.FxIndex;
        var beat = BeatMsNow();
        var both = _bothDecks && !xf; // con «Dos decks», la frase es para los dos
        if (_run is { } r) r.Lanes.RemoveAll(l => (l.D == deck || both && l.D == 3 - deck) && l.Fx == fx); // ese fader lo llevas tú
        if (_playDown)
        {
            _pianoTouched[(xf ? 0 : page, slot.Strip)] = now;
            _piano.Nota(deck, fx, cc, now, beat);
            if (both) _piano.Nota(3 - deck, fx, cc, now, beat);
            return;
        }
        if (!_loose.Grabando) _loose.Empieza(BeatInBarNow(), now);
        _loose.Nota(deck, fx, cc, now, beat);
        if (both) _loose.Nota(3 - deck, fx, cc, now, beat);
        _looseTick = now;
        EnsureFraseTimer();
    }

    /// <summary>t130: un pad de preset. Con PLAY apretado entra en la frase; sin PLAY, una melodía de 8 golpes o más se guarda sola.</summary>
    private void OnPresetPadPlayed(int note)
    {
        var now = Environment.TickCount64;
        var deck = ShiftDeck();
        if (_run is { } r) r.Pads = false; // los pads los llevas tú
        if (_playDown) { _piano.Nota(deck, Frase.PadFx, note, now, BeatMsNow()); return; }
        if (!_loose.Grabando) _loose.Empieza(BeatInBarNow(), now);
        _loose.Nota(deck, Frase.PadFx, note, now, BeatMsNow());
        _looseTick = now;
        EnsureFraseTimer();
    }

    /// <summary>Toca el pad guardado en la hoja que esté puesta ahora.</summary>
    private void TocaPad(Frase f, int deck, int note)
    {
        if (PlaylistSheetsStore.ActiveSheet(_playlists) is not { } sh || note is < 0 or > 63) return;
        var row = 7 - note / 8;
        var col = note % 8;
        if (PlaylistSheet.IsBarCol(col) || _library.FindByRelative(sh.Slots[PlaylistSheet.IndexOf(col, row)]) is not { } item) return;
        LoadPresetItemIntoBeatDrop(item, $"Frase {f.Id} · pad {row + 1}{(char)('A' + col)} / hoja «{sh.Name}» → ", deck);
    }

    /// <summary>Fader soltado en modo piano: vuelve a donde estaba en medio beat.</summary>
    private void PianoSuelta((int Page, int Strip) k)
    {
        if (!_pianoBase.TryGetValue(k, out var v)) return;
        var now = Environment.TickCount64;
        var ms = Math.Clamp(BeatMsNow() / 2, 120, 400);
        if (k.Strip == StripModesService.CrossfadeStrip)
        {
            _piano.Nota(0, 0, -1, now, BeatMsNow());
            GlideFx(_stripModes.ActivePage, StripModesService.CrossfadeStrip, v, ms);
        }
        else
        {
            var slot = StripModesService.Slot(k.Page, k.Strip);
            var deck = StripModesService.DeckOfPage(k.Page);
            _piano.Nota(deck, slot.FxIndex, -1, now, BeatMsNow());
            GlideFx(k.Page, k.Strip, v, ms);
            if (_bothDecks && FxSlot(3 - deck, slot.FxIndex) is { } twin && _pianoBase.TryGetValue((twin.Page, twin.Strip), out var tv))
                GlideFx(twin.Page, twin.Strip, tv, ms);
            if (_bothDecks) _piano.Nota(3 - deck, slot.FxIndex, -1, now, BeatMsNow());
        }
        StartGlides();
    }

    private void GuardaFrase(Frase f)
    {
        var first = f.Pistas.Take(3).Select(p => p.Fx == Frase.PadFx ? "Pads" : p.D == 0 ? "Crossfade" : FxSlot(p.D, p.Fx)?.Label ?? "?").Distinct();
        f.Nombre = string.Join(" + ", first);
        Frases.Add(f);
        _lastFrase = f;
        _lastFraseTick = Environment.TickCount64;
        _rec?.Write("frase", new() { ["what"] = "guarda", ["id"] = f.Id, ["name"] = f.Nombre, ["origen"] = f.Origen, ["beats"] = f.Beats, ["notas"] = f.Notas.Count });
    }

    /// <summary>Voto que llega después de una frase.</summary>
    private void FraseVoto(int sign)
    {
        if (sign < 0 && _run is not null) ParaFrase("eso no");
        if (_lastFrase is not { } f || Environment.TickCount64 - _lastFraseTick > FraseVotoMs) return;
        f.Puntos = Math.Clamp(f.Puntos + sign, -3, 5);
        _lastFraseTick = 0; // un voto por vez que suena
        Frases.Save();
    }

    // ------------------------------------------------------------------ repetir una frase

    private sealed class FraseLane { public int D, Fx, SrcD; public StripSlotDef? Slot; public double Base, Now; }
    private sealed class FraseRun
    {
        public required Frase F;
        public required List<FraseLane> Lanes;
        public double Pos, Depth = 1; // Pos < 0 = espera al «1»
        public int Loops;
        public bool Auto, Pads;
        public int PadSwap; // deck que no se ve: sus pads van al otro
    }
    private FraseRun? _run;
    private long _runTick, _runUiTick;

    private void TocaFrase(Frase f, int loops, double depth, string src, bool auto = false)
    {
        ParaFrase(null);
        var xf = _stripModes.CrossfadeCc;
        var hide = xf >= 119 ? 1 : xf <= 8 ? 2 : 0; // deck que no se ve
        var lanes = new List<FraseLane>();
        foreach (var (d, fx) in f.Pistas)
        {
            var to = d != 0 && d == hide && !f.Pistas.Contains((3 - d, fx)) ? 3 - d : d; // que se note en el que se ve
            if (fx == Frase.PadFx) continue; // t130: van aparte
            if (d == 0 && auto) continue; // el crossfade del automático es suyo
            if (d == 0) lanes.Add(new FraseLane { D = 0, SrcD = 0, Base = xf, Now = xf });
            else if (FxSlot(to, fx) is { } slot)
            {
                var v = (double)_stripModes.GetPanelValue(slot.Page, slot.Strip);
                lanes.Add(new FraseLane { D = to, SrcD = d, Fx = fx, Slot = slot, Base = v, Now = v });
            }
        }
        var pads = f.TienePads && !auto;
        if (lanes.Count == 0 && !pads) return;
        foreach (var l in lanes) _fxGlides.RemoveAll(g => l.Slot is null ? g.Strip == StripModesService.CrossfadeStrip : g.Page == l.Slot.Page && g.Strip == l.Slot.Strip);
        var beat = BeatMsNow();
        var st = _clock?.State ?? default;
        var wait = st.HasTempo && st.Signal ? st.MsUntilNext(ClockUnit.Bar, BeatClockAnalyzer.NowMs()) / beat : 0;
        _run = new FraseRun { F = f, Lanes = lanes, Loops = loops, Depth = depth, Pos = -wait, Auto = auto, Pads = pads, PadSwap = f.Pistas.Contains((3 - hide, Frase.PadFx)) ? 0 : hide };
        f.Veces++;
        _lastFrase = f;
        _lastFraseTick = Environment.TickCount64 + (long)((wait + f.Beats * loops) * beat); // se puede votar mientras suena y 8 s después
        _rec?.Write("frase", new() { ["what"] = "toca", ["id"] = f.Id, ["name"] = f.Nombre, ["loops"] = loops, ["src"] = src });
        StatusText.Text = $"{src} → frase «{f.Nombre}», {f.Beats / 4:0} compás(es) × {loops}. PLAY mantenido = parar.";
        EnsureFraseTimer();
    }

    /// <summary>Otra cosa (reset, pad, transición) mueve esa barra: la frase la deja en paz.</summary>
    private void FraseCede(int page, int strip) =>
        _run?.Lanes.RemoveAll(l => l.Slot is null ? strip == StripModesService.CrossfadeStrip : l.Slot.Page == page && l.Slot.Strip == strip);

    private void ParaFrase(string? why)
    {
        if (_run is not { } r) return;
        _run = null;
        var ms = Math.Clamp(BeatMsNow(), 150, 700);
        foreach (var l in r.Lanes)
            GlideFx(l.Slot?.Page ?? _stripModes.ActivePage, l.Slot?.Strip ?? StripModesService.CrossfadeStrip, (int)Math.Round(l.Base), ms);
        StartGlides();
        ScheduleStripModesSave();
        if (why is null) return;
        _rec?.Write("frase", new() { ["what"] = "fin", ["id"] = r.F.Id, ["why"] = why });
        StatusText.Text = $"Frase «{r.F.Nombre}»: {why}.";
    }

    private void FraseTick()
    {
        var now = Environment.TickCount64;
        var dt = Math.Clamp(now - _runTick, 0, 200);
        _runTick = now;
        if (_playDown)
        {
            if (now - _playDownTick >= PlayHoldMs)
            foreach (var k in _pianoTouched.Where(x => now - x.Value > PianoSpringMs).Select(x => x.Key).ToList()) { _pianoTouched.Remove(k); PianoSuelta(k); }
            if (now - _playDownTick > PlayHoldMaxMs) PlayUp();
        }
        if (_loose.Grabando && now - _looseTick > LooseGapMs)
        {
            if ((_loose.Melodia || _loose.Cuenta >= (_bothDecks ? 12 : 6) && _loose.Pistas >= (_bothDecks ? 4 : 2) && _loose.Dura >= 1) && _loose.Termina("suelta", _musicNow.Print) is { } f) GuardaFrase(f);
            _loose.Olvida();
        }
        if (_run is { } r)
        {
            var beat = BeatMsNow();
            var was = r.Pos;
            r.Pos += dt / beat;
            var st = _clock?.State ?? default;
            if (r.Pos > 0 && st.HasTempo && st.Signal) // no perder el compás si el tempo se ajusta
            {
                var d = st.BarPhase(BeatClockAnalyzer.NowMs()) * 4 - r.Pos % 4;
                d -= 4 * Math.Round(d / 4);
                if (Math.Abs(d) < 0.5) r.Pos += d * 0.04;
            }
            if (r.Pads && r.Pos >= 0)
                foreach (var n in r.F.PadsEntre(Math.Max(was, -0.0001), Math.Min(r.Pos, r.F.Beats * r.Loops - 0.0001)).ToList()) TocaPad(r.F, n.D == r.PadSwap ? 3 - n.D : n.D, n.V);
            if (r.Pos >= r.F.Beats * r.Loops || r.Lanes.Count == 0 && !r.Pads) ParaFrase(r.Lanes.Count == 0 && !r.Pads && r.Pos < r.F.Beats * r.Loops ? "sus barras ya las mueve otra cosa" : "terminada");
            else if (r.Pos >= 0)
            {
                var xfMoved = false;
                _glideBatch = true;
                try
                {
                    foreach (var l in r.Lanes)
                    {
                        var want = r.F.Valor((l.SrcD, l.Fx), r.Pos % r.F.Beats) is { } v ? l.Base + (v - l.Base) * r.Depth : l.Base;
                        l.Now += (want - l.Now) * Math.Min(1, dt / 45.0);
                        if (l.Slot is null) { _stripModes.SetPanelValueFine(_stripModes.ActivePage, StripModesService.CrossfadeStrip, l.Now); xfMoved = true; }
                        else _stripModes.SetPanelValueFine(l.Slot.Page, l.Slot.Strip, l.Now);
                    }
                }
                finally { _glideBatch = false; }
                if (xfMoved) { try { NotifyCrossfadeChanged(); } catch { } }
                if (now - _runUiTick > 120) { _runUiTick = now; try { RefreshStripModeUi(); } catch { } }
                else PushFxAll();
            }
        }
        if (_run is null && !_playDown && !_loose.Grabando) _fraseTimer!.Stop();
    }

    // ------------------------------------------------------------------ el automático también toca

    private int _autoFraseLast;

    /// <summary>En un drop o al empezar frase: a veces, una de las tuyas, más suave y solo si no estás tocando.</summary>
    private void AutoFrase(bool drop)
    {
        if (_run is not null || _playDown || !(AutoOn(1) || AutoOn(2)) || Environment.TickCount64 - _handsTick < 15000) return;
        if (Random.Shared.NextDouble() > (drop ? 0.6 : 0.3)) return;
        if (Frases.Elige(_musicNow.Print, _autoFraseLast, Random.Shared.NextDouble) is not { } f) return;
        _autoFraseLast = f.Id;
        TocaFrase(f, 2, 0.75, "Auto", auto: true);
    }
}
