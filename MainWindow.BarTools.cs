using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t113:
///  · MUTE / SOLO / GRID del mando = resets con fundido (SHIFT = deck 2).
///      MUTE  → t125: preparar transición: el crossfade se va solo al otro deck (8 compases; SHIFT: 2) y el que se apaga queda limpio.
///      SOLO  → t125: apaga despacio la hoja de faders activa (4 compases; SHIFT: la del otro deck).
///      GRID  → todas las hojas de los dos decks a neutro, fundido lento (SHIFT+GRID: solo el deck 2).
///  · Presets de barras: 4×4 de abajo a la derecha (t115), botones 1–16 numerados desde abajo como los pads de un mando de 4×4.
///      pad = cargar en deck 1 (SHIFT: deck 2) · DUPLICATE mantenido + pad = guardar ahí las barras del deck 1 (SHIFT: deck 2).
///  · Cambio automático D1 / D2 (t114, en la Navegación): cada deck cambia solo cada N compases o cada X tiempo.
///  · Registro de rendimiento cada 10 s en panel.log y en la sesión.
///  · t121: cambio automático que sigue la estructura (espera en el breakdown, entra en el drop) y aprende de tus sesiones.
/// </summary>
public partial class MainWindow
{
    // ------------------------------------------------------------------ CC del mando (plantilla «Milkilla VJ» t113)
    private const int CcClear = 19;
    private const int CcDuplicate = 20;
    private const int CcMute = 114;
    private const int CcSolo = 115;
    private const int CcGrid = 116;

    private const double ResetFastMs = 450;
    private const double PageOffBars = 4;      // t125: SOLO
    private const double TransitionBars = 8;   // t125: MUTE
    private const double ResetSlowMs = 4000;
    private const double BarPresetGlideMs = 300;

    private void InitBarTools()
    {
        try { PushMixParams(); } catch { } // t125
        try { InitPerfLog(); } catch (Exception ex) { MilkillaLog.Write("rendimiento: no arrancó: " + ex.Message); }
        try { InitAuto(); } catch (Exception ex) { MilkillaLog.Write("auto: no arrancó: " + ex.Message); }
    }

    /// <summary>SHIFT del mando / teclado en el mensaje que se está procesando → deck 2.</summary>
    private int ShiftDeck() => _midiShiftSnapshot || TargetDeck() == 2 ? 2 : 1;

    // ------------------------------------------------------------------ botones de hoja (Group / flechas)

    /// <summary>
    /// t113: un botón de grupo o una flecha de banco se acaba de pulsar. La hoja ya es la activa (StripModesService);
    /// aquí se fuerza que el mando vuelva a dibujar los 8 strips y se apunta en el registro.
    /// </summary>
    private void OnStripPageButtonPressed(StripModesResult r, string src)
    {
        _stripLedPage = -1; // el próximo SendStripLeds manda los 8 valores aunque la página no haya cambiado
        var p = _stripModes.ActivePage;
        try
        {
            MilkillaLog.Write($"hoja de barras {StripModesService.PageLetter(p)} · {StripModesService.ModeName(p)} · deck {StripModesService.DeckOfPage(p)} ← {src}" +
                              (r.ModeChanged ? "" : " (ya estaba)"));
        }
        catch { }
    }

    // ------------------------------------------------------------------ MUTE / SOLO / GRID / DUPLICATE

    private bool _dupHeld;
    private long _dupHeldTick;

    /// <summary>DUPLICATE mantenido (con un tope de 20 s por si se perdió el mensaje de soltar).</summary>
    private bool DuplicateHeld => _dupHeld && Environment.TickCount64 - _dupHeldTick < 20000;

    /// <summary>true si el CC era de estas herramientas (y ya está gestionado).</summary>
    private bool HandleBarToolsCc(MidiMessage m)
    {
        if (HandleLeftColumnCc(m)) return true; // t126: SONG, STEP, PAD MODE, AUX, CONTROL = hojas MIX
        switch (m.Number)
        {
            case CcClear: // t125: CLEAR = Calma (apagada → media → fuerte). SHIFT+CLEAR = efectos a neutro, como antes.
            {
                var bound = _midiLearn.BindingForPhysical(isNote: false, m.Channel, m.Number);
                if (bound is not null && !bound.Target.Equals("FxReset", StringComparison.OrdinalIgnoreCase)) return false;
                if (m.Value < 64) return true;
                if (_midiShiftSnapshot) ResetFxActiveDeck("Mando SHIFT+CLEAR → ");
                else CycleCalm("Mando CLEAR");
                return true;
            }
            case CcDuplicate:
                // Si el mapa MIDI le dio otra función a DUPLICATE, se respeta.
                if (_midiLearn.BindingForPhysical(isNote: false, m.Channel, m.Number) is not null) return false;
                _dupHeld = m.Value >= 64;
                _dupHeldTick = Environment.TickCount64;
                if (_dupHeld)
                    StatusText.Text = "DUPLICATE: pulsa un pad de barras (columnas E–H) para guardar ahí las barras del deck 1. Con SHIFT, las del deck 2.";
                return true;
            case CcMute:
                if (m.Value >= 64) { MarkResetLed(0); PrepareTransition(_midiShiftSnapshot ? 2 : TransitionBars, "Mando MUTE"); }
                else SendResetLeds(force: true); // el mando puede apagar el LED al soltar
                return true;
            case CcSolo:
                if (m.Value >= 64)
                {
                    MarkResetLed(1);
                    if (StripModesService.IsDuoPage(_stripModes.ActivePage)) // t126: hoja MIX a cero, despacio
                    {
                        DuoPageZero(_stripModes.ActivePage, BarsToMs(PageOffBars), "Mando SOLO");
                        return true;
                    }
                    var own = StripModesService.DeckOfPage(_stripModes.ActivePage);
                    ResetPageGlide(_midiShiftSnapshot ? 3 - own : own, "Mando SOLO", BarsToMs(PageOffBars));
                    if (_bothDecks) ResetPageGlide(_midiShiftSnapshot ? own : 3 - own, "Mando SOLO", BarsToMs(PageOffBars)); // t126
                }
                else SendResetLeds(force: true);
                return true;
            case CcGrid:
                if (m.Value >= 64)
                {
                    MarkResetLed(2);
                    if (ShiftDeck() == 2) ResetDecksGlide(new[] { 2 }, ResetSlowMs, "Mando SHIFT+GRID");
                    else ResetDecksGlide(new[] { 1, 2 }, ResetSlowMs, "Mando GRID");
                }
                else SendResetLeds(force: true);
                return true;
        }
        return false;
    }

    // LEDs de MUTE / SOLO / GRID: tenues = disponibles, a tope mientras su reset está fundiendo.
    private const int ResetLedIdle = 24;
    private const int ResetLedActive = 127;
    private readonly int?[] _resetLedSent = new int?[3];
    private readonly bool[] _resetLedBusy = new bool[3];

    private void SendResetLeds(bool force)
    {
        SendLeftLeds(force); // t126
        if (!_midiOut.IsOpen || !_midiLearn.Leds.Enabled) return;
        var ccs = new[] { CcMute, CcSolo, CcGrid };
        for (var i = 0; i < 3; i++)
        {
            var v = _resetLedBusy[i] ? ResetLedActive : ResetLedIdle;
            if (!force && _resetLedSent[i] == v) continue;
            if (_midiOut.SendControlChange(StripModesService.MandoChannel, ccs[i], v)) _resetLedSent[i] = v;
        }
    }

    private void MarkResetLed(int which)
    {
        if (which < 0 || which > 2) return;
        _resetLedBusy[which] = true;
        SendResetLeds(force: false);
    }

    /// <summary>La hoja activa (su modo) del deck pedido a neutro (t125: con la duración que se pida).</summary>
    private void ResetPageGlide(int deck, string src, double ms = ResetFastMs)
    {
        var page = StripModesService.TwinPageOnDeck(_stripModes.ActivePage, deck);
        foreach (var slot in StripModesService.SlotsOfPage(page))
        {
            if (slot.Kind == StripSlotKind.Fx)
                GlideFx(slot.Page, slot.Strip, slot.FxNeutralCc, ms);
            else if (slot.Kind == StripSlotKind.Rate && BarForSlot(slot) is { } bar)
                GlideRate(deck, bar, 1.0, ms);
        }
        if (StripModesService.SlotsOfPage(page).Any(sl => sl.Kind == StripSlotKind.Fx && sl.FxIndex == FxSpinIndex))
            RequestStraighten(deck, ms); // t116: que no se quede girada
        ForgetMacrosOnPage(deck, page); // t125
        StartGlides();
        var what = $"hoja {StripModesService.PageLetter(page)} · {StripModesService.ModeName(page)} (deck {deck})";
        StatusText.Text = $"{src} → {what} a neutro en {ms / 1000.0:0.#} s.";
        _rec?.Write("pagereset", new() { ["deck"] = deck, ["page"] = StripModesService.PageLetter(page), ["src"] = src });
        MilkillaLog.Write($"reset {what} ← {src}");
    }

    /// <summary>SOLO / GRID: todas las hojas (2 bancos) y las rates de los decks pedidos a neutro.</summary>
    private void ResetDecksGlide(int[] decks, double ms, string src)
    {
        foreach (var deck in decks)
        {
            ForgetMacros(deck, colorOnly: false); // t125
            foreach (var slot in StripModesService.FxSlotsOfDeck(deck))
                GlideFx(slot.Page, slot.Strip, slot.FxNeutralCc, ms);
            foreach (var bar in _bars)
                GlideRate(deck, bar, 1.0, ms);
            RequestStraighten(deck, ms); // t116: que no se quede girada
        }
        StartGlides();
        var who = decks.Length == 2 ? "los dos decks" : "deck " + decks[0];
        StatusText.Text = $"{src} → todas las hojas de {who} a neutro ({ms / 1000.0:0.#} s). Crossfade y transición sin tocar.";
        _rec?.Write("allreset", new() { ["deck"] = decks.Length == 2 ? 0 : decks[0], ["fadeMs"] = ms, ["src"] = src }); // t125: «ms» pisaba la hora del evento
        MilkillaLog.Write($"reset todas las hojas de {who} ({ms:0} ms) ← {src}");
    }

    /// <summary>Índice del efecto «Giro» (giro continuo) en el canal FX.</summary>
    private const int FxSpinIndex = 8;

    /// <summary>
    /// t116: el Giro acumula ángulo en el visualizador; al pararlo, la imagen se quedaba torcida. Durante el reset
    /// (y 2,5 s más) se pide al visualizador que la enderece. Luego se vuelve a publicar sin la petición.
    /// </summary>
    private void RequestStraighten(int deck, double glideMs)
    {
        if (deck is not (1 or 2)) return;
        var until = Environment.TickCount64 + (long)glideMs + 2500;
        BeatDropFxChannel.StraightenUntil[deck] = Math.Max(BeatDropFxChannel.StraightenUntil[deck], until);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(glideMs + 2600) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { PushFxAll(); } catch { }
        };
        t.Start();
    }

    private BarDef? BarForSlot(StripSlotDef slot)
    {
        var key = MidiLearnService.FindTarget(slot.RateTargetId ?? "")?.BarKey;
        return key is null ? null : _bars.FirstOrDefault(b => b.Key == key);
    }

    // ------------------------------------------------------------------ fundidos de barras

    private sealed class FxGlide
    {
        public int Page, Strip;
        public double From, To, StartMs, DurMs;
    }

    private sealed class RateGlide
    {
        public int Deck;
        public BarDef Bar = null!;
        public double From, To, StartMs, DurMs;
    }

    private readonly List<FxGlide> _fxGlides = new();
    private readonly List<RateGlide> _rateGlides = new();
    private DispatcherTimer? _glideTimer;
    /// <summary>true mientras el fundido mueve barras: no repintar la UI en cada barra (una vez por fotograma).</summary>
    private bool _glideBatch;
    private bool _glideTouchedDeck2;
    private double _glideUiAt;

    private void GlideFx(int page, int strip, int to, double durMs)
    {
        FraseCede(page, strip); // t129: un reset o un efecto manda sobre la frase
        _fxGlides.RemoveAll(g => g.Page == page && g.Strip == strip);
        var from = _stripModes.GetPanelValue(page, strip);
        to = Math.Clamp(to, 0, 127);
        if (from == to) { _stripModes.SetPanelValue(page, strip, to); return; }
        _fxGlides.Add(new FxGlide { Page = page, Strip = strip, From = from, To = to, StartMs = Environment.TickCount64, DurMs = durMs });
    }

    private void GlideRate(int deck, BarDef bar, double to, double durMs)
    {
        _rateGlides.RemoveAll(g => g.Deck == deck && g.Bar == bar);
        EnsureDeck2RatesLoaded();
        var from = deck == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value;
        to = Math.Clamp(to, bar.Min, bar.Max);
        if (Math.Abs(from - to) < 1e-6) return;
        _rateGlides.Add(new RateGlide { Deck = deck, Bar = bar, From = from, To = to, StartMs = Environment.TickCount64, DurMs = durMs });
    }

    private void StartGlides()
    {
        if (_fxGlides.Count == 0 && _rateGlides.Count == 0)
        {
            Array.Clear(_resetLedBusy); // ya estaba todo en neutro
            SendResetLeds(force: false);
            RefreshStripModeUi();
            return;
        }
        if (_glideTimer is null)
        {
            _glideTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            _glideTimer.Tick += (_, _) => GlideTick();
        }
        if (!_glideTimer.IsEnabled) _glideTimer.Start();
        GlideTick();
    }

    private static double Ease(double t) => t * t * (3 - 2 * t); // smoothstep

    private void GlideTick()
    {
        var now = (double)Environment.TickCount64;
        var deck2 = false;
        var moved0 = false; // t125: un fundido movió el crossfade
        _glideBatch = true;
        try
        {
            for (var i = _fxGlides.Count - 1; i >= 0; i--)
            {
                var g = _fxGlides[i];
                var t = g.DurMs <= 0 ? 1.0 : Math.Clamp((now - g.StartMs) / g.DurMs, 0.0, 1.0);
                _stripModes.SetPanelValueFine(g.Page, g.Strip, g.From + (g.To - g.From) * Ease(t)); // t125: con decimales
                if (g.Strip == StripModesService.CrossfadeStrip) moved0 = true;
                if (t >= 1.0) _fxGlides.RemoveAt(i);
            }
            for (var i = _rateGlides.Count - 1; i >= 0; i--)
            {
                var g = _rateGlides[i];
                var t = g.DurMs <= 0 ? 1.0 : Math.Clamp((now - g.StartMs) / g.DurMs, 0.0, 1.0);
                var v = g.From + (g.To - g.From) * Ease(t);
                if (g.Deck == 2)
                {
                    g.Bar.Set(_deck2Rates, Math.Round(Math.Clamp(v, g.Bar.Min, g.Bar.Max), 6));
                    deck2 = true;
                }
                else
                {
                    g.Bar.Slider.Value = Math.Round(v, 4); // su ValueChanged publica las rates del deck 1
                }
                if (t >= 1.0) _rateGlides.RemoveAt(i);
            }
        }
        catch (Exception ex)
        {
            MilkillaLog.Write("fundido de barras: " + ex.Message);
            _fxGlides.Clear();
            _rateGlides.Clear();
        }
        finally
        {
            _glideBatch = false;
        }

        if (deck2)
        {
            _glideTouchedDeck2 = true;
            PushDeck2Rates(save: false);
        }
        if (moved0) { try { NotifyCrossfadeChanged(); } catch { } }
        // t125: los fundidos largos repintan el panel 10 veces por segundo; el efecto sale en todos los fotogramas.
        var ending = _fxGlides.Count == 0 && _rateGlides.Count == 0;
        if (ending || now - _glideUiAt >= 100)
        {
            _glideUiAt = now;
            try { RefreshStripModeUi(); } catch { } // repinta, LEDs de strips y PushFxAll
        }
        else PushFxAll();
        CheckTransitionDone();

        if (_fxGlides.Count == 0 && _rateGlides.Count == 0)
        {
            _glideTimer?.Stop();
            Array.Clear(_resetLedBusy);
            SendResetLeds(force: false);
            ScheduleStripModesSave();
            if (_glideTouchedDeck2)
            {
                _glideTouchedDeck2 = false;
                _deck2SaveTimer.Stop();
                _deck2SaveTimer.Start();
            }
        }
    }

    /// <summary>Si tocas un strip (Mando o ratón) mientras se funde, manda tu mano.</summary>
    private void CancelGlidesForSlot(int page, StripSlotDef slot)
    {
        if (slot.Kind == StripSlotKind.Crossfade) { CancelEmergency("has cogido tú el crossfade"); StopPair(); } // t127
        if (_fxGlides.Count == 0 && _rateGlides.Count == 0) return;
        if (slot.Kind == StripSlotKind.Rate)
        {
            var bar = BarForSlot(slot);
            var deck = StripModesService.DeckOfPage(page);
            if (bar is not null) _rateGlides.RemoveAll(g => g.Deck == deck && g.Bar == bar);
        }
        else if (slot.Kind == StripSlotKind.Crossfade)
        {
            _fxGlides.RemoveAll(g => g.Strip == StripModesService.CrossfadeStrip); // t125: compartido entre hojas
            _transitionHide = 0; // has cogido tú el crossfade
        }
        else
        {
            _fxGlides.RemoveAll(g => g.Page == page && g.Strip == slot.Strip);
        }
    }

    // ------------------------------------------------------------------ presets de barras

    /// <summary>Último preset de barras cargado o guardado en cada deck (índice 0–31; -1 = ninguno).</summary>
    private readonly int[] _barPresetActive = { -1, -1, -1 };
    private string? _barPresetActiveSheet;

    private void SaveBarPreset(PlaylistSheet sh, int idx, int deck, string src)
    {
        if (idx < 0 || idx >= PlaylistSheet.BarPresetCount) return;
        EnsureDeck2RatesLoaded();
        var bp = new BarPreset
        {
            Name = $"Barras {idx + 1}",
            Saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            FromDeck = deck
        };
        foreach (var slot in StripModesService.FxSlotsOfDeck(deck))
            bp.Fx[slot.FxIndex] = _stripModes.GetPanelValue(slot.Page, slot.Strip);
        foreach (var bar in _bars)
            bp.Rates[bar.Key] = Math.Round(deck == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value, 4);
        var existed = sh.BarPresets[idx] is not null;
        sh.BarPresets[idx] = bp;
        MarkBarPresetActive(sh, deck, idx);
        ScheduleSavePlaylists();
        RebuildSheetMatrix();
        StatusText.Text = $"{src} → guardadas las barras del deck {deck} en el botón {idx + 1} de «{sh.Name}»" + (existed ? " (sustituido)." : ".");
        _rec?.Write("barsave", new() { ["deck"] = deck, ["slot"] = idx + 1, ["sheet"] = sh.Name, ["src"] = src });
        MilkillaLog.Write($"preset de barras {idx + 1} («{sh.Name}») ← deck {deck} · {src}");
    }

    private void LoadBarPreset(PlaylistSheet sh, int idx, int deck, string src)
    {
        if (idx < 0 || idx >= PlaylistSheet.BarPresetCount) return;
        var bp = sh.BarPresets[idx];
        if (bp is null)
        {
            StatusText.Text = $"{src}: el botón de barras {idx + 1} está vacío. Para guardar: mantén DUPLICATE y pulsa este pad (SHIFT = barras del deck 2), o clic derecho en la casilla.";
            return;
        }
        ForgetMacros(deck, colorOnly: false); // t125: el preset guardado pone todas las barras
        foreach (var slot in StripModesService.FxSlotsOfDeck(deck))
        {
            var to = bp.Fx.TryGetValue(slot.FxIndex, out var v) ? v : slot.FxNeutralCc;
            GlideFx(slot.Page, slot.Strip, to, BarPresetGlideMs);
        }
        foreach (var bar in _bars)
        {
            var to = bp.Rates.TryGetValue(bar.Key, out var r) && !double.IsNaN(r) ? r : 1.0;
            GlideRate(deck, bar, to, BarPresetGlideMs);
        }
        StartGlides();
        MarkBarPresetActive(sh, deck, idx);
        try { RebuildSheetMatrix(); } catch { }
        StatusText.Text = $"{src} → barras {idx + 1} de «{sh.Name}» en el deck {deck}.";
        _rec?.Write("barload", new() { ["deck"] = deck, ["slot"] = idx + 1, ["sheet"] = sh.Name, ["src"] = src });
    }

    private void MarkBarPresetActive(PlaylistSheet sh, int deck, int idx)
    {
        if (_barPresetActiveSheet != sh.Id)
        {
            _barPresetActive[1] = _barPresetActive[2] = -1;
            _barPresetActiveSheet = sh.Id;
        }
        if (deck is 1 or 2) _barPresetActive[deck] = idx;
    }

    private bool IsBarPresetActive(PlaylistSheet sh, int idx, int deck) =>
        _barPresetActiveSheet == sh.Id && _barPresetActive[deck] == idx;

    /// <summary>Pad de las columnas E–H. barIdx = número del botón − 1 (desde abajo).</summary>
    internal bool TryBarPresetPad(PlaylistSheet sh, int barIdx)
    {
        if (barIdx < 0) return true;
        if (barIdx >= PlaylistSheet.BarPresetUsed) return UpperPad(barIdx, "Pad mando"); // t126: luces y momentos
        if (DuplicateHeld) SaveBarPreset(sh, barIdx, ShiftDeck(), "Mando DUPLICATE+pad");
        else TouchBarPad(sh, barIdx, TouchDecks(), "Pad mando"); // t126: con «Dos decks», a los dos
        return true;
    }

    /// <summary>Transición o barras guardadas, en uno o en los dos decks. Con los dos: si falta en alguno, entra; si no, se va.</summary>
    private void TouchBarPad(PlaylistSheet sh, int idx, int[] decks, string src)
    {
        if (sh.BarPresets[idx] is not null)
        {
            foreach (var d in decks) LoadBarPreset(sh, idx, d, src);
            return;
        }
        var turnOn = decks.Any(d => !IsMacroOn(idx, d));
        foreach (var d in decks)
            if (IsMacroOn(idx, d) != turnOn) ToggleMacro(idx, d, src);
        if (turnOn && src == "Pad mando") PadHeld(idx, decks); else _padHold = null; // t129
    }

    /// <summary>LED del pad: vacío = turquesa tenue (marca la zona), guardado = cian, en uso = blanco.</summary>
    private int BarPresetLedValue(PlaylistSheet sh, int idx)
    {
        var bp = idx >= 0 && idx < sh.BarPresets.Count ? sh.BarPresets[idx] : null;
        if (bp is null) return MacroLedValue(idx); // t125
        return StateLed(IsBarPresetActive(sh, idx, 1), IsBarPresetActive(sh, idx, 2));
    }

    // t127: cuatro estados, siempre los mismos colores: naranja = deck 1, azul = deck 2, magenta = los dos, apagado tenue = ninguno
    private static string DeckColorId(bool on1, bool on2) => on1 && on2 ? "magenta" : on1 ? "orange" : on2 ? "blue" : "white-dim";
    private int StateLed(bool on1, bool on2) => _ledPalette.ValueOf(DeckColorId(on1, on2), "white");
    private static readonly Brush StateNone = new SolidColorBrush(Color.FromRgb(0x1C, 0x22, 0x28));
    private static readonly Brush StateBoth = new SolidColorBrush(Color.FromRgb(0xD6, 0x3C, 0xB0));
    private static Brush StateBrush(bool on1, bool on2) => on1 && on2 ? StateBoth : on1 ? BarCellDeck1 : on2 ? BarCellDeck2 : StateNone;

    private static readonly Brush BarCellSaved = new SolidColorBrush(Color.FromRgb(0x14, 0x5C, 0x60));
    private static readonly Brush BarCellBorder = new SolidColorBrush(Color.FromRgb(0x1F, 0x6E, 0x74));
    private static readonly Brush BarCellDeck1 = new SolidColorBrush(Color.FromRgb(0xF0, 0xA0, 0x3C));
    private static readonly Brush BarCellDeck2 = new SolidColorBrush(Color.FromRgb(0x4A, 0x9C, 0xFF));

    /// <summary>Casilla del panel para un preset de barras (columnas E–H de la matriz).</summary>
    private Button BuildBarPresetCell(PlaylistSheet sh, int col, int row)
    {
        var idx = PlaylistSheet.BarIndexOf(col, row);
        var bp = idx < sh.BarPresets.Count ? sh.BarPresets[idx] : null;
        var a1 = bp is not null ? IsBarPresetActive(sh, idx, 1) : IsMacroOn(idx, 1);
        var a2 = bp is not null ? IsBarPresetActive(sh, idx, 2) : IsMacroOn(idx, 2);
        var text = bp is null ? $"{idx + 1}\n{MacroName(idx)}" + (a1 && a2 ? " D1·D2" : a1 ? " D1" : a2 ? " D2" : "") : $"{idx + 1}\n" + (a1 && a2 ? "D1·D2" : a1 ? "D1" : a2 ? "D2" : "barras");
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = bp is null ? 9 : 10,
                FontWeight = bp is null && !a1 && !a2 ? FontWeights.Normal : FontWeights.Bold
            },
            Tag = idx,
            Margin = new Thickness(1),
            Padding = new Thickness(1),
            Background = StateBrush(a1, a2), // t127
            Foreground = new SolidColorBrush(a1 && !a2 ? Color.FromRgb(0x18, 0x10, 0x08) : a1 || a2 ? Colors.White : bp is null ? Color.FromRgb(0x8A, 0xA0, 0xA8) : Color.FromRgb(0xC8, 0xF0, 0xF0)),
            BorderBrush = a1 || a2 ? Brushes.White : bp is null ? BarCellBorder : BarCellSaved,
            BorderThickness = new Thickness(a1 || a2 ? 2 : 1),
            ToolTip = bp is null
                ? $"Transición {idx + 1}: {MacroName(idx)} ({MacroBarsText(idx)}).\nClic = entra despacio en el deck 1 (SHIFT = deck 2); otra vez = vuelve.\nNaranja = deck 1 · azul = deck 2 · magenta = los dos · oscuro = ninguno.\nPara poner aquí tus barras: mantén DUPLICATE en el mando y pulsa este pad (SHIFT = deck 2), o clic derecho aquí."
                : $"Preset de barras {idx + 1} · guardado {bp.Saved} desde el deck {bp.FromDeck}\nClic = cargar en deck 1 (SHIFT = deck 2) · clic derecho = guardar encima / borrar"
        };
        btn.Click += (_, _) =>
        {
            var cur = PlaylistSheetsStore.ActiveSheet(_playlists);
            if (cur is null) return;
            TouchBarPad(cur, idx, TouchDecks(), "Panel"); // t126
        };
        btn.MouseRightButtonUp += (s, e) =>
        {
            e.Handled = true;
            var cur = PlaylistSheetsStore.ActiveSheet(_playlists);
            if (cur is null) return;
            var menu = new ContextMenu();
            MenuItem Item(string header, Action act)
            {
                var mi = new MenuItem { Header = header };
                mi.Click += (_, _) => act();
                return mi;
            }
            menu.Items.Add(Item($"Guardar aquí las barras del deck 1 (botón {idx + 1})", () => SaveBarPreset(cur, idx, 1, "Panel")));
            menu.Items.Add(Item($"Guardar aquí las barras del deck 2 (botón {idx + 1})", () => SaveBarPreset(cur, idx, 2, "Panel")));
            if (cur.BarPresets[idx] is not null)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Cargar en deck 1", () => LoadBarPreset(cur, idx, 1, "Panel")));
                menu.Items.Add(Item("Cargar en deck 2", () => LoadBarPreset(cur, idx, 2, "Panel")));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Borrar este preset de barras", () =>
                {
                    cur.BarPresets[idx] = null;
                    if (_barPresetActive[1] == idx) _barPresetActive[1] = -1;
                    if (_barPresetActive[2] == idx) _barPresetActive[2] = -1;
                    ScheduleSavePlaylists();
                    RebuildSheetMatrix();
                    StatusText.Text = $"Preset de barras {idx + 1} borrado de «{cur.Name}».";
                }));
            }
            menu.PlacementTarget = (UIElement)s;
            menu.IsOpen = true;
        };
        return btn;
    }

    // ------------------------------------------------------------------ Cambio automático D1 / D2 (t114)

    /// <summary>Opciones del «Cambio» de cada deck: «b16» = cada 16 compases (al 1), «s60» = cada 60 s, «0» = no.</summary>
    private static readonly (string Label, string Tag)[] AutoChoices =
    {
        ("No", "0"),
        ("4 comp.", "b4"), ("8 comp.", "b8"), ("16 comp.", "b16"), ("32 comp.", "b32"), ("64 comp.", "b64"),
        ("30 s", "s30"), ("1 min", "s60"), ("2 min", "s120"), ("5 min", "s300")
    };
    private readonly int[] _autoBarCount = new int[3];
    private readonly long[] _autoLastChange = new long[3];
    private long _autoLastBeatTick;
    private DispatcherTimer? _autoTimer;
    private bool _autoUiSync;

    private int AutoBarsOf(int deck) => deck == 1 ? _playlists.AutoBars1 : _playlists.AutoBars2;
    private double AutoSecondsOf(int deck) => deck == 1 ? _playlists.AutoSeconds1 : _playlists.AutoSeconds2;

    private string AutoTagOf(int deck)
    {
        var bars = AutoBarsOf(deck);
        if (bars > 0) return "b" + bars;
        var sec = AutoSecondsOf(deck);
        return sec > 0 ? "s" + Math.Round(sec).ToString(CultureInfo.InvariantCulture) : "0";
    }

    private static string AutoLabelOf(string tag) =>
        AutoChoices.FirstOrDefault(c => c.Tag == tag).Label ?? (tag.StartsWith("b") ? tag[1..] + " comp." : tag.StartsWith("s") ? tag[1..] + " s" : "No");

    /// <summary>Rellena el combo «Cambio D1 / D2» de la Navegación.</summary>
    private void FillAutoCombo(ComboBox? combo, int deck)
    {
        if (combo is null) return;
        _autoUiSync = true;
        try
        {
            combo.Items.Clear();
            var tag = AutoTagOf(deck);
            ComboBoxItem? sel = null;
            foreach (var (label, t) in AutoChoices)
            {
                var it = new ComboBoxItem { Content = label, Tag = t };
                combo.Items.Add(it);
                if (t == tag) sel = it;
            }
            if (sel is null)
            {
                sel = new ComboBoxItem { Content = AutoLabelOf(tag), Tag = tag };
                combo.Items.Add(sel);
            }
            combo.SelectedItem = sel;
        }
        finally { _autoUiSync = false; }
    }

    private void SetAutoFromTag(int deck, string tag)
    {
        int bars = 0;
        double sec = 0;
        if (tag.StartsWith("b", StringComparison.Ordinal)) int.TryParse(tag[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out bars);
        else if (tag.StartsWith("s", StringComparison.Ordinal)) double.TryParse(tag[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out sec);
        if (deck == 1) { _playlists.AutoBars1 = bars; _playlists.AutoSeconds1 = sec; }
        else { _playlists.AutoBars2 = bars; _playlists.AutoSeconds2 = sec; }
        ScheduleSavePlaylists();
        ResetAutoCounters(deck);
        _rec?.Write("auto", new() { ["deck"] = deck, ["bars"] = bars, ["sec"] = sec });
        var what = bars > 0 ? $"cada {bars} compases (entra en el 1)" : sec > 0 ? $"cada {AutoLabelOf(tag)}" : "no cambia";
        MilkillaLog.Write($"Cambio automático deck {deck}: {what}");
        var same = AutoTagOf(1) == AutoTagOf(2) && tag != "0";
        StatusText.Text = bars <= 0 && sec <= 0
            ? $"Cambio automático del deck {deck}: apagado."
            : $"Cambio automático del deck {deck}: {what}, con las .milk de la hoja activa (si está vacía, la cola)." +
              (same ? " D1 y D2 tienen el mismo tiempo: el D2 va desfasado medio periodo." : "");
    }

    private void ResetAutoCounters(int deck)
    {
        var now = Environment.TickCount64;
        _autoLastChange[deck] = now;
        _autoBarCount[deck] = 0;
        if (deck != 2) return;
        // El deck 2 empieza a mitad de periodo para que los dos no cambien en el mismo momento.
        var bars2 = AutoBarsOf(2);
        if (bars2 > 0)
        {
            var other = AutoBarsOf(1) > 0 ? AutoBarsOf(1) : bars2;
            _autoBarCount[2] = -Math.Max(1, Math.Min(other, bars2) / 2);
        }
        var sec2 = AutoSecondsOf(2);
        if (sec2 > 0)
        {
            var sec1 = AutoSecondsOf(1);
            var half = (sec1 > 0 ? Math.Min(sec1, sec2) : sec2) * 500.0; // medio periodo en ms
            _autoLastChange[2] = now - (long)(sec2 * 1000) + (long)half;
        }
    }

    private void InitAuto()
    {
        ResetAutoCounters(1);
        ResetAutoCounters(2);
        _autoTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _autoTimer.Tick += (_, _) => AutoTimeTick();
        _autoTimer.Start();
        MilkillaLog.Write($"Cambio automático al abrir: deck 1 {AutoLabelOf(AutoTagOf(1))} · deck 2 {AutoLabelOf(AutoTagOf(2))}" +
                          (_playlists.AutoSmart ? " · listo (sigue drops y aprende)" : " · listo apagado"));
        StartAutoLearn();
    }

    // ------------------------------------------------------------------ t121: auto listo (estructura + aprendizaje)

    /// <summary>Compases seguidos sin bombo para considerar que estamos en un breakdown y aguantar el cambio.</summary>
    private const int AutoHoldQuietBars = 2;
    /// <summary>Compases sin bombo para llamarlo drop de verdad (y adelantar un cambio que ya casi tocaba).</summary>
    private const int AutoDropQuietBars = 4;
    /// <summary>Si el breakdown se alarga, el cambio entra igualmente al empezar frase pasados estos compases…</summary>
    private const int AutoMaxHoldBars = 32;
    /// <summary>…y sin esperar a la frase pasados estos.</summary>
    private const int AutoHardHoldBars = 48;
    /// <summary>Compases tras el drop en los que entra el segundo deck si los dos estaban esperando.</summary>
    private const int AutoSecondDeckBars = 4;
    /// <summary>En el drop se adelanta el cambio de un deck si ya ha pasado este tanto de su periodo.</summary>
    private const double AutoDropAdvance = 0.3; // t132: antes 0,6. Un drop es un cambio evidente

    private AutoLearnService? _autoLearn;
    private int _autoQuietBars;   // compases completos seguidos sin bombo
    private int _autoBarKicks;    // bombos en el compás en curso
    private bool _autoBarSeen;
    // t125: «sin bombo» solo cuenta si además bajan los graves. En el set del 16-12, 11 de 21 huecos eran falsos
    // (bajo a tope, o el reloj reajustándose al cambiar de tema).
    private double _autoLowSum;
    private int _autoLowN;
    private double _autoLowRef = double.NaN;
    private int _autoNoKickBars;
    private const double AutoLowDropDb = 8;
    private const int AutoNoKickAlways = 8;
    private readonly bool[] _autoHeld = new bool[3];
    private readonly int[] _autoHeldBars = new int[3];
    private readonly int[] _autoAfterDrop = { -1, -1, -1 };

    private void StartAutoLearn()
    {
        var folder = SessionRecorder.Folder;
        var skip = _rec?.FilePath;
        Task.Run(() =>
        {
            var svc = AutoLearnService.LoadFrom(folder, skip);
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _autoLearn = svc;
                    try { RebuildSheetMatrix(); } catch { } // t127: ya se pueden elegir las parejas de la hoja
                    MilkillaLog.Write("auto aprende: " + svc.Summary());
                }));
            }
            catch { }
        });
    }

    private bool AutoSmart => _playlists.AutoSmart;

    private bool AutoClockAlive => Environment.TickCount64 - _autoLastBeatTick < 4000;

    /// <summary>¿Hay que aguantar el cambio de este deck? (estamos en un tramo sin bombo)</summary>
    private bool AutoShouldHold() => AutoSmart && AutoClockAlive && _autoQuietBars >= AutoHoldQuietBars;

    /// <summary>Lo que lleva hecho el periodo del cambio automático de un deck (0..1+).</summary>
    private double AutoProgress(int d)
    {
        var bars = AutoBarsOf(d);
        if (bars > 0) return Math.Max(0, _autoBarCount[d]) / (double)bars;
        var sec = AutoSecondsOf(d);
        return sec > 0 ? (Environment.TickCount64 - _autoLastChange[d]) / (sec * 1000.0) : 0;
    }

    private bool AutoOn(int d) => AutoBarsOf(d) > 0 || AutoSecondsOf(d) > 0;

    /// <summary>Hace el cambio de verdad y deja las cuentas a cero.</summary>
    private void AutoFire(int d, string src)
    {
        _autoHeld[d] = false;
        _autoHeldBars[d] = 0;
        _autoAfterDrop[d] = -1;
        _autoBarCount[d] = 0;
        AutoChange(d, src);
    }

    /// <summary>Le tocaba cambiar a un deck: o cambia ya, o espera al drop si estamos en un breakdown.</summary>
    private void AutoDue(int d, string src)
    {
        if (_autoHeld[d]) return;
        if (AutoShouldHold())
        {
            _autoHeld[d] = true;
            _autoHeldBars[d] = 0;
            StatusText.Text = $"Cambio D{d}: estamos en un tramo sin bombo, espero al drop.";
            MilkillaLog.Write($"auto D{d}: espero al drop ({_autoQuietBars} compases sin bombo)");
            _rec?.Write("autohold", new() { ["deck"] = d, ["what"] = "hold", ["quiet"] = _autoQuietBars });
            return;
        }
        AutoFire(d, src);
    }

    /// <summary>Vuelve el bombo (o lo marcas tú): entran los cambios que esperaban, y se adelanta el que ya casi tocaba.</summary>
    private void AutoOnDrop(int quietBars, string label)
    {
        if (!AutoSmart) return;
        if (quietBars >= AutoDropQuietBars) { _cambio.YaCambiado(); _cambioPend = 0; } // t132: el drop ya trae su cambio
        if (quietBars >= AutoDropQuietBars && TryAutoMomento()) // t126: drop de verdad → un momento entero
        {
            for (var d = 1; d <= 2; d++) { _autoHeld[d] = false; _autoHeldBars[d] = 0; _autoAfterDrop[d] = -1; }
            ResetAutoCounters(1);
            ResetAutoCounters(2);
            return;
        }
        var held = new List<int>();
        for (var d = 1; d <= 2; d++) if (_autoHeld[d] && AutoOn(d)) held.Add(d);
        if (held.Count == 0 && quietBars >= AutoDropQuietBars)
        {
            // Nadie esperaba, pero es un drop de verdad: si a un deck ya le quedaba poco, cambia ahora, en el golpe.
            var best = 0;
            var bestP = AutoDropAdvance;
            for (var d = 1; d <= 2; d++)
            {
                if (!AutoOn(d) || _autoAfterDrop[d] >= 0) continue;
                var p = AutoProgress(d);
                if (p >= bestP) { best = d; bestP = p; }
            }
            if (best > 0) held.Add(best);
        }
        if (held.Count == 0) return;
        // El que más lleva esperando entra en el golpe; el otro unos compases después.
        held.Sort((a, b) => _autoHeldBars[b].CompareTo(_autoHeldBars[a]));
        _rec?.Write("autohold", new() { ["deck"] = held[0], ["what"] = "drop", ["quiet"] = quietBars, ["label"] = label });
        MilkillaLog.Write($"auto: {label} tras {quietBars} compases sin bombo → cambia D{held[0]}" +
                          (held.Count > 1 ? $", D{held[1]} en {AutoSecondDeckBars} compases" : ""));
        AutoFire(held[0], $"Cambio D{held[0]} (drop{(label == "drop" ? "" : ", " + label)})");
        if (held.Count > 1)
        {
            _autoHeld[held[1]] = false;
            _autoHeldBars[held[1]] = 0;
            _autoAfterDrop[held[1]] = AutoSecondDeckBars - 1;
        }
    }

    /// <summary>Marca manual de drop (MIDI «Marcar: aquí entra un DROP»): suelta lo que esperaba.</summary>
    private void AutoOnManualDrop()
    {
        var quiet = _autoQuietBars;
        _autoQuietBars = 0;
        AutoOnDrop(Math.Max(quiet, AutoDropQuietBars), "drop marcado");
    }

    /// <summary>Cada beat del reloj (UI). Modo compases: cuenta en el 1 y cambia en el último beat para entrar en el 1.
    /// t121: además sigue si hay bombo para esperar en los breakdowns y entrar en el drop.</summary>
    private void AutoOnBeat(BeatInfo b)
    {
        _autoLastBeatTick = Environment.TickCount64;
        try { CambioOnBeat(b); } catch (Exception ex) { MilkillaLog.Write("cambio de música: " + ex.Message); } // t132
        if (b.Confidence < 0.3 || _emDeck != 0 || _parRun is not null) return; // t127: en una emergencia o una pareja el automático espera

        // --- estructura: compases sin bombo
        if (b.BeatInBar == 0)
        {
            if (_autoBarSeen && _autoLowN > 0)
            {
                var low = _autoLowSum / _autoLowN;
                if (_autoBarKicks > 0)
                {
                    _autoLowRef = double.IsNaN(_autoLowRef) ? low : _autoLowRef * 0.85 + low * 0.15;
                    _autoNoKickBars = 0;
                    _autoQuietBars = 0;
                }
                else
                {
                    _autoNoKickBars++;
                    var lowGone = double.IsNaN(_autoLowRef) || low <= _autoLowRef - AutoLowDropDb;
                    _autoQuietBars = lowGone ? _autoQuietBars + 1 : _autoNoKickBars >= AutoNoKickAlways ? _autoNoKickBars : 0;
                }
            }
            _autoBarKicks = 0;
            _autoLowSum = 0;
            _autoLowN = 0;
            _autoBarSeen = true;
            for (var d = 1; d <= 2; d++)
            {
                if (_autoHeld[d]) _autoHeldBars[d]++;
                if (_autoAfterDrop[d] > 0) _autoAfterDrop[d]--;
            }
        }
        if (b.BeatInBar == 0 && b.BarInPhrase == 0) AutoFrase(drop: false); // t129
        if (b.LowDb > -110) { _autoLowSum += b.LowDb; _autoLowN++; }
        if (b.Kick)
        {
            var quiet = _autoQuietBars;
            _autoBarKicks++;
            _autoQuietBars = 0;
            if (quiet >= AutoHoldQuietBars) DropHit(quiet); // t128: distorsión en el drop
            if (quiet >= AutoDropQuietBars) AutoFrase(drop: true); // t129
            if (quiet >= AutoHoldQuietBars)
                AutoOnDrop(quiet, quiet >= AutoDropQuietBars ? "drop" : "vuelve el bombo");
        }

        for (var d = 1; d <= 2; d++)
        {
            if (!AutoOn(d))
            {
                _autoHeld[d] = false;
                _autoAfterDrop[d] = -1;
                continue;
            }
            // segundo deck tras un drop
            if (_autoAfterDrop[d] == 0 && b.BeatInBar == 3)
            {
                AutoFire(d, $"Cambio D{d} (tras el drop)");
                continue;
            }
            // breakdown muy largo: entra al empezar frase o, si no, pasado el límite
            if (_autoHeld[d])
            {
                var phraseBars = Math.Max(1, _settings.ClockPhraseBars);
                if (b.BeatInBar == 3 && (_autoHeldBars[d] >= AutoHardHoldBars ||
                                         _autoHeldBars[d] >= AutoMaxHoldBars && b.BarInPhrase == phraseBars - 1))
                    AutoFire(d, $"Cambio D{d} (breakdown largo)");
                continue;
            }
            var bars = AutoBarsOf(d);
            if (bars <= 0) continue;
            if (b.BeatInBar == 0) _autoBarCount[d]++;
            if (b.BeatInBar == 3 && _autoBarCount[d] >= bars && _autoAfterDrop[d] < 0)
                AutoDue(d, $"Cambio D{d} ({bars} comp.)");
        }
    }

    /// <summary>Modo tiempo; y modo compases sin reloj (silencio o sin señal más de 4 s), con el último BPM o 140.</summary>
    private void AutoTimeTick()
    {
        var now = Environment.TickCount64;
        for (var d = 1; d <= 2; d++)
        {
            var bars = AutoBarsOf(d);
            var sec = AutoSecondsOf(d);
            double periodMs;
            string src;
            if (bars > 0)
            {
                if (now - _autoLastBeatTick < 4000) continue; // manda el reloj
                var bpm = _clock?.State.Bpm ?? 0;
                if (bpm < 60 || bpm > 220) bpm = 140;
                periodMs = bars * 4 * 60000.0 / bpm;
                if (d == 2 && _autoBarCount[2] < 0) periodMs *= 1.5;
                src = $"Cambio D{d} ({bars} comp., sin reloj)";
            }
            else if (sec > 0)
            {
                periodMs = sec * 1000.0;
                src = $"Cambio D{d} ({AutoLabelOf(AutoTagOf(d))})";
            }
            else continue;
            if (_autoHeld[d])
            {
                // Esperaba al drop pero el reloj se ha perdido (pausa, fin del tema): entra ya.
                if (!AutoClockAlive) AutoFire(d, src);
                continue;
            }
            if (_autoAfterDrop[d] >= 0)
            {
                if (!AutoClockAlive) AutoFire(d, src); // se perdió el reloj antes de entrar
                continue; // va a entrar unos compases después del drop
            }
            if (now - _autoLastChange[d] >= periodMs)
            {
                if (bars > 0) AutoFire(d, src); // sin reloj no hay estructura que seguir
                else AutoDue(d, src);
            }
        }
    }

    // t115: de dónde vino lo que suena en cada deck, para que el cambio automático siga por ahí.
    private sealed class DeckOrigin
    {
        public string? SheetId;   // null = biblioteca
        public string? Key;       // RelativeKey del preset que suena
    }
    private readonly DeckOrigin[] _deckOrigin = { new(), new(), new() };
    /// <summary>Últimos presets que han sonado (los dos decks), para no repetir.</summary>
    private readonly List<string> _recentPlayed = new();

    /// <summary>Llamado tras cada carga correcta. Apunta el origen (hoja o biblioteca) y reinicia la cuenta del
    /// cambio automático de ese deck si la carga fue a mano.</summary>
    internal void NoteDeckLoad(int deck, string key, string prefix)
    {
        if (deck is not (1 or 2)) return;
        var auto = prefix.StartsWith("Cambio", StringComparison.Ordinal) || prefix.StartsWith("Auto", StringComparison.Ordinal);
        var o = _deckOrigin[deck];
        if (!auto)
        {
            var fromSheet = prefix.StartsWith("Hoja", StringComparison.Ordinal) || prefix.Contains("hoja «") || prefix.Contains("hoja:");
            if (prefix.StartsWith("Pareja", StringComparison.Ordinal)) o.SheetId = _playlists.ActiveSheetId; // t127
            else if (!prefix.StartsWith("Momento", StringComparison.Ordinal) && !prefix.StartsWith("Emergencia", StringComparison.Ordinal)) // t126: un momento no cambia de dónde sigue el automático
                o.SheetId = fromSheet ? _playlists.ActiveSheetId : null;
            _autoLastChange[deck] = Environment.TickCount64; // la cuenta empieza desde tu carga
            _autoBarCount[deck] = Math.Min(_autoBarCount[deck], 0);
            _autoHeld[deck] = false;      // t121: has cargado tú: el automático deja de esperar
            _autoAfterDrop[deck] = -1;
        }
        try { _autoLearn?.FeedLive(deck, key, prefix.Trim().TrimEnd('→', '-', '>', ' '), _clock?.State.Bpm ?? 0); } catch { }
        o.Key = key;
        _recentPlayed.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
        _recentPlayed.Add(key);
        while (_recentPlayed.Count > 12) _recentPlayed.RemoveAt(0);
    }

    private void AutoChange(int deck, string src)
    {
        _autoLastChange[deck] = Environment.TickCount64;
        var o = _deckOrigin[deck];
        var otherKey = deck == 1 ? (_decks.PresetKey2 ?? _settings.LastLoadedPreset2) : (_decks.PresetKey1 ?? _settings.LastLoadedPreset);
        var current = o.Key ?? (deck == 1 ? _decks.PresetKey1 ?? _settings.LastLoadedPreset : _decks.PresetKey2 ?? _settings.LastLoadedPreset2);

        // Lista ordenada de donde viene lo que suena: la hoja (orden de sus casillas) o la biblioteca (orden de la lista).
        List<string> order = new();
        string where;
        var sheet = o.SheetId is null ? null : PlaylistSheetsStore.FindSheet(_playlists, o.SheetId);
        if (o.SheetId is not null && sheet is null) sheet = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sheet is not null)
        {
            for (var i = 0; i < PlaylistSheet.MilkSlots && i < sheet.Slots.Count; i++)
                if (!string.IsNullOrWhiteSpace(sheet.Slots[i])) order.Add(sheet.Slots[i]!);
            where = $"hoja «{sheet.Name}»";
        }
        else
        {
            order.AddRange(_visible.Select(p => p.RelativeKey));
            where = "biblioteca";
        }
        order = order.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (order.Count == 0)
        {
            StatusText.Text = $"{src}: no hay presets en la {where}.";
            return;
        }

        bool Same(string a, string? b) => b is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);
        var start = current is null ? -1 : order.FindIndex(k => Same(k, current));
        // Candidatas en orden desde lo que suena: ni lo que suena, ni lo del otro deck, ni algo reciente
        // (si no queda nada, se permite lo reciente).
        var cands = new List<(string Key, int Step)>();
        for (var pass = 0; pass < 2 && cands.Count == 0; pass++)
        {
            for (var step = 1; step <= order.Count; step++)
            {
                var k = order[((start < 0 ? -1 : start) + step + order.Count) % order.Count];
                if (Same(k, current) && order.Count > 1) continue;
                if (Same(k, otherKey) && order.Count > 2) continue;
                if (pass == 0 && _recentPlayed.Any(r => Same(k, r)) && order.Count > _recentPlayed.Count / 2 + 2) continue;
                if (cands.Any(c => Same(c.Key, k))) continue;
                cands.Add((k, step));
            }
        }
        string? pick = cands.Count > 0 ? cands[0].Key : null;
        var learnNote = "";
        var learn = _autoLearn;
        if (AutoSmart && learn is not null && cands.Count > 1)
        {
            var bpm = _clock?.State.Bpm ?? 0;
            var music = _musicNow.Print; // t128
            var ok = cands.Where(c => !learn.IsBanned(c.Key)).ToList();
            if (ok.Count == 0) ok = cands;
            // t130: además de la hoja, lo que sabes que combina con el otro deck, esté en la hoja o no
            foreach (var k in DbPartners(otherKey, 8))
                if (!Same(k, current) && !Same(k, otherKey) && !ok.Any(c => Same(c.Key, k)) && !_recentPlayed.Any(r => Same(k, r))) ok.Add((k, 2));
            if (sheet is not null)
            {
                // Hoja: «la siguiente u otra de esa hoja». Sorteo con peso: más tuyo y más cerca = más probable.
                var weights = ok.Select(c => Math.Exp(learn.Score(c.Key, bpm) + MomentoBonus(c.Key, otherKey) + learn.PairScore(c.Key, otherKey) + learn.MusicScore(c.Key, music)) / (1 + 0.15 * (c.Step - 1))).ToList();
                var r = Random.Shared.NextDouble() * weights.Sum();
                var i = 0;
                for (; i < ok.Count - 1; i++) { r -= weights[i]; if (r <= 0) break; }
                pick = ok[i].Key;
            }
            else
            {
                // Biblioteca: «la siguiente», pero de las 6 siguientes elige la más tuya para este BPM.
                pick = ok.Take(6).Concat(ok.Skip(6).Where(c => !order.Contains(c.Key, StringComparer.OrdinalIgnoreCase))).Select((c, idx) => (c.Key, V: learn.Score(c.Key, bpm) + MomentoBonus(c.Key, otherKey) + learn.PairScore(c.Key, otherKey) + learn.MusicScore(c.Key, music) - 0.12 * idx))
                         .OrderByDescending(x => x.V).First().Key;
            }
            if (!Same(pick!, cands[0].Key))
                learnNote = $" (aprendido, {AutoLearnService.BandLabel(AutoLearnService.BandOf(bpm))} BPM)";
        }
        pick ??= order[0];
        if (!order.Contains(pick!, StringComparer.OrdinalIgnoreCase)) where = "base de datos"; // t130
        var item = _library.FindByRelative(pick);
        if (item is null)
        {
            StatusText.Text = $"{src}: no encuentro {pick} en la biblioteca.";
            return;
        }
        if (learnNote.Length > 0) MilkillaLog.Write($"auto D{deck}: elijo {item.Name}{learnNote} en vez de {System.IO.Path.GetFileName(cands[0].Key)}");
        LoadPresetItemIntoBeatDrop(item, src + $" · {where} → ", deck);
    }

    // ------------------------------------------------------------------ rendimiento

    private DispatcherTimer? _perfTimer;
    private TimeSpan _perfPanelCpu;
    private readonly TimeSpan[] _perfDeckCpu = new TimeSpan[3];
    private readonly int[] _perfDeckPid = new int[3];
    private long _perfT0;
    private int _perfSamples;
    private double _perfFpsMin = double.MaxValue, _perfFpsSum;
    private int _perfFpsN;
    private GpuMonitor? _gpuMon; // t122
    private double _perfGpuSum, _perfGpuMax; private int _perfGpuN;
    // t122: pestaña Rendimiento
    private string _perfCpuLine = "CPU —";
    private double _perfGpuPeak10;
    private readonly Dictionary<string, (double Max, double Sum, int N)> _perfHeavy = new(StringComparer.OrdinalIgnoreCase);
    private int _perfHeavyTick;

    private void InitPerfLog()
    {
        try { _gpuMon = new GpuMonitor(); _gpuMon.Start(); } catch { _gpuMon = null; } // t122
        _perfT0 = Environment.TickCount64;
        using (var me = Process.GetCurrentProcess()) _perfPanelCpu = me.TotalProcessorTime;
        _perfTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _perfTimer.Tick += (_, _) => PerfTick();
        _perfTimer.Start();
    }

    private void PerfTick()
    {
        try
        {
            var fps = _crossfadeOut?.GpuFps ?? 0;
            if (fps > 0)
            {
                _perfFpsMin = Math.Min(_perfFpsMin, fps);
                _perfFpsSum += fps;
                _perfFpsN++;
            }
            UpdatePerfUi(fps); // t122: zona Rendimiento cada segundo
            if (++_perfSamples < 10) return;
            _perfSamples = 0;

            var now = Environment.TickCount64;
            var wallMs = Math.Max(1, now - _perfT0);
            _perfT0 = now;
            var cores = Math.Max(1, Environment.ProcessorCount);
            double Pct(TimeSpan cpu) => cpu.TotalMilliseconds / (wallMs * cores) * 100.0;

            double panel;
            using (var me = Process.GetCurrentProcess())
            {
                var cpu = me.TotalProcessorTime;
                panel = Pct(cpu - _perfPanelCpu);
                _perfPanelCpu = cpu;
            }

            var deckPct = new double[3];
            for (var d = 1; d <= 2; d++)
            {
                deckPct[d] = -1;
                var pid = _decks.PidOfHwnd(_decks.HwndFor(d));
                if (pid <= 0) { _perfDeckPid[d] = 0; continue; }
                try
                {
                    using var pr = Process.GetProcessById(pid);
                    var cpu = pr.TotalProcessorTime;
                    if (_perfDeckPid[d] == pid) deckPct[d] = Pct(cpu - _perfDeckCpu[d]);
                    _perfDeckCpu[d] = cpu;
                    _perfDeckPid[d] = pid;
                }
                catch { _perfDeckPid[d] = 0; }
            }

            var fpsAvg = _perfFpsN > 0 ? _perfFpsSum / _perfFpsN : 0;
            var fpsMin = _perfFpsN > 0 ? _perfFpsMin : 0;
            _perfFpsMin = double.MaxValue;
            _perfFpsSum = 0;
            _perfFpsN = 0;

            string D(double v) => v < 0 ? "—" : v.ToString("0", CultureInfo.InvariantCulture) + "%";
            var spout = _milkillaSpout?.Paused == true ? "Spout «Milkilla» desde la GPU"
                : _milkillaSpout is not null && _settings.MilkillaSpoutEnabled ? "Spout panel ON (captura de decks)" : "Spout panel off";
            // t122: GPU (media y pico de los últimos 10 s), por deck, memoria de vídeo y calidad de las decks
            var gpuAvg = _perfGpuN > 0 ? _perfGpuSum / _perfGpuN : -1;
            var gpuMax = _perfGpuN > 0 ? _perfGpuMax : -1;
            _perfGpuSum = 0; _perfGpuMax = 0; _perfGpuN = 0;
            var g1 = _gpuMon?.PidPct(_perfDeckPid[1]) ?? -1;
            var g2 = _gpuMon?.PidPct(_perfDeckPid[2]) ?? -1;
            var vram = _gpuMon?.VramUsedBytes ?? -1;
            var gpuTxt = gpuAvg < 0 ? "GPU —" : $"GPU {gpuAvg:0}% (pico {gpuMax:0}%) · D1 {D(g1)} · D2 {D(g2)}" +
                (vram > 0 ? $" · VRAM {vram / 1073741824.0:0.0} GB" : "");
            _perfCpuLine = $"CPU (de todo el PC): panel {D(panel)} · deck1 {D(deckPct[1])} · deck2 {D(deckPct[2])}";
            _perfGpuPeak10 = gpuMax;
            MilkillaLog.Write($"rendimiento: salida GPU {fpsAvg:0} fps (mín {fpsMin:0}) · {gpuTxt} · decks {DualDeckService.RenderScalePercent}% · CPU panel {D(panel)} · deck1 {D(deckPct[1])} · deck2 {D(deckPct[2])} (de todo el PC, {cores} hilos) · {spout} · D1 {PresetNameForLog(1)} · D2 {PresetNameForLog(2)}");
            _rec?.Write("perf", new()
            {
                ["fps"] = Math.Round(fpsAvg, 1), ["fpsMin"] = Math.Round(fpsMin, 1),
                ["cpuPanel"] = Math.Round(panel, 1), ["cpuD1"] = Math.Round(deckPct[1], 1), ["cpuD2"] = Math.Round(deckPct[2], 1),
                ["spout"] = _milkillaSpout is not null && _settings.MilkillaSpoutEnabled,
                ["gpu"] = Math.Round(gpuAvg, 1), ["gpuMax"] = Math.Round(gpuMax, 1),
                ["gpuD1"] = Math.Round(g1, 1), ["gpuD2"] = Math.Round(g2, 1),
                ["vramMB"] = vram > 0 ? vram / 1048576 : -1, ["deckScale"] = DualDeckService.RenderScalePercent
            });
        }
        catch { }
    }

    /// <summary>t122: preset que suena en cada deck, para saber en el log qué preset gasta qué.</summary>
    private string PresetNameForLog(int deck)
    {
        try
        {
            var n = deck == 1 ? _decks.PresetName1 : _decks.PresetName2;
            return string.IsNullOrWhiteSpace(n) ? "—" : System.IO.Path.GetFileNameWithoutExtension(n);
        }
        catch { return "—"; }
    }

    /// <summary>t122: pestaña Rendimiento (cada segundo).</summary>
    private void UpdatePerfTab(GpuMonitor? mon, double total, double fps, int pid1, int pid2, int me, long vram, long vtot)
    {
        if (PerfGpuBig is null) return;
        string P(double v) => v < 0 ? "—" : v.ToString("0", CultureInfo.InvariantCulture) + " %";
        var col = (total >= 92 || (fps > 0 && fps < 50)) ? Color.FromRgb(0xFF, 0x6B, 0x6B)
                : (total >= 80 || (fps > 0 && fps < 58)) ? Color.FromRgb(0xF5, 0xD7, 0x6E)
                : Color.FromRgb(0x8F, 0xD6, 0xA8);
        PerfGpuBig.Text = P(total);
        PerfGpuBig.Foreground = new SolidColorBrush(col);
        PerfGpuPeak.Text = _perfGpuPeak10 > 0 ? $"pico 10 s: {_perfGpuPeak10:0} %" : "pico —";
        PerfFpsBig.Text = fps > 0 ? $"{fps:0} fps" : "—";
        PerfMixMode.Text = _crossfadeOut is null ? "salida cerrada"
            : _crossfadeOut.GpuActive ? "mezcla en la GPU" : "mezcla antigua (DWM/CPU)";
        PerfVramBig.Text = vram > 0
            ? (vram / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + (vtot > 0 ? " / " + (vtot / 1073741824.0).ToString("0", CultureInfo.InvariantCulture) : "") + " GB"
            : "—";
        PerfAdapter.Text = GpuMixer.LastAdapterName.Length > 0 ? GpuMixer.LastAdapterName : (mon?.Error ?? "");
        var g1 = mon?.PidPct(pid1) ?? -1;
        var g2 = mon?.PidPct(pid2) ?? -1;
        PerfDecksLine.Text = $"GPU  D1 {P(g1)} ({PresetNameForLog(1)})   ·   D2 {P(g2)} ({PresetNameForLog(2)})   ·   panel {P(mon?.PidPct(me) ?? -1)}   ·   decks al {DualDeckService.RenderScalePercent} %";
        PerfCpuLine.Text = _perfCpuLine;
        PerfSpoutLine.Text = _milkillaSpout?.Status ?? "Spout —";

        // presets pesados: GPU de la deck mientras suena cada preset
        void Track(int deck, double g)
        {
            if (g < 0) return;
            var n = PresetNameForLog(deck);
            if (n == "—") return;
            var cur = _perfHeavy.TryGetValue(n, out var v) ? v : (0, 0, 0);
            _perfHeavy[n] = (Math.Max(cur.Max, g), cur.Sum + g, cur.N + 1);
        }
        Track(1, g1);
        Track(2, g2);
        if (++_perfHeavyTick % 3 == 0 && _perfHeavy.Count > 0)
        {
            var top = _perfHeavy.Where(kv => kv.Value.N >= 3)
                .OrderByDescending(kv => kv.Value.Sum / kv.Value.N).Take(12)
                .Select(kv => $"{kv.Value.Sum / kv.Value.N,4:0} %  (pico {kv.Value.Max,3:0} %)  {kv.Key}");
            var txt = string.Join("\n", top);
            if (txt.Length > 0) PerfHeavyList.Text = txt;
        }
    }

    /// <summary>t122: línea «Rendimiento» del panel (cada segundo).</summary>
    private void UpdatePerfUi(double fps)
    {
        try
        {
            var mon = _gpuMon;
            var total = mon?.TotalPct ?? -1;
            if (total >= 0) { _perfGpuSum += total; _perfGpuMax = Math.Max(_perfGpuMax, total); _perfGpuN++; }
            if (PerfStatusText is null) return;
            string P(double v) => v < 0 ? "—" : v.ToString("0", CultureInfo.InvariantCulture) + " %";
            var pid1 = _decks.PidOfHwnd(_decks.HwndFor(1));
            var pid2 = _decks.PidOfHwnd(_decks.HwndFor(2));
            var me = Environment.ProcessId;
            var vram = mon?.VramUsedBytes ?? -1;
            var vtot = GpuMixer.AdapterVramBytes;
            var sb = new System.Text.StringBuilder("Rendimiento: ");
            if (mon is not null && total < 0 && mon.Error.Length > 0) sb.Append("GPU sin datos (").Append(mon.Error).Append(")");
            else sb.Append("GPU ").Append(P(total))
                   .Append(" · D1 ").Append(P(mon?.PidPct(pid1) ?? -1))
                   .Append(" · D2 ").Append(P(mon?.PidPct(pid2) ?? -1))
                   .Append(" · panel ").Append(P(mon?.PidPct(me) ?? -1));
            if (vram > 0)
            {
                sb.Append(" · VRAM ").Append((vram / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture));
                if (vtot > 0) sb.Append('/').Append((vtot / 1073741824.0).ToString("0", CultureInfo.InvariantCulture));
                sb.Append(" GB");
            }
            sb.Append(fps > 0 ? $" · salida {fps:0} fps" : " · salida sin GPU");
            sb.Append(" · decks ").Append(DualDeckService.RenderScalePercent).Append(" %");
            PerfStatusText.Text = sb.ToString();
            UpdatePerfTab(mon, total, fps, pid1, pid2, me, vram, vtot);
            PerfStatusText.Foreground = new SolidColorBrush(
                (total >= 92 || (fps > 0 && fps < 50)) ? Color.FromRgb(0xFF, 0x6B, 0x6B)
                : (total >= 80 || (fps > 0 && fps < 58)) ? Color.FromRgb(0xF5, 0xD7, 0x6E)
                : Color.FromRgb(0x8F, 0xD6, 0xA8));
        }
        catch { }
    }
}
