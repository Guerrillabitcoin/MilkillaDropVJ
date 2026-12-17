using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t100: reloj musical (BPM, compases, frases) + strobe a tempo + cargas cuantizadas + grabación de sesiones.
/// Ver docs\RELOJ-Y-SESIONES.md.
/// </summary>
public partial class MainWindow
{
    private BeatClockService? _clock;
    private SessionRecorder? _rec;
    private DispatcherTimer? _clockUiTimer;
    private Timer? _fxClockTimer;
    private readonly object _fxGate = new();
    private float[] _fxCache1 = new float[18];
    private float[] _fxCache2 = new float[18];

    private TextBlock? _clockBpmText, _clockBarText;
    private readonly Ellipse[] _clockDots = new Ellipse[4];
    private ToggleButton? _clockLockBtn;
    private ComboBox? _clockQuantCombo, _clockDivCombo, _clockPhraseCombo;
    private CheckBox? _clockStrobeCheck, _clockRecCheck;
    private bool _clockUiSync;
    private int _recPageLast = -1;
    private readonly Dictionary<(int page, int strip), (double value, string label, long tick)> _recStripPending = new();

    private static readonly string[] QuantNames = { "off", "beat", "bar", "phrase" };
    private static readonly string[] QuantLabels = { "Cargar ya", "Al beat", "Al compás", "Auto a la frase" };
    private static readonly string[] DivLabels = { "1/4", "1/8", "1/16", "1/2", "Solo el 1" };

    private static readonly Brush DotOff = new SolidColorBrush(Color.FromRgb(0x2E, 0x2A, 0x3A));
    private static readonly Brush DotBeat = new SolidColorBrush(Color.FromRgb(0xC6, 0xFF, 0x00));
    private static readonly Brush DotOne = new SolidColorBrush(Color.FromRgb(0xFF, 0x3D, 0xCB));
    private static readonly Brush DotDim = new SolidColorBrush(Color.FromRgb(0x6F, 0x68, 0x80));

    // ------------------------------------------------------------------ arranque / cierre

    private void InitClock()
    {
        try
        {
            if (string.Equals(_settings.ClockQuantize, "phrase", StringComparison.OrdinalIgnoreCase))
            {
                _settings.ClockQuantize = "bar"; // t128: se quedó puesto sin querer el 17-12
                AppSettingsStore.Save(_settings);
                MilkillaLog.Write("cargas: estaban «a la frase»; las paso a «al compás»");
            }
            BuildClockUi();
            InitAtencion(); // t128
            if (_settings.RecordSessions) StartRecorder();
            if (_settings.ClockEnabled)
            {
                _clock = new BeatClockService();
                _clock.Beat += OnClockBeat;
                _clock.Start(_settings.ClockPhraseBars);
            }
            _clockUiTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _clockUiTimer.Tick += (_, _) => ClockUiTick();
            _clockUiTimer.Start();
            _fxClockTimer = new Timer(_ => FxClockTick(), null, 40, 40);
        }
        catch (Exception ex)
        {
            MilkillaLog.Write("reloj: no arrancó: " + ex);
            StatusText.Text = "Reloj: no se pudo arrancar (" + ex.Message + "). El resto del panel funciona igual.";
        }
    }

    private void StartRecorder()
    {
        try
        {
            _rec = new SessionRecorder();
            _rec.Write("start", new Dictionary<string, object?>
            {
                ["ver"] = 1,
                ["d1"] = _decks.PresetName1,
                ["d2"] = _decks.PresetName2,
                ["quant"] = _settings.ClockQuantize,
                ["strobeSync"] = _settings.ClockStrobeSync,
                ["phraseBars"] = _settings.ClockPhraseBars
            });
            MilkillaLog.Write("sesión: grabando en " + _rec.FilePath);
        }
        catch (Exception ex)
        {
            _rec = null;
            MilkillaLog.Write("sesión: no se pudo grabar: " + ex.Message);
        }
    }

    private void ShutdownClock()
    {
        try { _clockUiTimer?.Stop(); } catch { }
        try { _fxClockTimer?.Dispose(); } catch { }
        _fxClockTimer = null;
        try { _clock?.Dispose(); } catch { }
        _clock = null;
        ShutdownAtencion(); // t128
        FlushRecStrips(force: true);
        try { CommitVote(); } catch { } // t127
        WriteSnap("stop"); // t126
        NoteVideos();
        try { _rec?.Dispose(); } catch { }
        _rec = null;
    }

    private void OnClockBeat(BeatInfo b)
    {
        _rec?.Beat(b);
        _musicNow.Beat(b); // t128: cómo suena la música (para los votos y el automático)
        GolpeOnBeat(b); // t126
        // t114: cambio automático D1 / D2 en compases (hilo de audio → UI)
        // t128: siempre, porque también detecta los drops para la distorsión
        try { Dispatcher.BeginInvoke(new Action(() => AutoOnBeat(b))); } catch { }
    }

    // ------------------------------------------------------------------ UI de cabecera

    private void BuildClockUi()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var small = 10.0;

        _clockBpmText = new TextBlock
        {
            Text = "— BPM", FontSize = 14, FontWeight = FontWeights.SemiBold, MinWidth = 86,
            Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right,
            ToolTip = "Tempo detectado escuchando el audio del PC. Gris = sin señal o poca confianza."
        };
        bar.Children.Add(_clockBpmText);

        var dots = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 4; i++)
        {
            _clockDots[i] = new Ellipse { Width = 10, Height = 10, Margin = new Thickness(2, 0, 2, 0), Fill = DotOff };
            dots.Children.Add(_clockDots[i]);
        }
        dots.ToolTip = "Beats del compás (rosa = el 1).";
        bar.Children.Add(dots);

        _clockBarText = new TextBlock
        {
            Text = "compás –", FontSize = small, Foreground = DotDim, MinWidth = 104,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Compás dentro de la frase y número de frase. «?» = el 1 aún no está fijado (pulsa «1» en el primer golpe de una frase)."
        };
        bar.Children.Add(_clockBarText);

        Button Btn(string text, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = text, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(2, 0, 2, 0), FontSize = small, ToolTip = tip };
            if (TryFindResource("DarkButton") is Style st) b.Style = st;
            b.Click += click;
            return b;
        }
        _mandoBtn = Btn("Mando", "Conexión con el mando. Si no responde, púlsalo: reconecta sin cerrar el panel.", (_, _) => { _ = ReconnectMando("lo has pedido tú"); });
        bar.Children.Add(_mandoBtn); // t129
        bar.Children.Add(Btn("♥", "Me gusta lo que se ve (Ctrl+Alt+M desde cualquier programa).", (_, _) => Reporte("gusta", "Panel")));
        bar.Children.Add(Btn("Eso no", "No me gusta: lo quita y lo apunta (Ctrl+Alt+N desde cualquier programa).", (_, _) => Reporte("no", "Panel")));
        bar.Children.Add(Btn("Tap", "Tap tempo: pulsa 4 veces o más al ritmo.", (_, _) => ClockAction("ClockTap", "Mouse")));
        bar.Children.Add(Btn("1", "«Este es el 1»: púlsalo en el primer golpe de una frase (p. ej. al entrar el drop).", (_, _) => ClockAction("ClockDownbeat", "Mouse")));

        _clockLockBtn = new ToggleButton { Content = "🔒", Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(2, 0, 6, 0), FontSize = small,
            ToolTip = "Bloquear el BPM (solo se ajusta la fase). Útil si el tema tiene partes raras." };
        _clockLockBtn.Click += (_, _) => { if (!_clockUiSync) ClockAction("ClockLock", "Mouse"); };
        bar.Children.Add(_clockLockBtn);

        _clockQuantCombo = new ComboBox { FontSize = small, Margin = new Thickness(2, 0, 2, 0), MinWidth = 92,
            ToolTip = "Cargas de preset: al momento o esperando al próximo beat / compás / frase." };
        foreach (var l in QuantLabels) _clockQuantCombo.Items.Add(l);
        _clockQuantCombo.SelectionChanged += (_, _) =>
        {
            if (_clockUiSync || _clockQuantCombo.SelectedIndex < 0) return;
            _settings.ClockQuantize = QuantNames[_clockQuantCombo.SelectedIndex];
            AppSettingsStore.Save(_settings);
            _rec?.Write("clock", new() { ["what"] = "quantize", ["v"] = _settings.ClockQuantize });
        };
        bar.Children.Add(_clockQuantCombo);

        _clockStrobeCheck = new CheckBox { Content = "Strobe a tempo", FontSize = small, Margin = new Thickness(8, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xDC)),
            ToolTip = "El strip Strobe (página D / H) pasa a ser la intensidad de un destello sincronizado con el beat.\nNecesita el visualizador t100 o posterior; con el antiguo sigue el strobe libre." };
        _clockStrobeCheck.Click += (_, _) => { if (!_clockUiSync) ClockAction("ClockStrobeSync", "Mouse"); };
        bar.Children.Add(_clockStrobeCheck);

        _clockDivCombo = new ComboBox { FontSize = small, Margin = new Thickness(2, 0, 2, 0), MinWidth = 70, ToolTip = "Cada cuánto destella el strobe a tempo." };
        foreach (var l in DivLabels) _clockDivCombo.Items.Add(l);
        _clockDivCombo.SelectionChanged += (_, _) =>
        {
            if (_clockUiSync || _clockDivCombo.SelectedIndex < 0) return;
            _settings.ClockStrobeDiv = _clockDivCombo.SelectedIndex;
            AppSettingsStore.Save(_settings);
            _rec?.Write("clock", new() { ["what"] = "strobeDiv", ["v"] = _settings.ClockStrobeDiv });
        };
        bar.Children.Add(_clockDivCombo);

        _clockPhraseCombo = new ComboBox { FontSize = small, Margin = new Thickness(6, 0, 2, 0), MinWidth = 58, ToolTip = "Compases por frase." };
        foreach (var l in new[] { "8 c.", "16 c.", "32 c." }) _clockPhraseCombo.Items.Add(l);
        _clockPhraseCombo.SelectionChanged += (_, _) =>
        {
            if (_clockUiSync || _clockPhraseCombo.SelectedIndex < 0) return;
            _settings.ClockPhraseBars = _clockPhraseCombo.SelectedIndex switch { 0 => 8, 2 => 32, _ => 16 };
            AppSettingsStore.Save(_settings);
            _clock?.SetPhraseBars(_settings.ClockPhraseBars);
            _rec?.Write("clock", new() { ["what"] = "phraseBars", ["v"] = _settings.ClockPhraseBars });
        };
        bar.Children.Add(_clockPhraseCombo);

        _clockRecCheck = new CheckBox { Content = "● Grabar sesión", FontSize = small, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0xE2)),
            ToolTip = "Guarda en milkilla\\sesiones qué hace la música (BPM, compás, energía) y qué haces tú (presets, barras, marcas).\nSolo números, sin audio ni vídeo. Sirve para que el modo automático aprenda de cómo tocas." };
        _clockRecCheck.Click += (_, _) =>
        {
            if (_clockUiSync) return;
            _settings.RecordSessions = _clockRecCheck.IsChecked == true;
            AppSettingsStore.Save(_settings);
            if (_settings.RecordSessions && _rec is null) StartRecorder();
            else if (!_settings.RecordSessions && _rec is not null) { FlushRecStrips(force: true); _rec.Dispose(); _rec = null; }
            StatusText.Text = _settings.RecordSessions ? "Grabando la sesión en " + SessionRecorder.Folder : "Grabación de sesión desactivada.";
        };
        bar.Children.Add(_clockRecCheck);

        ClockHost.Content = bar;
        SyncClockUi();
    }

    private void SyncClockUi()
    {
        _clockUiSync = true;
        try
        {
            if (_clockQuantCombo is not null) _clockQuantCombo.SelectedIndex = Math.Max(0, Array.IndexOf(QuantNames, (_settings.ClockQuantize ?? "off").ToLowerInvariant()));
            if (_clockDivCombo is not null) _clockDivCombo.SelectedIndex = Math.Clamp(_settings.ClockStrobeDiv, 0, DivLabels.Length - 1);
            if (_clockPhraseCombo is not null) _clockPhraseCombo.SelectedIndex = _settings.ClockPhraseBars switch { 8 => 0, 32 => 2, _ => 1 };
            if (_clockStrobeCheck is not null) _clockStrobeCheck.IsChecked = _settings.ClockStrobeSync;
            if (_clockRecCheck is not null) _clockRecCheck.IsChecked = _settings.RecordSessions;
            if (_clockLockBtn is not null) _clockLockBtn.IsChecked = _clock?.TempoLocked == true;
        }
        finally { _clockUiSync = false; }
    }

    private void ClockUiTick()
    {
        try
        {
            var st = _clock?.State ?? default;
            var now = BeatClockAnalyzer.NowMs();
            var good = st.Signal && st.HasTempo && st.Confidence >= 0.3;
            if (_clockBpmText is not null)
            {
                _clockBpmText.Text = st.HasTempo ? st.Bpm.ToString("0.0", CultureInfo.InvariantCulture) + " BPM" : "— BPM";
                _clockBpmText.Foreground = good ? DotBeat : DotDim;
                _clockBpmText.ToolTip = (_clock?.Status ?? "reloj apagado") +
                                        (st.HasTempo ? $"\nConfianza {st.Confidence:P0}" + (st.Locked ? " · BPM bloqueado" : "") : "") +
                                        (st.Signal ? "" : "\nSin señal de audio");
            }
            var beatIdx = -1;
            if (st.HasTempo)
            {
                var since = Math.Max(0, (int)Math.Floor((now - st.LastBeatMs) / st.PeriodMs));
                beatIdx = (st.BeatInBar + since) % 4;
                var frac = st.BeatPhase(now);
                for (var i = 0; i < 4; i++)
                {
                    var on = i == beatIdx && frac < 0.5;
                    _clockDots[i].Fill = !good ? (i == beatIdx ? DotDim : DotOff)
                        : on ? (i == 0 && st.BarsAligned ? DotOne : DotBeat) : DotOff;
                }
                if (_clockBarText is not null)
                {
                    var barNum = st.BarInPhrase + 1 + (st.BeatInBar + since) / 4;
                    var ph = st.PhraseCount;
                    while (barNum > st.PhraseBars) { barNum -= st.PhraseBars; ph++; }
                    _clockBarText.Text = st.BarsAligned
                        ? $"compás {barNum}/{st.PhraseBars} · frase {ph}"
                        : $"compás {barNum}/{st.PhraseBars} ?";
                    _clockBarText.Foreground = good ? Brushes.Gainsboro : DotDim;
                }
            }
            else
            {
                foreach (var d in _clockDots) d.Fill = DotOff;
                if (_clockBarText is not null) { _clockBarText.Text = st.Signal ? "escuchando…" : "sin señal"; _clockBarText.Foreground = DotDim; }
            }

            // grabación: barras (con 250 ms de calma) y cambios de página
            FlushRecStrips(force: false);
            LightsTick(); // t126
            DatosTick();
            if (_rec is not null && _stripModes.ActivePage != _recPageLast)
            {
                _recPageLast = _stripModes.ActivePage;
                _rec.Write("page", new() { ["page"] = StripModesService.PageLetter(_recPageLast), ["mode"] = StripModesService.ModeName(_recPageLast) });
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ acciones (Mando / ratón)

    /// <summary>true si el id es del reloj o de marcas (lo gestiona aquí).</summary>
    private bool ClockAction(string id, string src)
    {
        switch (id)
        {
            case "ClockTap":
                _clock?.Tap();
                _rec?.Write("clock", new() { ["what"] = "tap", ["src"] = src });
                StatusText.Text = "Reloj: tap.";
                return true;
            case "ClockDownbeat" when src == "Mando" && !_midiShiftSnapshot: // t127: PLAY (verde) = me gusta; SHIFT+PLAY = este es el 1
                Vote(+1, "PLAY");
                return true;
            case "MarkDrop" when src == "Mando" && !_midiShiftSnapshot:      // t127: REC (rojo) = no me gusta; SHIFT+REC = marca de drop
                Vote(-1, "REC");
                return true;
            case "ClockDownbeat":
                _clock?.SetDownbeat();
                _rec?.Write("clock", new() { ["what"] = "downbeat", ["src"] = src });
                StatusText.Text = "Reloj: este es el 1 (compás 1 de una frase nueva).";
                return true;
            case "ClockLock":
                if (_clock is not null)
                {
                    _clock.SetLocked(!_clock.TempoLocked);
                    _rec?.Write("clock", new() { ["what"] = "lock", ["v"] = _clock.TempoLocked, ["src"] = src });
                    StatusText.Text = _clock.TempoLocked ? "Reloj: BPM bloqueado." : "Reloj: BPM libre.";
                }
                SyncClockUi();
                return true;
            case "ClockQuantizeCycle":
            {
                // t128: el botón AUTO del mando ya no llega a «frase» (solo desde el desplegable del panel)
                var i = (Math.Max(0, Array.IndexOf(QuantNames, _settings.ClockQuantize)) + 1) % (QuantNames.Length - 1);
                _settings.ClockQuantize = QuantNames[i];
                AppSettingsStore.Save(_settings);
                _rec?.Write("clock", new() { ["what"] = "quantize", ["v"] = _settings.ClockQuantize, ["src"] = src });
                StatusText.Text = "Cargas: " + QuantLabels[i] + ".";
                SyncClockUi();
                return true;
            }
            case "ClockStrobeSync":
                _settings.ClockStrobeSync = !_settings.ClockStrobeSync;
                AppSettingsStore.Save(_settings);
                _rec?.Write("clock", new() { ["what"] = "strobeSync", ["v"] = _settings.ClockStrobeSync, ["src"] = src });
                StatusText.Text = _settings.ClockStrobeSync
                    ? "Strobe a tempo: el strip Strobe es la intensidad del destello (" + DivLabels[Math.Clamp(_settings.ClockStrobeDiv, 0, 4)] + ")."
                    : "Strobe a tempo desactivado (strobe libre).";
                SyncClockUi();
                PushFxAll();
                return true;
            case "ClockStrobeDivCycle":
                _settings.ClockStrobeDiv = (Math.Clamp(_settings.ClockStrobeDiv, 0, 4) + 1) % DivLabels.Length;
                AppSettingsStore.Save(_settings);
                _rec?.Write("clock", new() { ["what"] = "strobeDiv", ["v"] = _settings.ClockStrobeDiv, ["src"] = src });
                StatusText.Text = "Strobe a tempo: " + DivLabels[_settings.ClockStrobeDiv] + ".";
                SyncClockUi();
                return true;
            case "MarkBreakdown": // t126: en 24 sesiones no se usaron nunca como marcas: ahora son el voto
                Vote(+1, src);
                return true;
            case "MarkBuild":
                Vote(-1, src);
                return true;
            case "MarkDrop":
            {
                var what = "drop";
                var st = _clock?.State ?? default;
                _rec?.Write("mark", new()
                {
                    ["what"] = what, ["src"] = src, ["bpm"] = Math.Round(st.Bpm, 2), ["b"] = st.BeatInBar,
                    ["bar"] = st.BarInPhrase, ["ph"] = st.PhraseCount, ["aligned"] = st.BarsAligned
                });
                StatusText.Text = _rec is null
                    ? "Marca «" + what + "» (activa «Grabar sesión» para guardarla)."
                    : "Marca «" + what + "» guardada en la sesión.";
                if (id == "MarkDrop") { try { AutoOnManualDrop(); } catch { } } // t121: suelta el cambio que esperaba al drop
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ strobe a tempo (canal FX)

    /// <summary>Guarda los 18 efectos de cada deck y los publica con los 4 valores del reloj.</summary>
    private void PublishFxWithClock(float[] fx1, float[] fx2)
    {
        lock (_fxGate)
        {
            _fxCache1 = fx1;
            _fxCache2 = fx2;
        }
        PublishFxCached();
    }

    private void FxClockTick()
    {
        // Solo hace falta refrescar la fase si el strobe a tempo está activo (40 ms = 25 veces/s).
        if (!_settings.ClockStrobeSync) return;
        PublishFxCached();
    }

    private void PublishFxCached()
    {
        float[] a, b;
        lock (_fxGate) { a = _fxCache1; b = _fxCache2; }
        var st = _clock?.State ?? default;
        var sync = _settings.ClockStrobeSync && st.HasTempo && st.Signal;
        var qpc = Stopwatch.GetTimestamp();
        var nowMs = qpc * 1000.0 / Stopwatch.Frequency;
        var barPhase = sync ? (float)st.BarPhase(nowMs + _settings.ClockOffsetMs) : 0f;
        var clock = new[]
        {
            sync ? 1f : 0f,
            barPhase,
            sync ? (float)(st.Bpm / 300.0) : 0f,
            Math.Clamp(_settings.ClockStrobeDiv, 0, 4) / 8f
        };
        try { BeatDropFxChannel.Publish(1, Concat(a, clock), sync ? qpc : 0); } catch { }
        try { BeatDropFxChannel.Publish(2, Concat(b, clock), sync ? qpc : 0); } catch { }
    }

    private static float[] Concat(float[] fx, float[] clock)
    {
        var v = new float[BeatDropFxChannel.Count];
        Array.Copy(fx, v, Math.Min(18, fx.Length));
        Array.Copy(clock, 0, v, 18, Math.Min(4, BeatDropFxChannel.Count - 18));
        // banco 2 (Sensibilidad, Textura, Movimiento, Ambiente): índices 22–45
        var first = BeatDropFxChannel.Bank2First;
        if (fx.Length > first)
            Array.Copy(fx, first, v, first, Math.Min(fx.Length, BeatDropFxChannel.Count) - first);
        return v;
    }

    // ------------------------------------------------------------------ cuantización de cargas

    /// <summary>Milisegundos a esperar antes de mandar una carga (0 = ya). Nunca espera sin reloj fiable.</summary>
    /// t128: «a la frase» puede ser casi un minuto. En la sesión del 17-12 un toque sin querer en AUTO dejó así los cambios
    /// y parecía que el panel no cargaba nada. Ahora la frase solo vale para el automático: lo tuyo entra en el compás siguiente.
    private int QuantizeWaitMs(bool auto, out string label)
    {
        label = "";
        var mode = (_settings.ClockQuantize ?? "off").ToLowerInvariant();
        if (mode == "off" || _clock is null) return 0;
        if (!auto && mode == "phrase") mode = "bar";
        var st = _clock.State;
        if (!st.Signal || !st.HasTempo || st.Confidence < 0.3) return 0;
        var unit = mode switch { "beat" => ClockUnit.Beat, "phrase" => ClockUnit.Phrase, _ => ClockUnit.Bar };
        label = unit switch { ClockUnit.Beat => "beat", ClockUnit.Phrase => "inicio de frase", _ => "compás" };
        var ms = st.MsUntilNext(unit, BeatClockAnalyzer.NowMs()) - _settings.ClockAnticipateMs;
        if (ms < 15) return 0;
        return (int)Math.Min(ms, auto ? 60000 : LoadManualMaxWaitMs);
    }

    // ------------------------------------------------------------------ grabación de acciones

    private void RecordLoad(int deck, Models.PresetItem p, string prefix, bool ok)
    {
        if (_rec is null) return;
        var st = _clock?.State ?? default;
        _rec.Write("load", new()
        {
            ["deck"] = deck, ["preset"] = p.Name, ["key"] = p.RelativeKey, ["src"] = prefix.Trim().TrimEnd('→', '-', '>', ' '),
            ["ok"] = ok, ["bpm"] = Math.Round(st.Bpm, 2), ["b"] = st.BeatInBar, ["bar"] = st.BarInPhrase, ["ph"] = st.PhraseCount
        });
    }

    private void RecordStrip(int page, int strip, double value, string label)
    {
        if (_rec is null) return;
        _recStripPending[(page, strip)] = (value, label, Environment.TickCount64);
    }

    private void FlushRecStrips(bool force)
    {
        if (_rec is null || _recStripPending.Count == 0) return;
        var now = Environment.TickCount64;
        List<(int, int)>? done = null;
        foreach (var kv in _recStripPending)
        {
            if (!force && now - kv.Value.tick < 250) continue;
            _rec.Write("strip", new()
            {
                ["page"] = StripModesService.PageLetter(kv.Key.page), ["strip"] = kv.Key.strip,
                ["label"] = kv.Value.label, ["v"] = Math.Round(kv.Value.value, 3)
            });
            (done ??= new()).Add(kv.Key);
        }
        if (done is not null) foreach (var k in done) _recStripPending.Remove(k);
    }
}
