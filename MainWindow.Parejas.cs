using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t127: parejas de cada hoja (pads 25–32): dos presets de esa hoja, uno por deck, que entran con transición.
/// Solo hay dos decks, así que entran de uno en uno y siempre en el que no se ve:
///   0 se recoge lo que suena en un deck → 1 carga el nuevo en el oculto → 2 fundido hacia él → 3 carga el segundo en el que
///   ha quedado oculto → 4 se abre la mezcla de los dos, con su fusión.
/// Duración total: strip H «Tiempo transición» (1–60 s). Cada pulsación más = otro efecto; si la pareja ya está puesta,
/// la mezcla se va hacia el otro deck con ese efecto. Tocar el crossfade la deja donde esté.
/// </summary>
public partial class MainWindow
{
    private sealed record ParFx(string Name, (int Fx, int Cc)[] Fx, bool Cut = false);
    private static readonly ParFx[] ParEffects =
    {
        new("Fundido", Array.Empty<(int, int)>()),
        new("Resplandor", new[] { (28, 112), (1, 80) }),
        new("Caleido", new[] { (9, 90) }),
        new("Túnel", new[] { (35, 100), (6, 92) }),
        new("Remolino", new[] { (36, 104), (34, 60) }),
        new("Píxeles", new[] { (11, 72) }),
        new("Cortes a ritmo", Array.Empty<(int, int)>(), Cut: true)
    };

    private sealed class ParRun
    {
        public Momento M = new();
        public string SheetId = "";
        public int N, Target, Keep, Phase, Effect, Wait; // Wait = deck que estamos cargando (0 = ninguno)
        public long LoadAt;
        public double TotalMs;
    }

    private ParRun? _parRun;
    private (string SheetId, int N)? _parActive;   // pareja puesta
    private Momento? _parActiveM;
    private int _parEffect;                        // último efecto usado con la pareja puesta
    private DispatcherTimer? _parTimer, _parCut, _parBack;
    private const int ParLoadMaxMs = 9000;

    // ------------------------------------------------------------------ qué pareja hay en cada pad

    private static bool IsMomentosSheet(PlaylistSheet? sh) => sh?.Pack == PackSheets.MomentosPack;

    private static SheetPair? PairAt(PlaylistSheet? sh, int n) =>
        sh?.Pairs is { } p && n >= 1 && n <= p.Count ? p[n - 1] : null;

    private Momento? PadMomento(PlaylistSheet? sh, int n)
    {
        if (sh is null) return null;
        if (IsMomentosSheet(sh)) return MomentoForPad(n);
        if (PairAt(sh, n) is not { } p) return null;
        var m = new Momento { Name = p.Name, Blend = p.Blend, Crossfade = p.Crossfade, Nota = 3 };
        m.Side1.Key = p.Key1;
        m.Side2.Key = p.Key2;
        foreach (var kv in p.Fx1) m.Side1.Fx[kv.Key] = kv.Value;
        foreach (var kv in p.Fx2) m.Side2.Fx[kv.Key] = kv.Value;
        foreach (var kv in p.Rates1) m.Side1.Rates[kv.Key] = kv.Value;
        foreach (var kv in p.Rates2) m.Side2.Rates[kv.Key] = kv.Value;
        return m;
    }

    private static SheetPair PairFrom(Momento m, bool auto) => new()
    {
        Name = m.Name, Auto = auto, Key1 = m.Side1.Key, Key2 = m.Side2.Key, Blend = m.Blend, Crossfade = m.Crossfade,
        Fx1 = new Dictionary<int, int>(m.Side1.Fx), Fx2 = new Dictionary<int, int>(m.Side2.Fx),
        Rates1 = new Dictionary<string, double>(m.Side1.Rates), Rates2 = new Dictionary<string, double>(m.Side2.Rates)
    };

    // ------------------------------------------------------------------ t130: la base de datos (todos los Guerrilla)

    private Dictionary<string, string> _dbKeys = new(StringComparer.OrdinalIgnoreCase);
    private int _dbCount = -1;

    /// <summary>Nombre sin «Guerrilla» ni extensión → clave del archivo. Sin SENS ni los que fallan.</summary>
    private Dictionary<string, string> Db()
    {
        if (_dbCount == _library.All.Count) return _dbKeys;
        _dbCount = _library.All.Count;
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _library.All)
            if (p.Name.StartsWith("Guerrilla", StringComparison.OrdinalIgnoreCase) && !p.Name.EndsWith(" SENS.milk", StringComparison.OrdinalIgnoreCase))
                d.TryAdd(BareName(p.Name), p.RelativeKey);
        return _dbKeys = d;
    }

    private string? DbKey(string name) => Db().TryGetValue(BareName(name), out var k) && _autoLearn?.IsBanned(k) != true ? k : null;

    /// <summary>Con qué combina lo que suena en el otro deck, según tus votos, el tiempo juntas y los momentos.</summary>
    private List<string> DbPartners(string? other, int max)
    {
        if (string.IsNullOrWhiteSpace(other)) return new();
        var o = BareName(other);
        var l = new List<string?>();
        foreach (var m in Momentos().Where(m => m.Nota >= 4).OrderByDescending(m => m.Nota))
            if (BareName(m.Side1.Key).Equals(o, StringComparison.OrdinalIgnoreCase)) l.Add(DbKey(m.Side2.Key));
            else if (BareName(m.Side2.Key).Equals(o, StringComparison.OrdinalIgnoreCase)) l.Add(DbKey(m.Side1.Key));
        foreach (var (a, b, _) in _autoLearn?.GoodPairs() ?? new())
            if (BareName(a).Equals(o, StringComparison.OrdinalIgnoreCase)) l.Add(DbKey(b));
            else if (BareName(b).Equals(o, StringComparison.OrdinalIgnoreCase)) l.Add(DbKey(a));
        return l.Where(k => k is not null).Select(k => k!).Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }

    /// <summary>Una pareja nueva de la base, sin repetir presets: un momento, una que ya te gustó, o dos tuyos que pegan.</summary>
    private SheetPair? DbPair(HashSet<string> used, bool momentos = true)
    {
        bool Free(string? k) => k is not null && !used.Contains(k);
        if (momentos)
        {
            var mo = Momentos().Where(m => m.Nota >= 4 && Free(DbKey(m.Side1.Key)) && Free(DbKey(m.Side2.Key))).ToList();
            if (mo.Count > 0 && Random.Shared.NextDouble() < 0.4) return PairFrom(mo[Random.Shared.Next(mo.Count)], auto: true);
        }
        var good = (_autoLearn?.GoodPairs() ?? new()).Select(p => (A: DbKey(p.A), B: DbKey(p.B), p.Score))
            .Where(p => Free(p.A) && Free(p.B) && !PackSheets.SameDrawing(p.A!, p.B!)).Take(40).ToList();
        if (good.Count > 0 && Random.Shared.NextDouble() < 0.6)
        {
            var r = Random.Shared.NextDouble() * good.Sum(p => p.Score);
            foreach (var p in good) { r -= p.Score; if (r <= 0) return NewPair(p.A!, p.B!); }
        }
        // probar algo nuevo: de 40 al azar, el más tuyo, con el que mejor le vaya
        var keys = Db().Values.Where(k => Free(k) && _autoLearn?.IsBanned(k) != true).OrderBy(_ => Random.Shared.Next()).Take(41).ToList();
        if (keys.Count < 2) return null;
        var bpm = _clock?.State.Bpm ?? 0;
        double Own(string k) => _autoLearn?.Score(k, bpm) ?? 0;
        var a = keys.OrderByDescending(Own).First();
        var b = keys.Where(k => k != a).OrderByDescending(k => PairTaste(a, k) + 0.5 * Own(k)).First();
        return NewPair(a, b);
    }

    private HashSet<string> PairKeysInUse() => new(
        _playlists.Sheets.Where(s => !IsMomentosSheet(s)).SelectMany(s => s.Pairs ?? new()).Where(p => p is not null && (!p.Auto || p.FromDb)).SelectMany(p => new[] { p!.Key1, p.Key2 }),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rellena los huecos con combinaciones de toda la base Guerrilla (t130; antes, solo de los presets de la hoja), sin repetir
    /// presets entre las hojas puestas. Las que guardaste tú no se tocan.
    /// </summary>
    private void EnsurePairs(PlaylistSheet sh, bool force = false)
    {
        if (IsMomentosSheet(sh) || (_autoLearn is null && !force) || _library.All.Count == 0) return;
        while (sh.Pairs.Count < PlaylistSheet.PairCount) sh.Pairs.Add(null);
        var changed = false;
        for (var i = 0; i < sh.Pairs.Count; i++) // las automáticas de antes salían de la hoja: se vuelven a elegir, y las que ya no existen
            if (sh.Pairs[i] is { Auto: true } old && (!old.FromDb || _library.FindByRelative(old.Key1) is null || _library.FindByRelative(old.Key2) is null)) { sh.Pairs[i] = null; changed = true; }
        if (sh.Pairs.Contains(null) && Db().Count >= 2)
        {
            var used = PairKeysInUse();
            for (var i = 0; i < sh.Pairs.Count; i++)
            {
                if (sh.Pairs[i] is not null) continue;
                if (DbPair(used) is not { } p) break;
                p.Auto = true;
                p.FromDb = true;
                sh.Pairs[i] = p;
                used.Add(p.Key1);
                used.Add(p.Key2);
                changed = true;
            }
        }
        if (changed) ScheduleSavePlaylists();
    }

    private double PairTaste(string a, string b)
    {
        var s = (_autoLearn?.PairScore(a, b) ?? 0) + MomentoBonus(a, b) + Random.Shared.NextDouble() * 0.6;
        if (PackSheets.SameDrawing(a, b)) s -= 4;
        return s;
    }

    private static SheetPair NewPair(string a, string b) => new()
    {
        Name = ShortTitle(a) + " + " + ShortTitle(b), Key1 = a, Key2 = b, Blend = "Recorte luma", Crossfade = 72
    };

    private static string ShortTitle(string key) => BareName(key).Split(" - ")[^1];

    // ------------------------------------------------------------------ pads 25–32

    private void PressPairPad(int n, string src)
    {
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return;
        if (DuplicateHeld) { SavePair(sh, n, src); return; }
        EnsurePairs(sh, force: true);
        if (PadMomento(sh, n) is not { } m)
        {
            StatusText.Text = $"Pareja {n}: vacía. Hacen falta presets en la hoja, o mantén DUPLICATE y pulsa este pad para guardar lo que suena.";
            return;
        }
        if (_parRun is { } run && run.SheetId == sh.Id && run.N == n) { NextRunEffect(run, src); return; }
        if (_parRun is null && _parActive == (sh.Id, n)) { SweepPair(src); return; }
        StartPair(m, sh, n, src);
    }

    /// <summary>Guarda lo que suena en el pad n de esta hoja (y en la base de momentos, para aprender).</summary>
    private void SavePair(PlaylistSheet sh, int n, string src)
    {
        if (IsMomentosSheet(sh)) { SaveMomento(n, src); return; }
        if (!SaveMomento(0, src)) return;
        if (Momentos().LastOrDefault() is not { } m) return;
        while (sh.Pairs.Count < PlaylistSheet.PairCount) sh.Pairs.Add(null);
        sh.Pairs[n - 1] = PairFrom(m, auto: false);
        _parActive = (sh.Id, n);
        _parActiveM = m;
        ScheduleSavePlaylists();
        RebuildSheetMatrix();
        StatusText.Text = $"{src} → guardado en la pareja {n} de «{sh.Name}»: {m.Name}.";
    }

    // ------------------------------------------------------------------ entrada con transición

    private double PairTimeMs => Math.Clamp(_playlists.TransitionSeconds, 1, 60) * 1000;

    /// <summary>Ajusta una duración para que acabe en un golpe de la música (si hay reloj).</summary>
    private double OnBeat(double ms)
    {
        var bar = BarMs(out var ok);
        if (!ok) return Math.Max(60, ms);
        var beat = bar / 4;
        var next = _clock!.State.MsUntilNext(ClockUnit.Beat, BeatClockAnalyzer.NowMs());
        return Math.Max(60, next + Math.Max(0, Math.Round((ms - next) / beat)) * beat);
    }

    private void StartPair(Momento m, PlaylistSheet sh, int n, string src)
    {
        for (var d = 1; d <= 2; d++)
            if (_library.FindByRelative(m.Side(d).Key) is null)
            {
                StatusText.Text = $"Pareja «{m.Name}»: no encuentro {m.Side(d).Short} en la biblioteca.";
                return;
            }
        StopPair();
        CancelEmergency("has lanzado una pareja");
        DisarmGolpe(null);
        _momentoLoading = null;
        _transitionHide = 0;
        _parActive = null;
        var keep = _stripModes.CrossfadeCc < 64 ? 1 : 2;
        _parRun = new ParRun { M = m, SheetId = sh.Id, N = n, Keep = keep, Target = 3 - keep, TotalMs = PairTimeMs };
        _parEffect = 0;
        _rec?.Write("pareja", new()
        {
            ["what"] = "start", ["sheet"] = sh.Name, ["pad"] = n, ["name"] = m.Name, ["a"] = m.Side1.Short, ["b"] = m.Side2.Short,
            ["totalMs"] = Math.Round(_parRun.TotalMs), ["src"] = src
        });
        MilkillaLog.Write($"pareja {n} de «{sh.Name}»: {m.Name} ({_parRun.TotalMs / 1000:0.#} s) ← {src}");
        // 0: recoger lo que suena en un solo deck
        var gone = keep == 1 ? _stripModes.CrossfadeCc <= 3 : _stripModes.CrossfadeCc >= 124;
        var ms = gone ? 0 : OnBeat(_parRun.TotalMs * 0.2);
        if (!gone) MoveCrossfade(keep == 2 ? 127 : 0, ms);
        SayPair(_parRun, src);
        After(ms + 30);
        RefreshLightPadsSoon();
    }

    private void SayPair(ParRun r, string src) =>
        StatusText.Text = $"{src} → «{r.M.Name}» entra en unos {r.TotalMs / 1000:0.#} s · {ParEffects[r.Effect].Name}. Otra pulsación = otro efecto.";

    private void NextRunEffect(ParRun r, string src)
    {
        r.Effect = (r.Effect + 1) % ParEffects.Length;
        _rec?.Write("pareja", new() { ["what"] = "fx", ["pad"] = r.N, ["fx"] = ParEffects[r.Effect].Name, ["src"] = src });
        SayPair(r, src);
    }

    private void MoveCrossfade(int to, double ms)
    {
        _fxGlides.RemoveAll(g => g.Strip == StripModesService.CrossfadeStrip);
        GlideFx(_stripModes.ActivePage, StripModesService.CrossfadeStrip, to, ms);
        StartGlides();
    }

    private void After(double ms)
    {
        if (_parTimer is null)
        {
            _parTimer = new DispatcherTimer(DispatcherPriority.Send);
            _parTimer.Tick += (_, _) =>
            {
                _parTimer!.Stop();
                try { PairStep(); }
                catch (Exception ex) { MilkillaLog.Write("pareja: " + ex); StopPair(); }
            };
        }
        _parTimer.Stop();
        _parTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(10, ms));
        _parTimer.Start();
    }

    /// <summary>Ha acabado una espera: pasa a lo siguiente.</summary>
    private void PairStep()
    {
        if (_parRun is not { } r) return;
        if (r.Wait != 0) // seguimos esperando una carga
        {
            if (Environment.TickCount64 - r.LoadAt > ParLoadMaxMs)
            {
                StopPair();
                StatusText.Text = $"Pareja «{r.M.Name}»: un preset no ha cargado a tiempo; lo dejo como está.";
                return;
            }
            After(100);
            return;
        }
        switch (r.Phase)
        {
            case 0: // oculto libre: carga el primero
                r.Phase = 1;
                LoadPairSide(r, r.Target);
                break;
            case 1: // cargado: fundido hacia él
            {
                r.Phase = 2;
                var ms = OnBeat(r.TotalMs * 0.45);
                Segment(r, r.Keep, r.Target, ms, r.Target == 2 ? 127 : 0);
                After(ms + 40);
                break;
            }
            case 2: // el de antes ya no se ve: carga el segundo ahí
                r.Phase = 3;
                LoadPairSide(r, r.Keep);
                break;
            case 3: // se abre la mezcla
            {
                r.Phase = 4;
                SetBlendMode(BlendIndexOf(r.M.Blend), "Pareja → "); // con un solo deck a la vista, cambiar la fusión no se nota
                var ms = OnBeat(r.TotalMs * 0.35);
                Segment(r, 0, r.Keep, ms, r.M.Crossfade);
                After(ms + 40);
                break;
            }
            default:
                EndPair(r);
                break;
        }
    }

    private void LoadPairSide(ParRun r, int deck)
    {
        var side = r.M.Side(deck);
        var current = deck == 1 ? _decks.PresetKey1 ?? _settings.LastLoadedPreset : _decks.PresetKey2 ?? _settings.LastLoadedPreset2;
        if (string.Equals(current, side.Key, StringComparison.OrdinalIgnoreCase))
        {
            ApplySide(deck, side, 60);
            StartGlides();
            After(80);
            return;
        }
        r.Wait = deck;
        r.LoadAt = Environment.TickCount64;
        LoadPresetItemIntoBeatDrop(_library.FindByRelative(side.Key)!, "Pareja → ", deck);
        After(100);
    }

    /// <summary>La llama cada carga correcta.</summary>
    private void PairDeckReady(int deck, string key)
    {
        if (_parRun is not { } r)
        {
            if (_parActive is not null && _parActiveM is { } m && !string.Equals(m.Side(deck).Key, key, StringComparison.OrdinalIgnoreCase))
            {
                _parActive = null; // has cargado otra cosa encima
                RefreshLightPadsSoon();
            }
            return;
        }
        if (r.Wait != deck || !string.Equals(r.M.Side(deck).Key, key, StringComparison.OrdinalIgnoreCase))
        {
            StopPair(); // has cargado otro preset a mitad: mandas tú
            return;
        }
        ApplySide(deck, r.M.Side(deck), 60);
        StartGlides();
        r.Wait = 0;
        After(120); // que pinte un par de fotogramas antes de enseñarlo
    }

    /// <summary>Un tramo: el que sale se va hacia el efecto y el que entra viene de él hasta sus barras. outDeck 0 = nadie sale.</summary>
    private void Segment(ParRun r, int outDeck, int inDeck, double ms, int xf)
    {
        var fx = ParEffects[r.Effect];
        foreach (var (id, cc) in fx.Fx)
        {
            if (FxSlot(inDeck, id) is { } s)
            {
                _fxGlides.RemoveAll(g => g.Page == s.Page && g.Strip == s.Strip);
                _stripModes.SetPanelValue(s.Page, s.Strip, cc);
                GlideFx(s.Page, s.Strip, r.M.Side(inDeck).Fx.TryGetValue(id, out var v) ? v : s.FxNeutralCc, ms);
            }
            if (outDeck != 0 && FxSlot(outDeck, id) is { } o) GlideFx(o.Page, o.Strip, cc, ms);
        }
        if (fx.Cut && outDeck != 0) CutsTo(inDeck, ms);
        else MoveCrossfade(xf, ms);
        StartGlides();
    }

    /// <summary>Cortes a ritmo entre los dos decks; acaba en el que entra. Como mucho unos tres por segundo.</summary>
    private void CutsTo(int deck, double ms)
    {
        var beat = BarMs(out _) / 4;
        while (beat < 340) beat *= 2;
        var left = Math.Max(1, (int)(ms / beat));
        var on = true;
        void Cut(bool showNew) => MoveCrossfade((deck == 2) == showNew ? 127 : 0, 30);
        Cut(true);
        _parCut?.Stop();
        if (left < 2) return;
        _parCut = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(beat) };
        var timer = _parCut;
        _parCut.Tick += (_, _) =>
        {
            on = --left <= 1 || !on;
            Cut(on);
            if (left <= 1) timer.Stop();
        };
        _parCut.Start();
    }

    private void EndPair(ParRun r)
    {
        _parRun = null;
        _parActive = (r.SheetId, r.N);
        _parActiveM = r.M;
        _parEffect = r.Effect;
        if (r.M.Id > 0) _momentoActive = r.M.Id;
        ScheduleStripModesSave();
        _rec?.Write("pareja", new() { ["what"] = "in", ["pad"] = r.N, ["name"] = r.M.Name, ["fx"] = ParEffects[r.Effect].Name });
        StatusText.Text = $"«{r.M.Name}» puesta. Otra pulsación = la mezcla se mueve con otro efecto.";
        RefreshLightPadsSoon();
    }

    /// <summary>Deja la pareja a medias donde esté y quita el efecto que hubiera a mitad.</summary>
    private void StopPair()
    {
        _parTimer?.Stop();
        _parCut?.Stop();
        RestoreSweep(400, moveXf: false);
        if (_parRun is not { } r) return;
        _parRun = null;
        if (r.Phase is 2 or 4)
        {
            foreach (var (id, _) in ParEffects.SelectMany(e => e.Fx).DistinctBy(f => f.Fx))
                for (var d = 1; d <= 2; d++)
                    if (FxSlot(d, id) is { } s && _fxGlides.Any(g => g.Page == s.Page && g.Strip == s.Strip))
                        GlideFx(s.Page, s.Strip, s.FxNeutralCc, 400);
            StartGlides();
        }
        RefreshLightPadsSoon();
    }

    /// <summary>Con la pareja puesta: la mezcla se va hacia el otro deck pasando por el siguiente efecto.</summary>
    private void SweepPair(string src)
    {
        _parEffect = (_parEffect + 1) % ParEffects.Length;
        var fx = ParEffects[_parEffect];
        var ms = OnBeat(Math.Max(1000, PairTimeMs * 0.5));
        var to = _stripModes.CrossfadeCc >= 64 ? 34 : 93; // manda el otro, pero se siguen viendo los dos
        _transitionHide = 0;
        _parCut?.Stop();
        RestoreSweep(200, moveXf: false); // si aún volvía del efecto anterior
        if (fx.Cut) CutsTo(to >= 64 ? 2 : 1, ms);
        else MoveCrossfade(to, ms);

        var back = _parRestore;
        foreach (var (id, cc) in fx.Fx)
            for (var d = 1; d <= 2; d++)
                if (FxSlot(d, id) is { } s)
                {
                    back.Add((s, _parActiveM?.Side(d).Fx.TryGetValue(id, out var v) == true ? v : s.FxNeutralCc));
                    GlideFx(s.Page, s.Strip, cc, ms / 2);
                }
        StartGlides();
        _parBackXf = fx.Cut ? to : -1;
        _parBack = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(fx.Cut ? ms + 60 : ms / 2) };
        _parBack.Tick += (_, _) => RestoreSweep(ms / 2, moveXf: true);
        _parBack.Start();
        StatusText.Text = $"{src} → {fx.Name}: manda el deck {(to >= 64 ? 2 : 1)}.";
        _rec?.Write("pareja", new() { ["what"] = "sweep", ["pad"] = _parActive?.N ?? 0, ["fx"] = fx.Name, ["to"] = to, ["ms"] = Math.Round(ms), ["src"] = src });
    }

    private readonly List<(StripSlotDef Slot, int Cc)> _parRestore = new();
    private int _parBackXf = -1;

    /// <summary>Vuelta del efecto de SweepPair: cada barra, a donde la tenía la pareja. No hace nada si no hay vuelta pendiente.</summary>
    private void RestoreSweep(double ms, bool moveXf)
    {
        if (_parBack is null) return;
        _parBack.Stop();
        _parBack = null;
        foreach (var (s, cc) in _parRestore) GlideFx(s.Page, s.Strip, cc, ms);
        _parRestore.Clear();
        if (moveXf && _parBackXf >= 0) MoveCrossfade(_parBackXf, 200);
        StartGlides();
        ScheduleStripModesSave();
    }

    // ------------------------------------------------------------------ luces y casillas

    private bool IsPairOn(PlaylistSheet? sh, int n) => sh is not null && _parActive == (sh.Id, n);
    private bool IsPairRunning(PlaylistSheet? sh, int n) => sh is not null && _parRun is { } r && r.SheetId == sh.Id && r.N == n;

    /// <summary>Vacía = apagada, lista = violeta tenue, entrando = violeta parpadeando, puesta = blanca.</summary>
    private int PairPadLed(int n)
    {
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (PadMomento(sh, n) is null) return 0;
        if (IsPairRunning(sh, n)) return _ledPalette.ValueOf("violet", "magenta") + 1; // +1 = mismo color, parpadeando
        return IsPairOn(sh, n) ? _ledPalette.ValueOf("white", "white") : _ledPalette.ValueOf("violet-dim", "turquoise-dim");
    }

    private FrameworkElement BuildPairCell(int n)
    {
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is not null) EnsurePairs(sh);
        var m = PadMomento(sh, n);
        var on = IsPairOn(sh, n);
        var run = IsPairRunning(sh, n);
        var auto = PairAt(sh, n)?.Auto != false && !IsMomentosSheet(sh);
        var b = new Button
        {
            Content = new TextBlock
            {
                Text = (run ? "… " : "") + (m?.Name ?? "—"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                FontSize = 8.5, FontWeight = on || run ? FontWeights.Bold : FontWeights.Normal
            },
            Margin = new Thickness(1),
            Padding = new Thickness(1),
            Background = new SolidColorBrush(on || run ? Color.FromRgb(0x5A, 0x2E, 0x8C) : Color.FromRgb(0x2A, 0x18, 0x40)),
            Foreground = Brushes.Gainsboro,
            BorderBrush = on ? Brushes.White : new SolidColorBrush(auto ? Color.FromRgb(0x4A, 0x3A, 0x5A) : Color.FromRgb(0xB0, 0x80, 0xFF)),
            BorderThickness = new Thickness(on ? 2 : 1),
            ToolTip = (m is null ? $"Pareja {n}: vacía." : $"Pareja {n}: {m.Name}\nD1 {m.Side1.Short}\nD2 {m.Side2.Short}" + (auto ? "\nElegida por Milkilla entre toda la base Guerrilla." : "")) +
                      $"\nClic = entra con transición ({PairTimeMs / 1000:0.#} s, strip H). Más clics = otros efectos." +
                      "\nDUPLICATE + pad en el mando, o clic derecho = guardar aquí lo que suena."
        };
        b.Click += (_, _) => PressPairPad(n, "Panel");
        b.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (PlaylistSheetsStore.ActiveSheet(_playlists) is not { } cur) return;
            var menu = new ContextMenu { PlacementTarget = b };
            void Add(string header, Action act)
            {
                var mi = new MenuItem { Header = header };
                mi.Click += (_, _) => { try { act(); } catch (Exception ex) { StatusText.Text = "Parejas: " + ex.Message; } };
                menu.Items.Add(mi);
            }
            Add($"Guardar aquí lo que suena (pareja {n})", () => SavePair(cur, n, "Panel"));
            if (!IsMomentosSheet(cur))
            {
                Add("Elegir otra pareja de la base", () =>
                {
                    while (cur.Pairs.Count < PlaylistSheet.PairCount) cur.Pairs.Add(null);
                    ReplacePair(cur, n);
                });
            }
            menu.IsOpen = true;
        };
        return b;
    }

    /// <summary>Cambia la pareja n por otra de la base de datos.</summary>
    private void ReplacePair(PlaylistSheet sh, int n)
    {
        if (DbPair(PairKeysInUse()) is not { } p) { StatusText.Text = "Parejas: no quedan presets libres en la base."; return; }
        p.Auto = true;
        p.FromDb = true;
        sh.Pairs[n - 1] = p;
        if (_parActive == (sh.Id, n)) _parActive = null;
        ScheduleSavePlaylists();
        RebuildSheetMatrix();
        StatusText.Text = $"Pareja {n} de «{sh.Name}»: {sh.Pairs[n - 1]!.Name}.";
    }

    private string PairTimeText()
    {
        var bars = PairTimeMs / BarMs(out var ok);
        return $"Transición de las parejas (pads 25–32): {_playlists.TransitionSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s" +
               (ok ? $" · unos {bars.ToString("0.#", CultureInfo.InvariantCulture)} compases." : ".");
    }
}
