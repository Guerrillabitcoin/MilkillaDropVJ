using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MilkillaDropVJ.Models;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

public partial class MainWindow : Window
{
    private sealed class BarDef
    {
        public string Key = "";
        public string Label = "";
        public double Min;
        public double Max;
        public Color Accent;
        public Slider Slider = null!;
        public TextBlock ValueText = null!;
        public Func<DeckBarsState, double> Get = _ => 1.0;
        public Action<DeckBarsState, double> Set = (_, _) => { };
        public Button MidiLearnButton = null!;
        public TextBlock MidiBindText = null!;
    }

    private readonly List<BarDef> _bars = new();
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _bridgeTimer;
    private BeatDropRatesChannel.PublishResult? _lastOss;
    private bool _loading = true;
    private bool _libraryBusy;

    // Notas del preset seleccionado
    private readonly DispatcherTimer _notesTimer;
    private string? _notesKey;      // preset al que pertenece el texto del cuadro Notas
    private bool _notesDirty;
    private bool _notesLoading;     // evita marcar dirty cuando cargamos texto por código

    private readonly DeckBarsState _deckDefaults;
    private readonly string _defaultsSource;

    private readonly PresetLibraryService _library = new();
    private AppSettingsState _settings = AppSettingsStore.LoadOrDefault();
    private List<PresetItem> _visible = new();

    // Hojas / cola / tiempo de cambio (playlist-sheets.json)
    private PlaylistSheetsState _playlists = PlaylistSheetsStore.LoadOrDefault();
    private readonly DualDeckService _decks = new();
    private MilkillaSpoutService? _milkillaSpout;
    private CrossfadeOutputWindow? _crossfadeOut;
    private EmbeddedDecksPanel? _embedPanel;
    /// <summary>true mientras el binding MIDI Deck2Hold está pulsado (Note On / CC≥64).</summary>
    private bool _mandoDeck2Hold;
    private readonly DispatcherTimer _rotationTimer = new();
    private bool _playlistsUiLoading;
    private readonly List<Button> _sheetTabButtons = new();
    private readonly DispatcherTimer _playlistSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _deck2SaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _decksStarting;
    private string? _loadFailedWarning;


    public MainWindow()
    {
        InitializeComponent();
        // t120: panel y decks en la gráfica dedicada (portátiles con dos GPU)
        try { GpuPreference.EnsureHighPerformance(_settings.BeatDropPath); } catch { }
        // t97: logo Milkilla VJ en la cabecera
        try { BrandHeader.Content = Brand.BuildLogo(vertical: false, markHeight: 34, wordSize: 22); } catch { }
        // t100: reloj musical (BPM / compases / frases), strobe a tempo, cargas cuantizadas y grabación de sesiones
        Loaded += (_, _) => InitClock();
        Loaded += (_, _) => ScheduleStartupSheetThumbs(); // t96b
        Loaded += (_, _) => InitBarTools(); // t113: resets con fundido, presets de barras, Auto 1/2, rendimiento

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveNow(auto: true);
        };

        _bridgeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _bridgeTimer.Tick += (_, _) => RefreshBridgeStatus(push: false);
        _bridgeTimer.Start();

        var parsed = DeckBarsStore.TryReadDeck1Defaults();
        if (parsed is not null)
        {
            _deckDefaults = parsed;
            _defaultsSource = "Defaults de barras Deck1 leídos del perfil (DefaultUserProfile.xml).";
        }
        else
        {
            _deckDefaults = DeckBarsStore.HardcodedDeck1Defaults.Clone();
            _defaultsSource = "Defaults de barras Deck1 copiados a mano (no se pudo leer el perfil).";
        }
        DefaultsSourceText.Text = _defaultsSource;

        _notesTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _notesTimer.Tick += (_, _) =>
        {
            _notesTimer.Stop();
            FlushNotes(auto: true);
        };

        BuildBars();

        var saved = DeckBarsStore.TryLoadSaved();
        if (saved is not null)
        {
            ApplyState(saved);
            StatusText.Text = "Cargado: " + DeckBarsStore.FilePath +
                              (saved.Updated is not null ? "  (guardado " + saved.Updated + ")" : "");
        }
        else
        {
            ApplyState(_deckDefaults);
            StatusText.Text = "Sin deck-bars.json todavía: usando defaults de barras Deck1.";
        }

        try
        {
            _library.Reload();
            RefreshLibraryUi(selectRelative: _settings.LastLoadedPreset ?? _library.LastLoadedRelative);
            UpdateInUseFromSettings();
            var st = _library.Stats();
            StatusText.Text += "  |  Biblioteca: " + st.Total + " presets.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Error al cargar biblioteca: " + ex.Message;
        }

        _loading = false;
        PushOssRates();
        InitMidi();
        InitPlaylistsAndRotation();
        InitPackSheets(); // t127: una hoja por pack
        InitBeatDropTextsOption();
        InitMilkillaOutputOptions();
        InitEmbeddedDecks();
        InitZones(); // t112: zonas que se pueden sacar a otra pantalla
        _playlistSaveTimer.Tick += (_, _) => { _playlistSaveTimer.Stop(); TrySavePlaylists(); };
        _deck2SaveTimer.Tick += (_, _) => { _deck2SaveTimer.Stop(); try { DeckBarsStore.SaveDeck2(_deck2Rates); } catch { } };
        ShowLoadFailedWarnings();
        if (string.IsNullOrWhiteSpace(_decks.PresetName1)) _decks.PresetName1 = _settings.LastLoadedPresetName;
        if (string.IsNullOrWhiteSpace(_decks.PresetName2)) _decks.PresetName2 = _settings.LastLoadedPresetName2;
    }

    /// <summary>Camino OSS: publica las 6 barras en Local\MilkillaBeatDropRates (las leera el fork de rates del visualizador).</summary>
    private void PushOssRates()
    {
        try
        {
            _lastOss = BeatDropRatesChannel.Publish(ReadState());
        }
        catch (Exception ex)
        {
            _lastOss = new BeatDropRatesChannel.PublishResult(false, false, "Error rates: " + ex.Message, "");
        }
        ApplyOssBanner();
    }

    private void ApplyOssBanner()
    {
        if (BridgeStatusText is null || _lastOss is null) return;
        var full = _lastOss.Status + (_lastOss.Detail.Length == 0 ? "" : "  [" + _lastOss.Detail + "]");
        // t89: avisar si un deck corre el BeatDrop sin rates (las barras no le llegarían).
        string? ratesWarn = null;
        try { _decks.RefreshFromRunning(); ratesWarn = _decks.RatesExeWarning(_settings.BeatDropPath); } catch { }
        if (ratesWarn is not null) full = "⚠ " + ratesWarn + "  ·  " + full;
        BridgeStatusText.Text = full;
        BridgeStatusText.ToolTip = full;
        if (StripModeTitleText is not null)
            StripModeTitleText.ToolTip = full;
        if (BridgeBanner is null) return;
        if (!_lastOss.Ok || ratesWarn is not null)
        {
            BridgeBanner.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x14, 0x18));
            BridgeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x5A, 0x6A));
            BridgeStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD0, 0xD6));
        }
        else if (_lastOss.ReaderAlive)
        {
            BridgeBanner.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x2A, 0x1C));
            BridgeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0xC7, 0x6A));
            BridgeStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xF0, 0xC0));
        }
        else
        {
            BridgeBanner.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x1F, 0x14));
            BridgeBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0xC9, 0xA2, 0x27));
            BridgeStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xD7, 0x6E));
        }
    }

    private void RefreshLibraryUi(string? selectRelative = null)
    {
        _libraryBusy = true;
        try
        {
            var filter = CurrentFilter();
            var search = SearchBox?.Text;
            _visible = _library.Query(filter, search).ToList();
            ApplyQueueOrdinalsToVisible();
            foreach (var it in _visible)
            {
                it.IsActive = IsActiveKey(it.RelativeKey);
                it.IsActiveDeck2 = IsActiveKey2(it.RelativeKey);
            }
            PresetList.ItemsSource = null;
            PresetList.ItemsSource = _visible;

            var st = _library.Stats();
            StatsText.Text = st.Favorites + " favoritos · " + st.Unmarked + " sin marcar · " +
                             st.Discarded + " descartados  (" + _visible.Count + " visibles / " + st.Total + " total)";

            if (!string.IsNullOrWhiteSpace(selectRelative))
            {
                var hit = _visible.FirstOrDefault(p =>
                    p.RelativeKey.Equals(selectRelative, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    PresetList.SelectedItem = hit;
                    PresetList.ScrollIntoView(hit);
                }
            }
        }
        finally
        {
            _libraryBusy = false;
        }
        SyncNotesToSelection();
        UpdateBottomPresetName();
    }

    private PresetFilter CurrentFilter()
    {
        if (FilterCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "Favorites" => PresetFilter.Favorites,
                "Unmarked" => PresetFilter.Unmarked,
                "Discarded" => PresetFilter.Discarded,
                _ => PresetFilter.All
            };
        }
        return PresetFilter.All;
    }

    private PresetItem? SelectedPreset() => PresetList.SelectedItem as PresetItem;

    /// <summary>Presets seleccionados (modo Multi = Extended; si no, solo el primario).</summary>
    private List<PresetItem> SelectedPresets()
    {
        var list = new List<PresetItem>();
        if (PresetList?.SelectedItems is null) return list;
        foreach (var o in PresetList.SelectedItems)
            if (o is PresetItem p) list.Add(p);
        return list;
    }

    private void UpdateInUseFromSettings()
    {
        string name;
        string? pathTip = null;
        if (!string.IsNullOrWhiteSpace(_settings.LastLoadedPresetName))
        {
            name = _settings.LastLoadedPresetName!;
            pathTip = _settings.LastLoadedPreset;
        }
        else if (!string.IsNullOrWhiteSpace(_library.LastLoadedRelative))
        {
            var item = _library.FindByRelative(_library.LastLoadedRelative);
            name = item?.Name ?? _library.LastLoadedRelative!;
            pathTip = _library.LastLoadedRelative;
        }
        else
        {
            name = "(ninguno)";
        }
        var d1 = name;
        var d2 = !string.IsNullOrWhiteSpace(_settings.LastLoadedPresetName2)
            ? _settings.LastLoadedPresetName2!
            : (_decks.PresetName2 ?? "(ninguno)");
        if (string.IsNullOrWhiteSpace(d2)) d2 = "(ninguno)";
        InUseText.Text = "En uso D1: " + d1 + "  ·  D2: " + d2;
        InUseText.ToolTip = "Deck 1: " + (pathTip ?? d1) + "\nDeck 2: " +
                            (_settings.LastLoadedPreset2 ?? _decks.PresetKey2 ?? d2);
        if (DefaultsSourceText is not null)
            DefaultsSourceText.ToolTip = _defaultsSource;
        UpdateDeckTargetHint();
    }

    private void FilterOrSearch_Changed(object sender, EventArgs e)
    {
        if (_loading || _libraryBusy) return;
        var keep = SelectedPreset()?.RelativeKey;
        RefreshLibraryUi(keep);
    }

    private void ReloadLibrary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            FlushNotes(auto: true);
            var keep = SelectedPreset()?.RelativeKey;
            _library.Reload();
            RefreshLibraryUi(keep);
            StatusText.Text = "Biblioteca recargada.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Error al recargar: " + ex.Message;
        }
    }

    private void PresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_libraryBusy) return;
        SyncNotesToSelection();
        UpdateBottomPresetName();
        var p = SelectedPreset();
        if (p is null) return;
        SelectionHint.Text = p.Category + "  →  " + p.Name +
                             (p.Mark is null ? "" : "  [" + p.Mark + "]");
    }

    // ---------- Notas ----------

    private static bool SameKey(string? a, string? b) =>
        string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    /// <summary>Si cambió el preset seleccionado, guarda la nota anterior y carga la del nuevo.</summary>
    private void SyncNotesToSelection()
    {
        var p = SelectedPreset();
        var newKey = p?.RelativeKey;
        if (SameKey(newKey, _notesKey))
        {
            UpdateNotesPlaceholder();
            return;
        }

        FlushNotes(auto: true);
        _notesKey = newKey;
        _notesLoading = true;
        try
        {
            NotesBox.Text = newKey is null ? "" : _library.GetNote(newKey);
            NotesBox.IsEnabled = newKey is not null;
        }
        finally
        {
            _notesLoading = false;
        }
        _notesDirty = false;
        NotesPresetText.Text = p is null ? "(ningún preset seleccionado)" : p.Name;
        UpdateNotesPlaceholder();
    }

    private void UpdateNotesPlaceholder()
    {
        NotesPlaceholder.Visibility = string.IsNullOrEmpty(NotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NotesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateNotesPlaceholder();
        if (_notesLoading || _notesKey is null) return;
        _notesDirty = true;
        _notesTimer.Stop();
        _notesTimer.Start();
    }

    private void NotesBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _notesTimer.Stop();
        FlushNotes(auto: true);
    }

    private void FlushNotes(bool auto)
    {
        _notesTimer?.Stop();
        if (!_notesDirty || _notesKey is null) return;
        try
        {
            _library.SetNote(_notesKey, NotesBox.Text);
            _notesDirty = false;
            NotesStatusText.Text = "Nota guardada " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception ex)
        {
            NotesStatusText.Text = "No se pudo guardar la nota: " + ex.Message;
        }
    }

    // ---------- Nombre abajo ----------

    private void UpdateBottomPresetName()
    {
        var inUse = _settings.LastLoadedPresetName;
        if (string.IsNullOrWhiteSpace(inUse) && !string.IsNullOrWhiteSpace(_library.LastLoadedRelative))
            inUse = _library.FindByRelative(_library.LastLoadedRelative)?.Name ?? _library.LastLoadedRelative;

        var sel = SelectedPreset()?.Name;
        var text = string.IsNullOrWhiteSpace(inUse) ? "Preset: (ninguno)" : "Preset: " + inUse;
        if (!string.IsNullOrWhiteSpace(sel) && !SameKey(sel, inUse))
            text += "  ·  sel: " + sel;
        BottomPresetName.Text = text;
        var tip = text;
        if (!string.IsNullOrWhiteSpace(_settings.LastLoadedPreset))
            tip += "\n" + _settings.LastLoadedPreset;
        BottomPresetName.ToolTip = tip;
    }

    // ---------- Eliminar (mover a Papelera Milkilla) ----------

    private void TrashPreset_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = "Selecciona un preset para eliminar.";
            return;
        }

        FlushNotes(auto: true);

        // Siguiente en la lista filtrada (si es el último, el anterior).
        var idx = PresetList.SelectedIndex;
        string? nextKey = null;
        if (idx >= 0 && idx + 1 < _visible.Count) nextKey = _visible[idx + 1].RelativeKey;
        else if (idx > 0) nextKey = _visible[idx - 1].RelativeKey;

        var res = _library.MoveToTrash(p);
        if (!res.Ok)
        {
            StatusText.Text = res.Message;
            return;
        }

        if (SameKey(_notesKey, p.RelativeKey))
        {
            _notesDirty = false;
            _notesKey = null;
        }

        RefreshLibraryUi(nextKey);
        var next = SelectedPreset();
        if (next is null && _visible.Count > 0)
        {
            PresetList.SelectedIndex = Math.Clamp(idx, 0, _visible.Count - 1);
            next = SelectedPreset();
        }

        var msg = "Eliminado (movido a Papelera Milkilla): " + p.Name;
        if (next is not null)
        {
            LoadSelectedIntoBeatDrop();
            msg += "  →  siguiente: " + next.Name + "  |  " + StatusText.Text;
        }
        else
        {
            msg += "  (no quedan presets en este filtro)";
        }
        StatusText.Text = msg;
        UpdateBottomPresetName();
    }

    private void PresetList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedPreset() is not null) LoadSelectedIntoBeatDrop();
    }

    private void MarkFavorite_Click(object sender, RoutedEventArgs e) => ApplyMark("favorite");
    private void MarkDiscard_Click(object sender, RoutedEventArgs e) => ApplyMark("discard");
    private void ClearMark_Click(object sender, RoutedEventArgs e) => ApplyMark(null);

    private void ApplyMark(string? mark)
    {
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = "Selecciona un preset en la lista.";
            return;
        }
        try
        {
            _library.SetMark(p, mark);
            var key = p.RelativeKey;
            RefreshLibraryUi(key);
            StatusText.Text = mark switch
            {
                "favorite" => "Marcado favorito: " + p.Name,
                "discard" => "Descartado: " + p.Name,
                _ => "Marca quitada: " + p.Name
            } + "  →  " + _library.MarksPath;
        }
        catch (Exception ex)
        {
            StatusText.Text = "No se pudo guardar la marca: " + ex.Message;
        }
    }

    private void PrevPreset_Click(object sender, RoutedEventArgs e) => MoveSelection(-1);
    private void NextPreset_Click(object sender, RoutedEventArgs e) => MoveSelection(+1);

    private void MoveSelection(int delta)
    {
        if (_visible.Count == 0) return;
        var idx = PresetList.SelectedIndex;
        if (idx < 0) idx = 0;
        else idx = Math.Clamp(idx + delta, 0, _visible.Count - 1);
        PresetList.SelectedIndex = idx;
        if (PresetList.SelectedItem is not null)
            PresetList.ScrollIntoView(PresetList.SelectedItem);
    }

    private void LoadBeatDrop_Click(object sender, RoutedEventArgs e) => LoadSelectedIntoBeatDrop();

    private void LoadSelectedIntoBeatDrop()
    {
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = "Selecciona un preset para cargar.";
            return;
        }
        LoadPresetItemIntoBeatDrop(p, "");
    }

    private void BuildBars()
    {
        AddBar("AnimSpeed", "Anim", 0.0, 3.0, Color.FromRgb(0xE0, 0x5A, 0x8A),
            s => s.AnimSpeed, (s, v) => s.AnimSpeed = v);
        AddBar("ZoomSpeed", "Zoom", 0.0, 3.0, Color.FromRgb(0x4F, 0xB3, 0xE8),
            s => s.ZoomSpeed, (s, v) => s.ZoomSpeed = v);
        AddBar("ZoomExp", "Zoom Exp", 0.25, 4.0, Color.FromRgb(0x6A, 0x6A, 0x80),
            s => s.ZoomExp, (s, v) => s.ZoomExp = v);
        AddBar("RotationSpeed", "Rotación", 0.0, 3.0, Color.FromRgb(0xF2, 0xB1, 0x4B),
            s => s.RotationSpeed, (s, v) => s.RotationSpeed = v);
        AddBar("WrapSpeed", "Wrap", 0.0, 3.0, Color.FromRgb(0x9B, 0x7B, 0xF0),
            s => s.WrapSpeed, (s, v) => s.WrapSpeed = v);
        AddBar("StretchSpeed", "Stretch", 0.0, 3.0, Color.FromRgb(0x7D, 0xD1, 0x5A),
            s => s.StretchSpeed, (s, v) => s.StretchSpeed = v);
    }

    /// <summary>
    /// Crea la barra de rate (slider vivo) sin UI grande: vive en BarsPanel oculto.
    /// Los 8 faders visibles de la página activa se construyen en BuildStripModeUi.
    /// </summary>
    private void AddBar(string key, string label, double min, double max, Color accent,
        Func<DeckBarsState, double> get, Action<DeckBarsState, double> set)
    {
        var def = new BarDef { Key = key, Label = label, Min = min, Max = max, Accent = accent, Get = get, Set = set };

        def.ValueText = new TextBlock { Text = "1.000" };
        def.MidiLearnButton = new Button
        {
            Content = "MIDI Learn",
            Tag = MidiLearnService.FindRateTargetForBar(key)?.Id
        };
        def.MidiLearnButton.Click += MidiLearnButton_Click;
        def.MidiBindText = new TextBlock { Text = "MIDI: —" };

        def.Slider = new Slider
        {
            Orientation = Orientation.Vertical,
            IsDirectionReversed = false,
            Minimum = min,
            Maximum = max,
            SmallChange = 0.01,
            LargeChange = 0.1,
            TickFrequency = 0.25,
            MinHeight = 40,
            Foreground = new SolidColorBrush(accent),
            Style = (Style)FindResource("VFader"),
            ToolTip = key + " (" + F(min) + " … " + F(max) + ")"
        };
        def.Slider.Ticks = new DoubleCollection { 1.0 };
        def.Slider.ValueChanged += (_, e) =>
        {
            def.ValueText.Text = F(e.NewValue);
            if (!_loading)
            {
                PushOssRates();
                ScheduleSave();
                if (!_glideBatch) RefreshStripModeUi(); // t113: durante un fundido se repinta una vez por fotograma
            }
        };

        // Mantener el slider en el árbol visual (oculto) para que ValueChanged y MIDI sigan vivos.
        BarsPanel.Children.Add(def.Slider);
        _bars.Add(def);
    }

    private static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);
    private static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    private void ApplyState(DeckBarsState s)
    {
        foreach (var b in _bars)
        {
            var v = b.Get(s);
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 1.0;
            b.Slider.Value = Math.Clamp(v, b.Min, b.Max);
            b.ValueText.Text = F(b.Slider.Value);
        }
    }

    private DeckBarsState ReadState()
    {
        var s = new DeckBarsState { Deck = 1 };
        foreach (var b in _bars) b.Set(s, Math.Round(b.Slider.Value, 6));
        return s;
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow(bool auto)
    {
        try
        {
            var s = ReadState();
            DeckBarsStore.Save(s);
            _lastOss = BeatDropRatesChannel.Publish(s);
            ApplyOssBanner();
            StatusText.Text = (auto ? "Autoguardado: " : "Guardado: ") + DeckBarsStore.FilePath +
                              "  (" + s.Updated + ")  ·  " +
                              (_lastOss is { ReaderAlive: true }
                                  ? "Live rates: visualizador"
                                  : _lastOss is { Ok: true }
                                      ? "Rates publicados en el canal (falta el fork de rates del visualizador)"
                                      : "Error publicando rates en el canal");
        }
        catch (Exception ex)
        {
            StatusText.Text = "Error al guardar: " + ex.Message;
        }
    }

    // ---------- t95: vigilante de caídas de las decks ----------
    private bool _restartingDeck;

    private static string CrashCodeHint(int exitCode) => (uint)exitCode switch
    {
        0xE06D7363 => " (excepción C++ sin capturar)",
        0xC0000005 => " (acceso a memoria inválido)",
        0xC00000FD => " (desbordamiento de pila)",
        0xC0000374 => " (memoria corrupta)",
        0xC0000409 => " (fallo de seguridad / abort)",
        1 => " (cerrado a la fuerza, p. ej. Administrador de tareas)",
        _ => ""
    };

    // t95: decks que no responden (cuelgue): se apunta cuándo empiezan y cuándo vuelven.
    private readonly long[] _deckHungSince = new long[3];
    /// <summary>t111: tras este tiempo sin responder, la deck se reinicia sola.</summary>
    private const long HangKillMs = 25_000;
    /// <summary>t111: preset con el que se colgó cada deck (no se vuelve a cargar al relanzarla).</summary>
    private readonly string?[] _hangKilledPreset = new string?[3];
    private bool _hangCheckRunning;

    private async void CheckDeckHangs()
    {
        if (_hangCheckRunning) return;
        _hangCheckRunning = true;
        try
        {
            foreach (var deck in new[] { 1, 2 })
            {
                var hwnd = _decks.HwndFor(deck);
                if (hwnd == IntPtr.Zero) { _deckHungSince[deck] = 0; continue; }
                var ok = await Task.Run(() => WindowSafe.IsResponsive(hwnd, 300));
                var now = Environment.TickCount64;
                if (!ok && _deckHungSince[deck] == 0)
                {
                    _deckHungSince[deck] = now;
                    MilkillaLog.Write($"deck {deck} no responde (cargando o colgada) · último preset: " +
                                      ((deck == 2 ? _settings.LastLoadedPresetName2 : _settings.LastLoadedPresetName) ?? "—"));
                }
                else if (!ok && _deckHungSince[deck] != 0 && now - _deckHungSince[deck] > HangKillMs)
                {
                    // t111: colgada de verdad (no solo compilando): cerrarla para que el vigilante de caídas la relance.
                    var last = (deck == 2 ? _settings.LastLoadedPresetName2 : _settings.LastLoadedPresetName) ?? "";
                    _hangKilledPreset[deck] = last;
                    _deckHungSince[deck] = 0;
                    var pid = deck == 2 ? _decks.Pid2 : _decks.Pid1;
                    MilkillaLog.Write($"deck {deck} colgada más de {HangKillMs / 1000} s con «{last}»: la cierro para relanzarla sin ese preset");
                    StatusText.Text = $"⚠ Deck {deck} colgada con «{last}». La reinicio (sin volver a cargar ese preset)…";
                    try { if (pid is int pp) System.Diagnostics.Process.GetProcessById(pp).Kill(); } catch { }
                }
                else if (ok && _deckHungSince[deck] != 0)
                {
                    MilkillaLog.Write($"deck {deck} vuelve a responder tras {(now - _deckHungSince[deck]) / 1000.0:0.0} s");
                    _deckHungSince[deck] = 0;
                }
            }
        }
        catch { }
        finally { _hangCheckRunning = false; }
    }

    private async void CheckDeckCrashes()
    {
        if (_restartingDeck || _decksStarting) return;
        List<DualDeckService.DeckCrash> crashes;
        try { crashes = _decks.PollCrashes(); } catch { return; }
        if (crashes.Count == 0) return;
        _restartingDeck = true;
        try
        {
            foreach (var c in crashes)
            {
                var code = "0x" + ((uint)c.ExitCode).ToString("X8");
                MilkillaLog.Write($"CAIDA deck {c.Deck} (pid {c.Pid}) con código {code}" + CrashCodeHint(c.ExitCode) +
                                  " · último preset: " + ((c.Deck == 2 ? _settings.LastLoadedPresetName2 : _settings.LastLoadedPresetName) ?? "—") +
                                  " · detalles en logs\\beatdrop.log");
                if (!_decks.AllowRestart(c.Deck))
                {
                    StatusText.Text = $"⚠ Deck {c.Deck} se ha caído otra vez ({code}): 3 caídas en un minuto, no la relanzo. Pulsa «Arrancar 2 decks».";
                    MilkillaLog.Write($"deck {c.Deck}: 3 caídas en un minuto, no se relanza");
                    continue;
                }
                StatusText.Text = $"⚠ Deck {c.Deck} se ha caído ({code}). Relanzando…";
                var w = _settings.MixOutputWidth > 0 ? _settings.MixOutputWidth : 1920;
                var h = _settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080;
                await _decks.EnsureDecksAsync(_settings.BeatDropPath, startMissing: true, renderW: w, renderH: h);
                var key = c.Deck == 2 ? _settings.LastLoadedPreset2 : _settings.LastLoadedPreset;
                var item = string.IsNullOrWhiteSpace(key) ? null : _library.FindByRelative(key!);
                // t111: si se reinició por colgarse con ese preset, no volver a cargarlo (se colgaría otra vez)
                var hungWith = _hangKilledPreset[c.Deck == 2 ? 2 : 1];
                _hangKilledPreset[c.Deck == 2 ? 2 : 1] = null;
                if (item is not null && !string.IsNullOrEmpty(hungWith) && string.Equals(item.Name, hungWith, StringComparison.OrdinalIgnoreCase))
                {
                    MilkillaLog.Write($"deck {c.Deck}: no recargo «{item.Name}» porque se colgó con él");
                    item = null;
                }
                MilkillaLog.Write($"deck {c.Deck} relanzada" + (item is not null ? ", recargo " + item.Name : ""));
                if (item is not null)
                    LoadPresetItemIntoBeatDrop(item, $"Deck {c.Deck} relanzada tras caída ({code}) → ", c.Deck);
                else
                    StatusText.Text = $"Deck {c.Deck} relanzada tras caída ({code}).";
                PushFxAll();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "No pude relanzar la deck: " + ex.Message;
            MilkillaLog.Write("ERROR relanzando deck: " + ex);
        }
        finally
        {
            _restartingDeck = false;
        }
    }

    private void RefreshBridgeStatus(bool push)
    {
        // Camino OSS: republica (si push) y refresca el banner con el estado del lector visualizador.
        if (push || _lastOss is null) PushOssRates();
        else ApplyOssBanner();
        PushFxAll(); // t91: refresca el canal de efectos (por si visualizador se reinició)
        CheckDeckCrashes(); // t95: relanzar una deck que se haya caído
        CheckDeckHangs();   // t95: apuntar en logs\panel.log si una deck deja de responder
        try
        {
            // t102: un deck medio fuera de la pantalla pinta en blanco lo de fuera (y la salida lo copia)
            // t93: solo recolocar decks embebidos; los sacados los mueve el usuario.
            var emb = _embedPanel?.CaptureState();
            var moved = _decks.KeepDecksOnScreen(
                keep1: emb is null || emb.Value.Embed1,
                keep2: emb is null || emb.Value.Embed2);
            if (moved is not null) StatusText.Text = moved;
        }
        catch { }
    }

    private void RefreshBridge_Click(object sender, RoutedEventArgs e)
    {
        RefreshBridgeStatus(push: true);
        StatusText.Text = BridgeStatusText?.Text ?? "";
    }

    private void BeatDropNext_Click(object sender, RoutedEventArgs e)
    {
        var r = BeatDropHotkeys.NextPresetSoft();
        StatusText.Text = r.Message;
    }

    private void BeatDropHard_Click(object sender, RoutedEventArgs e)
    {
        var r = BeatDropHotkeys.NextPresetHard();
        StatusText.Text = r.Message;
    }

    private void BeatDropPrev_Click(object sender, RoutedEventArgs e)
    {
        var r = BeatDropHotkeys.PrevPreset();
        StatusText.Text = r.Message;
    }

    private void ResetDeck1_Click(object sender, RoutedEventArgs e)
    {
        ApplyState(_deckDefaults);
        ScheduleSave();
        StatusText.Text = "Reset a defaults de barras Deck1. " + _defaultsSource;
    }

    private void ResetOne_Click(object sender, RoutedEventArgs e)
    {
        foreach (var b in _bars) b.Slider.Value = 1.0;
        ScheduleSave();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _saveTimer.Stop();
        SaveNow(auto: false);
    }


    // ---------- t90: vistas embebidas D1 / Mezcla / D2 ----------

    private void InitEmbeddedDecks()
    {
        try
        {
            if (EmbedStripHost is null) return;
            _embedPanel = new EmbeddedDecksPanel(this, _decks, () => _stripModes.CrossfadeCc);
            _embedPanel.OpenMixWindowRequested += () =>
            {
                try { OpenCrossfadeOutput_Click(this, new RoutedEventArgs()); } catch { }
            };
            _embedPanel.StateChanged += () => { try { PersistEmbedState(); } catch { }; };
            _embedPanel.ApplyMixWindowVisibility = SyncFloatingMixWindow;
            if (EmbedPreviewRow is not null && PrincipalContentRow is not null)
                _embedPanel.BindLayoutRows(EmbedPreviewRow, PrincipalContentRow);
            EmbedStripHost.Child = _embedPanel;
            _embedPanel.LoadState(_settings.EmbedDeck1, _settings.EmbedDeck2, _settings.EmbedMixInPanel);
            _embedPanel.SetViewMode(_settings.EmbedViewMode); // t112: 4:3 por defecto
        }
        catch (Exception ex)
        {
            try { StatusText.Text = "Vistas embebidas: " + ex.Message; } catch { }
        }
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            var onPrincipal = MainTabs?.SelectedIndex == 0;
            _embedPanel?.SetTabVisible(onPrincipal);
        }
        catch { }
    }

    // Mientras la mezcla está embebida, la ventana suelta «Milkilla» se oculta.
    // Sacar la vuelve a mostrar. No se cierra, para no perder Spout ni el estado.
    private void SyncFloatingMixWindow(bool mixEmbedded)
    {
        try
        {
            if (_crossfadeOut is null || !_crossfadeOut.IsLoaded) return;
            if (mixEmbedded)
            {
                if (_crossfadeOut.IsVisible) _crossfadeOut.Hide();
            }
            else if (!_crossfadeOut.IsVisible)
            {
                _crossfadeOut.Show();
                ApplyOutputPresentation();
            }
        }
        catch { }
    }

    private void PersistEmbedState()
    {
        if (_embedPanel is null) return;
        try
        {
            var s = _embedPanel.CaptureState();
            _settings.EmbedDeck1 = s.Embed1;
            _settings.EmbedDeck2 = s.Embed2;
            _settings.EmbedMixInPanel = s.ShowMix;
            _settings.EmbedViewMode = _embedPanel.ViewMode;
            AppSettingsStore.Save(_settings);
        }
        catch { }
    }
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try { CloseZonesForShutdown(); } catch { } // t112
        try { PersistEmbedState(); } catch { }
        FlushNotes(auto: true);
        _rotationTimer.Stop();
        _playlistSaveTimer.Stop();
        _deck2SaveTimer.Stop();
        TrySavePlaylists();
        try { DeckBarsStore.SaveDeck2(_deck2Rates); } catch { }
        ShutdownMidi();
        ShutdownClock();
        _saveTimer.Stop();
        SaveNow(auto: true);
        try { _milkillaSpout?.Dispose(); } catch { }
        _milkillaSpout = null;
        try { _embedPanel?.DisposePanel(); } catch { }
        _embedPanel = null;
        try { _crossfadeOut?.Close(); } catch { }
        _crossfadeOut = null;
    }

    /// <summary>Usado por App.DispatcherUnhandledException: no tumba la sesión en directo.</summary>
    public void ReportUnhandledException(Exception ex)
    {
        try
        {
            if (StatusText is not null)
                StatusText.Text = "Error (ver milkilla\\_tmp\\panel-errors.log): " + ex.Message;
        }
        catch { }
    }

    private void ShowLoadFailedWarnings()
    {
        var parts = new List<string>();
        if (PlaylistSheetsStore.LoadFailed) parts.Add("playlist-sheets.json dañado (no se sobrescribirá; copia .corrupt-*)");
        if (AppSettingsStore.LoadFailed) parts.Add("settings.json dañado (no se sobrescribirá)");
        if (MidiLearnService.LoadFailed) parts.Add("midi-map.json dañado (no se sobrescribirá)");
        if (parts.Count == 0) return;
        _loadFailedWarning = string.Join(" · ", parts);
        StatusText.Text = "⚠ " + _loadFailedWarning;
    }

    private void ScheduleSavePlaylists()
    {
        if (PlaylistSheetsStore.LoadFailed) return;
        _playlistSaveTimer.Stop();
        _playlistSaveTimer.Start();
    }

    private void TrySavePlaylists()
    {
        if (PlaylistSheetsStore.LoadFailed) return;
        try { PlaylistSheetsStore.Save(_playlists); } catch { }
    }

    // ========== Hojas / cola / tiempo de cambio ==========

    private void InitPlaylistsAndRotation()
    {
        _playlists = PlaylistSheetsStore.LoadOrDefault();
        BuildGroupPalette();
        // Sincronizar transición del fader H si strip-modes ya tiene valor
        try
        {
            // Preferir valor ya guardado en strip-modes; si no, el de playlist-sheets
            if (_stripModes.TransitionCc > 0)
                _playlists.TransitionSeconds = _stripModes.TransitionSeconds;
            else
                _stripModes.TransitionSeconds = _playlists.TransitionSeconds;
        }
        catch { }

        _playlistsUiLoading = true;
        try
        {
            BuildChangeIntervalCombo();
            if (PadsUseSheetCheck is not null)
                PadsUseSheetCheck.IsChecked = _playlists.PadsUseActiveSheet;
            RebuildSheetTabs();
            UpdateQueueSummary();
        }
        finally { _playlistsUiLoading = false; }

        _rotationTimer.Tick += (_, _) => OnRotationTick();
        ApplyChangeInterval(restartTimer: true, writeIni: true, sendLock: false);
        ApplyQueueOrdinalsToVisible();
        if (PresetList.ItemsSource is not null)
        {
            // refrescar labels +
            var keep = SelectedPreset()?.RelativeKey;
            RefreshLibraryUi(keep);
        }
    }

    private void BuildChangeIntervalCombo()
    {
        // t114: «Cambio» = cambio automático de cada deck (D1 y D2, tiempos distintos). Ver MainWindow.BarTools.cs.
        FillAutoCombo(ChangeIntervalCombo, 1);
        FillAutoCombo(ChangeInterval2Combo, 2);
    }

    private void ChangeInterval_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _playlistsUiLoading || _autoUiSync) return;
        if (sender is not ComboBox cb || cb.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        SetAutoFromTag(cb == ChangeInterval2Combo ? 2 : 1, tag);
    }

    /// <summary>
    /// Gobierna la rotación del panel y intenta parar el slideshow del visualizador.
    /// Causa del salto automático: beatdrop.ini fTimeBetweenPresets≈5 + rand≈21 y sin lock.
    /// </summary>
    private void ApplyChangeInterval(bool restartTimer, bool writeIni, bool sendLock)
    {
        var sec = _playlists.ChangeIntervalSeconds;
        if (restartTimer)
        {
            _rotationTimer.Stop();
            if (sec > 0 && _playlists.RotationQueue.Count > 0)
            {
                _rotationTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, sec));
                _rotationTimer.Start();
            }
        }

        var msgs = new List<string>();
        if (writeIni)
        {
            // t113: el slideshow interno del visualizador se queda siempre parado (99999 s). Antes, con «cada 60 s»,
            // el deck 2 cambiaba solo a presets al azar de toda la carpeta con fundidos de 14 s (doble preset en la GPU).
            // Los cambios automáticos los hace el panel: la cola (deck 1) y Auto 1 / Auto 2.
            var r = BeatDropIniService.ApplyChangeInterval(_settings, 0);
            msgs.Add(r.Ok ? "ini ok" : "ini: " + r.Message);
        }
        if (sendLock && sec <= 0)
        {
            var lockR = BeatDropHotkeys.TogglePresetLock();
            msgs.Add(lockR.Ok ? "Scroll Lock enviado (puede que haya que pulsar otra vez si ya estaba bloqueado)" : lockR.Message);
        }

        // t114: el «Cambio» de cada deck lo gestiona el auto (BarTools). Aquí solo se avisa si el ini falló.
        if (msgs.Any(m => !m.StartsWith("ini ok", StringComparison.Ordinal)))
            StatusText.Text = string.Join(" · ", msgs);
    }

    private static string FormatInterval(double sec) =>
        sec < 60 ? sec.ToString("0") + " s" :
        sec < 120 ? "1 min" :
        (sec / 60.0).ToString("0") + " min";

    private void PresetLock_Click(object sender, RoutedEventArgs e)
    {
        var r = BeatDropHotkeys.TogglePresetLock();
        StatusText.Text = r.Message + "  (Scroll Lock = bloquear/desbloquear el cambio automático interno del visualizador)";
    }

    private void OnRotationTick()
    {
        if (_playlists.ChangeIntervalSeconds <= 0) { _rotationTimer.Stop(); return; }
        if (_playlists.AutoBars1 > 0) return; // t113: Auto 1 manda en el deck 1
        if (_playlists.RotationQueue.Count == 0) return;
        var key = PlaylistSheetsStore.AdvanceQueue(_playlists);
        if (key is null) return;
        ScheduleSavePlaylists();
        UpdateQueueSummary();
        var item = _library.FindByRelative(key);
        if (item is null)
        {
            StatusText.Text = "Cola: no encuentro " + key + " en la biblioteca.";
            return;
        }
        // Seleccionar y cargar
        var inVisible = _visible.FirstOrDefault(p => p.RelativeKey.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (inVisible is not null)
        {
            PresetList.SelectedItem = inVisible;
            PresetList.ScrollIntoView(inVisible);
        }
        LoadPresetItemIntoBeatDrop(item, "Rotación → ");
    }

    private void ApplyQueueOrdinalsToVisible()
    {
        foreach (var p in _visible)
            p.QueueOrdinal = PlaylistSheetsStore.QueueOrdinal(_playlists, p.RelativeKey);
    }

    private void UpdateQueueSummary()
    {
        if (QueueSummaryText is null) return;
        if (_playlists.RotationQueue.Count == 0)
        {
            QueueSummaryText.Text = "Cola: (vacía) — pulsa + a la izquierda de un preset";
            return;
        }
        var parts = new List<string>();
        for (var i = 0; i < _playlists.RotationQueue.Count; i++)
        {
            var key = _playlists.RotationQueue[i];
            var name = _library.FindByRelative(key)?.Name ?? System.IO.Path.GetFileName(key);
            var mark = i == _playlists.RotationIndex ? "►" : "";
            parts.Add(mark + (i + 1) + "." + Trunc(name, 18));
            if (parts.Count >= 6 && _playlists.RotationQueue.Count > 6)
            {
                parts.Add("…+" + (_playlists.RotationQueue.Count - 6));
                break;
            }
        }
        QueueSummaryText.Text = "Cola (" + _playlists.RotationQueue.Count + "): " + string.Join(" → ", parts);
    }

    private static string Trunc(string s, int n) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..(n - 1)] + "…");

    private void QueueToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not PresetItem p) return;
        e.Handled = true;
        PlaylistSheetsStore.ToggleQueue(_playlists, p.RelativeKey);
        ScheduleSavePlaylists();
        var keep = p.RelativeKey;
        RefreshLibraryUi(keep);
        UpdateQueueSummary();
        // Reiniciar timer si hace falta
        ApplyChangeInterval(restartTimer: true, writeIni: false, sendLock: false);
        var ord = PlaylistSheetsStore.QueueOrdinal(_playlists, p.RelativeKey);
        StatusText.Text = ord is int n
            ? $"Cola: #{n} ← {p.Name}"
            : $"Cola: quitado {p.Name} (renumerado)";
    }

    // ----- Hojas -----

    private void RebuildSheetTabs()
    {
        if (SheetTabsPanel is null) return;
        SheetTabsPanel.Children.Clear();
        _sheetTabButtons.Clear();
        var num = 0;
        foreach (var sh in _playlists.Sheets)
        {
            num++;
            var empty = sh.IsEmpty;
            var b = new Button
            {
                Content = num + " · " + sh.Name,
                Tag = sh.Id,
                Style = (Style)FindResource("DarkButton"),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11,
                Opacity = empty ? 0.55 : 1.0,
                ToolTip = $"Hoja {num} (Scene {num} del mando): «{sh.Name}»" + (empty ? " · vacía" : "") +
                          "\nClic = activarla · doble clic = renombrar · arrastrar = cambiar de sitio o guardar en el cajón · clic derecho = vaciar, borrar, mover, guardar/cargar del archivo"
            };
            b.Click += SheetTab_Click;
            b.MouseDoubleClick += SheetTab_MouseDoubleClick;
            b.MouseRightButtonUp += SheetTab_RightClick; // t114: gestionar hojas
            WireSheetTab(b); // t127: arrastrar hojas
            // resaltar activa
            if (sh.Id.Equals(_playlists.ActiveSheetId, StringComparison.OrdinalIgnoreCase))
            {
                b.Background = new SolidColorBrush(Color.FromRgb(0x2E, 0x6B, 0x45));
                b.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0xC7, 0x6A));
            }
            SheetTabsPanel.Children.Add(b);
            _sheetTabButtons.Add(b);
        }
        RebuildPackDrawer(); // t127
        RebuildSheetMatrix();
    }


    // ---------- t75: hojas por MIDI ----------

    private void SelectSheetRelative(int delta, string prefix)
    {
        if (_playlists.Sheets.Count == 0) { StatusText.Text = prefix + "No hay hojas."; return; }
        var idx = _playlists.Sheets.FindIndex(s => s.Id.Equals(_playlists.ActiveSheetId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;
        idx = (idx + delta) % _playlists.Sheets.Count;
        if (idx < 0) idx += _playlists.Sheets.Count;
        SelectSheetById(_playlists.Sheets[idx].Id, prefix);
    }

    private void SelectSheetByNumber(int oneBased, string prefix)
    {
        if (oneBased < 1 || oneBased > _playlists.Sheets.Count)
        {
            StatusText.Text = prefix + "Hoja " + oneBased + " no existe (hay " + _playlists.Sheets.Count + ").";
            return;
        }
        SelectSheetById(_playlists.Sheets[oneBased - 1].Id, prefix);
    }

    private void SelectSheetById(string id, string prefix)
    {
        _playlists.ActiveSheetId = id;
        ScheduleSavePlaylists();
        RebuildSheetTabs();
        try { RefreshMandoLeds(); } catch { }
        var name = PlaylistSheetsStore.ActiveSheet(_playlists)?.Name ?? id;
        StatusText.Text = prefix + "Hoja activa: " + name;
    }

    private void SheetTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        SelectSheetById(id, "");
    }

    private void LibraryMultiSelect_Changed(object sender, RoutedEventArgs e)
    {
        if (PresetList is null) return;
        var multi = LibraryMultiSelectToggle?.IsChecked == true;
        PresetList.SelectionMode = multi ? SelectionMode.Extended : SelectionMode.Single;
        if (SelectionHint is not null)
        {
            SelectionHint.Text = multi
                ? "Modo Multi ON: Ctrl/Shift+clic. Usa -> Hoja todos o + Anadir seleccionados. Cargar/doble clic = deck (primario)."
                : "Multi = varios presets. -> Hoja todos crea hoja con nombre. Arrastra / doble clic / Cargar = deck.";
        }
        StatusText.Text = multi ? "Seleccion multiple ON." : "Seleccion multiple OFF.";
    }

    private void SheetTab_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        e.Handled = true;
        var sh = PlaylistSheetsStore.FindSheet(_playlists, id);
        if (sh is null) return;
        var name = SheetNameDialog.Ask(this, "Renombrar hoja", sh.Name, "Nuevo nombre para la hoja:");
        if (string.IsNullOrWhiteSpace(name)) return;
        sh.Name = name.Trim();
        ScheduleSavePlaylists();
        RebuildSheetTabs();
        StatusText.Text = "Hoja renombrada: " + sh.Name;
    }

    private void LoadAllSelectedToSheet_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedPresets();
        if (selected.Count == 0)
        {
            StatusText.Text = "Selecciona presets (activa Multi y marca varios) para crear una hoja.";
            return;
        }

        var defaultName = "Sesion " + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        var name = SheetNameDialog.Ask(
            this,
            "Cargar en una hoja todos",
            defaultName,
            "Nombre de la hoja nueva (" + selected.Count + " preset(s); caben 32 en las 4 columnas de la izquierda). Va a la primera hoja vacía de las 8.");
        if (string.IsNullOrWhiteSpace(name)) { StatusText.Text = "Cancelado."; return; }

        var sh = new PlaylistSheet { Name = name.Trim() };
        // t114: solo las columnas A–D son de .milk (32 casillas)
        var take = selected.Take(PlaylistSheet.MilkSlots).ToList();
        foreach (var t in take)
            PlaylistSheetsStore.AddToFirstFree(sh, t.RelativeKey);

        var pos = PlaylistSheetsStore.PlaceSheet(_playlists, sh); // t114: en la primera hoja vacía de las 8
        ScheduleSavePlaylists();
        RebuildSheetTabs();

        var extra = selected.Count > PlaylistSheet.MilkSlots
            ? " (solo los " + PlaylistSheet.MilkSlots + " primeros; habia " + selected.Count + ")."
            : ".";
        StatusText.Text = "Hoja " + (pos + 1) + " '" + sh.Name + "' creada con " + take.Count + " presets" + extra;
    }

    private void NewSheet_Click(object sender, RoutedEventArgs e)
    {
        var free = _playlists.Sheets.FindIndex(x => x.IsEmpty);
        var suggested = "Hoja " + (free >= 0 ? free + 1 : _playlists.Sheets.Count + 1);
        var name = SheetNameDialog.Ask(this, "Nueva hoja", suggested, "Nombre de la hoja nueva (vacia):") ?? suggested;
        if (string.IsNullOrWhiteSpace(name)) name = suggested;
        var sh = new PlaylistSheet { Name = name.Trim() };
        var pos = PlaylistSheetsStore.PlaceSheet(_playlists, sh); // t114: siempre 8 hojas
        ScheduleSavePlaylists();
        RebuildSheetTabs();
        StatusText.Text = $"Nueva hoja {pos + 1}: {sh.Name}" + (free < 0 ? " (no había hojas vacías: la que estaba pasó al archivo)" : "");
    }

    private void PadsUseSheet_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _playlistsUiLoading) return;
        _playlists.PadsUseActiveSheet = PadsUseSheetCheck?.IsChecked == true;
        ScheduleSavePlaylists();
    }

    private void AddSelectedToSheet_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedPresets();
        if (selected.Count == 0) { StatusText.Text = "Selecciona uno o mas presets para anadir a la hoja."; return; }
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) { StatusText.Text = "No hay hoja activa."; return; }
        var added = 0;
        var skipped = 0;
        foreach (var p in selected)
        {
            if (sh.Slots.Any(s => !string.IsNullOrWhiteSpace(s) &&
                                  s!.Equals(p.RelativeKey, StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }
            var idx = PlaylistSheetsStore.AddToFirstFree(sh, p.RelativeKey);
            if (idx < 0)
            {
                StatusText.Text = "Hoja llena tras anadir " + added + " (32 casillas de .milk en A–D; E–H son presets de barras).";
                break;
            }
            added++;
        }
        if (added > 0)
        {
            ScheduleSavePlaylists();
            RebuildSheetMatrix();
        }
        StatusText.Text = added == 0 && skipped > 0
            ? "Nada nuevo: ya estaban en la hoja activa."
            : "Anadidos " + added + " a la hoja activa" + (skipped > 0 ? " (" + skipped + " ya estaban)." : ".");
    }

    private void ClearSheet_Click(object sender, RoutedEventArgs e)
    {
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return;
        var ask = MessageBox.Show(
            "¿Vaciar todas las casillas de «" + sh.Name + "»?",
            "Vaciar hoja",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;
        for (var i = 0; i < sh.Slots.Count; i++) sh.Slots[i] = null;
        ScheduleSavePlaylists();
        RebuildSheetMatrix();
        StatusText.Text = "Hoja vaciada: " + sh.Name;
    }


    // ========== t96b: miniaturas de la hoja ==========
    private readonly int[] _sheetThumbGen = new int[3];

    /// <summary>Tras cargar un preset en un deck, espera a que se esté dibujando y captura su miniatura
    /// en segundo plano (no bloquea la UI). Si mientras tanto se carga otro preset en ese deck, se descarta.</summary>
    private void ScheduleSheetThumb(int deck, string relativeKey)
    {
        if (deck is not (1 or 2) || string.IsNullOrWhiteSpace(relativeKey)) return;
        var gen = ++_sheetThumbGen[deck];
        _ = CaptureSheetThumbLaterAsync(deck, relativeKey, gen);
    }

    private async Task CaptureSheetThumbLaterAsync(int deck, string relativeKey, int gen)
    {
        // Esperas crecientes: el preset puede tardar en aparecer (transición, compilación de shaders).
        foreach (var delay in new[] { 2500, 2500, 3500 })
        {
            await Task.Delay(delay).ConfigureAwait(true);
            if (gen != _sheetThumbGen[deck]) return;
            var current = deck == 2 ? _decks.PresetKey2 : _decks.PresetKey1;
            if (!string.Equals(current, relativeKey, StringComparison.OrdinalIgnoreCase)) return;
            var hwnd = deck == 2 ? _decks.Hwnd2 : _decks.Hwnd1;
            if (hwnd == IntPtr.Zero) continue;
            SheetThumbCache.CaptureResult res;
            try { res = await Task.Run(() => SheetThumbCache.CaptureAndSave(hwnd, relativeKey)).ConfigureAwait(true); }
            catch (Exception ex) { res = new SheetThumbCache.CaptureResult { Detail = ex.Message }; }
            if (gen != _sheetThumbGen[deck]) return;
            if (res.Saved)
            {
                MilkillaLog.Write($"miniatura hoja deck {deck} «{relativeKey}» con {res.Method} ({res.Detail})");
                try { RebuildSheetMatrix(); } catch { }
                return;
            }
            if (res.Detail.Contains("negra") || res.Detail.Contains("ocupado")) continue;
        }
        MilkillaLog.Write($"miniatura hoja deck {deck} «{relativeKey}»: no capturada");
    }

    /// <summary>Al abrir el panel, si ya hay un preset en un deck, captura su miniatura una vez.</summary>
    private void ScheduleStartupSheetThumbs()
    {
        try
        {
            var k1 = _decks.PresetKey1 ?? _settings.LastLoadedPreset ?? _library.LastLoadedRelative;
            var k2 = _decks.PresetKey2 ?? _settings.LastLoadedPreset2;
            if (!string.IsNullOrWhiteSpace(k1)) ScheduleSheetThumb(1, k1!);
            if (!string.IsNullOrWhiteSpace(k2)) ScheduleSheetThumb(2, k2!);
        }
        catch { }
    }

    private void RebuildSheetMatrix()
    {
        if (SheetMatrixPanel is null) return;
        SheetMatrixPanel.Children.Clear();
        EnsureGroupSelectionSheet();
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (SheetMatrixTitle is not null)
            SheetMatrixTitle.Text = sh is null
                ? "Sin hoja"
                : $"«{sh.Name}» · izquierda .milk: clic = reproducir · vacía+selección = colocar · arrastrar = mover · derecho = vaciar  ·  abajo a la derecha: transiciones 1–16 (clic = entra / vuelve, SHIFT = deck 2, derecho = guardar ahí tus barras) · arriba a la derecha: luces y parejas de la hoja";
        if (sh is null) return;

        // UniformGrid fills row-major visually; we want display as rows of the pad matrix
        // Pad layout: row 0 = top. Slot index = col*8+row. For visual grid Cells[r,c] = slot col*8+row
        for (var row = 0; row < 8; row++)
        for (var col = 0; col < 8; col++)
        {
            if (PlaylistSheet.IsBarCol(col))
            {
                // t114: las 4 columnas de la derecha son presets de barras (t115: solo el 4×4 de abajo, 1–16)
                if (PlaylistSheet.BarIndexOf(col, row) < PlaylistSheet.BarPresetUsed)
                    SheetMatrixPanel.Children.Add(BuildBarPresetCell(sh, col, row));
                else
                    SheetMatrixPanel.Children.Add(BuildUpperCell(PlaylistSheet.BarIndexOf(col, row))); // t126: luces y momentos
                continue;
            }
            var idx = PlaylistSheet.IndexOf(col, row);
            var key = idx < sh.Slots.Count ? sh.Slots[idx] : null;
            var name = string.IsNullOrWhiteSpace(key)
                ? ""
                : (_library.FindByRelative(key)?.Name ?? System.IO.Path.GetFileName(key) ?? "");
            var content = new TextBlock
            {
                Text = string.IsNullOrEmpty(name) ? "·" : ShortCellName(name),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center,
                FontSize = 8.5,
                LineHeight = 11,
                MaxHeight = 44
            };
            var btn = new Button
            {
                Content = content,
                Tag = idx,
                Margin = new Thickness(1),
                Padding = new Thickness(1),
                FontSize = 9,
                AllowDrop = true,
                Background = string.IsNullOrEmpty(key)
                    ? new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x24))
                    : new SolidColorBrush(Color.FromRgb(0x2A, 0x3A, 0x55)),
                Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x4C)),
                ToolTip = string.IsNullOrEmpty(key)
                    ? $"Vacío (col {col + 1}, fila {row + 1})"
                    : $"{name}\n{key}\nClic: reemplazar · Derecho: vaciar"
            };
            try
            {
                var thumb = string.IsNullOrWhiteSpace(key) ? null : SheetThumbCache.TryGetImage(key);
                StyleSheetCell(btn, content, sh, idx, key, thumb);
            }
            catch (Exception ex)
            {
                try { MilkillaLog.Write("casilla hoja " + idx + ": " + ex.Message); } catch { }
                try { btn.Content = content; } catch { }
            }
            if (IsActiveKey(key) && !string.IsNullOrWhiteSpace(key))
                btn.ToolTip = "▶ ACTIVO (en uso en un deck)\n" + btn.ToolTip;
            btn.Click += SheetCell_Click;
            btn.MouseRightButtonUp += SheetCell_RightClick;
            btn.PreviewMouseLeftButtonDown += SheetCell_PreviewMouseLeftButtonDown;
            btn.PreviewMouseMove += SheetCell_PreviewMouseMove;
            btn.DragOver += SheetCell_DragOver;
            btn.Drop += SheetCell_Drop;
            SheetMatrixPanel.Children.Add(btn);
        }
        try { RefreshMandoLeds(force: false); } catch { }
    }

    private void SheetCell_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressCellClick) { _suppressCellClick = false; return; }
        if (sender is not Button b || b.Tag is not int idx) return;
        if (GroupSelectMode || (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            ToggleGroupSelection(idx);
            return;
        }
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return;
        var key = sh.Slots[idx];
        // Casilla con preset → reproducir (activo se ilumina). Vacía + selección en lista → colocar.
        // Arrastrar desde la lista sigue colocando/reemplazando sin cargar.
        if (!string.IsNullOrWhiteSpace(key))
        {
            var item = _library.FindByRelative(key);
            if (item is not null) LoadPresetItemIntoBeatDrop(item, "Hoja → ");
            else StatusText.Text = "Casilla con clave desconocida: " + key;
            return;
        }
        var p = SelectedPreset();
        if (p is null)
        {
            StatusText.Text = "Casilla vacía: selecciona un preset en la lista y haz clic, o arrástralo aquí.";
            return;
        }
        sh.Slots[idx] = p.RelativeKey;
        ScheduleSavePlaylists();
        RebuildSheetMatrix();
        var (col, row) = PlaylistSheet.FromIndex(idx);
        StatusText.Text = $"Casilla col {col + 1} fila {row + 1} ← {p.Name}";
    }

    private void SheetCell_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button b || b.Tag is not int idx) return;
        e.Handled = true;
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return;
        sh.Slots[idx] = null;
        ScheduleSavePlaylists();
        RebuildSheetMatrix();
    }

    /// <summary>
    /// Pad de la Matrix Page 1 del mando (notas 0–63) → casilla de la hoja activa.
    /// Correspondencia (plantilla el programa del mando):
    ///   fila física 1 (arriba) = notas 56–63 … fila 8 (abajo) = notas 0–7; col A–H = note % 8.
    ///   En la matriz del panel (fila 0 = arriba): visualRow = 7 − (note/8), col = note%8,
    ///   índice column-major = col*8 + visualRow.
    /// </summary>
    internal bool TryLoadSheetPad(int note)
    {
        if (!_playlists.PadsUseActiveSheet) return false;
        if (note < 0 || note > 63) return false;
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return false;

        // note/8: 0 = fila física de abajo (Mando fila 8), 7 = fila de arriba (Mando fila 1)
        var mandoRowFromBottom = note / 8;
        var visualRow = 7 - mandoRowFromBottom; // 0 = arriba en la UI
        var col = note % 8;
        var idx = PlaylistSheet.IndexOf(col, visualRow);
        var mandoFila = 8 - mandoRowFromBottom; // 1 = arriba … 8 = abajo (como en docs)
        if (PlaylistSheet.IsBarCol(col))
            return TryBarPresetPad(sh, PlaylistSheet.BarIndexOf(col, visualRow)); // t114: columnas E–H = presets de barras (t115: 1–16 abajo)
        var key = sh.Slots[idx];
        if (string.IsNullOrWhiteSpace(key))
        {
            StatusText.Text = $"Pad nota {note} (Mando fila {mandoFila} col {(char)('A' + col)}): casilla vacía en «{sh.Name}»";
            return true; // consumido (pad de hoja sin preset)
        }
        var item = _library.FindByRelative(key);
        if (item is null)
        {
            StatusText.Text = $"Pad nota {note}: no encuentro {key}";
            return true;
        }
        OnPresetPadPlayed(note); // t130
        LoadPresetItemIntoBeatDrop(item, $"Pad mando {mandoFila}{(char)('A' + col)} / hoja «{sh.Name}» → ");
        return true;
    }

    /// <summary>Llamado desde MIDI cuando cambia el fader H (tiempo de transición).</summary>
    internal void OnTransitionTimeChangedFromStrip(double seconds)
    {
        _playlists.TransitionSeconds = Math.Clamp(seconds, 1, 60);
        ScheduleSavePlaylists();
        StatusText.Text = PairTimeText(); // t127: antes escribía el fundido interno de BeatDrop, que el panel no usa (carga siempre a 0 s)
    }

    // ---------- Arrastrar y soltar: biblioteca → matriz, casilla → casilla ----------

    private const string DragFormatLibrary = "MilkillaLibraryPreset";
    private const string DragFormatSheetCell = "MilkillaSheetCell";
    private Point? _dragStart;
    private object? _dragSource;
    private bool _suppressCellClick;

    private static string ShortCellName(string name)
    {
        var n = name ?? "";
        if (n.EndsWith(".milk", StringComparison.OrdinalIgnoreCase)) n = n[..^5];
        n = n.Replace('_', ' ').Trim();
        // El prefijo común «Guerrilla» ocupa sitio y no distingue un preset de otro.
        if (n.StartsWith("Guerrilla ", StringComparison.OrdinalIgnoreCase))
            n = n["Guerrilla ".Length..].TrimStart(' ', '-', '–');
        else if (n.StartsWith("Guerrilla-", StringComparison.OrdinalIgnoreCase))
            n = n["Guerrilla-".Length..].TrimStart(' ', '-', '–');
        return n;
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private static bool MovedEnough(Point start, Point now) =>
        Math.Abs(now.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(now.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private void PresetList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        if (FindAncestor<Button>(src) is not null) { _dragStart = null; return; } // botón + de la cola
        var item = FindAncestor<ListBoxItem>(src);
        _dragStart = item is null ? null : e.GetPosition(null);
        _dragSource = item?.DataContext;
    }

    private void PresetList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        if (_dragSource is not PresetItem p) return;
        if (!MovedEnough(start, e.GetPosition(null))) return;
        _dragStart = null;
        var data = new DataObject();
        data.SetData(DragFormatLibrary, p.RelativeKey);
        DragDrop.DoDragDrop(PresetList, data, DragDropEffects.Copy);
    }

    private void SheetCell_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _suppressCellClick = false;
        if (sender is not Button b || b.Tag is not int idx) return;
        if (GroupSelectMode || (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _dragStart = null;
            _dragSource = null;
            return;
        }
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        var has = sh is not null && idx < sh.Slots.Count && !string.IsNullOrWhiteSpace(sh.Slots[idx]);
        _dragStart = has ? e.GetPosition(null) : null;
        _dragSource = has ? idx : null;
    }

    private void SheetCell_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        if (_dragSource is not int idx) return;
        if (!MovedEnough(start, e.GetPosition(null))) return;
        _dragStart = null;
        _suppressCellClick = true;
        var data = new DataObject();
        data.SetData(DragFormatSheetCell, idx);
        DragDrop.DoDragDrop((Button)sender, data, DragDropEffects.Move);
    }

    private void SheetCell_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragFormatLibrary) ? DragDropEffects.Copy
            : e.Data.GetDataPresent(DragFormatSheetCell) || e.Data.GetDataPresent(DragFormatSheet) ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void SheetCell_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DragFormatSheet) is string sheetId) { DropSheetAt(sheetId, ActiveSheetIndex()); return; } // t127: una hoja entera
        if (sender is not Button b || b.Tag is not int target) return;
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return;
        var (tcol, trow) = PlaylistSheet.FromIndex(target);

        if (e.Data.GetDataPresent(DragFormatLibrary) && e.Data.GetData(DragFormatLibrary) is string key)
        {
            sh.Slots[target] = key;
            ScheduleSavePlaylists();
            RebuildSheetMatrix();
            var nm = _library.FindByRelative(key)?.Name ?? key;
            StatusText.Text = $"«{sh.Name}» col {tcol + 1} fila {trow + 1} ← {nm}";
            return;
        }

        if (e.Data.GetDataPresent(DragFormatSheetCell) && e.Data.GetData(DragFormatSheetCell) is int from)
        {
            if (from == target) return;
            var tmp = sh.Slots[target];
            sh.Slots[target] = sh.Slots[from];
            sh.Slots[from] = tmp; // si el destino estaba vacío, equivale a mover
            // t64: el color de grupo viaja con la casilla
            if (from < sh.Colors.Count && target < sh.Colors.Count)
            {
                var tmpC = sh.Colors[target];
                sh.Colors[target] = sh.Colors[from];
                sh.Colors[from] = tmpC;
            }
            _groupSelection.Clear();
            ScheduleSavePlaylists();
            RebuildSheetMatrix();
            var (fcol, frow) = PlaylistSheet.FromIndex(from);
            StatusText.Text = string.IsNullOrWhiteSpace(tmp)
                ? $"Movido col {fcol + 1} fila {frow + 1} → col {tcol + 1} fila {trow + 1}"
                : $"Intercambiadas col {fcol + 1} fila {frow + 1} ↔ col {tcol + 1} fila {trow + 1}";
        }
    }

    // ---------- t63: preset activo (el cargado en el visualizador desde el panel) ----------

    /// <summary>Clave del preset activo: el último cargado correctamente por el panel («En uso»).</summary>
    private string? ActivePresetKey =>
        !string.IsNullOrWhiteSpace(_settings.LastLoadedPreset) ? _settings.LastLoadedPreset
        : _library.LastLoadedRelative;

    private string? ActivePresetKey2 =>
        !string.IsNullOrWhiteSpace(_settings.LastLoadedPreset2) ? _settings.LastLoadedPreset2
        : _decks.PresetKey2;

    private bool IsActiveKey(string? key)
    {
        var a = ActivePresetKey;
        return !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(a) &&
               string.Equals(key, a, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsActiveKey2(string? key)
    {
        var a = ActivePresetKey2;
        return !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(a) &&
               string.Equals(key, a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Marca IsActive / IsActiveDeck2 y repinta. Llamar tras cada carga.</summary>
    private void RefreshActivePresetHighlight()
    {
        foreach (var p in _library.All)
        {
            p.IsActive = IsActiveKey(p.RelativeKey);
            p.IsActiveDeck2 = IsActiveKey2(p.RelativeKey);
        }
        if (PresetList?.ItemsSource is not null)
            PresetList.Items.Refresh();
        RebuildSheetMatrix();
        try { RefreshMandoLeds(force: true); } catch { }
        try { _crossfadeOut?.SetCrossfadeCc(_stripModes.CrossfadeCc); } catch { }
    }

    // ---------- Dual deck / fundido / Shift→deck2 ----------

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// Shift físico del teclado, aunque el panel no tenga el foco.
    /// Keyboard.Modifiers de WPF se queda atrás si otra ventana (visualizador, grabador) está delante.
    /// El SHIFT del mando no manda MIDI, así que no se puede leer aquí.
    /// </summary>
    private static bool IsShiftDown()
    {
        const int VK_SHIFT = 0x10;
        const int VK_LSHIFT = 0xA0;
        const int VK_RSHIFT = 0xA1;
        if ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0) return true;
        if ((GetAsyncKeyState(VK_LSHIFT) & 0x8000) != 0) return true;
        if ((GetAsyncKeyState(VK_RSHIFT) & 0x8000) != 0) return true;
        return (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
    }

    private int TargetDeck()
    {
        if (_mandoDeck2Hold) return 2;
        if (ForceDeck2Toggle?.IsChecked == true) return 2;
        if (_midiShiftSnapshot) return 2;
        if (IsShiftDown()) return 2;
        try { if (_mandoHidShift.ShiftDown) return 2; } catch { }
        return 1;
    }

    private void UpdateDeckTargetHint()
    {
        if (DeckTargetHint is null) return;
        DeckTargetHint.Text = TargetDeck() == 2 ? "→ Deck 2" : "";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl)
            UpdateDeckTargetHint();
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift)
            UpdateDeckTargetHint();
    }


    // ---------- t72: ocultar textos de BeatDrop (por defecto) ----------

    private bool _beatDropTextsUiLoading;
    /// <summary>Decks (hwnd) que el panel ya ha puesto en el estado deseado en esta sesión.</summary>
    private readonly HashSet<IntPtr> _beatDropTextsSynced = new();

    /// <summary>
    /// Aplica «ocultar textos BeatDrop»: escribe el ini (para próximos arranques de BeatDrop) y manda F4
    /// (show/hide preset info) a cada deck que esté en el estado contrario. También apaga «Press F1 for help» y fps en el ini.
    /// </summary>
    private string ApplyBeatDropTextsOption(bool hide, bool includeRunning)
    {
        var notes = new List<string>();
        try
        {
            var prevInfo = BeatDropIniService.SetBool(_settings, "bShowPresetInfo", !hide);
            BeatDropIniService.SetBool(_settings, "bShowPressF1ForHelp", !hide);
            BeatDropIniService.SetBool(_settings, "show_press_f1_msg", !hide);
            if (hide)
            {
                BeatDropIniService.SetBool(_settings, "bShowSongTitle", false);
                BeatDropIniService.SetBool(_settings, "bEnableLyrics", false);
            }
            if (hide) BeatDropIniService.SetBool(_settings, "bShowFPS", false);
            notes.Add(hide ? "beatdrop.ini: textos ocultos para próximos arranques" : "beatdrop.ini: textos visibles para próximos arranques");

            if (includeRunning)
            {
                _decks.RefreshFromRunning();
                var sent = 0;
                foreach (var h in new[] { _decks.Hwnd1, _decks.Hwnd2 })
                {
                    if (h == IntPtr.Zero) continue;
                    // Si el ini ya estaba en el estado deseado, las instancias arrancadas después ya lo tienen.
                    // Solo alternamos si el ini estaba en el estado contrario (instancia arrancada antes del cambio).
                    var wasVisible = prevInfo ?? true;
                    var needToggle = hide ? wasVisible : !wasVisible;
                    var startedByPanel = _decks.StartedByPanelPids.Contains(_decks.PidOfHwnd(h));
                    if (needToggle && !startedByPanel && BeatDropHotkeys.PostKeyTo(h, BeatDropHotkeys.VK_F4)) sent++;
                    _beatDropTextsSynced.Add(h);
                }
                if (sent > 0) notes.Add($"F4 enviado a {sent} deck(s) en marcha");
            }
        }
        catch (Exception ex)
        {
            notes.Add("error: " + ex.Message);
        }
        return string.Join(" · ", notes);
    }

    private void HideBeatDropTexts_Changed(object sender, RoutedEventArgs e)
    {
        // Se dispara también al cargar el XAML (IsChecked="True"), antes de que exista la ventana.
        if (_beatDropTextsUiLoading || !IsInitialized || StatusText is null) return;
        var hide = HideBeatDropTextsCheck?.IsChecked == true;
        _settings.HideBeatDropTexts = hide;
        try { AppSettingsStore.Save(_settings); } catch { }
        var note = ApplyBeatDropTextsOption(hide, includeRunning: true);
        _crossfadeOut?.SetBeatDropTextsVisible(!hide);
        StatusText.Text = (hide ? "Textos del visualizador ocultos. " : "Textos del visualizador visibles. ") + note;
    }

    /// <summary>Al arrancar el panel: ini según la opción (por defecto ocultos).</summary>

    // ---------- t73: rates propias del deck 2 (páginas E–H) ----------

    private DeckBarsState _deck2Rates = new() { Deck = 2 };
    private bool _deck2RatesLoaded;

    private void EnsureDeck2RatesLoaded()
    {
        if (_deck2RatesLoaded) return;
        _deck2RatesLoaded = true;
        _deck2Rates = DeckBarsStore.TryLoadSavedDeck2() ?? new DeckBarsState { Deck = 2 };
        _deck2Rates.Deck = 2;
    }

    private int ActiveStripDeck => StripModesService.DeckOfPage(_stripModes.ActivePage);

    /// <summary>Rates del deck 2: publica en Local\MilkillaBeatDropRates2 y guarda deck-bars2.json.</summary>
    private void PushDeck2Rates(bool save)
    {
        EnsureDeck2RatesLoaded();
        try { BeatDropRatesChannel.Publish(2, _deck2Rates); } catch { }
        if (save)
        {
            try { DeckBarsStore.SaveDeck2(_deck2Rates); } catch { }
        }
    }

    /// <summary>Mueve un fader de rates grande del deck 2.</summary>
    private void SetDeck2Rate(BarDef bar, double v)
    {
        EnsureDeck2RatesLoaded();
        v = Math.Round(Math.Clamp(v, bar.Min, bar.Max), 6);
        bar.Set(_deck2Rates, v);
        PushDeck2Rates(save: false);
        _deck2SaveTimer.Stop();
        _deck2SaveTimer.Start();
        RefreshStripModeUi();
    }


    private void InitMilkillaOutputOptions()
    {
        if (MilkillaSpoutCheck is not null)
            MilkillaSpoutCheck.IsChecked = _settings.MilkillaSpoutEnabled;
        SyncOutputChecks();
        GpuMixer.TargetHeight = _settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080; // t112
        // t122: calidad de las decks y nitidez del reescalado
        DualDeckService.RenderScalePercent = Math.Clamp(_settings.DeckRenderScale, 50, 100);
        GpuMixer.SharpenPercent = Math.Clamp(_settings.SharpenPercent, 0, 100);
        _perfUiLoading = true;
        try
        {
            SelectComboByTag(DeckScaleCombo, DualDeckService.RenderScalePercent.ToString());
            SelectComboByTag(SharpenCombo, GpuMixer.SharpenPercent.ToString());
        }
        finally { _perfUiLoading = false; }
        if (MixResolutionCombo is not null)
        {
            var key = (_settings.MixOutputWidth > 0 ? _settings.MixOutputWidth : 1920) + "x" + (_settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080);
            for (var i = 0; i < MixResolutionCombo.Items.Count; i++)
            {
                if (MixResolutionCombo.Items[i] is ComboBoxItem it &&
                    string.Equals((it.Tag as string) ?? it.Content?.ToString(), key, StringComparison.OrdinalIgnoreCase))
                { MixResolutionCombo.SelectedIndex = i; break; }
            }
        }
    }

    private void InitBeatDropTextsOption()
    {
        _beatDropTextsUiLoading = true;
        try
        {
            if (HideBeatDropTextsCheck is not null)
                HideBeatDropTextsCheck.IsChecked = _settings.HideBeatDropTexts;
        }
        finally { _beatDropTextsUiLoading = false; }
        ApplyBeatDropTextsOption(_settings.HideBeatDropTexts, includeRunning: true);
    }

    private void OnOutputTextsHideChanged(bool hide)
    {
        _beatDropTextsUiLoading = true;
        try { if (HideBeatDropTextsCheck is not null) HideBeatDropTextsCheck.IsChecked = hide; }
        finally { _beatDropTextsUiLoading = false; }
        _settings.HideBeatDropTexts = hide;
        try { AppSettingsStore.Save(_settings); } catch { }
        var note = ApplyBeatDropTextsOption(hide, includeRunning: true);
        StatusText.Text = (hide ? "Textos del visualizador ocultos. " : "Textos del visualizador visibles. ") + note;
    }

    private async void EnsureDualDecks_Click(object sender, RoutedEventArgs e)
    {
        if (_decksStarting) { StatusText.Text = "Arranque de decks en curso…"; return; }
        _decksStarting = true;
        try
        {
            var w = _settings.MixOutputWidth > 0 ? _settings.MixOutputWidth : 1920;
            var h = _settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080;
            StatusText.Text = "Arrancando Milkilla1/2 Deck…";
            var msg = await _decks.EnsureDecksAsync(_settings.BeatDropPath, startMissing: true, renderW: w, renderH: h);
            StatusText.Text = "Decks: " + msg;
            UpdateInUseFromSettings();
            EnsureMilkillaSpout();
            try { _crossfadeOut?.SetCrossfadeCc(_stripModes.CrossfadeCc); } catch { }
        }
        finally { _decksStarting = false; }
    }

    private async void OpenCrossfadeOutput_Click(object sender, RoutedEventArgs e)
    {
        if (_decksStarting) { StatusText.Text = "Arranque de decks en curso…"; return; }
        _decksStarting = true;
        try
        {
            var w = _settings.MixOutputWidth > 0 ? _settings.MixOutputWidth : 1920;
            var h = _settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080;
            StatusText.Text = "Arrancando decks para salida Milkilla…";
            await _decks.EnsureDecksAsync(_settings.BeatDropPath, startMissing: true, renderW: w, renderH: h);
            if (_crossfadeOut is null || !_crossfadeOut.IsLoaded)
            {
                _crossfadeOut = new CrossfadeOutputWindow(_decks);
                _crossfadeOut.GpuActiveChanged += _ => SetBlendMode(_blendMode, ""); // t107: recalcular si hace falta la mezcla de la CPU
                _crossfadeOut.GpuActiveChanged += a => { try { _milkillaSpout?.SetGpuMixActive(a); } catch { } }; // t120
                _crossfadeOut.Closed += (_, _) =>
                {
                    _crossfadeOut = null;
                    try { _milkillaSpout?.SetMixNeeded(false); } catch { } // t106
                    try { _milkillaSpout?.SetGpuMixActive(false); } catch { } // t120
                };
                _crossfadeOut.BeatDropTextsHideChanged += OnOutputTextsHideChanged;
                _crossfadeOut.FullscreenChanged += OnOutputFullscreenChanged;
                _crossfadeOut.SetBeatDropTextsVisible(!_settings.HideBeatDropTexts);
                _crossfadeOut.Show();
                ApplyOutputPresentation();
            }
            else
            {
                _crossfadeOut.Activate();
                ApplyOutputPresentation();
            }
            _crossfadeOut.SetCrossfadeCc(_stripModes.CrossfadeCc);
            EnsureMilkillaSpout();
            SetBlendMode(_blendMode, ""); // t106: la salida nueva hereda el modo de fusión
            StatusText.Text = "Salida Milkilla abierta (preview). Spout Milkilla " + w + "x" + h + ". Shift+cargar = deck 2.";
        }
        finally { _decksStarting = false; }
    }

    private bool _outputUiLoading;

    private void ApplyOutputPresentation()
    {
        if (_crossfadeOut is null || !_crossfadeOut.IsLoaded) return;
        _crossfadeOut.SetLabelsVisible(!_settings.OutputHideLabels);
        _crossfadeOut.SetFullscreen(_settings.OutputFullscreen);
    }

    private void OutputHideLabels_Changed(object sender, RoutedEventArgs e)
    {
        if (_outputUiLoading || !IsInitialized) return;
        _settings.OutputHideLabels = OutputHideLabelsCheck?.IsChecked == true;
        try { AppSettingsStore.Save(_settings); } catch { }
        _crossfadeOut?.SetLabelsVisible(!_settings.OutputHideLabels);
        StatusText.Text = _settings.OutputHideLabels
            ? "Salida Milkilla sin letras (barra D1/D2 oculta)."
            : "Salida Milkilla: letras de la barra visibles.";
    }

    private async void OutputFullscreen_Click(object sender, RoutedEventArgs e)
    {
        var turnOn = !(_crossfadeOut?.IsOutputFullscreen ?? _settings.OutputFullscreen);
        _settings.OutputFullscreen = turnOn;
        if (turnOn) _settings.OutputHideLabels = true;
        try { AppSettingsStore.Save(_settings); } catch { }
        SyncOutputChecks();

        if (_crossfadeOut is null || !_crossfadeOut.IsLoaded)
        {
            OpenCrossfadeOutput_Click(sender, e);
            return;
        }
        _crossfadeOut.SetLabelsVisible(!_settings.OutputHideLabels);
        _crossfadeOut.SetFullscreen(turnOn);
        StatusText.Text = turnOn
            ? "Salida Milkilla a pantalla completa, sin letras. Esc o F11 para salir."
            : "Salida Milkilla en ventana.";
        await System.Threading.Tasks.Task.CompletedTask;
    }

    private void OnOutputFullscreenChanged(bool fullscreen)
    {
        _settings.OutputFullscreen = fullscreen;
        if (fullscreen) _settings.OutputHideLabels = true;
        try { AppSettingsStore.Save(_settings); } catch { }
        SyncOutputChecks();
    }

    private void SyncOutputChecks()
    {
        _outputUiLoading = true;
        try
        {
            if (OutputHideLabelsCheck is not null)
                OutputHideLabelsCheck.IsChecked = _settings.OutputHideLabels || _settings.OutputFullscreen;
        }
        finally { _outputUiLoading = false; }
        if (OutputFullscreenButton is not null)
            OutputFullscreenButton.Content = _settings.OutputFullscreen ? "Salir de pantalla completa" : "Pantalla completa";
    }

    private void EnsureMilkillaSpout()
    {
        var w = _settings.MixOutputWidth > 0 ? _settings.MixOutputWidth : 1920;
        var h = _settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080;
        _decks.ApplyMilkillaTitles();
        _decks.ApplyRenderSize(w, h);
        if (_milkillaSpout is null)
        {
            _milkillaSpout = new MilkillaSpoutService(_decks);
            // t106: en modos de fusión la ventana de salida muestra la mezcla del panel
            _milkillaSpout.MixReady += (buf, mw, mh) =>
            {
                try { _crossfadeOut?.PushMixFrame(buf, mw, mh); } catch { }
            };
            _milkillaSpout.StatusChanged += s =>
            {
                try { if (SpoutStatusText is not null) SpoutStatusText.Text = s; }
                catch { }
            };
        }
        _milkillaSpout.SetResolution(w, h);
        _milkillaSpout.SetCrossfadeCc(_stripModes.CrossfadeCc);
        GpuMixer.SpoutOut = _settings.MilkillaSpoutEnabled; // t120b: la casilla «Spout panel» también manda en la salida GPU
        _milkillaSpout.SetGpuMixActive(_crossfadeOut?.GpuActive == true); // t120
        _milkillaSpout.SetEnabled(_settings.MilkillaSpoutEnabled);
        if (SpoutStatusText is not null) SpoutStatusText.Text = _milkillaSpout.Status;
    }

    private void MixResolution_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MixResolutionCombo is null) return;
        if (MixResolutionCombo.SelectedItem is not ComboBoxItem it) return;
        var tag = it.Tag as string ?? it.Content?.ToString() ?? "1920x1080";
        var parts = tag.ToLowerInvariant().Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var ww) || !int.TryParse(parts[1], out var hh)) return;
        _settings.MixOutputWidth = ww;
        _settings.MixOutputHeight = hh;
        try { AppSettingsStore.Save(_settings); } catch { }
        _decks.ApplyRenderSize(ww, hh);
        _milkillaSpout?.SetResolution(ww, hh);
        GpuMixer.TargetHeight = hh; // t112: la mezcla en la GPU a esa altura
        StatusText.Text = "Resolucion Milkilla: " + ww + "x" + hh;
    }

    // ---------- t122: calidad de las decks / nitidez ----------
    private bool _perfUiLoading;

    private static void SelectComboByTag(ComboBox? combo, string tag)
    {
        if (combo is null) return;
        for (var i = 0; i < combo.Items.Count; i++)
            if (combo.Items[i] is ComboBoxItem it && string.Equals(it.Tag as string, tag, StringComparison.Ordinal))
            { combo.SelectedIndex = i; return; }
    }

    private static int ComboTagInt(ComboBox? combo, int fallback) =>
        combo?.SelectedItem is ComboBoxItem it && int.TryParse(it.Tag as string, out var v) ? v : fallback;

    private void DeckScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _perfUiLoading || DeckScaleCombo is null) return;
        var pct = Math.Clamp(ComboTagInt(DeckScaleCombo, 100), 50, 100);
        if (pct == DualDeckService.RenderScalePercent) return;
        DualDeckService.RenderScalePercent = pct;
        _settings.DeckRenderScale = pct;
        try { AppSettingsStore.Save(_settings); } catch { }
        var w = _settings.MixOutputWidth > 0 ? _settings.MixOutputWidth : 1920;
        var h = _settings.MixOutputHeight > 0 ? _settings.MixOutputHeight : 1080;
        try { _decks.ApplyRenderSize(w, h); } catch { }
        MilkillaLog.Write($"rendimiento: decks al {pct} % ({(int)Math.Round(w * pct / 200.0) * 2}×{(int)Math.Round(h * pct / 200.0) * 2})");
        StatusText.Text = pct == 100 ? "Decks a resolución completa" : $"Decks al {pct} %: la mezcla las sube a {w}×{h} con nitidez";
    }

    private void Sharpen_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _perfUiLoading || SharpenCombo is null) return;
        var pct = Math.Clamp(ComboTagInt(SharpenCombo, 50), 0, 100);
        GpuMixer.SharpenPercent = pct;
        _settings.SharpenPercent = pct;
        try { AppSettingsStore.Save(_settings); } catch { }
    }

    private void MilkillaSpoutEnable_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.MilkillaSpoutEnabled = MilkillaSpoutCheck?.IsChecked == true;
        try { AppSettingsStore.Save(_settings); } catch { }
        EnsureMilkillaSpout();
    }


    private void NotifyCrossfadeChanged()
    {
        try { _crossfadeOut?.SetCrossfadeCc(_stripModes.CrossfadeCc); } catch { }
        try { _milkillaSpout?.SetCrossfadeCc(_stripModes.CrossfadeCc); } catch { }
        try { _embedPanel?.NotifyCrossfadeChanged(); } catch { }
        UpdateDeckTargetHint();
    }


    // ---------- t64: colores de grupo en la matriz de la hoja ----------

    private static readonly (string Id, string Name, string Hex)[] GroupPalette =
    {
        ("rojo", "Rojo", "#E53935"),
        ("naranja", "Naranja", "#FB8C00"),
        ("amarillo", "Amarillo", "#FDD835"),
        ("verde", "Verde", "#43A047"),
        ("turquesa", "Turquesa", "#00ACC1"),
        ("azul", "Azul", "#1E88E5"),
        ("morado", "Morado", "#8E24AA"),
        ("rosa", "Rosa", "#EC407A"),
    };

    private readonly HashSet<int> _groupSelection = new();
    private string? _groupSelectionSheetId;

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }

    private static Color? GroupColorOf(PlaylistSheet? sh, int idx)
    {
        if (sh is null || idx < 0 || idx >= sh.Colors.Count) return null;
        var id = sh.Colors[idx];
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (var g in GroupPalette)
            if (g.Id == id) return (Color)ColorConverter.ConvertFromString(g.Hex)!;
        return null;
    }

    private static bool IsLightColor(Color c) =>
        (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) > 150;

    private void BuildGroupPalette()
    {
        if (GroupPalettePanel is null) return;
        GroupPalettePanel.Children.Clear();
        foreach (var g in GroupPalette)
        {
            var b = new Button
            {
                Width = 18, Height = 18, Margin = new Thickness(1, 0, 1, 0),
                Background = FrozenBrush(g.Hex),
                BorderBrush = FrozenBrush("#101014"),
                BorderThickness = new Thickness(1),
                Tag = g.Id,
                ToolTip = "Pintar las casillas seleccionadas de " + g.Name.ToLowerInvariant()
            };
            b.Click += GroupColor_Click;
            GroupPalettePanel.Children.Add(b);
        }
        var none = new Button
        {
            Content = "✕", Width = 22, Height = 18, Margin = new Thickness(4, 0, 0, 0),
            FontSize = 10, Padding = new Thickness(0),
            Background = FrozenBrush("#2A2A36"), Foreground = FrozenBrush("#E8E8F0"),
            BorderBrush = FrozenBrush("#3C3C4C"),
            Tag = "",
            ToolTip = "Quitar el color de grupo de las casillas seleccionadas"
        };
        none.Click += GroupColor_Click;
        GroupPalettePanel.Children.Add(none);
    }

    private void EnsureGroupSelectionSheet()
    {
        var id = PlaylistSheetsStore.ActiveSheet(_playlists)?.Id;
        if (_groupSelectionSheetId != id)
        {
            _groupSelection.Clear();
            _groupSelectionSheetId = id;
        }
    }

    private bool GroupSelectMode => GroupSelectToggle?.IsChecked == true;

    private void ToggleGroupSelection(int idx)
    {
        EnsureGroupSelectionSheet();
        if (!_groupSelection.Remove(idx)) _groupSelection.Add(idx);
        RebuildSheetMatrix();
        var (c, r) = PlaylistSheet.FromIndex(idx);
        StatusText.Text = $"Grupo: {_groupSelection.Count} casilla(s) seleccionada(s) (última col {c + 1} fila {r + 1}). Elige un color en «Grupo:».";
    }

    private void GroupSelectToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (GroupSelectMode)
            StatusText.Text = "Modo seleccionar grupo: pulsa casillas para marcarlas y luego un color de «Grupo:». También vale Ctrl+clic.";
        else if (_groupSelection.Count > 0)
            StatusText.Text = $"Grupo: {_groupSelection.Count} casilla(s) seleccionada(s).";
    }

    private void GroupColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        EnsureGroupSelectionSheet();
        var sh = PlaylistSheetsStore.ActiveSheet(_playlists);
        if (sh is null) return;
        if (_groupSelection.Count == 0)
        {
            StatusText.Text = "Grupo: primero selecciona casillas con Ctrl+clic o activa «Seleccionar».";
            return;
        }
        var id = b.Tag as string;
        foreach (var idx in _groupSelection)
            if (idx >= 0 && idx < sh.Colors.Count)
                sh.Colors[idx] = string.IsNullOrEmpty(id) ? null : id;
        ScheduleSavePlaylists();
        var n = _groupSelection.Count;
        _groupSelection.Clear();
        RebuildSheetMatrix();
        var gname = string.IsNullOrEmpty(id) ? null : GroupPalette.FirstOrDefault(g => g.Id == id).Name;
        StatusText.Text = string.IsNullOrEmpty(id)
            ? $"Grupo: color quitado de {n} casilla(s) de «{sh.Name}»."
            : $"Grupo: {n} casilla(s) de «{sh.Name}» pintadas de {(gname ?? id)?.ToLowerInvariant()}.";
        try { RefreshMandoLeds(force: true); } catch { }
    }

    /// <summary>Plantilla plana para casillas: permite borde + sombra (brillo) sin el cromado de Windows.</summary>
    private static ControlTemplate? _cellTemplate;
    private static ControlTemplate CellTemplate()
    {
        if (_cellTemplate is not null) return _cellTemplate;
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        // Stretch: la miniatura de fondo tiene que llenar la casilla.
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        bd.AppendChild(cp);
        _cellTemplate = new ControlTemplate(typeof(Button)) { VisualTree = bd };
        return _cellTemplate;
    }

    private static readonly SolidColorBrush ActiveRingBrush = FrozenBrush("#FFF176");

    /// <summary>Rellena una casilla de la matriz: color de grupo de fondo, marca de selección de grupo
    /// (borde blanco discontinuo) y, encima de todo, el brillo del preset activo (borde amarillo + halo).</summary>
    private void StyleSheetCell(Button btn, TextBlock content, PlaylistSheet sh, int idx, string? key, BitmapSource? thumb = null)
    {
        var occupied = !string.IsNullOrWhiteSpace(key);
        // Color de grupo solo si hay preset: casilla vacía = apagada (aunque tenga color guardado).
        var group = occupied ? GroupColorOf(sh, idx) : null;
        var active = occupied && IsActiveKey(key);
        var active2 = occupied && IsActiveKey2(key);
        var selectedForGroup = _groupSelection.Contains(idx) && _groupSelectionSheetId == sh.Id;

        btn.Template = CellTemplate();
        btn.Effect = null;

        if (group is Color gc)
        {
            btn.Background = new SolidColorBrush(gc);
            content.Foreground = IsLightColor(gc) ? FrozenBrush("#101014") : FrozenBrush("#FFFFFF");
        }
        else
        {
            btn.Background = occupied ? FrozenBrush("#2A3A55") : FrozenBrush("#1A1A24");
            content.Foreground = FrozenBrush("#E8E8F0");
        }

        if (active || active2)
        {
            // Deck1 = anillo amarillo; deck2 = anillo cian; ambos = amarillo+texto 12
            var ring = active ? ActiveRingBrush : FrozenBrush("#81D4FA");
            var glow = active
                ? Color.FromRgb(0xFF, 0xF1, 0x76)
                : Color.FromRgb(0x81, 0xD4, 0xFA);
            btn.BorderBrush = ring;
            btn.BorderThickness = new Thickness(3);
            btn.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = glow, BlurRadius = 12, ShadowDepth = 0, Opacity = 1
            };
            content.FontWeight = FontWeights.Bold;
            var mark = active && active2 ? "▶12 " : active ? "▶1 " : "▶2 ";
            content.Text = mark + content.Text;
            Panel.SetZIndex(btn, 10);
        }
        else
        {
            btn.BorderBrush = selectedForGroup ? FrozenBrush("#FFFFFF") : FrozenBrush("#3C3C4C");
            btn.BorderThickness = new Thickness(selectedForGroup ? 2 : 1);
        }

        // t90: cursor del D-pad (rosa, grueso). Se pinta encima del resto de estados.
        if (idx == SheetCursorIndex)
        {
            btn.BorderBrush = FrozenBrush("#FF4FD8");
            btn.BorderThickness = new Thickness(3);
            Panel.SetZIndex(btn, 11);
        }

        // Soltar el texto del botón ANTES de meterlo en otro contenedor.
        // Si sigue siendo hijo del botón, WPF lanza «ya es el elemento secundario lógico»
        // y RebuildSheetMatrix se corta: faltan filas, huecos, colores, miniaturas y LEDs.
        btn.Content = null;

        // t97: la miniatura va de fondo y el nombre, sin «Guerrilla», encima abajo.
        content.HorizontalAlignment = HorizontalAlignment.Stretch;
        content.VerticalAlignment = VerticalAlignment.Center;
        UIElement body = content;
        if (thumb is not null && occupied)
        {
            content.FontSize = 8;
            content.LineHeight = 9.5;
            content.MaxHeight = 30;
            content.Margin = new Thickness(1, 0, 1, 0);
            content.Foreground = FrozenBrush("#FFFFFF");
            content.FontWeight = FontWeights.SemiBold;
            var label = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x08, 0x08, 0x10)),
                Child = content,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(1, 0, 1, 1),
                IsHitTestVisible = false
            };
            var grid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            grid.Children.Add(new System.Windows.Controls.Image
            {
                Source = thumb,
                Stretch = Stretch.UniformToFill,
                SnapsToDevicePixels = true,
                IsHitTestVisible = false
            });
            grid.Children.Add(label);
            body = grid;

            // Color de grupo como borde, para no tapar la imagen.
            if (group is Color groupBorder && !(active || active2) && idx != SheetCursorIndex && !selectedForGroup)
            {
                btn.BorderBrush = new SolidColorBrush(groupBorder);
                btn.BorderThickness = new Thickness(3);
            }
        }
        if (selectedForGroup)
        {
            var grid = new Grid();
            grid.Children.Add(body);
            grid.Children.Add(new Border
            {
                Height = 4, Background = FrozenBrush("#FFFFFF"),
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(2, 0, 2, -1), CornerRadius = new CornerRadius(2),
                IsHitTestVisible = false
            });
            btn.Content = grid;
        }
        else
        {
            btn.Content = body;
        }
    }
}
