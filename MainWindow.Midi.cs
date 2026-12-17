using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// Parte MIDI del panel: dispositivo de entrada (winmm), MIDI Learn y aplicación de bindings
/// a las barras de rates (mismo camino que mover la barra con el ratón → BeatDropRatesChannel).
/// </summary>
public partial class MainWindow : Window
{
    private readonly MidiInputService _midi = new();
    private readonly MidiLearnService _midiLearn = new();
    private readonly MandoHidShiftWatcher _mandoHidShift = new();
    /// <summary>SHIFT (teclado o SHIFT del mando) en el instante en que llegó el mensaje MIDI que se está procesando.</summary>
    private bool _midiShiftSnapshot;
    private bool _midiUiLoading;
    private readonly Dictionary<string, (Button Learn, TextBlock Bind)> _midiRows = new();
    private readonly MidiOutputService _midiOut = new();
    private readonly MandoLedPalette _ledPalette = new();
    private bool _ledUiLoading = true; // evita guardar durante InitializeComponent
    private readonly Dictionary<int, ComboBox> _ledFavCombos = new();
    /// <summary>LEDs que Milkilla ha encendido (tipo nota?, canal, número) → valor enviado. Para apagarlos al cambiar el mapa.</summary>
    private readonly Dictionary<(bool IsNote, int Channel, int Number), int> _litLeds = new();
    private string _midiOutStatus = "Salida MIDI: —";
    private readonly StripModesService _stripModes = new();
    private readonly DispatcherTimer _stripModesSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _stripModesDirty;
    private readonly List<Button> _stripModeButtons = new();
    private sealed class StripFaderUi
    {
        public int Index;
        public Border Box = null!;
        public TextBlock Letter = null!;
        public TextBlock Func = null!;
        public TextBlock Value = null!;
        public Slider Slider = null!;
        public StackPanel TickCol = null!;
        public bool IsRate;
        public string? RateBarKey;
        public bool Syncing;
    }
    private readonly List<StripFaderUi> _stripFaders = new();
    private static readonly Color CrossfadeAccent = Color.FromRgb(0xF0, 0xA0, 0x3C);
    private static readonly Color PanelAccent = Color.FromRgb(0x7A, 0x9C, 0xF0);
    private static readonly Color FreeAccent = Color.FromRgb(0x6A, 0x6A, 0x80);
    private static readonly Color TransitionAccent = Color.FromRgb(0xE0, 0x7A, 0xC0);

    private void InitMidi()
    {
        _midiLearn.Load();
        _ledPalette.LoadOrCreate();
        _stripModes.Load();
        _stripModesSaveTimer.Tick += (_, _) =>
        {
            _stripModesSaveTimer.Stop();
            SaveStripModesNow();
        };
        BuildStripModeUi();
        _midi.MessageReceived += OnMidiMessageFromDriver;
        try { _mandoHidShift.Start(); } catch { }
        try { _mandoHidShift.ScenePressed += OnMandoScenePressed; } catch { }
        try { _mandoHidShift.ButtonPressed += OnMandoHidButton; } catch { } // t116: Group A–H sin MIDI
        BuildMidiRows();
        BuildLedFavoriteControls();
        SyncLedUiFromSettings();
        RefreshMidiDevices();
        RefreshMidiBindingsUi();
        RefreshMandoLeds();
        MidiMapPathText.Text = "Mapa: " + MidiLearnService.FilePath;
    }

    private void ShutdownMidi()
    {
        try
        {
            _midi.MessageReceived -= OnMidiMessageFromDriver;
            try { _mandoHidShift.Dispose(); } catch { }
            _midi.Close();
            _midiOut.Close(); // deja los LEDs como estaban (no los apaga)
            if (!MidiLearnService.LoadFailed) _midiLearn.Save();
            _stripModesSaveTimer.Stop();
            SaveStripModesNow(force: true);
        }
        catch { }
    }

    // ---------- Dispositivos ----------

    private void RefreshMidiDevices()
    {
        var devices = MidiInputService.ListDevices();
        _midiUiLoading = true;
        try
        {
            MidiDeviceCombo.ItemsSource = devices;
            MidiDeviceCombo.DisplayMemberPath = nameof(MidiDeviceInfo.Name);
        }
        finally
        {
            _midiUiLoading = false;
        }

        MidiDeviceInfo? pick = null;
        if (!string.IsNullOrWhiteSpace(_midiLearn.DeviceName))
            pick = devices.FirstOrDefault(d => d.Name.Equals(_midiLearn.DeviceName, StringComparison.OrdinalIgnoreCase));
        pick ??= MidiInputService.FindMando(devices, _midiLearn.DeviceName);

        if (pick is not null)
        {
            _midiUiLoading = true;
            try { MidiDeviceCombo.SelectedItem = pick; }
            finally { _midiUiLoading = false; }
            OpenMidiDevice(pick);
        }
        else
        {
            _midi.Close();
            OpenMidiOutputFor(null);
            SetMidiStatus(devices.Count == 0
                ? "MIDI: Windows no ve ninguna entrada MIDI."
                : "MIDI: sin dispositivo abierto. Entradas: " + string.Join(", ", devices.Select(d => d.Name)) +
                  ". Elige una en el combo." +
                  (MidiInputService.FindMando(devices, _midiLearn.DeviceName) is null
                      ? " (No se reconoce el mando: conéctalo, ponlo en modo MIDI y elígelo en la lista.)"
                      : ""), ok: false);
        }
    }

    private void OpenMidiDevice(MidiDeviceInfo device)
    {
        OpenMidiOutputFor(device.Name);

        if (_midi.IsOpen && _midi.OpenDeviceIndex == device.Index &&
            string.Equals(_midi.OpenDeviceName, device.Name, StringComparison.OrdinalIgnoreCase))
        {
            SetMidiStatus($"MIDI: escuchando '{device.Name}'.", ok: true);
            return;
        }

        if (_midi.Open(device, out var error))
        {
            _midiLearn.DeviceName = device.Name;
            SetMidiStatus($"MIDI: escuchando '{device.Name}'.", ok: true);
        }
        else
        {
            SetMidiStatus("MIDI: " + error, ok: false);
        }
    }

    /// <summary>Abre la salida MIDI con el mismo nombre que la entrada (p. ej. "Mando - 1") para mandar LEDs.</summary>
    private void OpenMidiOutputFor(string? inputName)
    {
        var outs = MidiOutputService.ListDevices();
        var pick = MidiOutputService.FindMatching(outs, inputName ?? _midiLearn.DeviceName);
        var wasOpen = _midiOut.IsOpen;
        if (pick is null)
        {
            _midiOut.Close();
            _midiOutStatus = outs.Count == 0
                ? "Salida MIDI: Windows no ve ninguna salida MIDI."
                : "Salida MIDI: no hay salida 'mando'. Salidas: " + string.Join(", ", outs.Select(d => d.Name));
        }
        else if (_midiOut.IsOpen && _midiOut.OpenDeviceIndex == pick.Index &&
                 string.Equals(_midiOut.OpenDeviceName, pick.Name, StringComparison.OrdinalIgnoreCase))
        {
            _midiOutStatus = $"Salida MIDI: '{pick.Name}' abierta.";
        }
        else if (_midiOut.Open(pick, out var error))
        {
            _midiOutStatus = $"Salida MIDI: '{pick.Name}' abierta.";
            _litLeds.Clear();
            if (!wasOpen) RefreshMandoLeds(force: true);
            else RefreshMandoLeds(force: true);
        }
        else
        {
            _midiOutStatus = "Salida MIDI: " + error;
        }
        UpdateLedStatus();
    }

    private void SetMidiStatus(string text, bool ok)
    {
        MidiStatusText.Text = text;
        MidiStatusBanner.BorderBrush = new SolidColorBrush(ok
            ? Color.FromRgb(0x3D, 0xC7, 0x6A)
            : Color.FromRgb(0xC9, 0xA2, 0x27));
    }

    private void MidiRefresh_Click(object sender, RoutedEventArgs e) => RefreshMidiDevices();

    private void MidiDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_midiUiLoading) return;
        if (MidiDeviceCombo.SelectedItem is MidiDeviceInfo d)
            OpenMidiDevice(d);
    }

    // ---------- Filas de bindings (pestaña MIDI) ----------

    private void BuildMidiRows()
    {
        MidiBindingsPanel.Children.Clear();
        _midiRows.Clear();
        foreach (var t in MidiLearnService.Targets)
        {
            var grid = new Grid { Margin = new Thickness(4, 3, 4, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = t.Label,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
                Foreground = new SolidColorBrush(t.Kind == MidiTargetKind.Rate
                    ? Color.FromRgb(0xE8, 0xE8, 0xF0)
                    : Color.FromRgb(0xC8, 0xC8, 0xDC))
            };
            Grid.SetColumn(label, 0);
            grid.Children.Add(label);

            var bind = new TextBlock
            {
                Text = "—",
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xF0, 0xC0))
            };
            Grid.SetColumn(bind, 1);
            grid.Children.Add(bind);

            var learn = new Button
            {
                Content = "MIDI Learn",
                Style = (Style)FindResource("DarkButton"),
                Tag = t.Id,
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 12
            };
            learn.Click += MidiLearnButton_Click;
            Grid.SetColumn(learn, 2);
            grid.Children.Add(learn);

            var clear = new Button
            {
                Content = "Quitar",
                Style = (Style)FindResource("DarkButton"),
                Tag = t.Id,
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 12
            };
            clear.Click += MidiClearBinding_Click;
            Grid.SetColumn(clear, 3);
            grid.Children.Add(clear);

            MidiBindingsPanel.Children.Add(grid);
            _midiRows[t.Id] = (learn, bind);
        }
    }

    private void RefreshMidiBindingsUi()
    {
        var learning = _midiLearn.LearningTargetId;

        foreach (var t in MidiLearnService.Targets)
        {
            var b = _midiLearn.BindingFor(t.Id);
            var desc = b?.Describe() ?? "—";
            var isLearning = learning is not null && learning.Equals(t.Id, StringComparison.OrdinalIgnoreCase);

            if (_midiRows.TryGetValue(t.Id, out var row))
            {
                row.Bind.Text = desc;
                row.Learn.Content = isLearning ? "escuchando…" : "MIDI Learn";
            }

            if (t.BarKey is not null)
            {
                var bar = _bars.FirstOrDefault(x => x.Key == t.BarKey);
                if (bar is not null)
                {
                    bar.MidiLearnButton.Content = isLearning ? "escuchando…" : "MIDI Learn";
                    bar.MidiBindText.Text = "MIDI: " + desc;
                }
            }
        }

        if (learning is not null)
        {
            var t = MidiLearnService.FindTarget(learning);
            MidiLearnText.Text = "Escuchando… mueve/pulsa el control del mando para asignarlo a: " + (t?.Label ?? learning);
        }
        else
        {
            MidiLearnText.Text = "";
        }
    }

    private void MidiLearnButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string targetId) return;
        if (string.Equals(_midiLearn.LearningTargetId, targetId, StringComparison.OrdinalIgnoreCase))
        {
            _midiLearn.CancelLearn();
        }
        else
        {
            _midiLearn.BeginLearn(targetId);
            if (!_midi.IsOpen)
                MidiLearnText.Text = "Escuchando… pero no hay dispositivo MIDI abierto.";
        }
        RefreshMidiBindingsUi();
    }

    private void MidiClearBinding_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string targetId) return;
        _midiLearn.RemoveBinding(targetId);
        TrySaveMidiMap();
        RefreshMidiBindingsUi();
        RefreshMandoLeds();
    }

    private void MidiCancelLearn_Click(object sender, RoutedEventArgs e)
    {
        _midiLearn.CancelLearn();
        RefreshMidiBindingsUi();
    }

    private void MidiSave_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_midi.OpenDeviceName is not null) _midiLearn.DeviceName = _midi.OpenDeviceName;
            if (!MidiLearnService.LoadFailed) _midiLearn.Save();
            RefreshMandoLeds();
            StatusText.Text = "Mapa MIDI guardado: " + MidiLearnService.FilePath;
        }
        catch (Exception ex)
        {
            StatusText.Text = "No se pudo guardar el mapa MIDI: " + ex.Message;
        }
    }

    private void MidiReload_Click(object sender, RoutedEventArgs e)
    {
        _midiLearn.CancelLearn();
        _midiLearn.Load();
        _ledPalette.LoadOrCreate();
        BuildLedFavoriteControls();
        SyncLedUiFromSettings();
        RefreshMidiBindingsUi();
        RefreshMandoLeds();
        StatusText.Text = "Mapa MIDI recargado: " + MidiLearnService.FilePath +
                          "  (" + _midiLearn.Bindings.Count + " bindings)";
    }

    private void TrySaveMidiMap()
    {
        if (MidiLearnService.LoadFailed) return;
        try { _midiLearn.Save(); } catch { }
    }

    // ---------- Mensajes entrantes ----------

    /// <summary>Llega en el hilo multimedia de winmm: reenviar al hilo de UI.</summary>
    // t110: los strips mandan decenas de CC por segundo. Si la UI va atrasada, se acumulaban y el fader
    // seguía moviéndose segundos después. Ahora solo se procesa el último valor de cada strip.
    private readonly object _ccCoalesceGate = new();
    private readonly Dictionary<(int Ch, int Cc), int> _ccLatest = new();

    private void OnMidiMessageFromDriver(MidiMessage m)
    {
        Interlocked.Exchange(ref _midiTick, Environment.TickCount64); // t129
        _midiHeard = true;
        NoteMidiForHidLearn(); // t116: un botón HID seguido de MIDI no es un Group
        if (m.Kind == MidiMessageKind.ControlChange && m.Number >= StripModesService.StripCcBase && m.Number <= StripModesService.StripCcLast)
        {
            var key = (m.Channel, m.Number);
            bool pending;
            lock (_ccCoalesceGate)
            {
                pending = _ccLatest.ContainsKey(key);
                _ccLatest[key] = m.Value;
            }
            if (pending) return; // ya hay uno en cola: usará este valor
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    int v;
                    lock (_ccCoalesceGate)
                    {
                        if (!_ccLatest.Remove(key, out v)) return;
                    }
                    var latest = m with { Value = v };
                    try { HandleMidiMessage(latest); } catch { }
                }));
            }
            catch { }
            return;
        }
        try
        {
            // Leer SHIFT en el momento del mensaje, no cuando la UI lo procese (puede ir con retraso).
            var shiftAtArrival = false;
            try { shiftAtArrival = IsShiftDown() || _mandoHidShift.ShiftDownOrRecent(250); } catch { }
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                _midiShiftSnapshot = shiftAtArrival;
                try { HandleMidiMessage(m); }
                finally { _midiShiftSnapshot = false; }
            }));
        }
        catch { }
    }

    private void HandleMidiMessage(MidiMessage m)
    {
        MidiLastMessageText.Text = "Último mensaje: " + m.Describe();
        if (m.Value > 0) NoteHands(); // t128
        // t108: resaltar el botón en la chuleta del mando
        if (_mandoMap is not null && m.Channel == StripModesService.MandoChannel &&
            ((m.Kind == MidiMessageKind.ControlChange && m.Value > 0) || (m.Kind == MidiMessageKind.NoteOn && m.Value > 0)))
        {
            try { _mandoMap.Flash(m.Kind == MidiMessageKind.NoteOn, m.Number); } catch { }
        }

        // t129: PLAY mantenido = piano; soltar un pad o un botón de fusión
        if (!_midiLearn.IsLearning && m.Channel == 1)
        {
            if (m.Kind == MidiMessageKind.ControlChange && m.Number == 43 && !_midiShiftSnapshot) { if (m.Value > 0) PlayDown(); else PlayUp(); }
            else if (m.Kind == MidiMessageKind.NoteOff) PadUp(m.Number);
            else if (m.Kind == MidiMessageKind.NoteOn) _padNote = m.Number;
        }

        // t127: soltar REC o LEVEL acaba el «mantenido» (derrota de la emergencia)
        if (m.Kind == MidiMessageKind.ControlChange && m.Channel == 1 && m.Number is 46 or 27 && m.Value < 64) EndDefeatHold();

        // Modos de los Smart Strips (páginas Touch Strip A–H) + soft takeover. Durante MIDI Learn no se intercepta nada.
        StripModesResult? strip = null;
        if (!_midiLearn.IsLearning && m.Kind == MidiMessageKind.ControlChange)
        {
            try { strip = HandleStripModes(m); }
            catch (Exception ex) { StatusText.Text = "Error en modos de strips: " + ex.Message; }
        }

        // t106: modos de fusión en la columna derecha del mando (SELECT = Normal y, encima, SWING, TUNE, LOCK, NOTES, PERFORM).
        // LOCK, TUNE y SWING siguen haciendo lo del reloj con SHIFT pulsado (pasan al mapa MIDI de siempre).
        if (!_midiLearn.IsLearning && m.Kind == MidiMessageKind.ControlChange && m.Channel == 1 &&
            Array.IndexOf(BlendModeCcs, m.Number) is var bmIdx && bmIdx >= 0)
        {
            var clockButton = m.Number is 34 or 35 or 36;
            if (!(clockButton && _midiShiftSnapshot))
            {
                if (m.Value > 0) { _blendHold = (_blendMode, Environment.TickCount64); SetBlendMode(bmIdx, "Mando → "); }
                else { BlendUp(); ResendBlendLedsSoon(); } // t110: al soltar, volver a encender el del modo activo
                return;
            }
        }

        // t113: MUTE / SOLO / GRID = resets con fundido (SHIFT = deck 2); DUPLICATE mantenido + pad de barras = guardar.
        if (!_midiLearn.IsLearning && m.Kind == MidiMessageKind.ControlChange && m.Channel == 1 && HandleBarToolsCc(m))
            return;

        // Scene 1–8, si las Matrix Pages están desactivadas, mandan CC 0–7.
        if (!_midiLearn.IsLearning &&
            m.Kind == MidiMessageKind.ControlChange &&
            m.Channel == 1 &&
            m.Number >= 0 && m.Number <= 7 &&
            m.Value > 0 &&
            _midiLearn.BindingForPhysical(isNote: false, m.Channel, m.Number) is null)
        {
            ApplyMandoSceneSheet(m.Number + 1, "MIDI Scene ");
            return;
        }

        // Pads → hoja activa.
        // Notas 0–63 en todas las páginas de matriz (Scene 1–8).
        // NO interceptar notas que ya tienen binding en midi-map.json (p. ej. Note 45 = pulsar ruleta
        // → LoadSelectedPreset; Note 56 = LoadFavorite1). Esas van al Process() de siempre.
        if (!_midiLearn.IsLearning &&
            m.Kind == MidiMessageKind.NoteOn && m.Value > 0 &&
            m.Channel == 1 &&
            m.Number >= 0 && m.Number <= 127)
        {
            var padNote = TranslateMandoPadNote(m.Number);
            if (padNote is int pn &&
                PadBelongsToSheet(pn) &&
                TryLoadSheetPad(pn))
            {
                return;
            }
        }

        // Deck2Hold: mientras esté pulsado, TargetDeck() = 2 (el SHIFT del mando no manda MIDI)
        try
        {
            var holdBind = _midiLearn.BindingFor("Deck2Hold");
            if (holdBind is not null && holdBind.Matches(m))
            {
                if (holdBind.IsNote)
                    _mandoDeck2Hold = m.Kind == MidiMessageKind.NoteOn && m.Value > 0;
                else
                    _mandoDeck2Hold = m.Value >= 64;
                UpdateDeckTargetHint();
            }
        }
        catch { }

        List<MidiAction> actions;
        try { actions = _midiLearn.Process(m); }
        catch (Exception ex)
        {
            StatusText.Text = "Error procesando MIDI: " + ex.Message;
            return;
        }

        foreach (var a in actions)
        {
            switch (a)
            {
                case MidiLearnedAction learned:
                    TrySaveMidiMap();
                    RefreshMidiBindingsUi();
                    RefreshMandoLeds();
                    var warnPad = "";
                    if (learned.Binding.IsNote && learned.Binding.Number is >= 0 and <= 63
                        && !learned.Target.Id.StartsWith("Sheet", StringComparison.OrdinalIgnoreCase))
                    {
                        warnPad = " ⚠ Nota " + learned.Binding.Number +
                                  " coincide con un pad de la hoja 8×8: ese pad ya no cargará la casilla mientras el binding esté activo.";
                    }
                    StatusText.Text = $"MIDI Learn: {learned.Target.Label} ← {learned.Binding.Describe()}" + warnPad;
                    break;

                case MidiLearnIgnoredAction ignored:
                    MidiLearnText.Text = "Escuchando… " + ignored.Reason;
                    break;

                case MidiRateAction rate:
                    // CC de Smart Strip ya gestionado arriba (con soft takeover): no aplicarlo otra vez ni saltarse el pickup.
                    if (strip is { IsStrip: true }) break;
                    ApplyMidiRate(rate.Target, rate.Normalized);
                    break;

                case MidiBrowseAction browse:
                    _lastNavIsSheet = false; // t90: el mando apunta a la Biblioteca
                    BrowseLibrarySelection(browse.Steps);
                    RecenterMandoEncoder(m); // t119: que la ruleta no se quede en el tope (0/127)
                    break;

                case MidiTriggerAction trig:
                    ExecuteMidiTrigger(trig.Target);
                    break;
            }
        }
    }

    /// <summary>Mueve la barra: su ValueChanged publica en Local\MilkillaBeatDropRates y programa el autoguardado.</summary>
    private void ApplyMidiRate(MidiTarget target, double normalized)
    {
        var bar = _bars.FirstOrDefault(b => b.Key == target.BarKey);
        if (bar is null) return;
        normalized = Math.Clamp(normalized, 0.0, 1.0);
        var v = bar.Min + normalized * (bar.Max - bar.Min);
        v = Math.Round(v, 4);
        if (Math.Abs(bar.Slider.Value - v) < 1e-6) return;
        bar.Slider.Value = v;
    }

    private void ExecuteMidiTrigger(MidiTarget target)
    {
        var id = target.Id;
        if (id.StartsWith("LoadFavorite", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(id.AsSpan("LoadFavorite".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
        {
            LoadFavoriteSlot(n);
            return;
        }

        if (ClockAction(id, "Mando")) return; // t100: reloj y marcas

        switch (id)
        {
            case "NextPreset":
                StatusText.Text = "MIDI → " + BeatDropHotkeys.NextPresetSoft().Message;
                break;
            case "PrevPreset":
                StatusText.Text = "MIDI → " + BeatDropHotkeys.PrevPreset().Message;
                break;

            // Biblioteca: mismo código que los botones de la pestaña Biblioteca (actúan sobre el seleccionado).
            case "ToggleFavorite":
                ToggleFavoriteSelected("MIDI → ");
                break;
            case "AddFavorite":
                AddFavoriteSelected("MIDI → ");
                break;
            case "RemoveFavorite":
                RemoveFavoriteSelected("MIDI → ");
                break;
            case "DeletePreset":
                StatusText.Text = "MIDI: «Eliminar preset» desactivado en directo (usa el botón del panel).";
                break;
            case "NextLibraryPreset":
                BrowseLibrarySelection(+1);
                break;
            case "PrevLibraryPreset":
                BrowseLibrarySelection(-1);
                break;
            case "RefreshLibrary":
                ReloadLibrary_Click(this, new RoutedEventArgs());
                break;
            case "LoadSelectedPreset":
                LoadSelectedPresetFromMidi();
                break;
            case "Deck2Hold":
                // Ya gestionado como hold en HandleMidiMessage; no disparar carga.
                break;

            // t90: cursor de la hoja con el D-pad, Note Repeat = cargar, mando por deck
            case "SheetCursorUp":
                MoveSheetCursor(0, -1);
                break;
            case "SheetCursorDown":
                MoveSheetCursor(0, +1);
                break;
            case "SheetCursorLeft":
                MoveSheetCursor(-1, 0);
                break;
            case "SheetCursorRight":
                MoveSheetCursor(+1, 0);
                break;
            case "SheetLoadCursor":
                LoadSheetCursor(null, "MIDI Note Repeat → ");
                break;
            case "LoadSelectedDeck1":
                LoadCurrentSelection(null, "MIDI mando (IN 1) → "); // SHIFT sigue mandando a deck 2
                break;
            case "LoadSelectedDeck2":
                LoadCurrentSelection(2, "MIDI mando (auriculares) → ");
                break;

            case "FxReset":
                ResetFxActiveDeck("MIDI → ");
                break;

            case "SheetNext":
                SelectSheetRelative(+1, "MIDI -> ");
                break;
            case "SheetPrev":
                SelectSheetRelative(-1, "MIDI -> ");
                break;
            default:
                if (id.StartsWith("Sheet", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(id.AsSpan("Sheet".Length), out var sheetN))
                {
                    SelectSheetByNumber(sheetN, "MIDI -> ");
                }
                break;
        }
    }


    // ---------- t100: Scene 1–8 del mando = hoja 1–8 ----------
    // t125: en la plantilla «Milkilla VJ» las 8 páginas de matriz usan las mismas notas 0–63. Antes el panel suponía +12 notas
    // por Scene: desde la hoja 2 las luces salían corridas hacia arriba y parte de los pads cargaban otra casilla.

    private void OnMandoScenePressed(int scene)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() => ApplyMandoSceneSheet(scene, "Scene ")));
        }
        catch { }
    }

    private void ApplyMandoSceneSheet(int scene, string prefix)
    {
        if (scene < 1 || scene > 8) return;
        SelectSheetByNumber(scene, prefix + scene + " → ");
        ResendMatrixLedsSoon(); // t125
        try { MilkillaLog.Write("scene mando " + scene + " → hoja"); } catch { }
    }

    private DispatcherTimer? _matrixLedTimer;
    private int _matrixLedTries;

    /// <summary>t125: al pulsar un Scene el mando pinta lo que recordaba de esa página; se le vuelve a mandar la hoja entera dos veces.</summary>
    private void ResendMatrixLedsSoon()
    {
        if (_matrixLedTimer is null)
        {
            _matrixLedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _matrixLedTimer.Tick += (_, _) =>
            {
                if (++_matrixLedTries >= 2) _matrixLedTimer!.Stop();
                try { RefreshMandoLeds(force: true); } catch { }
            };
        }
        _matrixLedTries = 0;
        _matrixLedTimer.Stop();
        _matrixLedTimer.Start();
    }

    /// <summary>Nota de un pad de la hoja (0–63), o null si no es un pad.</summary>
    private static int? TranslateMandoPadNote(int note) => note is >= 0 and <= 63 ? note : null;

    /// <summary>t125: A1 (nota 56) estaba cogido por «Favorito 1» y no cargaba su casilla. Si la casilla tiene .milk, manda la hoja.</summary>
    private bool PadBelongsToSheet(int note)
    {
        var b = _midiLearn.BindingForPhysical(isNote: true, StripModesService.MandoChannel, note);
        if (b is null) return true;
        if (!b.Target.StartsWith("LoadFavorite", StringComparison.OrdinalIgnoreCase)) return false;
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return false;
        var idx = PlaylistSheet.IndexOf(note % 8, 7 - note / 8);
        return PlaylistSheet.IsMilkIndex(idx) && idx < sh.Slots.Count && !string.IsNullOrWhiteSpace(sh.Slots[idx]);
    }

    // ---------- t90: cursor sobre la matriz de la hoja ----------
    /// <summary>Casilla del cursor (índice de PlaylistSheet, column-major). -1 = aún no se ha movido.</summary>
    private int _sheetCursor = -1;
    /// <summary>true si lo último que se movió fue el cursor de la hoja (D-pad); false si fue la lista (mando).</summary>
    private bool _lastNavIsSheet;

    internal int SheetCursorIndex => _sheetCursor;

    private void MoveSheetCursor(int dx, int dy)
    {
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null)
        {
            StatusText.Text = "MIDI → cursor: no hay hoja activa.";
            return;
        }
        int col, row;
        if (_sheetCursor < 0)
        {
            // Primer movimiento: empezar en la casilla activa del deck 1 o arriba a la izquierda.
            col = 0; row = 0;
            for (var i = 0; i < sh.Slots.Count && i < 64; i++)
            {
                if (!PlaylistSheet.IsMilkIndex(i)) continue; // t114: columnas de presets de barras
                if (!string.IsNullOrWhiteSpace(sh.Slots[i]) && IsActiveKey(sh.Slots[i]))
                {
                    (col, row) = PlaylistSheet.FromIndex(i);
                    break;
                }
            }
        }
        else
        {
            (col, row) = PlaylistSheet.FromIndex(_sheetCursor);
            col = Math.Clamp(col + dx, 0, PlaylistSheet.MilkCols - 1); // t114: el cursor no entra en los presets de barras
            row = Math.Clamp(row + dy, 0, 7);
        }
        _sheetCursor = PlaylistSheet.IndexOf(col, row);
        _lastNavIsSheet = true;
        RebuildSheetMatrix(); // repinta el cursor en el panel y en los pads del mando

        var key = _sheetCursor < sh.Slots.Count ? sh.Slots[_sheetCursor] : null;
        var name = string.IsNullOrWhiteSpace(key) ? "(vacía)" : (_library.FindByRelative(key!)?.Name ?? key);
        StatusText.Text = $"MIDI → cursor hoja «{sh.Name}» col {(char)('A' + col)} fila {row + 1}: {name}  ·  " +
                          "Note Repeat = cargar (SHIFT o auriculares = deck 2)";
    }

    private PresetItem? SheetCursorPreset(out string why)
    {
        why = "";
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) { why = "no hay hoja activa"; return null; }
        if (_sheetCursor < 0 || _sheetCursor >= sh.Slots.Count) { why = "mueve antes el cursor con las flechas"; return null; }
        var key = sh.Slots[_sheetCursor];
        if (string.IsNullOrWhiteSpace(key)) { why = "la casilla del cursor está vacía"; return null; }
        var item = _library.FindByRelative(key);
        if (item is null) why = "no encuentro " + key;
        return item;
    }

    private void LoadSheetCursor(int? forceDeck, string prefix)
    {
        var item = SheetCursorPreset(out var why);
        if (item is null)
        {
            StatusText.Text = prefix + "nada que cargar: " + why + ".";
            return;
        }
        LoadPresetItemIntoBeatDrop(item, prefix, forceDeck);
    }

    /// <summary>t90: pulsar el mando carga lo último que hayas movido: la casilla del cursor (D-pad) o la selección de la lista (mando).</summary>
    private void LoadCurrentSelection(int? forceDeck, string prefix)
    {
        if (_lastNavIsSheet)
        {
            LoadSheetCursor(forceDeck, prefix + "hoja: ");
            return;
        }
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = prefix + "no hay ningún preset seleccionado en la lista de la Biblioteca.";
            return;
        }
        LoadPresetItemIntoBeatDrop(p, prefix, forceDeck);
    }

    /// <summary>Mando giratorio / flechas: mueve la selección en la lista de la Biblioteca (con ScrollIntoView), sin cargar.</summary>
    private void BrowseLibrarySelection(int steps)
    {
        if (steps == 0) return;
        if (_visible.Count == 0)
        {
            StatusText.Text = "MIDI → selección: la lista de la Biblioteca está vacía (revisa filtro/búsqueda).";
            return;
        }
        MoveSelection(steps);
        var p = SelectedPreset();
        var idx = PresetList.SelectedIndex;
        StatusText.Text = p is null
            ? "MIDI → selección: (nada seleccionado)"
            : $"MIDI → selección {idx + 1}/{_visible.Count} (sin cargar): {p.Name}  ·  pulsa el mando para cargarlo";
    }

    /// <summary>Pulsar el mando: carga el preset seleccionado en el visualizador (mismo código que el botón Cargar / doble clic).</summary>
    private void LoadSelectedPresetFromMidi()
    {
        if (SelectedPreset() is null)
        {
            StatusText.Text = "MIDI → Cargar preset seleccionado: no hay ningún preset seleccionado en la lista de la Biblioteca.";
            return;
        }
        LoadSelectedIntoBeatDrop();
        StatusText.Text = "MIDI → " + StatusText.Text;
    }

    // ---------- Biblioteca desde MIDI (seleccionado en la lista) ----------

    /// <summary>★ Alternar favorito del seleccionado: si ya es ★ → quita la marca; si no → ★ (mismo ApplyMark que los botones ★ Favorito / Quitar marca).</summary>
    private void ToggleFavoriteSelected(string prefix)
    {
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = prefix + "Alternar favorito: selecciona un preset en la lista de la Biblioteca.";
            return;
        }
        ApplyMark(p.IsFavorite ? null : "favorite");
        StatusText.Text = prefix + StatusText.Text;
    }

    /// <summary>★ Añadir a favoritos el seleccionado (= botón ★ Favorito).</summary>
    private void AddFavoriteSelected(string prefix)
    {
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = prefix + "Añadir a favoritos: selecciona un preset en la lista de la Biblioteca.";
            return;
        }
        if (p.IsFavorite)
        {
            StatusText.Text = prefix + "Ya era favorito: " + p.Name;
            return;
        }
        ApplyMark("favorite");
        StatusText.Text = prefix + StatusText.Text;
    }

    /// <summary>Quitar de favoritos el seleccionado (= botón Quitar marca, solo si estaba ★; no toca la marca ✕ Descartar).</summary>
    private void RemoveFavoriteSelected(string prefix)
    {
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = prefix + "Quitar de favoritos: selecciona un preset en la lista de la Biblioteca.";
            return;
        }
        if (!p.IsFavorite)
        {
            StatusText.Text = prefix + "No era favorito: " + p.Name + (p.IsDiscard ? " (está descartado ✕)" : "");
            return;
        }
        ApplyMark(null);
        StatusText.Text = prefix + StatusText.Text;
    }

    /// <summary>Favorito N = N-ésimo preset marcado ★ (orden de la biblioteca: categoría, nombre).</summary>
    private void LoadFavoriteSlot(int n)
    {
        var favs = _library.Query(PresetFilter.Favorites, null).ToList();
        if (n < 1 || n > favs.Count)
        {
            StatusText.Text = $"MIDI → Favorito {n}: solo hay {favs.Count} favoritos (★) en la biblioteca.";
            return;
        }

        var p = favs[n - 1];
        var visible = _visible.FirstOrDefault(x => x.RelativeKey.Equals(p.RelativeKey, StringComparison.OrdinalIgnoreCase));
        if (visible is not null)
        {
            PresetList.SelectedItem = visible;
            PresetList.ScrollIntoView(visible);
        }
        LoadPresetItemIntoBeatDrop(p, "MIDI → Favorito " + n + ": ");
    }

    // ---------- t87: cola de carga por deck ----------
    // Antes cada clic / pad mandaba un WM_DROPFILES aunque el deck siguiera compilando el anterior:
    // los drops se apilaban y el deck (y con él el panel) se atascaba. Ahora cada deck tiene un único
    // «pendiente» (gana el último pedido), un hueco mínimo entre cargas y solo se envía cuando el
    // deck vuelve a responder.
    private const int LoadMinGapMs = 250;
    private const int LoadWaitDeckMs = 15000;
    /// <summary>t128: lo más que espera una carga hecha a mano (un compás lento).</summary>
    private const int LoadManualMaxWaitMs = 2600;
    private static bool IsAutoLoad(string prefix) => prefix.StartsWith("Cambio", StringComparison.Ordinal);
    private int LoadWaitMs(string prefix, out string label)
    {
        label = "";
        // t121: un cambio automático en el drop ya llega en el golpe: no se cuantiza.
        if (IsAutoLoad(prefix) && (prefix.Contains("(drop", StringComparison.Ordinal) || prefix.Contains("(eso no", StringComparison.Ordinal))) return 0;
        if (prefix.StartsWith("Emergencia", StringComparison.Ordinal) || prefix.StartsWith("Pareja", StringComparison.Ordinal)) return 0; // t127
        return QuantizeWaitMs(IsAutoLoad(prefix), out label);
    }
    private readonly PresetItem?[] _pendingLoad = new PresetItem?[3];
    private readonly string[] _pendingLoadPrefix = { "", "", "" };
    private readonly bool[] _loadPumpRunning = new bool[3];
    private readonly long[] _lastLoadTicks = new long[3];

    private void LoadPresetItemIntoBeatDrop(PresetItem p, string prefix, int? forceDeck = null)
    {
        if (_decksStarting)
        {
            StatusText.Text = prefix + "Ignorado: arranque de decks en curso.";
            return;
        }
        // No recargar settings.json en cada preset (C1): usar _settings en memoria.
        // t90: forceDeck = 2 para el botón de auriculares; si no, SHIFT/hold/toggle deciden (TargetDeck).
        var deck = forceDeck ?? TargetDeck();
        if (deck is not (1 or 2)) deck = 1;
        UpdateDeckTargetHint();
        if (IsAutoLoad(prefix) && _pendingLoad[deck] is not null && !IsAutoLoad(_pendingLoadPrefix[deck])) return; // t128: lo tuyo manda
        // t128: quitar a mano un rescate recién puesto = no ha funcionado (la otra mitad del propio rescate no cuenta)
        if (!IsAutoLoad(prefix) && !prefix.StartsWith("Emergencia", StringComparison.Ordinal) && !prefix.Contains("relanzada", StringComparison.Ordinal))
        {
            try { JudgeRescue(); } catch { }
        }
        _pendingLoad[deck] = p;
        _pendingLoadPrefix[deck] = prefix;
        if (_loadPumpRunning[deck])
        {
            StatusText.Text = prefix + $"Deck {deck}: en cola «{p.Name}» (espera a que termine la carga anterior).";
            return;
        }
        RunLoadPump(deck);
    }

    private bool TakePendingLoad(int deck, out PresetItem p, out string prefix)
    {
        var next = _pendingLoad[deck];
        prefix = _pendingLoadPrefix[deck];
        _pendingLoad[deck] = null;
        p = next!;
        return next is not null;
    }

    private async void RunLoadPump(int deck)
    {
        _loadPumpRunning[deck] = true;
        try
        {
            while (TakePendingLoad(deck, out var p, out var prefix))
            {
                // Hueco mínimo desde la última carga en este deck.
                var since = Environment.TickCount64 - _lastLoadTicks[deck];
                if (since < LoadMinGapMs)
                    await Task.Delay((int)(LoadMinGapMs - since)).ConfigureAwait(true);

                // Esperar (sin bloquear la UI) a que el deck termine lo que esté haciendo.
                var hwnd = _decks.HwndFor(deck);
                if (hwnd != IntPtr.Zero && !await WaitDeckResponsiveAsync(hwnd))
                {
                    MilkillaLog.Write($"deck {deck} lleva {LoadWaitDeckMs / 1000} s sin responder: descarto la carga de {p.Name}");
                    _pendingLoad[deck] = null;
                    StatusText.Text = prefix + $"Deck {deck} no responde desde hace {LoadWaitDeckMs / 1000} s: " +
                                      "no le mando más presets. Si no vuelve, ciérralo y pulsa «Arrancar 2 decks».";
                    return;
                }

                // Mientras esperábamos pudo llegar otro pedido: gana el último.
                if (_pendingLoad[deck] is not null && TakePendingLoad(deck, out var newer, out var newerPrefix))
                {
                    p = newer;
                    prefix = newerPrefix;
                }

                // t100: cargas cuantizadas: esperar al próximo beat / compás / frase (si el reloj es fiable)
                // t128: la espera se puede interrumpir: si pides otra cosa, no aguarda a que acabe la anterior.
                var qWait = LoadWaitMs(prefix, out var qLabel);
                if (qWait > 0)
                {
                    StatusText.Text = prefix + $"Deck {deck}: «{p.Name}» entra en el próximo {qLabel} ({qWait / 1000.0:0.0} s)…";
                    var until = Environment.TickCount64 + qWait;
                    while (until - Environment.TickCount64 is var left and > 0)
                    {
                        await Task.Delay((int)Math.Min(left, 30)).ConfigureAwait(true);
                        if (_pendingLoad[deck] is null) continue;
                        if (IsAutoLoad(_pendingLoadPrefix[deck]) && !IsAutoLoad(prefix)) { _pendingLoad[deck] = null; continue; }
                        if (!TakePendingLoad(deck, out var newer2, out var newerPrefix2)) continue;
                        p = newer2;
                        prefix = newerPrefix2;
                        until = Environment.TickCount64 + LoadWaitMs(prefix, out _);
                    }
                }

                _lastLoadTicks[deck] = Environment.TickCount64;
                await LoadOnePresetIntoDeckAsync(p, prefix, deck).ConfigureAwait(true);
            }
        }
        finally
        {
            _loadPumpRunning[deck] = false;
        }
    }

    private static async Task<bool> WaitDeckResponsiveAsync(IntPtr hwnd)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < LoadWaitDeckMs)
        {
            // En un hilo aparte: ni siquiera los 100 ms del timeout tocan la UI.
            if (await Task.Run(() => WindowSafe.IsResponsive(hwnd, 100)).ConfigureAwait(true))
                return true;
            await Task.Delay(100).ConfigureAwait(true);
        }
        return false;
    }

    private async Task LoadOnePresetIntoDeckAsync(PresetItem p, string prefix, int deck)
    {
        try
        {
            var result = await BeatDropLoader.LoadMilkToDeckAsync(p.FullPath, _settings, _decks, deck);
            StatusText.Text = prefix + result.Message;
            MilkillaLog.Write($"deck {deck} ← {p.Name}" + (result.Ok ? "" : " · FALLO: " + result.Message));
            RecordLoad(deck, p, prefix, result.Ok); // t100
            if (result.Ok)
            {
                try { NoteDeckLoad(deck, p.RelativeKey, prefix); } catch { } // t115: origen para el cambio automático
                if (deck == 2)
                {
                    _decks.PresetKey2 = p.RelativeKey;
                    _decks.PresetName2 = p.Name;
                    _settings.LastLoadedPreset2 = p.RelativeKey;
                    _settings.LastLoadedPresetName2 = p.Name;
                }
                else
                {
                    _library.SetLastLoaded(p);
                    _decks.PresetKey1 = p.RelativeKey;
                    _decks.PresetName1 = p.Name;
                    _settings.LastLoadedPreset = p.RelativeKey;
                    _settings.LastLoadedPresetName = p.Name;
                }
                // t93: no trasladar Color/Invertir del preset anterior a este deck
                ResetColorOnLoad(deck); // t125: como siempre, pero respeta las transiciones de color que tengas puestas
                ScheduleStripModesSave();
                PushFxAll();
                AppSettingsStore.Save(_settings);
                UpdateInUseFromSettings();
                UpdateBottomPresetName();
                RefreshActivePresetHighlight();
                try { RefreshStripModeUi(); } catch { }
                try { _crossfadeOut?.SetCrossfadeCc(_stripModes.CrossfadeCc); _crossfadeOut?.RefreshTitles(); } catch { }
                ScheduleSheetThumb(deck, p.RelativeKey); // t96b: miniatura de la hoja
                try { EmergencyDeckReady(deck, p.RelativeKey); } catch (Exception ex) { MilkillaLog.Write("emergencia: " + ex.Message); } // t127
                try { PairDeckReady(deck, p.RelativeKey); } catch (Exception ex) { MilkillaLog.Write("pareja: " + ex.Message); } // t127
                try { MomentoDeckReady(deck, p.RelativeKey); } catch (Exception ex) { MilkillaLog.Write("momento: " + ex.Message); } // t126
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = prefix + "Error al cargar: " + ex.Message;
            MilkillaLog.Write($"ERROR cargando {p.Name} en deck {deck}: " + ex);
        }
    }

    // ---------- LEDs del mando (salida MIDI) ----------

    private static readonly Brush LedMutedBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xBC));

    private static Brush BrushFromRgb(string rgb)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(rgb)); }
        catch { return Brushes.Gray; }
    }

    /// <summary>Crea los 8 selectores de color (uno por favorito) con muestra de color.</summary>
    private void BuildLedFavoriteControls()
    {
        _ledUiLoading = true;
        try
        {
            MandoLedFavoritesPanel.Children.Clear();
            _ledFavCombos.Clear();
            for (var n = 1; n <= 8; n++)
            {
                var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 6) };
                group.Children.Add(new TextBlock
                {
                    Text = "★ " + n,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xD7, 0x6E)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0),
                    FontSize = 13
                });

                var combo = new ComboBox
                {
                    Style = (Style)FindResource("DarkCombo"),
                    Width = 150,
                    Tag = n
                };
                foreach (var c in _ledPalette.Colors)
                {
                    var item = new ComboBoxItem { Tag = c.Id, ToolTip = $"{c.Name} — valor MIDI {c.Value}" };
                    var sp = new StackPanel { Orientation = Orientation.Horizontal };
                    sp.Children.Add(new Border
                    {
                        Width = 14,
                        Height = 14,
                        CornerRadius = new CornerRadius(3),
                        Background = BrushFromRgb(c.Rgb),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x66)),
                        BorderThickness = new Thickness(1),
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    sp.Children.Add(new TextBlock { Text = c.Name, VerticalAlignment = VerticalAlignment.Center });
                    item.Content = sp;
                    combo.Items.Add(item);
                }
                combo.SelectionChanged += MandoLedFavoriteColor_Changed;
                group.Children.Add(combo);
                MandoLedFavoritesPanel.Children.Add(group);
                _ledFavCombos[n] = combo;
            }
        }
        finally
        {
            _ledUiLoading = false;
        }
    }

    private void SyncLedUiFromSettings()
    {
        _ledUiLoading = true;
        try
        {
            MandoLedEnableCheck.IsChecked = _midiLearn.Leds.Enabled;
            for (var n = 1; n <= 8; n++)
            {
                if (!_ledFavCombos.TryGetValue(n, out var combo)) continue;
                var id = _midiLearn.FavoriteColorId(n);
                ComboBoxItem? match = null;
                foreach (var o in combo.Items)
                    if (o is ComboBoxItem it && it.Tag is string cid && cid.Equals(id, StringComparison.OrdinalIgnoreCase))
                        match = it;
                combo.SelectedItem = match ?? (combo.Items.Count > 0 ? combo.Items[0] : null);
            }
        }
        finally
        {
            _ledUiLoading = false;
        }
    }

    private void MandoLedEnable_Changed(object sender, RoutedEventArgs e)
    {
        if (_ledUiLoading) return;
        _midiLearn.Leds.Enabled = MandoLedEnableCheck.IsChecked == true;
        TrySaveMidiMap();
        if (_midiLearn.Leds.Enabled)
            RefreshMandoLeds(force: true);
        else
            TurnOffLitLeds();
        UpdateLedStatus(_midiLearn.Leds.Enabled ? null : "envío de colores desactivado.");
    }

    private void MandoLedFavoriteColor_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ledUiLoading) return;
        if (sender is not ComboBox combo || combo.Tag is not int n) return;
        if (combo.SelectedItem is not ComboBoxItem it || it.Tag is not string id) return;
        _midiLearn.SetFavoriteColorId(n, id);
        TrySaveMidiMap();
        RefreshMandoLeds(force: true);
    }

    private void MandoLedRefresh_Click(object sender, RoutedEventArgs e)
    {
        _ledPalette.LoadOrCreate();
        BuildLedFavoriteControls();
        SyncLedUiFromSettings();
        OpenMidiOutputFor(_midi.OpenDeviceName ?? _midiLearn.DeviceName);
        RefreshMandoLeds(force: true);
        var outOk = _midiOut.IsOpen
            ? $"salida '{_midiOut.OpenDeviceName}' OK, enviados={_midiOut.SentCount}"
            : "SIN salida MIDI";
        StatusText.Text = "LEDs mando: " + outOk + " · " + MandoLedStatusText.Text +
            " · Si no se ven en el mando: el programa del mando → LED On = For MIDI In, Color Mode = Indexed.";
    }

    private void MandoLedAllOff_Click(object sender, RoutedEventArgs e)
    {
        if (!_midiOut.IsOpen)
        {
            UpdateLedStatus("no hay salida MIDI abierta.");
            return;
        }
        var n = TurnOffLitLeds();
        // Barrido: velocity 0 en las notas 0–127 del canal 1 (matriz de pads de la página 1 = notas 0–63).
        for (var note = 0; note <= 127; note++)
            if (_midiOut.SendNoteOn(1, note, 0)) n++;
        UpdateLedStatus($"apagados ({n} mensajes).");
    }

    /// <summary>
    /// Pinta LEDs: (1) pads 0–63 de la hoja activa (vacío=apagado, con preset=color de grupo o blanco tenue,
    /// activo=mismo color brillante); (2) favoritos 1–8 del mapa si su nota no es un pad de hoja ocupado;
    /// (3) rates mapeadas a nota. Requiere el programa del mando: LED On = For MIDI In, Color Mode = Indexed.
    /// </summary>
    private void RefreshMandoLeds(bool force = false)
    {
        if (!_midiOut.IsOpen)
        {
            UpdateLedStatus("sin salida MIDI (¿mando conectado? abre el dispositivo en la pestaña MIDI).");
            return;
        }
        if (!_midiLearn.Leds.Enabled)
        {
            TurnOffLitLeds();
            UpdateLedStatus("envío de colores desactivado.");
            return;
        }

        var desired = new Dictionary<(bool IsNote, int Channel, int Number), int>();
        var painted = new List<string>();
        var unmapped = new List<string>();
        var sheetLit = 0;
        var sheetOff = 0;

        // --- Matriz de la hoja (pads Page 1, notas 0–63, canal 1) ---
        // Vacías = 0 (apagadas). Con preset = color de grupo (tenue) o blanco tenue.
        // Activo = misma familia en brillante. El color de grupo de la hoja se traduce a la paleta Indexed del mando.
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is not null)
        {
            for (var row = 0; row < 8; row++)
            for (var col = 0; col < 8; col++)
            {
                var idx = PlaylistSheet.IndexOf(col, row);
                var mandoRowFromBottom = 7 - row;
                var note = mandoRowFromBottom * 8 + col; // misma fórmula inversa que TryLoadSheetPad (t125: sin desplazar por Scene)
                if (PlaylistSheet.IsBarCol(col))
                {
                    // t114: presets de barras (columnas E–H) en otro color
                    var bi = PlaylistSheet.BarIndexOf(col, row);
                    desired[(true, 1, note)] = bi < PlaylistSheet.BarPresetUsed ? BarPresetLedValue(sh, bi) : UpperPadLed(bi); // t126: luces y momentos
                    continue;
                }
                var key = idx < sh.Slots.Count ? sh.Slots[idx] : null;
                var occupied = !string.IsNullOrWhiteSpace(key);
                int value;
                if (!occupied)
                {
                    value = 0;
                    sheetOff++;
                }
                else
                {
                    var groupId = (idx < sh.Colors.Count) ? sh.Colors[idx] : null;
                    var mandoId = GroupColorToMandoLedId(groupId) ?? "white";
                    if (IsActiveKey(key) || IsActiveKey2(key)) mandoId = DeckColorId(IsActiveKey(key), IsActiveKey2(key)); // t127
                    var active = IsActiveKey(key) || IsActiveKey2(key);
                    // brillante = índice*4+2; tenue = índice*4  → ids "red" / "red-dim"
                    var ledId = active ? mandoId : mandoId + "-dim";
                    value = _ledPalette.ValueOf(ledId, active ? "white" : "white-dim");
                    sheetLit++;
                }
                desired[(true, 1, note)] = value;
            }
            painted.Add($"hoja «{sh.Name}»: {sheetLit} encendidos, {sheetOff} apagados");

            // t90: el cursor del D-pad en blanco brillante
            if (_sheetCursor >= 0 && _sheetCursor < 64)
            {
                var (cc0, cr0) = PlaylistSheet.FromIndex(_sheetCursor);
                var cursorNote = (7 - cr0) * 8 + cc0;
                desired[(true, 1, cursorNote)] = _ledPalette.ValueOf("white", "white");
                painted.Add($"cursor {(char)('A' + cc0)}{cr0 + 1}");
            }
        }

        // --- t114: Scene 1–8 = hojas 1–8 (activa a tope, con contenido tenue, vacía apagada) ---
        for (var i = 0; i < 8 && i < _playlists.Sheets.Count; i++)
        {
            var shi = _playlists.Sheets[i];
            var activeSheet = shi.Id.Equals(_playlists.ActiveSheetId ?? "", StringComparison.OrdinalIgnoreCase);
            desired[(false, 1, i)] = activeSheet ? 127 : shi.IsEmpty ? 0 : 24;
        }

        // --- Favoritos 1–8 (solo si su pad no está ya pintado por una casilla ocupada de la hoja) ---
        for (var n = 1; n <= 8; n++)
        {
            var b = _midiLearn.BindingFor("LoadFavorite" + n);
            if (b is null) { unmapped.Add(n.ToString()); continue; }
            var favKey = (b.IsNote, b.Channel, b.Number);
            // Si es un pad de hoja (nota 0–63 ch1) y la casilla tiene preset, manda la hoja
            if (b.IsNote && b.Channel == 1 && b.Number is >= 0 and <= 63 &&
                desired.TryGetValue(favKey, out var sheetVal) && sheetVal > 0)
            {
                painted.Add($"★{n}→pad hoja (no pisa)");
                continue;
            }
            var value = _ledPalette.ValueOf(_midiLearn.FavoriteColorId(n), MandoLedPalette.DefaultFavoriteColorIds[n - 1]);
            desired[favKey] = value;
            painted.Add($"★{n}→{(b.IsNote ? "Note" : "CC")} {b.Number}={value}");
        }

        foreach (var t in MidiLearnService.Targets.Where(t => t.Kind == MidiTargetKind.Rate))
        {
            var b = _midiLearn.BindingFor(t.Id);
            if (b is null || !b.IsNote) continue; // strips (CC): la cadena de LEDs muestra posición, no color RGB
            var rk = (true, b.Channel, b.Number);
            if (desired.TryGetValue(rk, out var sheetVal) && sheetVal > 0) continue;
            desired[rk] = _ledPalette.ValueOf(_midiLearn.Leds.RateNoteColor, MandoLedPalette.DefaultRateNoteColorId);
        }

        // Apagar lo que ya no está en el mapa
        foreach (var key in _litLeds.Keys.ToList())
        {
            if (desired.ContainsKey(key)) continue;
            _midiOut.SendFeedback(key.IsNote, key.Channel, key.Number, 0);
            _litLeds.Remove(key);
        }

        var sent = 0;
        foreach (var (key, value) in desired)
        {
            if (!force && _litLeds.TryGetValue(key, out var prev) && prev == value) continue;
            if (_midiOut.SendFeedback(key.IsNote, key.Channel, key.Number, value)) sent++;
            _litLeds[key] = value;
        }

        var msg = painted.Count == 0
            ? "nada que pintar todavía."
            : string.Join("  ·  ", painted) + $"  ({sent} enviados, out={_midiOut.OpenDeviceName})";
        if (unmapped.Count > 0)
            msg += "  · ★sin pad: " + string.Join(", ", unmapped);
        UpdateLedStatus(msg);

        // t88: posición de los 8 strips de la página activa.
        if (force) ResetStripLeds();
        SendStripLeds(force);
    }

    /// <summary>Id de color de grupo de la hoja → id de la paleta Indexed del mando (mando-led-palette.json).</summary>
    private static string? GroupColorToMandoLedId(string? groupId) => groupId switch
    {
        "rojo" => "red",
        "naranja" => "orange",
        "amarillo" => "yellow",
        "verde" => "green",
        "turquesa" => "turquoise",
        "azul" => "blue",
        "morado" => "purple",
        "rosa" => "magenta",
        _ => null
    };

    private int TurnOffLitLeds()
    {
        var n = 0;
        foreach (var key in _litLeds.Keys.ToList())
            if (_midiOut.SendFeedback(key.IsNote, key.Channel, key.Number, 0)) n++;
        _litLeds.Clear();
        return n;
    }

    private void UpdateLedStatus(string? detail = null)
    {
        var text = _midiOutStatus;
        if (!string.IsNullOrWhiteSpace(detail)) text += "  · LEDs: " + detail;
        if (_ledPalette.LoadWarning is not null) text += "  · " + _ledPalette.LoadWarning;
        MandoLedStatusText.Text = text;
        MandoLedStatusText.Foreground = LedMutedBrush;
    }

    // ---------- Modos de los Smart Strips (páginas Touch Strip A–H del mando) ----------

    /// <summary>Valor guardado (0–127) de un slot: rates = barra actual convertida; resto = valor de panel.</summary>
    private int StripStoredCc(StripSlotDef slot)
    {
        // Si el mapa asigna una rate a este CC, el valor guardado es el de esa barra (manda el mapa).
        var bound = RateBindingForSlot(slot);
        var boundTarget = bound is null ? null : MidiLearnService.FindTarget(bound.Target);
        if (slot.Kind == StripSlotKind.Rate || boundTarget?.BarKey is not null)
        {
            var t = boundTarget?.BarKey is not null ? boundTarget
                : slot.RateTargetId is null ? null : MidiLearnService.FindTarget(slot.RateTargetId);
            var bar = t?.BarKey is null ? null : _bars.FirstOrDefault(b => b.Key == t.BarKey);
            if (bar is null || bar.Max <= bar.Min) return 0;
            EnsureDeck2RatesLoaded();
            var cur = StripModesService.DeckOfPage(slot.Page) == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value;
            var norm = (cur - bar.Min) / (bar.Max - bar.Min);
            return (int)Math.Round(Math.Clamp(norm, 0.0, 1.0) * 127.0);
        }
        return _stripModes.GetPanelValue(slot.Page, slot.Strip);
    }

    /// <summary>Banco 2: sus strips usan los mismos CC que el banco 1, pero no son rates aunque el mapa asigne ese CC a una rate.</summary>
    private MidiBinding? RateBindingForSlot(StripSlotDef slot) =>
        slot.Page >= 8 || slot.Kind == StripSlotKind.Mix ? null : RateBindingForCc(slot.Cc); // t125: B/F C–G ya no son rates

    /// <summary>Binding de rate del mapa que usa este CC (canal 1). Así se respeta el mapa aunque el usuario lo cambie.</summary>
    private MidiBinding? RateBindingForCc(int cc) =>
        _midiLearn.Bindings.FirstOrDefault(b => !b.IsNote && b.Channel == StripModesService.MandoChannel && b.Number == cc &&
                                                MidiLearnService.FindTarget(b.Target)?.Kind == MidiTargetKind.Rate);

    private StripModesResult HandleStripModes(MidiMessage m)
    {
        var r = _stripModes.Handle(m, StripStoredCc);
        if (!r.Recognized) return r;

        if (r.IsBankButton || r.IsGroupButton) { ResendBlendLedsSoon(); ResendStripLedsSoon(); } // t110 / t115
        if (r.IsBankButton)
        {
            if (r.ModeChanged)
            {
                ScheduleStripModesSave();
                StatusText.Text = $"Banco {_stripModes.Bank + 1} → página {StripModesService.PageLetter(r.Page)} · {StripModesService.ModeName(r.Page)} (deck {StripModesService.DeckOfPage(r.Page)}). Strips con su valor guardado.";
            }
            if (r.Pressed) OnStripPageButtonPressed(r, m.Number == StripModesService.BankRightCc ? "flecha ›" : "flecha ‹"); // t113
            RefreshStripModeUi();
            return r;
        }

        if (r.IsGroupButton)
        {
            if (r.ModeChanged)
            {
                ScheduleStripModesSave();
                StatusText.Text = $"Botón Group {StripModesService.PageLetter(r.Page)} → modo strips {StripModesService.PageLetter(r.Page)} · {StripModesService.ModeName(r.Page)} (deck {StripModesService.DeckOfPage(r.Page)}; strips con su valor guardado de esta página)";
            }
            if (r.Pressed) OnStripPageButtonPressed(r, "Group " + StripModesService.PageLetters[(m.Number - StripModesService.GroupCcBase) & 7]); // t113
            RefreshStripModeUi();
            return r;
        }

        // Smart Strip
        var slot = r.Slot!;
        var binding = RateBindingForSlot(slot);
        // t73: las páginas E–H usan otros CC (88–111) que no están en el mapa; si el slot es de rates,
        // usar el destino de rates del propio slot (RateAnim, RateZoom…).
        var slotRateTarget = binding is null && slot.Kind == StripSlotKind.Rate && slot.RateTargetId is not null
            ? MidiLearnService.FindTarget(slot.RateTargetId)
            : null;
        if (r.Applied && (binding is not null || slotRateTarget is not null))
        {
            var target = binding is not null ? MidiLearnService.FindTarget(binding.Target) : slotRateTarget;
            if (target is not null)
            {
                if (StripModesService.DeckOfPage(r.Page) == 2)
                {
                    // t73: páginas E–H = deck 2
                    var bar2 = _bars.FirstOrDefault(b => b.Key == target.BarKey);
                    if (bar2 is not null)
                        SetDeck2Rate(bar2, bar2.Min + Math.Clamp(r.IncomingCc / 127.0, 0.0, 1.0) * (bar2.Max - bar2.Min));
                }
                else
                    ApplyMidiRate(target, r.IncomingCc / 127.0); // mueve la barra → publica en Local\MilkillaBeatDropRates
            }
        }
        if (r.Applied)
            CancelGlidesForSlot(r.Page, slot); // t113: tocar el strip manda sobre un reset en curso
        if (r.ModeChanged)
            LearnGroupFromStrip(r.Page); // t116: el mando cambió de página con un Group que no manda MIDI
        if (r.Applied && slot.Kind != StripSlotKind.Rate)
            ScheduleStripModesSave();
        if (r.Applied)
        {
            RecordStrip(r.Page, slot.Strip, r.IncomingCc, slot.Label); // t100: sesión (valor CC del mando)
            MirrorStrip(r.Page, slot, r.IncomingCc); // t126
            OnMandoStripPlayed(r.Page, slot, r.IncomingCc); // t129
        }
        if (r.ModeChanged)
            ScheduleStripModesSave();
        if (r.Applied && slot.Kind == StripSlotKind.Crossfade)
            NotifyCrossfadeChanged();
        if (r.Applied && slot.Kind == StripSlotKind.Mix)
            PushMixParams(); // t125
        if (r.Applied && slot.Kind == StripSlotKind.Duo)
            OnDuoStrip(slot, r.IncomingCc); // t126
        if (r.Applied && slot.Kind == StripSlotKind.TransitionTime)
            OnTransitionTimeChangedFromStrip(StripModesService.CcToTransitionSeconds(r.IncomingCc));

        if (r.WaitingPickup)
        {
            StatusText.Text = $"Strip {slot.StripLetter} (CC {m.Number}, modo {StripModesService.PageLetter(r.Page)} · {StripModesService.ModeName(r.Page)}): " +
                              $"soft takeover, «{slot.Label}» sigue en {r.StoredCc}/127; el strip manda {r.IncomingCc}/127. Muévelo hasta pasar por {r.StoredCc}.";
        }
        else if (r.ModeChanged)
        {
            StatusText.Text = $"Modo strips {StripModesService.PageLetter(r.Page)} · {StripModesService.ModeName(r.Page)} (por CC {m.Number}).";
        }

        RefreshStripModeUi();
        return r;
    }

    private void BuildStripModeUi()
    {
        StripModeButtonsPanel.Children.Clear();
        _stripModeButtons.Clear();
        // Banco 2: botón para cambiar de banco (igual que las flechas de página ‹ › del mando).
        _stripBankButton = new Button
        {
            Style = (Style)FindResource("DarkButton"),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Banco de hojas de barras. Banco 1: Color, Directo, Geometría, FX. Banco 2: Sensibilidad, Textura, Movimiento, Ambiente.\nEn el mando: flecha de página ‹ = banco 1, › = banco 2."
        };
        _stripBankButton.Click += (_, _) =>
        {
            if (_stripModes.SetBank(_stripModes.Bank == 0 ? 1 : 0))
            {
                ScheduleStripModesSave();
                StatusText.Text = $"Banco {_stripModes.Bank + 1} → página {StripModesService.PageLetter(_stripModes.ActivePage)} · {StripModesService.ModeName(_stripModes.ActivePage)}.";
            }
            RefreshStripModeUi();
        };
        StripModeButtonsPanel.Children.Add(_stripBankButton);

        for (var p = 0; p < 8; p++)
        {
            var b = new Button
            {
                Style = (Style)FindResource("DarkButton"),
                Tag = p,
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 2, 0),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Content = $"{StripModesService.PageLetters[p]}\nD{StripModesService.DeckOfPage(p)}"
            };
            b.Click += StripModeButton_Click;
            StripModeButtonsPanel.Children.Add(b);
            _stripModeButtons.Add(b);
        }

        // t93: botón visible para resetear Color/Invertir del deck de la página activa
        var resetColorBtn = new Button
        {
            Style = (Style)FindResource("DarkButton"),
            Content = "Reset color",
            Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(6, 0, 0, 0),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Pone Brillo, Contraste, Saturación, Tono, Invertir y Master del deck activo a neutro. También se resetea solo al cargar un preset nuevo en ese deck."
        };
        resetColorBtn.Click += (_, _) => ResetColorActiveDeck("Panel → ");
        StripModeButtonsPanel.Children.Add(resetColorBtn);

        // t95: botón «Reset todo»: todos los modificadores (Color, Geometría, FX y rates) del deck de la página activa
        var resetAllBtn = new Button
        {
            Style = (Style)FindResource("DarkButton"),
            Content = "Reset todo",
            Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(3, 0, 0, 0),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Pone a neutro todos los modificadores del deck de la página de barras activa (A–D = deck 1, E–H = deck 2): Color, Geometría, FX y rates (Anim, Zoom, Rotación, Wrap, Stretch, Zoom Exp = 1.0). No toca el crossfade, el tiempo de transición ni el otro deck."
        };
        resetAllBtn.Click += (_, _) => ResetAllActiveDeck("Panel → ");
        StripModeButtonsPanel.Children.Add(resetAllBtn);
        BuildBlendButtons(); // t107

        // t108: chuleta del mando
        var mapBtn = new Button
        {
            Style = (Style)FindResource("DarkButton"),
            Content = "Mapa mando",
            Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Abre la chuleta del mando: qué hace cada botón ahora (banco, hoja, fusión) y cuál pulsas."
        };
        mapBtn.Click += (_, _) => OpenMandoMap();
        StripModeButtonsPanel.Children.Add(mapBtn);

        StripFadersPanel.Children.Clear();
        _stripFaders.Clear();
        for (var s = 0; s < 8; s++)
        {
            var ui = new StripFaderUi { Index = s };
            ui.Box = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x22)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x3F)),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(1, 2, 1, 2),
                Margin = new Thickness(1, 0, 1, 0)
            };

            var root = new DockPanel { LastChildFill = true };

            ui.Letter = new TextBlock
            {
                FontSize = 13, // t113: más grande para verlo de lejos
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xBC)),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2)
            };
            DockPanel.SetDock(ui.Letter, Dock.Top);
            root.Children.Add(ui.Letter);

            ui.Func = new TextBlock
            {
                FontSize = 12, // t113: antes 9
                LineHeight = 14,
                FontWeight = FontWeights.Bold,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 3),
                MaxHeight = 30,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            DockPanel.SetDock(ui.Func, Dock.Top);
            root.Children.Add(ui.Func);

            ui.Value = new TextBlock
            {
                FontSize = 11, // t113: antes 9
                FontFamily = new FontFamily("Consolas"),
                Foreground = Brushes.White,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            };
            DockPanel.SetDock(ui.Value, Dock.Bottom);
            root.Children.Add(ui.Value);

            var mid = new Grid();
            mid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            ui.TickCol = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 4, 2, 4),
                Width = 0,
                Visibility = Visibility.Collapsed
            };
            // Marcas de escala discretas
            for (var t = 0; t < 5; t++)
            {
                ui.TickCol.Children.Add(new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x66)),
                    Margin = new Thickness(0, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top
                });
                if (t < 4)
                    ui.TickCol.Children.Add(new Border { Height = 1, Margin = new Thickness(0), Opacity = 0 });
            }
            // Usar un grid con 5 filas iguales para ticks
            var tickGrid = new Grid { Width = 0, Margin = new Thickness(0), Visibility = Visibility.Collapsed };
            for (var r = 0; r < 5; r++)
                tickGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            for (var r = 0; r < 5; r++)
            {
                var tick = new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x6E)),
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                Grid.SetRow(tick, r);
                tickGrid.Children.Add(tick);
            }
            Grid.SetColumn(tickGrid, 0);
            mid.Children.Add(tickGrid);

            ui.Slider = new Slider
            {
                Orientation = Orientation.Vertical,
                IsDirectionReversed = false,
                Minimum = 0,
                Maximum = 127,
                SmallChange = 1,
                LargeChange = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                MinHeight = 48,
                Style = (Style)FindResource("VFader"),
                Foreground = new SolidColorBrush(PanelAccent)
            };
            var stripIndex = s;
            ui.Slider.ValueChanged += (_, e) => OnStripFaderChanged(stripIndex, e.NewValue);
            Grid.SetColumn(ui.Slider, 1);
            mid.Children.Add(ui.Slider);
            root.Children.Add(mid);

            ui.Box.Child = root;
            StripFadersPanel.Children.Add(ui.Box);
            _stripFaders.Add(ui);
        }
        RefreshStripModeUi();
    }

    private static int RateToCc(BarDef bar, double v) => (int)Math.Round(Math.Clamp((v - bar.Min) / (bar.Max - bar.Min), 0, 1) * 127);

    private void OnStripFaderChanged(int stripIndex, double value)
    {
        if (_loading || stripIndex < 0 || stripIndex >= _stripFaders.Count) return;
        var ui = _stripFaders[stripIndex];
        if (ui.Syncing) return;

        var page = _stripModes.ActivePage;
        var slot = StripModesService.Slot(page, stripIndex);
        CancelGlidesForSlot(page, slot); // t113: el ratón manda sobre un reset en curso

        if (ui.IsRate && ui.RateBarKey is not null)
        {
            var bar = _bars.FirstOrDefault(b => b.Key == ui.RateBarKey);
            if (bar is null) return;
            if (StripModesService.DeckOfPage(page) == 2)
            {
                // t73: página de rates del deck 2 (F) → rates propias del deck 2
                EnsureDeck2RatesLoaded();
                var v2 = Math.Clamp(value, bar.Min, bar.Max);
                if (Math.Abs(bar.Get(_deck2Rates) - v2) < 1e-6) return;
                RecordStrip(page, stripIndex, v2, slot.Label); // t100
                MirrorStrip(page, slot, RateToCc(bar, v2)); // t126
                SetDeck2Rate(bar, v2);
                return;
            }
            var v = Math.Clamp(value, bar.Min, bar.Max);
            if (Math.Abs(bar.Slider.Value - v) < 1e-6) return;
            RecordStrip(page, stripIndex, v, slot.Label); // t100
            MirrorStrip(page, slot, RateToCc(bar, v)); // t126
            // bar.Slider.ValueChanged → PushOssRates + RefreshStripModeUi
            bar.Slider.Value = v;
            return;
        }

        var cc = (int)Math.Round(Math.Clamp(value, 0, 127));
        if (_stripModes.GetPanelValue(page, stripIndex) == cc)
        {
            ui.Value.Text = FormatStripValue(slot, cc);
            return;
        }
        _stripModes.SetPanelValue(page, stripIndex, cc);
        ui.Value.Text = FormatStripValue(slot, cc);
        RecordStrip(page, stripIndex, cc, slot.Label); // t100
        MirrorStrip(page, slot, cc); // t126
        ScheduleStripModesSave();
        if (slot.Kind == StripSlotKind.Fx) PushFxAll(); // t91: en directo
        if (slot.Kind == StripSlotKind.TransitionTime)
            OnTransitionTimeChangedFromStrip(StripModesService.CcToTransitionSeconds(cc));
        if (slot.Kind == StripSlotKind.Crossfade)
            NotifyCrossfadeChanged();
        if (slot.Kind == StripSlotKind.Mix)
            PushMixParams(); // t125
        if (slot.Kind == StripSlotKind.Duo)
            OnDuoStrip(slot, cc); // t126
    }

    private static string FormatStripValue(StripSlotDef slot, int cc) =>
        slot.Kind == StripSlotKind.Duo ? FormatDuo(slot.FxIndex, cc) :
        slot.Kind == StripSlotKind.Mix ? FormatMixValue(slot.FxIndex, cc) :
        slot.Kind == StripSlotKind.TransitionTime
            ? StripModesService.CcToTransitionSeconds(cc).ToString("0.#", CultureInfo.InvariantCulture) + " s"
            : cc.ToString(CultureInfo.InvariantCulture);

    private void StripModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not int jp) return;
        var p = _stripModes.Bank * 8 + jp; // banco 2: A2–H2
        if (_stripModes.SetActivePage(p))
        {
            ScheduleStripModesSave();
            StatusText.Text = $"Página {StripModesService.PageLetter(p)} · {StripModesService.ModeName(p)}. Strips con su valor guardado de esta página.";
        }
        _stripLedPage = -1; // t115: mandar siempre el estado de la hoja al mando
        RefreshStripModeUi();
    }

    private void RefreshStripModeUi()
    {
        if (_stripFaders.Count != 8) return;
        var page = _stripModes.ActivePage;
        var letter = StripModesService.PageLetter(page);
        var deck = StripModesService.DeckOfPage(page);
        var duo = StripModesService.IsDuoPage(page);
        var title = duo ? $"MIX {letter} · {StripModesService.ModeName(page)} · las DOS decks" : $"Página {letter} · {StripModesService.ModeName(page)} · controla DECK {deck}";
        StripModeTitleText.Text = title;
        if (StripDeckBadgeText is not null)
        {
            StripDeckBadgeText.Text = duo ? "MIX" : $"DECK {deck}";
            StripDeckBadge.Background = new SolidColorBrush(duo ? Color.FromRgb(0x8E, 0x24, 0xAA) : deck == 2 ? Color.FromRgb(0x15, 0x65, 0xC0) : Color.FromRgb(0xC9, 0x7A, 0x2A));
        }
        MidiStripModeText.Text = title + $"  (banco {_stripModes.Bank + 1}, CC {48 + page % 8 * 8}–{55 + page % 8 * 8})";

        if (_stripBankButton is not null)
        {
            var b2 = _stripModes.Bank == 1;
            _stripBankButton.Content = b2 ? "Banco\n› 2" : "Banco\n‹ 1";
            _stripBankButton.Background = new SolidColorBrush(b2 ? Color.FromRgb(0x5A, 0x2E, 0x7A) : Color.FromRgb(0x2E, 0x55, 0x2E));
        }

        for (var p = 0; p < _stripModeButtons.Count; p++)
        {
            var pp = _stripModes.Bank * 8 + p;
            _stripModeButtons[p].Content = $"{StripModesService.PageLetter(pp)}\nD{StripModesService.DeckOfPage(pp)}";
            _stripModeButtons[p].ToolTip = $"Página {StripModesService.PageLetter(pp)} · {StripModesService.ModeName(pp)} · deck {StripModesService.DeckOfPage(pp)} (CC {48 + p * 8}–{55 + p * 8}). Cada página recuerda sus valores.";
            var active = pp == page;
            _stripModeButtons[p].Background = new SolidColorBrush(active ? Color.FromRgb(0x2E, 0x6B, 0x45) : Color.FromRgb(0x2A, 0x2A, 0x36));
            _stripModeButtons[p].BorderBrush = new SolidColorBrush(active ? Color.FromRgb(0x3D, 0xC7, 0x6A) : Color.FromRgb(0x3C, 0x3C, 0x4C));
        }

        var waiting = new List<string>();
        for (var s = 0; s < 8; s++)
        {
            var slot = StripModesService.Slot(page, s);
            var ui = _stripFaders[s];
            var binding = RateBindingForSlot(slot);
            var boundTarget = binding is null ? null : MidiLearnService.FindTarget(binding.Target);

            ui.Letter.Text = slot.StripLetter;
            var label = slot.Label;
            if (slot.Kind == StripSlotKind.Rate)
            {
                if (boundTarget is null && (slot.RateTargetId is null || MidiLearnService.FindTarget(slot.RateTargetId) is null)) label += " (!)";
                else if (boundTarget is not null && !boundTarget.Id.Equals(slot.RateTargetId, StringComparison.OrdinalIgnoreCase))
                    label = boundTarget.Label;
            }
            else if (boundTarget is not null)
            {
                label = boundTarget.Label;
            }
            ui.Func.Text = ShortStripLabel(label);
            ui.Func.ToolTip = label;

            var hooked = _stripModes.IsHooked(s);
            if (!hooked) waiting.Add(slot.StripLetter);
            ui.Box.BorderBrush = new SolidColorBrush(hooked
                ? (slot.Kind == StripSlotKind.Crossfade
                    ? Color.FromRgb(0xC9, 0x7A, 0x2A)
                    : slot.Kind == StripSlotKind.TransitionTime
                        ? Color.FromRgb(0xA0, 0x4A, 0x88)
                        : Color.FromRgb(0x33, 0x33, 0x3F))
                : Color.FromRgb(0xC9, 0xA2, 0x27));
            ui.Box.BorderThickness = new Thickness(hooked ? 1.5 : 2.5);

            ui.Syncing = true;
            try
            {
                var isRate = slot.Kind == StripSlotKind.Rate || boundTarget?.BarKey is not null;
                if (isRate)
                {
                    var barKey = slot.Kind == StripSlotKind.Rate
                        ? MidiLearnService.FindTarget(slot.RateTargetId ?? "")?.BarKey
                        : boundTarget?.BarKey;
                    var bar = barKey is null ? null : _bars.FirstOrDefault(b => b.Key == barKey);
                    ui.IsRate = bar is not null;
                    ui.RateBarKey = bar?.Key;
                    if (bar is not null)
                    {
                        EnsureDeck2RatesLoaded();
                        var deckOfPage = StripModesService.DeckOfPage(page);
                        var shown = deckOfPage == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value;
                        ui.Slider.Minimum = bar.Min;
                        ui.Slider.Maximum = bar.Max;
                        ui.Slider.Foreground = new SolidColorBrush(bar.Accent);
                        if (Math.Abs(ui.Slider.Value - shown) > 1e-4)
                            ui.Slider.Value = shown;
                        ui.Value.Text = F(shown);
                        ui.Func.Foreground = new SolidColorBrush(bar.Accent);
                        ui.Slider.ToolTip = $"{slot.StripLetter} · {label}\nRate → deck {StripModesService.DeckOfPage(page)}" ;
                    }
                    else
                    {
                        ui.IsRate = false;
                        ui.RateBarKey = null;
                        ui.Slider.Minimum = 0;
                        ui.Slider.Maximum = 127;
                        ui.Slider.Foreground = new SolidColorBrush(FreeAccent);
                        var cc = StripStoredCc(slot);
                        if ((int)Math.Round(ui.Slider.Value) != cc) ui.Slider.Value = cc;
                        ui.Value.Text = cc + "/127";
                        ui.Func.Foreground = new SolidColorBrush(FreeAccent);
                    }
                }
                else
                {
                    ui.IsRate = false;
                    ui.RateBarKey = null;
                    ui.Slider.Minimum = 0;
                    ui.Slider.Maximum = 127;
                    var accent = slot.Kind == StripSlotKind.Crossfade ? CrossfadeAccent
                        : slot.Kind == StripSlotKind.TransitionTime ? TransitionAccent
                        : slot.Kind == StripSlotKind.Free ? FreeAccent : PanelAccent;
                    ui.Slider.Foreground = new SolidColorBrush(accent);
                    ui.Func.Foreground = new SolidColorBrush(accent);
                    var cc = StripStoredCc(slot);
                    if ((int)Math.Round(ui.Slider.Value) != cc) ui.Slider.Value = cc;
                    ui.Value.Text = FormatStripValue(slot, cc);
                    ui.Slider.ToolTip = slot.Kind == StripSlotKind.Duo ? $"{slot.StripLetter} · {label}\n{DuoTooltip(slot.FxIndex)}"
                        : slot.Kind == StripSlotKind.Mix
                        ? $"{slot.StripLetter} · {label}\n{MixTooltip(slot.FxIndex)}"
                        : slot.Kind == StripSlotKind.Fx
                        ? $"{slot.StripLetter} · {label}\nEn directo → deck {StripModesService.DeckOfPage(page)}"
                        : slot.Kind == StripSlotKind.Crossfade
                        ? $"{slot.StripLetter} · Crossfade (compartido en A–H)\n0 = solo deck 1 · 127 = solo deck 2. Abre «Salida mezcla»."
                        : slot.Kind == StripSlotKind.TransitionTime
                            ? $"{slot.StripLetter} · Tiempo de transición (compartido)\nLo que tarda en entrar una pareja (pads 25–32): 1–60 s"
                            : $"{slot.StripLetter} · {label}\nSolo panel";
                }
            }
            finally
            {
                ui.Syncing = false;
            }
        }

        StripModeStatusText.Text = "Cada página recuerda sus strips; tocar uno aplica su posición al momento. A=Crossfade · H=Tiempo de las parejas (pads 25–32, 1–60 s).";
        if (_stripModes.LoadWarning is not null)
            StripModeStatusText.Text += "  · " + _stripModes.LoadWarning;

        // t88: que los LEDs de los 8 strips del mando dibujen el valor guardado de la página activa.
        SendStripLeds(force: false);
        // t91: efectos VJ en directo (Color / Geometría / FX) → visualizador
        PushFxAll();
    }

    /// <summary>t91: publica los 18 efectos de cada deck en Local\MilkillaBeatDropFx / Fx2 (barato; se llama en cada cambio).</summary>
    internal void PushFxAll()
    {
        // t100: con los 4 valores del reloj (strobe a tempo); el hilo del reloj los refresca 25 veces/s
        try { PublishFxWithClock(_stripModes.FxValues(1), _stripModes.FxValues(2)); } catch { }
    }

    /// <summary>t91: efectos del deck de la página activa a neutro.</summary>
    private void ResetFxActiveDeck(string prefix)
    {
        var deck = StripModesService.DeckOfPage(_stripModes.ActivePage);
        ForgetMacros(deck, colorOnly: false); // t125
        _stripModes.ResetFx(deck);
        _rec?.Write("fxreset", new() { ["deck"] = deck }); // t100
        ScheduleStripModesSave();
        RefreshStripModeUi();
        StatusText.Text = prefix + $"efectos del deck {deck} a neutro (Color, Geometría y FX).";
    }

    /// <summary>t95: todos los modificadores del deck de la página activa a neutro (botón «Reset todo»).</summary>
    private void ResetAllActiveDeck(string prefix)
    {
        var deck = StripModesService.DeckOfPage(_stripModes.ActivePage);
        if (deck is not (1 or 2)) deck = 1;
        ForgetMacros(deck, colorOnly: false); // t125

        // Color, Geometría y FX de ese deck (no toca crossfade ni tiempo de transición: no son Fx).
        _stripModes.ResetFx(deck);

        // Rates de ese deck a 1.0 (el neutro de «Reset 1.0»), sin tocar el otro deck.
        if (deck == 2)
        {
            EnsureDeck2RatesLoaded();
            _deck2Rates.AnimSpeed = 1.0;
            _deck2Rates.ZoomSpeed = 1.0;
            _deck2Rates.RotationSpeed = 1.0;
            _deck2Rates.WrapSpeed = 1.0;
            _deck2Rates.StretchSpeed = 1.0;
            _deck2Rates.ZoomExp = 1.0;
            PushDeck2Rates(save: true);
        }
        else
        {
            foreach (var b in _bars) b.Slider.Value = 1.0; // ValueChanged publica y programa el guardado
            PushOssRates();
            ScheduleSave();
        }

        _rec?.Write("allreset", new() { ["deck"] = deck });
        ScheduleStripModesSave();
        RefreshStripModeUi();
        PushFxAll();
        StatusText.Text = prefix + $"deck {deck}: todo a neutro (Color, Geometría, FX y rates a 1.0). Crossfade y transición sin cambios.";
    }

    /// <summary>t93: solo Color/Invertir del deck de la página activa (botón «Reset color»).</summary>
    private void ResetColorActiveDeck(string prefix)
    {
        var deck = StripModesService.DeckOfPage(_stripModes.ActivePage);
        ResetColorForDeck(deck, prefix);
    }

    /// <summary>t93: Color/Invertir de un deck a neutro y publicar al visualizador.</summary>
    private void ResetColorForDeck(int deck, string prefix)
    {
        if (deck is not (1 or 2)) deck = 1;
        ForgetMacros(deck, colorOnly: true); // t125
        _stripModes.ResetColor(deck);
        _rec?.Write("colorreset", new() { ["deck"] = deck });
        ScheduleStripModesSave();
        RefreshStripModeUi();
        StatusText.Text = prefix + $"color del deck {deck} a neutro (Brillo/Contraste/Saturación/Tono/Invertir/Master).";
    }

    // ---------- t88: LEDs de los Smart Strips ----------
    // El mando no sabe qué valor tiene cada strip en cada página: se lo mandamos (mismo CC que manda el strip).
    // Para que el mando lo dibuje, cada strip debe tener en el programa del mando «LED On = For MIDI In».
    private readonly int?[] _stripLedSent = new int?[StripModesService.TotalPages * 8];
    private int _stripLedPage = -1;
    private readonly int?[] _bankLedSent = new int?[10]; // 0–7 grupos, 8 ‹, 9 ›

    // ---------- t106: modos de fusión entre decks ----------
    /// <summary>CC de cada modo (índice = modo): SELECT 37 Normal, SWING 36 Recorte D1, TUNE 35 Desplazar,
    /// LOCK 34 Contornos, NOTES 33 Diferencia+, PERFORM 32 Recorte luma (t125).</summary>
    private static readonly int[] BlendModeCcs = { 37, 36, 35, 34, 33, 32 };
    private int _blendMode;
    private readonly int?[] _blendLedSent = new int?[6];

    internal void SetBlendMode(int mode, string prefix)
    {
        mode = Math.Clamp(mode, 0, MilkillaSpoutService.BlendNames.Length - 1);
        _blendMode = mode;
        var outputOpen = _crossfadeOut is not null && _crossfadeOut.IsLoaded;
        try { _crossfadeOut?.SetBlendMode(mode); } catch { }
        if (mode != 0 && _milkillaSpout is null && outputOpen) { try { EnsureMilkillaSpout(); } catch { } }
        try
        {
            _milkillaSpout?.SetBlendMode(mode);
            _milkillaSpout?.SetMixNeeded(mode != 0 && outputOpen && _crossfadeOut?.GpuActive != true); // t107
        }
        catch { }
        _rec?.Write("blend", new() { ["mode"] = MilkillaSpoutService.BlendNames[mode] });
        SendBlendLeds(force: true);
        ResendBlendLedsSoon();
        RefreshBlendButtons();
        StatusText.Text = prefix + "fusión de decks: " + MilkillaSpoutService.BlendNames[mode] +
                          (mode == 0 ? " (fundido normal)." : ". Crossfade: izquierda = deck 1, centro = mezcla completa, derecha = deck 2.") +
                          (mode != 0 && !outputOpen ? " Abre la salida Milkilla para verlo." : "");
    }

    // t107: botones de fusión en el panel (muestran el modo activo y permiten cambiarlo)
    private readonly List<Button> _blendButtons = new();
    private static readonly string[] BlendMandoLabels = { "SELECT", "SWING", "TUNE", "LOCK", "NOTES", "PERFORM" };

    private void BuildBlendButtons()
    {
        _blendButtons.Clear();
        StripModeButtonsPanel.Children.Add(new TextBlock
        {
            Text = "Fusión:",
            Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xBC)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 4, 0)
        });
        for (var i = 0; i < MilkillaSpoutService.BlendNames.Length; i++)
        {
            var mode = i;
            var b = new Button
            {
                Style = (Style)FindResource("DarkButton"),
                Content = MilkillaSpoutService.BlendNames[i] switch { "Recorte D1" => "Luma D1", "Diferencia+" => "Dif.+", "Recorte luma" => "Luma", var n => n },
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 2, 0),
                FontSize = 11,
                ToolTip = $"{MilkillaSpoutService.BlendNames[i]} (Mando: {BlendMandoLabels[i]}). Con el crossfade: izquierda = deck 1, centro = mezcla, derecha = deck 2."
            };
            b.Click += (_, _) => SetBlendMode(mode, "Panel → ");
            StripModeButtonsPanel.Children.Add(b);
            _blendButtons.Add(b);
        }
        RefreshBlendButtons();
    }

    private void RefreshBlendButtons()
    {
        for (var i = 0; i < _blendButtons.Count; i++)
        {
            var on = i == _blendMode;
            _blendButtons[i].Background = new SolidColorBrush(on ? Color.FromRgb(0x7A, 0x2E, 0x9A) : Color.FromRgb(0x2A, 0x2A, 0x36));
            _blendButtons[i].BorderBrush = new SolidColorBrush(on ? Color.FromRgb(0xD0, 0x80, 0xFF) : Color.FromRgb(0x3C, 0x3C, 0x4C));
        }
    }

    /// <summary>t110: repetir los LEDs de fusión y bancos 80 ms después (por si el mando los pisó al soltar el botón).</summary>
    /// <summary>t115: valor mínimo que se dibuja en la tira del mando (≈ el primer LED encendido).</summary>
    private const int StripLedMin = 12;

    /// <summary>t115: el mando redibuja su página de strips al pulsar Group / flecha; repetir los 8 valores un poco después.</summary>
    private void ResendStripLedsSoon()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { SendStripLeds(force: true); } catch { }
        };
        t.Start();
    }

    private void ResendBlendLedsSoon()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { SendBlendLeds(force: true); SendBankLeds(force: true); } catch { }
        };
        t.Start();
    }

    /// <summary>t106: LED encendido en el botón del modo activo (plantilla t106: LED For MIDI In).</summary>
    private void SendBlendLeds(bool force)
    {
        if (!_midiOut.IsOpen || !_midiLearn.Leds.Enabled) return;
        for (var i = 0; i < BlendModeCcs.Length; i++)
        {
            var v = i == _blendMode ? 127 : 0;
            if (!force && _blendLedSent[i] == v) continue;
            if (_midiOut.SendControlChange(StripModesService.MandoChannel, BlendModeCcs[i], v)) _blendLedSent[i] = v;
        }
    }
    private Button? _stripBankButton;

    /// <summary>
    /// Banco 2: LEDs de las flechas de página (la del banco activo encendida) y de los botones Group
    /// (color por banco y deck, la página activa brillante). Plantilla «Milkilla VJ» t105:
    /// flechas = CC 112/113 con LED For MIDI In; grupos con LED For MIDI In en modo Indexed.
    /// </summary>
    private void SendBankLeds(bool force)
    {
        if (!_midiOut.IsOpen || !_midiLearn.Leds.Enabled) return;
        var page = _stripModes.ActivePage;
        var bank = _stripModes.Bank;
        void Send(int slot, int cc, int value)
        {
            if (!force && _bankLedSent[slot] == value) return;
            if (_midiOut.SendControlChange(StripModesService.MandoChannel, cc, value)) _bankLedSent[slot] = value;
        }
        Send(8, StripModesService.BankLeftCc, bank == 0 ? 127 : 0);
        Send(9, StripModesService.BankRightCc, bank == 1 ? 127 : 0);
        for (var g = 0; g < 8; g++)
        {
            var deck = g >= 4 ? 2 : 1;
            // banco 1: naranja (deck 1) / azul (deck 2) como antes; banco 2: verde / púrpura
            var id = bank == 0 ? (deck == 1 ? "orange" : "blue") : (deck == 1 ? "green" : "purple");
            var active = page % 8 == g;
            Send(g, StripModesService.GroupCcBase + g, _ledPalette.ValueOf(active ? id : id + "-dim", id));
        }
    }

    private void SendStripLeds(bool force)
    {
        if (!_midiOut.IsOpen || !_midiLearn.Leds.Enabled) return;
        var page = _stripModes.ActivePage;
        if (page != _stripLedPage)
        {
            force = true;
            _stripLedPage = page;
        }
        for (var s = 0; s < 8; s++)
        {
            var slot = StripModesService.Slot(page, s);
            int cc;
            try { cc = Math.Clamp(StripStoredCc(slot), 0, 127); }
            catch { continue; }
            // t115: en 0 (o casi) la tira del mando no enciende nada; se manda un mínimo para que se vea dónde está.
            if (cc < StripLedMin) cc = StripLedMin;
            var i = page * 8 + s;
            if (!force && _stripLedSent[i] == cc) continue;
            if (_midiOut.SendControlChange(StripModesService.MandoChannel, slot.Cc, cc))
                _stripLedSent[i] = cc;
        }
        SendBankLeds(force);
        SendBlendLeds(force);
        SendResetLeds(force); // t113: MUTE / SOLO / GRID
    }

    private void ResetStripLeds()
    {
        Array.Clear(_resetLedSent); // t113
        Array.Clear(_stripLedSent);
        Array.Clear(_bankLedSent);
        Array.Clear(_blendLedSent);
        _stripLedPage = -1;
    }

    private void ScheduleStripModesSave()
    {
        _stripModesDirty = true;
        _stripModesSaveTimer.Stop();
        _stripModesSaveTimer.Start();
    }

    private void SaveStripModesNow(bool force = false)
    {
        if (!_stripModesDirty && !force) return;
        if (!_stripModesDirty && !File.Exists(StripModesService.FilePath)) return; // no crear el archivo si no se usó
        try
        {
            _stripModes.Save();
            _stripModesDirty = false;
        }
        catch (Exception ex)
        {
            StatusText.Text = "No se pudo guardar strip-modes.json: " + ex.Message;
        }
    }


    /// <summary>Etiqueta corta para faders estrechos; el nombre completo queda en el tooltip.</summary>
    private static string ShortStripLabel(string label) => label switch
    {
        "Crossfade" => "Cross-\nfade",
        "Tiempo transición" => "Tiempo\ntransic.",
        "Velocidad LFO" => "Vel.\nLFO",
        "Profundidad" => "Profund.",
        "Ancho de pulso" => "Pulso",
        "Saturación" => "Satur.",
        "Contraste" => "Contr.",
        "Temperatura" => "Temp.",
        "Cant. tinte" => "Cant.\ntinte",
        "Posterizar" => "Poster.",
        "Suavizado" => "Suaviz.",
        "Líneas TV" => "Líneas\nTV",
        _ => label
    };
}
