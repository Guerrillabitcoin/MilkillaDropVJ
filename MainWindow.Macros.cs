using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t125: transiciones en los pads 1–16 (4×4 de abajo a la derecha del mando).
///  · Pad = el efecto entra despacio en el deck 1 (SHIFT: deck 2). Otra vez = vuelve. Se pueden sumar varias.
///  · Duración en compases: unas cortas y otras largas, y acaban en un «1». El strip «Tiempo FX» (hojas B y F, G)
///    las acorta o alarga todas (×¼ … ×4).
///  · Ritmo aprendido: si una la sueles quitar pronto, entra más rápido; si la dejas mucho, más lenta
///    (entre la mitad y el doble de su duración de fábrica, a partir del tercer uso).
///  · Un pad con barras guardadas por ti (DUPLICATE + pad) sigue cargando tus barras.
/// También: «Calma» (parpadeo), ajustes de la mezcla y «preparar transición» (MUTE).
/// </summary>
public partial class MainWindow
{
    private sealed record MacroDef(string Name, double Bars, string Led, (int Fx, int Cc)[] Fx, double? Anim = null, bool Cycle = false);

    // Índices del canal FX: ver BeatDropFxChannel / StripModesService.
    private static readonly MacroDef[] Macros =
    {
        // 1–4: luz y color (cortas)
        new("Menos brillo", 2, "warmyellow", new[] { (0, 42), (42, 86) }),
        new("Blanco y negro", 4, "warmyellow", new[] { (2, 0) }),
        new("Full glow", 4, "warmyellow", new[] { (28, 118), (1, 74) }),
        new("Negativo", 1, "warmyellow", new[] { (4, 127) }),
        // 5–8: geometría
        new("Caleido", 8, "magenta", new[] { (9, 64) }),
        new("Espejo", 4, "magenta", new[] { (10, 100) }),
        new("Acercar", 8, "magenta", new[] { (6, 88) }),
        new("Ojo de pez", 8, "magenta", new[] { (17, 112) }),
        // 9–12: movimiento
        new("Parar", 4, "green", new[] { (25, 0) }, Anim: 0.0),
        new("Giro lento", 8, "green", new[] { (8, 80) }),
        new("Túnel", 8, "green", new[] { (35, 86), (34, 64) }),
        new("Remolino", 8, "green", new[] { (36, 86), (34, 64) }),
        // 13–16: viajes (largas)
        new("Estela", 8, "cyan", new[] { (34, 80) }),
        new("Viaje de color", 16, "cyan", new[] { (3, 127) }, Cycle: true),
        new("Onírico", 16, "cyan", new[] { (16, 56), (29, 56) }),
        new("A negro", 4, "cyan", new[] { (5, 0) })
    };
    private const int MacroCount = 16;
    private const int MacroBlack = 15;

    /// <summary>Cuándo se encendió cada transición (Environment.TickCount64; 0 = apagada). [deck, índice]</summary>
    private readonly long[,] _macroSince = new long[3, MacroCount];

    private static string MacroName(int idx) => idx is >= 0 and < MacroCount ? Macros[idx].Name : "";
    private bool IsMacroOn(int idx, int deck) => idx is >= 0 and < MacroCount && deck is 1 or 2 && _macroSince[deck, idx] != 0;

    private int MacroLedValue(int idx)
    {
        if (idx is < 0 or >= MacroCount) return 0;
        return StateLed(IsMacroOn(idx, 1), IsMacroOn(idx, 2)); // t127: naranja D1, azul D2, magenta los dos
    }

    // ------------------------------------------------------------------ tiempo en compases

    private double BarMs(out bool clockOk)
    {
        var st = _clock?.State ?? default;
        clockOk = st.Signal && st.HasTempo && st.Confidence >= 0.3 && st.Bpm is >= 60 and <= 220;
        return 240000.0 / (clockOk ? st.Bpm : 140.0);
    }

    /// <summary>Compases → milisegundos, acabando en un «1» si hay reloj. Máximo 2 minutos.</summary>
    private double BarsToMs(double bars)
    {
        var bar = BarMs(out var ok);
        if (!ok || bars < 1) return Math.Clamp(bars * bar, 150, 120000);
        var whole = Math.Max(1, Math.Round(bars));
        var next = _clock!.State.MsUntilNext(ClockUnit.Bar, BeatClockAnalyzer.NowMs());
        var ms = next + (whole - 1) * bar;
        if (next < bar * 0.5) ms += bar; // pulsado casi en el «1»: cuenta entero el siguiente
        return Math.Clamp(ms, 150, 120000);
    }

    /// <summary>Strip «Tiempo FX»: centro = ×1, abajo = ×¼, arriba = ×4.</summary>
    private static double TimeFactor(int cc) => Math.Pow(2, (Math.Clamp(cc, 0, 127) - 64) / 32.0);

    // ------------------------------------------------------------------ encender / apagar

    private void ToggleMacro(int idx, int deck, string src, double? quickBars = null)
    {
        if (idx is < 0 or >= MacroCount || deck is not (1 or 2)) return;
        var m = Macros[idx];
        var turnOn = !IsMacroOn(idx, deck);
        var bars = MacroBars(idx) * TimeFactor(_stripModes.MixValue(StripModesService.MixTime));
        if (!turnOn) bars = Math.Max(0.5, bars / 2); // la vuelta, en la mitad
        var ms = quickBars is { } q ? Math.Clamp(q * BarMs(out _), 150, 2000) : BarsToMs(bars); // t129: al soltar un pad mantenido, rápido

        if (turnOn) _macroSince[deck, idx] = Environment.TickCount64;
        else EndMacro(deck, idx, learn: quickBars is null);

        foreach (var (fx, cc) in m.Fx)
        {
            var slot = FxSlot(deck, fx);
            if (slot is null) continue;
            GlideFx(slot.Page, slot.Strip, turnOn ? cc : MacroTargetOrNeutral(deck, slot), ms);
        }
        if (m.Anim is double anim && _bars.FirstOrDefault(b => b.Key == "AnimSpeed") is { } bar)
            GlideRate(deck, bar, turnOn ? anim : 1.0, ms);
        if (!turnOn && m.Fx.Any(f => f.Fx == FxSpinIndex)) RequestStraighten(deck, ms);
        StartGlides();
        if (turnOn && m.Cycle) FinishCycleAfter(deck, idx, _macroSince[deck, idx], ms);

        try { RebuildSheetMatrix(); } catch { }
        StatusText.Text = $"{src} → {m.Name} {(turnOn ? "entra" : "se va")} en el deck {deck} · {ms / 1000.0:0.#} s.";
        _rec?.Write("macro", new()
        {
            ["deck"] = deck, ["pad"] = idx + 1, ["name"] = m.Name, ["on"] = turnOn, ["fadeMs"] = Math.Round(ms), ["src"] = src
        });
    }

    private static StripSlotDef? FxSlot(int deck, int fx) =>
        StripModesService.FxSlotsOfDeck(deck).FirstOrDefault(s => s.FxIndex == fx);

    /// <summary>A dónde vuelve una barra: al valor de otra transición encendida que también la use, o a neutro.</summary>
    private int MacroTargetOrNeutral(int deck, StripSlotDef slot)
    {
        for (var i = 0; i < MacroCount; i++)
        {
            if (!IsMacroOn(i, deck)) continue;
            foreach (var (fx, cc) in Macros[i].Fx)
                if (fx == slot.FxIndex) return cc;
        }
        return slot.FxNeutralCc;
    }

    /// <summary>«Viaje de color»: al dar la vuelta entera queda igual que al principio, así que se apaga sola.</summary>
    private void FinishCycleAfter(int deck, int idx, long since, double ms)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms + 120) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_macroSince[deck, idx] != since) return; // ya la quitaste o se reinició
            _macroSince[deck, idx] = 0;
            foreach (var (fx, _) in Macros[idx].Fx)
                if (FxSlot(deck, fx) is { } slot && _stripModes.GetPanelValue(slot.Page, slot.Strip) >= 126)
                    _stripModes.SetPanelValue(slot.Page, slot.Strip, slot.FxNeutralCc);
            ScheduleStripModesSave();
            try { RefreshStripModeUi(); RebuildSheetMatrix(); } catch { }
        };
        t.Start();
    }

    private void EndMacro(int deck, int idx, bool learn)
    {
        var since = _macroSince[deck, idx];
        _macroSince[deck, idx] = 0;
        if (learn && since != 0 && !Macros[idx].Cycle) LearnMacro(idx, (Environment.TickCount64 - since) / BarMs(out _));
    }

    /// <summary>
    /// Un reset (GRID, CLEAR…) apaga las transiciones de ese deck. Quien llama mueve las barras; aquí se cortan sus
    /// fundidos en curso para que no peleen con el reset. colorOnly: solo las de la hoja Color.
    /// </summary>
    private void ForgetMacros(int deck, bool colorOnly)
    {
        if (!colorOnly) ForgetDuo(); // t126
        var any = false;
        for (var i = 0; i < MacroCount; i++)
        {
            if (!IsMacroOn(i, deck)) continue;
            if (colorOnly && !Macros[i].Fx.Any(f => f.Fx <= 5)) continue;
            EndMacro(deck, i, learn: true);
            any = true;
        }
        _fxGlides.RemoveAll(g => g.Strip is > 0 and < 7 && StripModesService.DeckOfPage(g.Page) == deck &&
                                 (!colorOnly || StripModesService.Slot(g.Page, g.Strip).FxIndex <= 5));
        if (any) RefreshMacroPadsSoon();
    }

    private void ForgetMacrosOnPage(int deck, int page)
    {
        var any = false;
        for (var i = 0; i < MacroCount; i++)
        {
            if (!IsMacroOn(i, deck)) continue;
            var here = Macros[i].Fx.Any(f => FxSlot(deck, f.Fx)?.Page == page) ||
                       Macros[i].Anim is not null && page % 8 is 1 or 5 && page < 8;
            if (!here) continue;
            EndMacro(deck, i, learn: true);
            any = true;
        }
        if (any) RefreshMacroPadsSoon();
    }

    private void RefreshMacroPadsSoon()
    {
        try { Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { try { RebuildSheetMatrix(); } catch { } })); }
        catch { }
    }

    /// <summary>
    /// Al cargar un preset, Color vuelve a neutro (t93). t125: salvo lo que tengas puesto con una transición
    /// (p. ej. blanco y negro). «A negro» sí se quita: si no, el preset nuevo no se vería.
    /// </summary>
    private void ResetColorOnLoad(int deck)
    {
        if (IsMacroOn(MacroBlack, deck))
        {
            EndMacro(deck, MacroBlack, learn: false);
            RefreshMacroPadsSoon();
        }
        _fxGlides.RemoveAll(g => StripModesService.DeckOfPage(g.Page) == deck && g.Strip is > 0 and < 7 &&
                                 StripModesService.Slot(g.Page, g.Strip).FxIndex == 5);
        var keep = new List<(int Page, int Strip, int Value)>();
        for (var i = 0; i < MacroCount; i++)
        {
            if (!IsMacroOn(i, deck)) continue;
            foreach (var (fx, _) in Macros[i].Fx)
                if (fx <= 5 && FxSlot(deck, fx) is { } slot)
                    keep.Add((slot.Page, slot.Strip, _stripModes.GetPanelValue(slot.Page, slot.Strip)));
        }
        _stripModes.ResetColor(deck);
        foreach (var (page, strip, value) in keep) _stripModes.SetPanelValue(page, strip, value);
        DuoAfterLoad(deck); // t126
    }

    // ------------------------------------------------------------------ ritmo aprendido

    public sealed class MacroHabit
    {
        public int Uses { get; set; }
        /// <summary>Media de compases que la dejas puesta.</summary>
        public double HoldBars { get; set; }
    }

    private static string MacroHabitsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ", "transiciones-aprendidas.json");
    private Dictionary<int, MacroHabit>? _macroHabits;

    private Dictionary<int, MacroHabit> MacroHabits()
    {
        if (_macroHabits is not null) return _macroHabits;
        try
        {
            if (File.Exists(MacroHabitsPath))
                _macroHabits = JsonSerializer.Deserialize<Dictionary<int, MacroHabit>>(File.ReadAllText(MacroHabitsPath));
        }
        catch (Exception ex) { MilkillaLog.Write("transiciones aprendidas: " + ex.Message); }
        return _macroHabits ??= new Dictionary<int, MacroHabit>();
    }

    private void LearnMacro(int idx, double heldBars)
    {
        if (heldBars is < 0.5 or > 128) return; // un toque por error, o se quedó puesta y olvidada
        var all = MacroHabits();
        if (!all.TryGetValue(idx + 1, out var h)) all[idx + 1] = h = new MacroHabit();
        h.HoldBars = h.Uses == 0 ? heldBars : h.HoldBars * 0.65 + heldBars * 0.35;
        h.Uses++;
        try { JsonPersist.SaveAtomic(MacroHabitsPath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }

    /// <summary>Duración de entrada: la de fábrica o, desde el tercer uso, la mitad de lo que la sueles dejar puesta.</summary>
    private double MacroBars(int idx)
    {
        var baseBars = Macros[idx].Bars;
        if (!MacroHabits().TryGetValue(idx + 1, out var h) || h.Uses < 3) return baseBars;
        var want = Math.Clamp(h.HoldBars / 2, baseBars / 2, baseBars * 2);
        return Math.Pow(2, Math.Round(Math.Log2(want))); // ½, 1, 2, 4, 8, 16, 32
    }

    private string MacroBarsText(int idx)
    {
        if (idx is < 0 or >= MacroCount) return "";
        var b = MacroBars(idx);
        return b.ToString("0.#", CultureInfo.InvariantCulture) + (b == 1 ? " compás" : " compases");
    }

    // ------------------------------------------------------------------ MUTE: preparar transición

    /// <summary>Deck que se está apagando con MUTE (0 = ninguno).</summary>
    private int _transitionHide;

    private void PrepareTransition(double bars, string src)
    {
        // t127: pulsar otra vez mientras se apaga = acabar ya (antes volvía a empezar o se daba la vuelta)
        var running = _transitionHide != 0 && _fxGlides.Any(g => g.Strip == StripModesService.CrossfadeStrip);
        var to = running ? (_transitionHide == 1 ? 127 : 0) : _stripModes.CrossfadeCc < 64 ? 127 : 0;
        var hide = to == 127 ? 1 : 2;
        var ms = BarsToMs(running ? 1 : bars);
        StopPair(); // t127
        var page = _stripModes.ActivePage;
        _fxGlides.RemoveAll(g => g.Strip == StripModesService.CrossfadeStrip);
        GlideFx(page, StripModesService.CrossfadeStrip, to, ms);
        _transitionHide = hide;
        StartGlides();
        StatusText.Text = $"{src} → el deck {hide} se apaga en {ms / 1000.0:0.#} s y queda limpio para cargarle otro preset. Si mueves el crossfade, mandas tú.";
        _rec?.Write("transition", new() { ["hide"] = hide, ["fadeMs"] = Math.Round(ms), ["src"] = src });
        MilkillaLog.Write($"preparar transición: se apaga el deck {hide} ({ms:0} ms) ← {src}");
    }

    /// <summary>Cuando el crossfade llega al final, el deck que ya no se ve queda con todas las barras a neutro.</summary>
    private void CheckTransitionDone()
    {
        var hide = _transitionHide;
        if (hide == 0 || _fxGlides.Any(g => g.Strip == StripModesService.CrossfadeStrip)) return;
        _transitionHide = 0;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { ResetDecksGlide(new[] { hide }, ResetFastMs, "Transición"); }
            catch (Exception ex) { MilkillaLog.Write("transición: " + ex.Message); }
        }));
    }

    // ------------------------------------------------------------------ Calma y ajustes de la mezcla

    /// <summary>Manda a la mezcla los strips C–F de las hojas B / F.</summary>
    private void PushMixParams()
    {
        GpuMixer.CalmCc = _stripModes.MixValue(StripModesService.MixCalm);
        GpuMixer.KeyCc = _stripModes.MixValue(StripModesService.MixKey);
        GpuMixer.EdgeCc = _stripModes.MixValue(StripModesService.MixEdge);
        GpuMixer.StrengthCc = _stripModes.MixValue(StripModesService.MixStrength);
    }

    /// <summary>CLEAR: Calma apagada → media → fuerte → apagada. Al encenderla corta también Strobe y Temblor.</summary>
    private void CycleCalm(string src)
    {
        var cur = _stripModes.MixValue(StripModesService.MixCalm);
        var next = cur < 20 ? 64 : cur < 90 ? 112 : 0;
        _stripModes.SetMixValue(StripModesService.MixCalm, next);
        PushMixParams();
        if (next > 0)
        {
            for (var deck = 1; deck <= 2; deck++)
                foreach (var fx in new[] { 12, 13 })
                    if (FxSlot(deck, fx) is { } slot) GlideFx(slot.Page, slot.Strip, slot.FxNeutralCc, 300);
            StartGlides();
        }
        ScheduleStripModesSave();
        RefreshStripModeUi();
        StatusText.Text = $"{src} → Calma {(next == 0 ? "apagada" : next < 90 ? "media" : "fuerte")}" +
                          (next > 0 ? ": frena los destellos de la salida." : ".") +
                          (next > 0 && _crossfadeOut?.GpuActive != true ? " Solo actúa con la mezcla por GPU (salida Milkilla abierta)." : "");
        _rec?.Write("calm", new() { ["v"] = next, ["src"] = src });
    }

    private static string FormatMixValue(int index, int cc) => index switch
    {
        StripModesService.MixCalm => cc <= 3 ? "no" : (cc * 100 / 127) + " %",
        StripModesService.MixTime => "×" + TimeFactor(cc).ToString("0.##", CultureInfo.InvariantCulture),
        _ => cc.ToString(CultureInfo.InvariantCulture)
    };

    private static string MixTooltip(int index) => index switch
    {
        StripModesService.MixCalm => "Calma: frena los destellos de la salida, zona por zona. 0 = apagada. En el mando: CLEAR.",
        StripModesService.MixKey => "Recorte: brillo a partir del cual una deck tapa a la otra (modos Luma, Luma D1 y Desplazar).",
        StripModesService.MixEdge => "Borde: duro abajo, difuminado arriba.",
        StripModesService.MixStrength => "Fuerza del modo de fusión.",
        StripModesService.MixTime => "Tiempo FX: duración de las transiciones de los pads 1–16. Centro = normal.",
        _ => ""
    };
}
