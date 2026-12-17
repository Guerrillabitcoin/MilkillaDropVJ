using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t126: botones de la izquierda, zona de luces y momentos.
///  · SONG, STEP, PAD MODE, AUX, CONTROL = hojas MIX (ver MainWindow.Mix.cs).
///  · 4×4 de arriba a la derecha (pads 17–32):
///      17 Dos decks  · lo que toques (strips, transiciones, barras guardadas, strobe, SOLO) va a los dos
///      18 Golpe      · el crossfade salta al otro deck en el drop (o en el próximo «1»)
///      19 Apagón     · negro hasta el próximo «1»
///      20 Strobe     · a tempo; se apaga solo a los 4 compases
///      21 y 22 sin usar (mandan la misma nota que pulsar la ruleta)
///      23 Invertir mix · 24 Potenciar mix
///      25–32 momentos 1–8: los dos presets, sus barras, la fusión y el crossfade. DUPLICATE + pad = guardar lo que suena.
/// </summary>
public partial class MainWindow
{
    private const int CcSong = 16, CcStep = 17, CcPadMode = 18, CcAux = 28, CcControl = 29;
    private static readonly int[] LeftCcs = { CcSong, CcStep, CcPadMode, CcAux, CcControl };

    private static readonly string[] LeftNames = { "SONG", "STEP", "PAD MODE", "AUX", "CONTROL" };

    private const int FxStrobeIndex = 12, FxShakeIndex = 13;
    private const double StrobeMaxBars = 4;

    // ------------------------------------------------------------------ dos decks a la vez

    private bool _bothDecks;

    /// <summary>Decks a los que va lo que se toca: los dos con «Dos decks»; si no, el 1 o el 2 (SHIFT).</summary>
    private int[] TouchDecks() => _bothDecks ? new[] { 1, 2 } : new[] { ShiftDeck() };

    private void SetBothDecks(bool on, string src)
    {
        if (_bothDecks == on) return;
        _bothDecks = on;
        StatusText.Text = on
            ? $"{src} → DOS DECKS: strips, transiciones y luces van a los dos a la vez."
            : $"{src} → cada deck por su lado.";
        _rec?.Write("both", new() { ["on"] = on, ["src"] = src });
        RefreshLightPadsSoon();
    }

    /// <summary>Con DOS DECKS, mover una barra mueve también la misma barra del otro deck.</summary>
    private void MirrorStrip(int page, StripSlotDef slot, int cc)
    {
        if (!_bothDecks || slot.Kind is not (StripSlotKind.Fx or StripSlotKind.Rate)) return;
        var other = 3 - StripModesService.DeckOfPage(page);
        var twin = StripModesService.TwinPageOnDeck(page, other);
        var twinSlot = StripModesService.Slot(twin, slot.Strip);
        CancelGlidesForSlot(twin, twinSlot);
        if (slot.Kind == StripSlotKind.Rate)
        {
            if (BarForSlot(twinSlot) is not { } bar) return;
            var v = bar.Min + Math.Clamp(cc / 127.0, 0, 1) * (bar.Max - bar.Min);
            if (other == 2) SetDeck2Rate(bar, v);
            else bar.Slider.Value = Math.Round(v, 4);
        }
        else
        {
            _stripModes.SetPanelValue(twin, slot.Strip, cc);
            ScheduleStripModesSave();
            PushFxAll();
        }
        RecordStrip(twin, slot.Strip, cc, twinSlot.Label);
    }

    // ------------------------------------------------------------------ columna izquierda del mando

    /// <summary>true si el CC es de la columna izquierda. Si el mapa MIDI le dio otra función, se respeta.</summary>
    private bool HandleLeftColumnCc(MidiMessage m)
    {
        if (Array.IndexOf(LeftCcs, m.Number) < 0) return false;
        if (_midiLearn.BindingForPhysical(isNote: false, m.Channel, m.Number) is not null) return false;
        var down = m.Value >= 64;
        PressDuoPage(Array.IndexOf(LeftCcs, m.Number), down, _midiShiftSnapshot);
        if (!down) SendLeftLeds(force: true); // el mando puede apagar el LED al soltar
        return true;
    }

    private readonly int?[] _leftLedSent = new int?[5];

    /// <summary>LEDs de la columna izquierda: a tope = hoja abierta, medio = tiene barras puestas, tenue = a cero. (Plantilla t126.)</summary>
    private void SendLeftLeds(bool force)
    {
        if (!_midiOut.IsOpen || !_midiLearn.Leds.Enabled) return;
        for (var i = 0; i < LeftCcs.Length; i++)
        {
            if (_midiLearn.BindingForPhysical(isNote: false, StripModesService.MandoChannel, LeftCcs[i]) is not null) continue;
            var used = false;
            for (var id = i * 6; id < i * 6 + 6; id++) used |= Math.Abs(_duo[id] - StripModesService.DuoNeutral(id)) > 3;
            var v = _stripModes.ActivePage == StripModesService.DuoPageFirst + i ? ResetLedActive : used ? 70 : ResetLedIdle;
            if (!force && _leftLedSent[i] == v) continue;
            if (_midiOut.SendControlChange(StripModesService.MandoChannel, LeftCcs[i], v)) _leftLedSent[i] = v;
        }
    }

    private string GpuNote() => _crossfadeOut?.GpuActive == true ? "" : " (solo se ve con la salida Milkilla abierta)";
    private static string DecksText(int[] decks) => decks.Length == 2 ? "los dos decks" : "el deck " + decks[0];

    // ------------------------------------------------------------------ strobe

    private int StrobeCc(int deck) => FxSlot(deck, FxStrobeIndex) is { } s ? _stripModes.GetPanelValue(s.Page, s.Strip) : 0;

    private void ToggleStrobe(string src)
    {
        var decks = TouchDecks();
        var on = decks.Any(d => StrobeCc(d) <= 12);
        if (on && !_settings.ClockStrobeSync)
        {
            _settings.ClockStrobeSync = true; // a tempo, nunca libre
            AppSettingsStore.Save(_settings);
            SyncClockUi();
        }
        foreach (var d in decks)
            if (FxSlot(d, FxStrobeIndex) is { } s)
                GlideFx(s.Page, s.Strip, on ? 90 : 0, 60);
        StartGlides();
        StatusText.Text = on
            ? $"{src} → strobe en {DecksText(decks)}; se apaga solo a los {StrobeMaxBars:0} compases."
            : $"{src} → strobe apagado en {DecksText(decks)}.";
        _rec?.Write("strobe", new() { ["on"] = on, ["decks"] = string.Join("", decks), ["src"] = src });
        RefreshLightPadsSoon();
    }

    private readonly int[] _strobeLastCc = new int[3];
    private readonly long[] _strobeSince = new long[3];
    private int _litLast;

    /// <summary>Cada 33 ms (reloj de la UI): apaga el strobe olvidado y el golpe que nunca llegó.</summary>
    private void LightsTick()
    {
        var now = Environment.TickCount64;
        for (var d = 1; d <= 2; d++)
        {
            if (FxSlot(d, FxStrobeIndex) is not { } s) continue;
            var cc = _stripModes.GetPanelValue(s.Page, s.Strip);
            if (cc <= 12) { _strobeLastCc[d] = cc; _strobeSince[d] = now; continue; }
            if (cc != _strobeLastCc[d])
            {
                _strobeLastCc[d] = cc;
                // mientras lo mueves, la cuenta vuelve a empezar (el propio apagado también lo mueve: no molesta)
                _strobeSince[d] = now;
                continue;
            }
            if (now - _strobeSince[d] < StrobeMaxBars * BarMs(out _) || _fxGlides.Any(g => g.Page == s.Page && g.Strip == s.Strip)) continue;
            _strobeSince[d] = now;
            if (_duo[DuoStrobe] > 3) GlideDuo(DuoStrobe, 0, 400); // venía de la hoja MIX Luces
            else { GlideFx(s.Page, s.Strip, 0, 400); StartGlides(); }
            ScheduleStripModesSave();
            StatusText.Text = $"Strobe del deck {d} apagado solo ({StrobeMaxBars:0} compases).";
            _rec?.Write("strobe", new() { ["on"] = false, ["decks"] = d.ToString(CultureInfo.InvariantCulture), ["src"] = "solo" });
        }
        if (_golpeArmed && now - _golpeArmedTick > 180000) DisarmGolpe("Golpe cancelado: han pasado 3 minutos sin drop.");
        DuoTick(now);
        var lit = (_golpeArmed ? 1 : 0) | (now < GpuMixer.BlackUntil ? 2 : 0) | (StrobeCc(1) > 12 ? 4 : 0) | (StrobeCc(2) > 12 ? 8 : 0);
        if (lit != _litLast) { _litLast = lit; RefreshLightPadsSoon(); }
        TickMomento(now);
    }

    // ------------------------------------------------------------------ golpe y apagón

    private volatile bool _golpeArmed;
    private long _golpeArmedTick;
    private DispatcherTimer? _golpeTimer;
    private int _beatsNoKick;      // solo hilo de audio
    private volatile bool _quietNow; // ≥ 8 beats sin bombo

    /// <summary>Hilo de audio, cada beat: sigue si hay bombo y suelta el golpe cuando vuelve.</summary>
    private void GolpeOnBeat(BeatInfo b)
    {
        if (b.Kick)
        {
            var wasQuiet = _quietNow;
            _beatsNoKick = 0;
            _quietNow = false;
            if (wasQuiet && _golpeArmed)
            {
                try { Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => FireGolpe("drop"))); } catch { }
            }
        }
        else if (++_beatsNoKick >= 8) _quietNow = true;
        if (b.BeatInBar == 0 && b.Confidence >= 0.3)
        {
            try { Dispatcher.BeginInvoke(new Action(() => { try { DuoOnBar(); } catch (Exception ex) { MilkillaLog.Write("mix auto: " + ex.Message); } })); } catch { }
        }
    }

    private void PressGolpe(string src)
    {
        if (_golpeArmed) { FireGolpe(src + " (a mano)"); return; }
        BarMs(out var ok);
        if (!ok) { FireGolpe(src + " (sin reloj)"); return; }
        _golpeArmed = true;
        _golpeArmedTick = Environment.TickCount64;
        if (_quietNow)
            StatusText.Text = $"{src} → golpe preparado: salta cuando vuelva el bombo. Otra vez = ya.";
        else
        {
            var ms = _clock!.State.MsUntilNext(ClockUnit.Bar, BeatClockAnalyzer.NowMs());
            _golpeTimer?.Stop();
            _golpeTimer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(Math.Max(10, ms - 30)) };
            _golpeTimer.Tick += (_, _) => { _golpeTimer?.Stop(); if (_golpeArmed) FireGolpe("en el 1"); };
            _golpeTimer.Start();
            StatusText.Text = $"{src} → golpe en el próximo «1».";
        }
        RefreshLightPadsSoon();
    }

    private void DisarmGolpe(string? text)
    {
        _golpeArmed = false;
        _golpeTimer?.Stop();
        if (text is not null) StatusText.Text = text;
    }

    private void FireGolpe(string why)
    {
        if (!_golpeArmed && why == "drop") return;
        StopPair(); // t127
        DisarmGolpe(null);
        var to = _stripModes.CrossfadeCc < 64 ? 127 : 0;
        _fxGlides.RemoveAll(g => g.Strip == StripModesService.CrossfadeStrip);
        GlideFx(_stripModes.ActivePage, StripModesService.CrossfadeStrip, to, 50);
        _transitionHide = to == 127 ? 1 : 2; // el que desaparece queda limpio para la siguiente
        StartGlides();
        StatusText.Text = $"Golpe ({why}) → deck {(to == 127 ? 2 : 1)}.";
        _rec?.Write("golpe", new() { ["to"] = to == 127 ? 2 : 1, ["why"] = why });
    }

    private void PressBlackout(string src)
    {
        var now = Environment.TickCount64;
        if (now < GpuMixer.BlackUntil)
        {
            GpuMixer.BlackUntil = 0;
            StatusText.Text = $"{src} → apagón fuera.";
            return;
        }
        var bar = BarMs(out var ok);
        var ms = ok ? _clock!.State.MsUntilNext(ClockUnit.Bar, BeatClockAnalyzer.NowMs()) : bar;
        if (ms < bar * 0.2) ms += bar; // pulsado casi en el «1»: aguanta un compás entero
        GpuMixer.BlackUntil = now + (long)ms;
        StatusText.Text = $"{src} → apagón hasta el próximo «1»." + GpuNote();
        _rec?.Write("blackout", new() { ["durMs"] = Math.Round(ms), ["src"] = src });
    }

    // ------------------------------------------------------------------ pads 17–32

    private const int MomentoFirstPad = 24; // índice 0–31 del primer pad de momentos (pad 25)
    private const int MomentoPads = 8;

    private static string LightName(int idx) => idx switch
    {
        16 => "Dos decks", 17 => "Golpe", 18 => "Apagón", 19 => "Strobe", 22 => "Invertir mix", 23 => "Potenciar mix", _ => ""
    };
    private static int MomentoOfPad(int idx) => idx >= MomentoFirstPad && idx < MomentoFirstPad + MomentoPads ? idx - MomentoFirstPad + 1 : 0;

    internal bool UpperPad(int idx, string src)
    {
        var n = MomentoOfPad(idx);
        if (n > 0)
        {
            PressPairPad(n, src); // t127: parejas de la hoja activa
            return true;
        }
        switch (idx)
        {
            case 16: SetBothDecks(!_bothDecks, src); return true;
            case 17: PressGolpe(src); return true;
            case 18: PressBlackout(src); return true;
            case 19: ToggleStrobe(src); return true;
            case 22: InvertDuo(src); return true;
            case 23: ToggleBoost(src); return true;
        }
        return false; // 21 y 22: la nota sigue su camino (pulsar la ruleta)
    }

    /// <summary>true si ese pad lo usa la zona de luces o de momentos.</summary>
    internal static bool UpperPadUsed(int idx) => idx is >= 16 and <= 19 or 22 or 23 || MomentoOfPad(idx) > 0;

    private bool LightOn(int idx) => idx switch
    {
        16 => _bothDecks,
        17 => _golpeArmed,
        18 => Environment.TickCount64 < GpuMixer.BlackUntil,
        19 => StrobeCc(1) > 12 || StrobeCc(2) > 12,
        23 => _duoBoost,
        _ => false
    };

    private int UpperPadLed(int idx)
    {
        int On(bool on, string color) => on ? _ledPalette.ValueOf("white", "white") : _ledPalette.ValueOf(color + "-dim", "turquoise-dim");
        var n = MomentoOfPad(idx);
        if (n > 0) return PairPadLed(n);
        return idx switch
        {
            16 => On(LightOn(idx), "green"),
            19 => StateLed(StrobeCc(1) > 12, StrobeCc(2) > 12), // t127
            17 or 18 => On(LightOn(idx), "red"),
            22 or 23 => On(LightOn(idx), "magenta"),
            _ => 0
        };
    }

    private FrameworkElement BuildUpperCell(int idx)
    {
        if (!UpperPadUsed(idx))
            return new Border
            {
                Margin = new Thickness(1),
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x16)),
                ToolTip = "Sin usar"
            };
        var n = MomentoOfPad(idx);
        if (n > 0) return BuildPairCell(n); // t127
        var on = LightOn(idx);
        var text = LightName(idx);
        var b = new Button
        {
            Content = new TextBlock { Text = text, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 9, FontWeight = on ? FontWeights.Bold : FontWeights.Normal },
            Margin = new Thickness(1),
            Padding = new Thickness(1),
            Background = idx == 19 && on ? StateBrush(StrobeCc(1) > 12, StrobeCc(2) > 12) : new SolidColorBrush(Color.FromRgb(0x3A, 0x16, 0x1C)),
            Foreground = Brushes.Gainsboro,
            BorderBrush = on ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x4A, 0x3A, 0x5A)),
            BorderThickness = new Thickness(on ? 2 : 1),
            ToolTip = idx switch
                {
                    16 => "Dos decks: strips, transiciones, barras guardadas y strobe van a los dos a la vez.",
                    17 => "Golpe: el crossfade salta al otro deck cuando vuelve el bombo, o en el próximo «1». Otra vez = ya.",
                    18 => "Apagón: salida en negro hasta el próximo «1».",
                    19 => "Strobe a tempo. Se apaga solo a los 4 compases. SHIFT = deck 2.",
                    22 => "Invertir mix: todo lo cruzado cambia de lado en un compás.",
                    _ => "Potenciar: todas las barras MIX empujan un 60 % más."
                }
        };
        b.Click += (_, _) => UpperPad(idx, "Panel");
        return b;
    }

    private bool _lightPadsPending;
    private void RefreshLightPadsSoon()
    {
        if (_lightPadsPending) return;
        _lightPadsPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _lightPadsPending = false;
            try { RebuildSheetMatrix(); } catch { }
        }));
    }

    // ------------------------------------------------------------------ momentos (milkilla\momentos\momentos.json)

    private sealed class MomentoSide
    {
        public string Key = "";
        public readonly Dictionary<int, int> Fx = new();
        public readonly Dictionary<string, double> Rates = new();
        public string Short => Path.GetFileNameWithoutExtension(Key.Replace('\\', '/').Split('/')[^1]).Replace("Guerrilla ", "");
    }

    private sealed class Momento
    {
        public int Id, Pad, Crossfade;
        public string Name = "", Blend = "";
        public double Nota, Bpm;
        public bool ForDrop;
        public MomentoSide Side1 = new(), Side2 = new();
        public MomentoSide Side(int deck) => deck == 2 ? Side2 : Side1;
    }

    private static string MomentosPath
    {
        get
        {
            var sesiones = SessionRecorder.Folder.TrimEnd('\\', '/');
            return Path.Combine(Path.GetDirectoryName(sesiones) ?? sesiones, "momentos", "momentos.json");
        }
    }

    private List<Momento> _momentos = new();
    private List<(string A, string B)> _momentosBad = new();
    private DateTime _momentosStamp;
    private long _momentosChecked;
    private int _momentoActive;

    private List<Momento> Momentos()
    {
        var now = Environment.TickCount64;
        if (_momentosChecked != 0 && now - _momentosChecked < 2000) return _momentos;
        _momentosChecked = now;
        try
        {
            var path = MomentosPath;
            if (!File.Exists(path)) { _momentos = new(); return _momentos; }
            var stamp = File.GetLastWriteTimeUtc(path);
            if (stamp == _momentosStamp) return _momentos;
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            _momentosStamp = stamp;
            var list = new List<Momento>();
            foreach (var n in root?["momentos"] as JsonArray ?? new JsonArray())
            {
                if (n is not JsonObject o) continue;
                try { list.Add(ParseMomento(o)); }
                catch (Exception ex) { MilkillaLog.Write("momentos: uno no se entiende: " + ex.Message); }
            }
            _momentos = list;
            _momentosBad = (root?["evitar_parejas"] as JsonArray ?? new JsonArray())
                .OfType<JsonArray>().Where(a => a.Count == 2)
                .Select(a => (BareName(a[0]!.ToString()), BareName(a[1]!.ToString()))).ToList();
            MilkillaLog.Write($"momentos: {list.Count} cargados de {path}");
        }
        catch (Exception ex) { MilkillaLog.Write("momentos: no pude leerlos: " + ex.Message); }
        return _momentos;
    }

    private static Momento ParseMomento(JsonObject o)
    {
        static double Num(JsonNode? n, double def) =>
            n is not null && double.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
        static MomentoSide Side(JsonNode? n)
        {
            var s = new MomentoSide { Key = n?["key"]?.ToString() ?? "" };
            if (n?["fx"] is JsonObject fx)
                foreach (var kv in fx)
                    if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                        s.Fx[i] = (int)Math.Clamp(Num(kv.Value, 0), 0, 127);
            if (n?["rates"] is JsonObject rt)
                foreach (var kv in rt) s.Rates[kv.Key] = Num(kv.Value, 1);
            return s;
        }
        var uses = (o["usar_en"] as JsonArray)?.Select(u => u?.ToString() ?? "").ToList();
        return new Momento
        {
            Id = (int)Num(o["id"], 0), Pad = (int)Num(o["pad"], 0), Name = o["nombre"]?.ToString() ?? "",
            Nota = Num(o["nota"], 3), Blend = o["fusion"]?.ToString() ?? "", Crossfade = (int)Math.Clamp(Num(o["crossfade"], 64), 0, 127),
            Bpm = Num(o["bpm"], 0),
            ForDrop = uses is null || uses.Count == 0 || uses.Any(u => u is "drop" or "alto"),
            Side1 = Side(o["deck1"]), Side2 = Side(o["deck2"])
        };
    }

    private Momento? MomentoForPad(int n) => Momentos().LastOrDefault(m => m.Pad == n);

    /// <summary>Nombre del preset sin carpeta, extensión ni «SENS»: para comparar parejas.</summary>
    private static string BareName(string? keyOrName)
    {
        var n = (keyOrName ?? "").Replace('\\', '/').Split('/')[^1];
        if (n.EndsWith(".milk", StringComparison.OrdinalIgnoreCase)) n = n[..^5];
        if (n.EndsWith(" SENS", StringComparison.Ordinal)) n = n[..^5];
        return n.StartsWith("Guerrilla ", StringComparison.OrdinalIgnoreCase) ? n[10..] : n;
    }

    /// <summary>«Diferencia» de las sesiones antiguas = Diferencia+. Los modos que ya no existen van a Recorte luma.</summary>
    private static int BlendIndexOf(string name)
    {
        if (name == "Diferencia") name = "Diferencia+";
        var i = Array.IndexOf(MilkillaSpoutService.BlendNames, name);
        return i >= 0 ? i : 5;
    }

    private Momento? _momentoLoading;
    private readonly bool[] _momentoWait = new bool[3];
    private long _momentoTick;

    /// <summary>Carga los dos presets; cuando cada uno ha entrado se ponen sus barras, y al final la fusión y el crossfade.</summary>
    private bool LoadMomento(Momento m, string prefix, string src)
    {
        var items = new PresetItem?[3];
        for (var d = 1; d <= 2; d++)
        {
            items[d] = _library.FindByRelative(m.Side(d).Key);
            if (items[d] is null)
            {
                StatusText.Text = $"Momento «{m.Name}»: no encuentro {m.Side(d).Short} en la biblioteca.";
                return false;
            }
        }
        StopPair(); // t127
        ParaFrase(null); // t129
        _momentoLoading = m;
        _momentoTick = Environment.TickCount64;
        _momentoWait[1] = _momentoWait[2] = true;
        _rec?.Write("momento", new() { ["id"] = m.Id, ["name"] = m.Name, ["src"] = src });
        MilkillaLog.Write($"momento {m.Id} «{m.Name}» ← {src}");
        for (var d = 1; d <= 2; d++)
        {
            var current = d == 1 ? _decks.PresetKey1 ?? _settings.LastLoadedPreset : _decks.PresetKey2 ?? _settings.LastLoadedPreset2;
            if (string.Equals(current, m.Side(d).Key, StringComparison.OrdinalIgnoreCase)) MomentoDeckReady(d, m.Side(d).Key);
            else LoadPresetItemIntoBeatDrop(items[d]!, prefix, d);
        }
        if (_momentoLoading is not null) StatusText.Text = $"Momento «{m.Name}»: entrando…";
        return true;
    }

    /// <summary>Lo llama cada carga correcta (y el propio momento si el preset ya estaba puesto).</summary>
    private void MomentoDeckReady(int deck, string key)
    {
        var m = _momentoLoading;
        if (m is null)
        {
            if (_momentoActive != 0) { _momentoActive = 0; RefreshLightPadsSoon(); } // has cargado otra cosa
            return;
        }
        if (deck is not (1 or 2) || !_momentoWait[deck]) return;
        var side = m.Side(deck);
        if (!string.Equals(side.Key, key, StringComparison.OrdinalIgnoreCase))
        {
            _momentoLoading = null; // has cargado otro preset a mitad: mandas tú
            return;
        }
        _momentoWait[deck] = false;
        ApplySide(deck, side, 500);
        if (!_momentoWait[1] && !_momentoWait[2])
        {
            _momentoLoading = null;
            _momentoActive = m.Id;
            SetBlendMode(BlendIndexOf(m.Blend), "Momento → ");
            _transitionHide = 0;
            _fxGlides.RemoveAll(g => g.Strip == StripModesService.CrossfadeStrip);
            GlideFx(_stripModes.ActivePage, StripModesService.CrossfadeStrip, m.Crossfade, 600);
            StatusText.Text = $"Momento «{m.Name}» puesto.";
            RefreshLightPadsSoon();
        }
        StartGlides();
        ScheduleStripModesSave();
    }

    /// <summary>Pone las barras que un momento guarda para ese deck; las demás, a neutro.</summary>
    private void ApplySide(int deck, MomentoSide side, double ms)
    {
        ForgetMacros(deck, colorOnly: false);
        foreach (var slot in StripModesService.FxSlotsOfDeck(deck))
            GlideFx(slot.Page, slot.Strip, side.Fx.TryGetValue(slot.FxIndex, out var v) ? v : slot.FxNeutralCc, ms);
        foreach (var bar in _bars)
            GlideRate(deck, bar, side.Rates.TryGetValue(bar.Key, out var r) ? r : 1.0, ms);
        if (!side.Fx.TryGetValue(FxSpinIndex, out var spin) || spin == 64) RequestStraighten(deck, ms);
    }

    private void TickMomento(long now)
    {
        if (_momentoLoading is null || now - _momentoTick < 70000) return; // una carga cuantizada a frase puede esperar 60 s
        MilkillaLog.Write($"momento «{_momentoLoading.Name}»: no entró entero, lo dejo");
        _momentoLoading = null;
    }

    /// <summary>Guarda lo que suena ahora (presets, barras, fusión y crossfade) en el pad n. El que hubiera sigue en la base.</summary>
    /// <remarks>n = 0: solo a la base, sin pad (t127: la pareja se guarda en su hoja). false si no se ha podido.</remarks>
    private bool SaveMomento(int n, string src)
    {
        try
        {
            var path = MomentosPath;
            var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : new JsonObject();
            if (root is null) { StatusText.Text = "Momentos: el archivo no se entiende; no guardo nada."; return false; }
            if (root["momentos"] is not JsonArray arr) root["momentos"] = arr = new JsonArray();
            var maxId = 0;
            foreach (var e in arr.OfType<JsonObject>())
            {
                if (int.TryParse(e["id"]?.ToString(), out var id)) maxId = Math.Max(maxId, id);
                if (n > 0 && e["pad"]?.ToString() == n.ToString(CultureInfo.InvariantCulture)) e.Remove("pad");
            }
            EnsureDeck2RatesLoaded();
            JsonObject Side(int deck)
            {
                var key = (deck == 1 ? _decks.PresetKey1 ?? _settings.LastLoadedPreset : _decks.PresetKey2 ?? _settings.LastLoadedPreset2) ?? "";
                var fx = new JsonObject();
                foreach (var slot in StripModesService.FxSlotsOfDeck(deck))
                    fx[slot.FxIndex.ToString(CultureInfo.InvariantCulture)] =
                        slot.FxIndex is FxStrobeIndex or FxShakeIndex ? 0 : _stripModes.GetPanelValue(slot.Page, slot.Strip);
                var rates = new JsonObject();
                foreach (var bar in _bars) rates[bar.Key] = Math.Round(deck == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value, 4);
                return new JsonObject { ["preset"] = key.Replace('\\', '/').Split('/')[^1], ["key"] = key, ["fx"] = fx, ["rates"] = rates };
            }
            var d1 = Side(1);
            var d2 = Side(2);
            if (d1["key"]!.ToString().Length == 0 || d2["key"]!.ToString().Length == 0)
            {
                StatusText.Text = "Momentos: hace falta un preset en cada deck.";
                return false;
            }
            var name = BareName(d1["key"]!.ToString()).Split(" - ")[^1] + " + " + BareName(d2["key"]!.ToString()).Split(" - ")[^1];
            arr.Add(new JsonObject
            {
                ["id"] = maxId + 1, ["nombre"] = name, ["nota"] = 5, ["pad"] = n, ["guardado_por"] = "directo",
                ["fecha"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ["sesion"] = _rec is null ? "" : Path.GetFileName(_rec.FilePath),
                ["bpm"] = Math.Round(_clock?.State.Bpm ?? 0, 1), ["fusion"] = MilkillaSpoutService.BlendNames[_blendMode],
                ["crossfade"] = _stripModes.CrossfadeCc, ["deck1"] = d1, ["deck2"] = d2
            });
            JsonPersist.SaveAtomic(path, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            }));
            _momentosChecked = 0;
            _momentoActive = maxId + 1;
            StatusText.Text = $"{src} → guardado en el momento {n}: {name}.";
            _rec?.Write("momentosave", new() { ["id"] = maxId + 1, ["pad"] = n, ["name"] = name, ["src"] = src });
            RefreshLightPadsSoon();
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Momentos: no se pudo guardar (" + ex.Message + ").";
            MilkillaLog.Write("momentos: " + ex);
            return false;
        }
    }

    // ------------------------------------------------------------------ momentos en el cambio automático

    private const long AutoMomentoGapMs = 180000;
    private long _autoMomentoTick;
    private readonly List<int> _autoMomentoRecent = new();

    /// <summary>Empuja parejas que funcionan y frena las que no (se suma a lo aprendido de ti).</summary>
    private double MomentoBonus(string key, string? otherKey)
    {
        var a = BareName(key);
        var b = BareName(otherKey);
        static bool Pair(string x, string y, string p, string q) =>
            x.Equals(p, StringComparison.OrdinalIgnoreCase) && y.Equals(q, StringComparison.OrdinalIgnoreCase) ||
            x.Equals(q, StringComparison.OrdinalIgnoreCase) && y.Equals(p, StringComparison.OrdinalIgnoreCase);
        var score = 0.0;
        foreach (var m in Momentos())
        {
            var p = BareName(m.Side1.Key);
            var q = BareName(m.Side2.Key);
            if (Pair(a, b, p, q)) score = Math.Max(score, 0.4 * m.Nota);
            else if (a.Equals(p, StringComparison.OrdinalIgnoreCase) || a.Equals(q, StringComparison.OrdinalIgnoreCase))
                score = Math.Max(score, 0.08 * m.Nota);
        }
        if (_momentosBad.Any(x => Pair(a, b, x.A, x.B))) score -= 3;
        return score;
    }

    /// <summary>En un drop de verdad, con los dos decks en automático: entra un momento entero (como mucho uno cada 3 minutos).</summary>
    private bool TryAutoMomento()
    {
        var now = Environment.TickCount64;
        if (!AutoOn(1) || !AutoOn(2) || _momentoLoading is not null) return false;
        if (_autoMomentoTick != 0 && now - _autoMomentoTick < AutoMomentoGapMs) return false;
        bool Ok(MomentoSide s) => s.Key.Length > 0 && _library.FindByRelative(s.Key) is not null && _autoLearn?.IsBanned(s.Key) != true;
        var all = Momentos().Where(m => m.ForDrop && m.Nota >= 4 && Ok(m.Side1) && Ok(m.Side2)).ToList();
        var list = all.Where(m => !_autoMomentoRecent.Contains(m.Id)).ToList();
        if (list.Count == 0) { _autoMomentoRecent.Clear(); list = all; }
        if (list.Count == 0) return false;
        var r = Random.Shared.NextDouble() * list.Sum(m => MomentoWeight(m));
        var pick = list[^1];
        foreach (var m in list) { r -= MomentoWeight(m); if (r <= 0) { pick = m; break; } }
        if (!LoadMomento(pick, "Cambio (drop, momento) → ", "auto, drop")) return false;
        _autoMomentoTick = now;
        _autoMomentoRecent.Add(pick.Id);
        return true;
    }
}
