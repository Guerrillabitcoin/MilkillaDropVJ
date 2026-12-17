using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MilkillaDropVJ.Services;

public enum MidiTargetKind
{
    /// <summary>Continuo: CC 0–127 se escala al rango de la barra.</summary>
    Rate,
    /// <summary>Disparo: Note On (vel > 0) o CC que pasa de <64 a >=64.</summary>
    Trigger,
    /// <summary>Encoder (mando giratorio): cada clic = un paso; interpreta relativo (two's complement) o absoluto (delta).</summary>
    Encoder
}

public sealed record MidiTarget(string Id, string Label, MidiTargetKind Kind, string? BarKey = null);

/// <summary>Un control físico (CC o nota, en un canal) asignado a un target.</summary>
public sealed class MidiBinding
{
    public string Target { get; set; } = "";
    /// <summary>"cc" | "note"</summary>
    public string Kind { get; set; } = "cc";
    /// <summary>Canal MIDI 1–16.</summary>
    public int Channel { get; set; } = 1;
    /// <summary>Número de CC o de nota (0–127).</summary>
    public int Number { get; set; }

    [JsonIgnore]
    public bool IsNote => string.Equals(Kind, "note", StringComparison.OrdinalIgnoreCase);

    public bool Matches(MidiMessage m)
    {
        if (m.Channel != Channel || m.Number != Number) return false;
        return IsNote
            ? m.Kind is MidiMessageKind.NoteOn or MidiMessageKind.NoteOff
            : m.Kind == MidiMessageKind.ControlChange;
    }

    public string Describe()
    {
        if (string.IsNullOrEmpty(Target)) return "—";
        return (IsNote ? "Note" : "CC") + $" ch{Channel} #{Number}";
    }
}

public sealed class MidiMapFile
{
    public int Version { get; set; } = 1;
    public string? Updated { get; set; }
    /// <summary>Último dispositivo MIDI abierto (nombre winmm).</summary>
    public string? DeviceName { get; set; }
    public List<MidiBinding> Bindings { get; set; } = new();
    /// <summary>Colores de LEDs del mando (favoritos 1–8 y opción de envío).</summary>
    public MidiLedSettings? Leds { get; set; }
    /// <summary>true = ya se intentaron preasignar una vez los controles de navegación del mando (mando, pulsar, D-pad).</summary>
    public bool MandoNavigationDefaultsApplied { get; set; }
    /// <summary>t90: true = ya se preasignaron D-pad → cursor de la hoja, Note Repeat → cargar, mando IN 1 / auriculares → deck 1 / 2.</summary>
    public bool MandoSheetNavDefaultsApplied { get; set; }
    /// <summary>t95: true = ya se asignó el botón CLEAR del mando (CC 19) a «Efectos a neutro».</summary>
    public bool MandoFxResetDefaultApplied { get; set; }
    public bool MandoClockDefaultsApplied { get; set; }
}

/// <summary>Ajustes de LEDs guardados dentro de midi-map.json.</summary>
public sealed class MidiLedSettings
{
    /// <summary>Checkbox "Enviar colores al mando".</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Id de color (mando-led-palette.json) por favorito 1–8.</summary>
    public List<string> FavoriteColors { get; set; } = new();
    /// <summary>Id de color para barras de rates cuyo binding sea una nota.</summary>
    public string? RateNoteColor { get; set; }
}

public abstract record MidiAction;
/// <summary>Aplicar valor normalizado 0..1 a una barra de rates.</summary>
public sealed record MidiRateAction(MidiTarget Target, double Normalized) : MidiAction;
/// <summary>Disparar un target de botón (favorito, next/prev).</summary>
public sealed record MidiTriggerAction(MidiTarget Target) : MidiAction;
/// <summary>Encoder girado: mover la selección de la lista Steps presets (+ siguiente, − anterior), sin cargar.</summary>
public sealed record MidiBrowseAction(MidiTarget Target, int Steps) : MidiAction;
/// <summary>MIDI Learn terminó: nuevo binding.</summary>
public sealed record MidiLearnedAction(MidiTarget Target, MidiBinding Binding) : MidiAction;
/// <summary>Mensaje ignorado durante Learn (p. ej. nota mientras se aprende una barra).</summary>
public sealed record MidiLearnIgnoredAction(MidiTarget Target, string Reason) : MidiAction;

/// <summary>
/// MIDI Learn + mapa control → target. Persistencia: %APPDATA%\MilkillaDropVJ\midi-map.json
/// Usar solo desde el hilo de UI (los mensajes MIDI se reenvían allí).
/// </summary>
public sealed class MidiLearnService
{
    public static readonly IReadOnlyList<MidiTarget> Targets = BuildTargets();

    private static List<MidiTarget> BuildTargets()
    {
        var t = new List<MidiTarget>
        {
            new("RateAnim", "Anim (AnimSpeed)", MidiTargetKind.Rate, "AnimSpeed"),
            new("RateZoom", "Zoom (ZoomSpeed)", MidiTargetKind.Rate, "ZoomSpeed"),
            new("RateRot", "Rotación (RotationSpeed)", MidiTargetKind.Rate, "RotationSpeed"),
            new("RateWrap", "Wrap (WrapSpeed)", MidiTargetKind.Rate, "WrapSpeed"),
            new("RateStretch", "Stretch (StretchSpeed)", MidiTargetKind.Rate, "StretchSpeed"),
            new("RateZoomExp", "Zoom Exp (ZoomExp)", MidiTargetKind.Rate, "ZoomExp"),
        };
        for (var i = 1; i <= 8; i++)
            t.Add(new MidiTarget("LoadFavorite" + i, "Favorito " + i, MidiTargetKind.Trigger));
        t.Add(new MidiTarget("NextPreset", "Siguiente preset (deck)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("PrevPreset", "Preset anterior (deck)", MidiTargetKind.Trigger));

        // Biblioteca (actúan sobre el preset seleccionado en la lista, igual que los botones de la pestaña Biblioteca)
        t.Add(new MidiTarget("ToggleFavorite", "★ Alternar favorito (seleccionado)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("AddFavorite", "★ Añadir a favoritos (seleccionado)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("RemoveFavorite", "Quitar de favoritos (seleccionado)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("DeletePreset", "Eliminar preset → Papelera Milkilla (seleccionado)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("NextLibraryPreset", "Selección siguiente en la lista (sin cargar)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("PrevLibraryPreset", "Selección anterior en la lista (sin cargar)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("RefreshLibrary", "Recargar biblioteca", MidiTargetKind.Trigger));

        // Navegación con el mando giratorio del mando (EncBrowse) y su pulsación (PshBrowse)
        t.Add(new MidiTarget("BrowseEncoder", "Mando giratorio: mover selección en la lista (sin cargar)", MidiTargetKind.Encoder));
        t.Add(new MidiTarget("LoadSelectedPreset", "Cargar preset seleccionado (pulsar mando)", MidiTargetKind.Trigger));
        // Mantener pulsado = cargar en deck 2 (el SHIFT físico del mando NO manda MIDI en la plantilla del mando)
        t.Add(new MidiTarget("Deck2Hold", "Mantener = cargar en el deck 2 (asignar un botón)", MidiTargetKind.Trigger));

        // Hojas (playlist): al cambiar por MIDI, el panel sincroniza la pestaña y la matriz
        t.Add(new MidiTarget("SheetNext", "Hoja siguiente", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("SheetPrev", "Hoja anterior", MidiTargetKind.Trigger));
        for (var i = 1; i <= 8; i++)
            t.Add(new MidiTarget("Sheet" + i, "Hoja " + i, MidiTargetKind.Trigger));

        // t90: cursor sobre la matriz de la hoja (D-pad) + cargar (Note Repeat) + mando por deck (IN 1 / auriculares)
        t.Add(new MidiTarget("SheetCursorUp", "Hoja: cursor arriba (D-pad)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("SheetCursorDown", "Hoja: cursor abajo (D-pad)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("SheetCursorLeft", "Hoja: cursor izquierda (D-pad)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("SheetCursorRight", "Hoja: cursor derecha (D-pad)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("SheetLoadCursor", "Hoja: cargar la casilla del cursor (Note Repeat; SHIFT = deck 2)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("BrowseEncoderInput", "Mando giratorio en página IN 1 (mover selección)", MidiTargetKind.Encoder));
        t.Add(new MidiTarget("LoadSelectedDeck1", "Cargar selección en deck 1 (pulsar mando con IN 1; SHIFT = deck 2)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("LoadSelectedDeck2", "Cargar selección en deck 2 (pulsar mando con auriculares)", MidiTargetKind.Trigger));
        // t91: efectos VJ
        t.Add(new MidiTarget("FxReset", "Efectos: volver a neutro (deck de la página activa)", MidiTargetKind.Trigger));
        // t100: reloj musical y marcas para aprender
        t.Add(new MidiTarget("ClockTap", "Reloj: tap tempo (4 golpes o más)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("ClockDownbeat", "Reloj: «este es el 1» (empieza compás y frase)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("ClockLock", "Reloj: bloquear / desbloquear el BPM", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("ClockQuantizeCycle", "Reloj: cuantizar cargas (no → beat → compás → frase)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("ClockStrobeSync", "Reloj: strobe a tempo sí / no", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("ClockStrobeDivCycle", "Reloj: división del strobe (1/4 → 1/8 → 1/16 → 1/2 → solo el 1)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("MarkDrop", "Marcar: aquí entra un DROP (para aprender)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("MarkBreakdown", "ME GUSTA lo que se ve (para aprender)", MidiTargetKind.Trigger));
        t.Add(new MidiTarget("MarkBuild", "NO me gusta lo que se ve (para aprender)", MidiTargetKind.Trigger));
        return t;
    }

    public static MidiTarget? FindTarget(string id) =>
        Targets.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static MidiTarget? FindRateTargetForBar(string barKey) =>
        Targets.FirstOrDefault(t => t.BarKey is not null && t.BarKey.Equals(barKey, StringComparison.OrdinalIgnoreCase));

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ");

    public static string FilePath => Path.Combine(Folder, "midi-map.json");

    /// <summary>true si la última carga falló. Save() no escribe mientras sea true.</summary>
    public static bool LoadFailed { get; private set; }
    public static string? LoadError { get; private set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly List<MidiBinding> _bindings = new();
    private readonly Dictionary<string, bool> _ccPressed = new(StringComparer.Ordinal);
    /// <summary>Último valor CC recibido por encoder (canal:número), para calcular el delta en modo absoluto.</summary>
    private readonly Dictionary<string, int> _encoderLast = new(StringComparer.Ordinal);

    /// <summary>t119: el panel ha devuelto la ruleta al centro en el mando; ese es ahora el valor anterior.</summary>
    public void SetEncoderLast(int channel, int number, int value) => _encoderLast[$"{channel}:{number}"] = value;
    public bool MandoNavigationDefaultsApplied { get; private set; }
    public bool MandoSheetNavDefaultsApplied { get; private set; }
    public bool MandoFxResetDefaultApplied { get; private set; }
    public bool MandoClockDefaultsApplied { get; private set; }

    public IReadOnlyList<MidiBinding> Bindings => _bindings;
    public string? DeviceName { get; set; }
    public MidiLedSettings Leds { get; private set; } = NewDefaultLeds();
    public string? LearningTargetId { get; private set; }

    public static MidiLedSettings NewDefaultLeds() => new()
    {
        Enabled = true,
        FavoriteColors = MandoLedPalette.DefaultFavoriteColorIds.ToList(),
        RateNoteColor = MandoLedPalette.DefaultRateNoteColorId
    };

    /// <summary>Id de color elegido para el favorito N (1–8).</summary>
    public string FavoriteColorId(int n)
    {
        if (n < 1 || n > 8) return "off";
        if (Leds.FavoriteColors.Count >= n && !string.IsNullOrWhiteSpace(Leds.FavoriteColors[n - 1]))
            return Leds.FavoriteColors[n - 1];
        return MandoLedPalette.DefaultFavoriteColorIds[n - 1];
    }

    public void SetFavoriteColorId(int n, string colorId)
    {
        if (n < 1 || n > 8) return;
        while (Leds.FavoriteColors.Count < 8)
            Leds.FavoriteColors.Add(MandoLedPalette.DefaultFavoriteColorIds[Leds.FavoriteColors.Count]);
        Leds.FavoriteColors[n - 1] = colorId;
    }
    public bool IsLearning => LearningTargetId is not null;

    public MidiBinding? BindingFor(string targetId) =>
        _bindings.FirstOrDefault(b => b.Target.Equals(targetId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Binding que usa este control físico (nota o CC + canal), si hay.</summary>
    public MidiBinding? BindingForPhysical(bool isNote, int channel, int number) =>
        _bindings.FirstOrDefault(b => b.IsNote == isNote && b.Channel == channel && b.Number == number);

    public void BeginLearn(string targetId)
    {
        LearningTargetId = FindTarget(targetId)?.Id;
    }

    public void CancelLearn() => LearningTargetId = null;

    public void RemoveBinding(string targetId) =>
        _bindings.RemoveAll(b => b.Target.Equals(targetId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Procesa un mensaje. Devuelve las acciones a ejecutar (0..n).</summary>
    public List<MidiAction> Process(MidiMessage m)
    {
        var actions = new List<MidiAction>();

        if (LearningTargetId is not null)
        {
            var target = FindTarget(LearningTargetId);
            if (target is null) { LearningTargetId = null; return actions; }

            if (m.Kind == MidiMessageKind.NoteOff)
                return actions; // soltar un pad no aprende nada

            if (target.Kind == MidiTargetKind.Rate && m.Kind == MidiMessageKind.NoteOn)
            {
                actions.Add(new MidiLearnIgnoredAction(target,
                    $"{m.Describe()}: las barras esperan un CC (mueve el Smart Strip, no un pad)."));
                return actions;
            }

            if (target.Kind == MidiTargetKind.Trigger && m.Kind == MidiMessageKind.ControlChange && m.Value < 64)
                return actions; // esperar a la pulsación

            if (target.Kind == MidiTargetKind.Encoder && m.Kind == MidiMessageKind.NoteOn)
            {
                actions.Add(new MidiLearnIgnoredAction(target,
                    $"{m.Describe()}: el mando giratorio espera un CC (gira el mando; para pulsarlo usa «Cargar preset seleccionado»)."));
                return actions;
            }

            var b = new MidiBinding
            {
                Target = target.Id,
                Kind = m.Kind == MidiMessageKind.NoteOn ? "note" : "cc",
                Channel = m.Channel,
                Number = m.Number
            };

            // Un control físico → un solo target; un target → un solo control.
            _bindings.RemoveAll(x =>
                x.Target.Equals(target.Id, StringComparison.OrdinalIgnoreCase) ||
                (x.Channel == b.Channel && x.Number == b.Number && x.IsNote == b.IsNote));
            _bindings.Add(b);
            LearningTargetId = null;
            actions.Add(new MidiLearnedAction(target, b));
            return actions;
        }

        foreach (var b in _bindings)
        {
            if (!b.Matches(m)) continue;
            var target = FindTarget(b.Target);
            if (target is null) continue;

            if (target.Kind == MidiTargetKind.Encoder)
            {
                if (m.Kind != MidiMessageKind.ControlChange) continue; // girar = CC
                var ekey = $"{b.Channel}:{b.Number}";
                int? prev = _encoderLast.TryGetValue(ekey, out var pv) ? pv : null;
                var steps = DecodeEncoderSteps(m.Value, prev);
                _encoderLast[ekey] = m.Value;
                if (steps != 0)
                    actions.Add(new MidiBrowseAction(target, steps));
            }
            else if (target.Kind == MidiTargetKind.Rate)
            {
                if (m.Kind == MidiMessageKind.ControlChange)
                    actions.Add(new MidiRateAction(target, m.Value / 127.0));
                else if (m.Kind == MidiMessageKind.NoteOn)
                    actions.Add(new MidiRateAction(target, m.Value / 127.0));
            }
            else
            {
                if (b.IsNote)
                {
                    if (m.Kind == MidiMessageKind.NoteOn && m.Value > 0)
                        actions.Add(new MidiTriggerAction(target));
                }
                else
                {
                    // CC como botón: disparo solo en el flanco de subida (<64 → >=64)
                    var key = $"{b.Channel}:{b.Number}";
                    var was = _ccPressed.TryGetValue(key, out var p) && p;
                    var now = m.Value >= 64;
                    _ccPressed[key] = now;
                    if (now && !was)
                        actions.Add(new MidiTriggerAction(target));
                }
            }
        }
        return actions;
    }

    /// <summary>Salto máximo (en unidades CC) que se acepta como "cambio gradual" de un encoder absoluto.</summary>
    public const int EncoderAbsoluteMaxDelta = 16;

    /// <summary>
    /// Convierte el valor de un CC de encoder en pasos de selección.
    /// - Relativo two's complement (modo "Relative"): 1..63 = +pasos, 65..127 = −pasos (127 = −1).
    ///   Se prioriza si el valor es 1 o 127.
    /// - Absoluto: si hay valor anterior y el cambio es pequeño (≤ EncoderAbsoluteMaxDelta), se usa el delta.
    /// - Sin valor anterior y valor distinto de 1/127: solo se toma como referencia (0 pasos), por si es absoluto.
    /// - Repetido el mismo valor (delta 0) distinto de 0/64: relativo two's complement (giro rápido con aceleración).
    /// </summary>
    public static int DecodeEncoderSteps(int value, int? previous)
    {
        value &= 0x7F;
        // t119: primero el modo absoluto (la plantilla del mando manda la ruleta 0–127). Antes un 127 al llegar
        // al tope se leía como «−1 relativo» y la lista retrocedía.
        if (previous is int p0 && value != p0 && Math.Abs(value - p0) <= EncoderAbsoluteMaxDelta)
            return value - p0;
        if (value == 1) return 1;
        if (value == 127) return -1;

        if (previous is int prev)
        {
            var delta = value - prev;
            if (delta != 0)
            {
                // salto grande: ambiguo; si cae en zona relativa úsalo como relativo, si no ignóralo
                return RelativeTwosComplement(value);
            }
            // mismo valor repetido
            if (value == 0 || value == 64) return 0;
            return RelativeTwosComplement(value);
        }

        return 0; // primera muestra: referencia
    }

    private static int RelativeTwosComplement(int value)
    {
        if (value >= 1 && value <= 63) return value;
        if (value >= 65 && value <= 127) return value - 128;
        return 0;
    }

    /// <summary>
    /// Preasigna una sola vez los controles de navegación del mando según su plantilla MIDI (página I/O "Cue"):
    /// mando girar CC 45 ch1 → BrowseEncoder; mando pulsar Note 45 ch1 → LoadSelectedPreset;
    /// D-pad izquierda CC 22 → PrevLibraryPreset; D-pad derecha CC 23 → NextLibraryPreset.
    /// No pisa bindings existentes: si el target ya tiene binding o el control físico ya está usado, se salta.
    /// </summary>
    private bool ApplyMandoNavigationDefaults()
    {
        if (MandoNavigationDefaultsApplied) return false;
        var defaults = new (string Target, string Kind, int Channel, int Number)[]
        {
            ("BrowseEncoder", "cc", 1, 45),
            ("LoadSelectedPreset", "note", 1, 45),
            ("PrevLibraryPreset", "cc", 1, 22),
            ("NextLibraryPreset", "cc", 1, 23),
        };
        foreach (var d in defaults)
        {
            if (FindTarget(d.Target) is null) continue;
            if (BindingFor(d.Target) is not null) continue;
            var isNote = d.Kind == "note";
            if (_bindings.Any(b => b.Channel == d.Channel && b.Number == d.Number && b.IsNote == isNote)) continue;
            _bindings.Add(new MidiBinding { Target = d.Target, Kind = d.Kind, Channel = d.Channel, Number = d.Number });
        }
        MandoNavigationDefaultsApplied = true;
        return true;
    }

    /// <summary>
    /// t90 (una sola vez): plantilla Template 1 del mando de ejemplo:
    /// D-pad CC 21/22/23/24 → cursor de la hoja arriba/izquierda/derecha/abajo; Note Repeat (BtnArpRepeat) CC 25 → cargar casilla;
    /// mando en página Input (IN 1): CC 44 → mover selección, Note 44 → cargar en deck 1;
    /// mando en página Cue (auriculares): Note 45 → cargar en deck 2.
    /// Sustituye solo los bindings de navegación antiguos (Prev/NextLibraryPreset, LoadSelectedPreset); no pisa lo aprendido a mano.
    /// </summary>
    private bool ApplyMandoSheetNavDefaults()
    {
        if (MandoSheetNavDefaultsApplied) return false;
        var replaceable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "PrevLibraryPreset", "NextLibraryPreset", "LoadSelectedPreset" };
        var defaults = new (string Target, string Kind, int Channel, int Number)[]
        {
            ("SheetCursorUp", "cc", 1, 21),
            ("SheetCursorLeft", "cc", 1, 22),
            ("SheetCursorRight", "cc", 1, 23),
            ("SheetCursorDown", "cc", 1, 24),
            ("SheetLoadCursor", "cc", 1, 25),
            ("BrowseEncoderInput", "cc", 1, 44),
            ("LoadSelectedDeck1", "note", 1, 44),
            ("LoadSelectedDeck2", "note", 1, 45),
        };
        foreach (var d in defaults)
        {
            if (FindTarget(d.Target) is null) continue;
            if (BindingFor(d.Target) is not null) continue;
            var isNote = d.Kind == "note";
            var used = _bindings.FirstOrDefault(b => b.Channel == d.Channel && b.Number == d.Number && b.IsNote == isNote);
            if (used is not null)
            {
                if (!replaceable.Contains(used.Target)) continue; // aprendido a mano para otra cosa: no tocar
                _bindings.Remove(used);
            }
            _bindings.Add(new MidiBinding { Target = d.Target, Kind = d.Kind, Channel = d.Channel, Number = d.Number });
        }
        MandoSheetNavDefaultsApplied = true;
        return true;
    }

    /// <summary>t95 (una vez): CLEAR del mando (BtnClear, CC 19) → FxReset, si ni el botón ni el target están usados.</summary>
    private bool ApplyMandoFxResetDefault()
    {
        if (MandoFxResetDefaultApplied) return false;
        if (BindingFor("FxReset") is null && !_bindings.Any(b => !b.IsNote && b.Channel == 1 && b.Number == 19))
            _bindings.Add(new MidiBinding { Target = "FxReset", Kind = "cc", Channel = 1, Number = 19 });
        MandoFxResetDefaultApplied = true;
        return true;
    }

    /// <summary>
    /// t104 (una vez): botones del mando para el reloj y las marcas (plantilla «Milkilla VJ» t104):
    /// TEMPO CC42 tap · PLAY CC43 «este es el 1» · LOCK CC34 bloquear BPM · SWING CC36 strobe a tempo ·
    /// TUNE CC35 división del strobe · AUTO CC30 cuantizar cargas · REC CC46 marcar drop ·
    /// MACRO CC26 marcar breakdown · LEVEL CC27 marcar build-up. Solo si ni el botón ni el destino están usados.
    /// </summary>
    private bool ApplyMandoClockDefaults()
    {
        if (MandoClockDefaultsApplied) return false;
        (string target, int cc)[] defs =
        {
            ("ClockTap", 42), ("ClockDownbeat", 43), ("ClockLock", 34), ("ClockStrobeSync", 36),
            ("ClockStrobeDivCycle", 35), ("ClockQuantizeCycle", 30), ("MarkDrop", 46),
            ("MarkBreakdown", 26), ("MarkBuild", 27)
        };
        foreach (var (target, cc) in defs)
        {
            if (BindingFor(target) is not null) continue;
            if (_bindings.Any(b => !b.IsNote && b.Channel == 1 && b.Number == cc)) continue;
            _bindings.Add(new MidiBinding { Target = target, Kind = "cc", Channel = 1, Number = cc });
        }
        MandoClockDefaultsApplied = true;
        return true;
    }

    public void Load()
    {
        LoadFailed = false;
        LoadError = null;
        // No vaciar bindings hasta haber leído con éxito (si falla, conservamos lo que hubiera en memoria).
        var previous = _bindings.ToList();
        var prevDevice = DeviceName;
        var prevLeds = Leds;
        var prevMando = MandoNavigationDefaultsApplied;
        var prevMandoSheet = MandoSheetNavDefaultsApplied;
        var prevMandoFx = MandoFxResetDefaultApplied;
        var prevMandoClock = MandoClockDefaultsApplied;

        try
        {
            if (!File.Exists(FilePath))
            {
                _bindings.Clear();
                DeviceName = null;
                Leds = NewDefaultLeds();
                MandoNavigationDefaultsApplied = false;
                MandoSheetNavDefaultsApplied = false;
                MandoFxResetDefaultApplied = false;
                MandoClockDefaultsApplied = false;
                var a1 = ApplyMandoNavigationDefaults();
                var a2 = ApplyMandoSheetNavDefaults();
                var a3 = ApplyMandoFxResetDefault();
                var a4 = ApplyMandoClockDefaults();
                if (a1 || a2 || a3 || a4) TrySaveQuiet();
                return;
            }

            var parsed = JsonPersist.TryLoad<MidiMapFile>(FilePath, JsonOpts, out var failed, out var err);
            if (failed)
            {
                LoadFailed = true;
                LoadError = err;
                // Restaurar estado previo en memoria; no tocar el fichero.
                _bindings.Clear();
                _bindings.AddRange(previous);
                DeviceName = prevDevice;
                Leds = prevLeds;
                MandoNavigationDefaultsApplied = prevMando;
                MandoSheetNavDefaultsApplied = prevMandoSheet;
                MandoFxResetDefaultApplied = prevMandoFx;
                MandoClockDefaultsApplied = prevMandoClock;
                return;
            }

            parsed ??= new MidiMapFile();
            _bindings.Clear();
            DeviceName = parsed.DeviceName;
            Leds = NewDefaultLeds();
            MandoNavigationDefaultsApplied = parsed.MandoNavigationDefaultsApplied;
            MandoSheetNavDefaultsApplied = parsed.MandoSheetNavDefaultsApplied;
            MandoFxResetDefaultApplied = parsed.MandoFxResetDefaultApplied;
            MandoClockDefaultsApplied = parsed.MandoClockDefaultsApplied;
            if (parsed.Leds is not null)
            {
                Leds.Enabled = parsed.Leds.Enabled;
                if (parsed.Leds.FavoriteColors is { Count: > 0 })
                {
                    for (var i = 0; i < Math.Min(8, parsed.Leds.FavoriteColors.Count); i++)
                        if (!string.IsNullOrWhiteSpace(parsed.Leds.FavoriteColors[i]))
                            Leds.FavoriteColors[i] = parsed.Leds.FavoriteColors[i];
                }
                if (!string.IsNullOrWhiteSpace(parsed.Leds.RateNoteColor))
                    Leds.RateNoteColor = parsed.Leds.RateNoteColor;
            }
            foreach (var b in parsed.Bindings ?? new())
            {
                if (FindTarget(b.Target) is null) continue;
                b.Channel = Math.Clamp(b.Channel, 1, 16);
                b.Number = Math.Clamp(b.Number, 0, 127);
                b.Kind = b.IsNote ? "note" : "cc";
                RemoveBinding(b.Target);
                _bindings.Add(b);
            }
            var n1 = ApplyMandoNavigationDefaults();
            var n2 = ApplyMandoSheetNavDefaults();
            var n3 = ApplyMandoFxResetDefault();
            var n4 = ApplyMandoClockDefaults();
            if (n1 || n2 || n3 || n4) TrySaveQuiet();
        }
        catch (Exception ex)
        {
            LoadFailed = true;
            LoadError = ex.Message;
            _bindings.Clear();
            _bindings.AddRange(previous);
            DeviceName = prevDevice;
            Leds = prevLeds;
            MandoNavigationDefaultsApplied = prevMando;
            MandoSheetNavDefaultsApplied = prevMandoSheet;
                MandoFxResetDefaultApplied = prevMandoFx;
                MandoClockDefaultsApplied = prevMandoClock;
        }
    }

    private void TrySaveQuiet()
    {
        try { Save(); } catch { }
    }

    public void Save()
    {
        if (LoadFailed) return;
        Directory.CreateDirectory(Folder);
        var payload = new MidiMapFile
        {
            Version = 1,
            Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            DeviceName = DeviceName,
            Bindings = _bindings.Select(b => new MidiBinding
            {
                Target = b.Target,
                Kind = b.Kind,
                Channel = b.Channel,
                Number = b.Number
            }).ToList(),
            MandoNavigationDefaultsApplied = this.MandoNavigationDefaultsApplied,
            MandoSheetNavDefaultsApplied = this.MandoSheetNavDefaultsApplied,
            MandoFxResetDefaultApplied = this.MandoFxResetDefaultApplied,
            MandoClockDefaultsApplied = this.MandoClockDefaultsApplied,
            Leds = new MidiLedSettings
            {
                Enabled = Leds.Enabled,
                FavoriteColors = Enumerable.Range(1, 8).Select(FavoriteColorId).ToList(),
                RateNoteColor = Leds.RateNoteColor
            }
        };
        JsonPersist.SaveAtomic(FilePath, JsonSerializer.Serialize(payload, JsonOpts));
    }
}
