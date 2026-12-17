using System.IO;
using System.Text.Json;

namespace MilkillaDropVJ.Services;

/// <summary>Qué hace un slot (página × strip) de los modos de Smart Strips.</summary>
public enum StripSlotKind
{
    /// <summary>Página B, strips B–G: una de las 6 barras de rates (valor real = la barra; se publica en Local\MilkillaBeatDropRates).</summary>
    Rate,
    /// <summary>Valor guardado solo en el panel (color, LFO, sprites). No llega al visualizador.</summary>
    Panel,
    /// <summary>Crossfade compartido entre las 8 páginas (un solo valor 0–127). Solo panel por ahora (aún no hay 2 decks).</summary>
    Crossfade,
    /// <summary>Tiempo de transición compartido (strip H). 0–127 → 1–60 s (escala log). Se intenta escribir en beatdrop.ini.</summary>
    TransitionTime,
    /// <summary>Sin asignar. Se guarda el valor y se muestra, sin efecto.</summary>
    Free,
    /// <summary>t91: efecto VJ en directo (color, geometría, FX) → Local\MilkillaBeatDropFx(2), índice FxIndex.</summary>
    Fx,
    /// <summary>t125: ajuste de la mezcla compartido por los dos decks (hojas B y F: Calma, Recorte, Borde, Fuerza, Tiempo FX). Índice = FxIndex.</summary>
    Mix,
    /// <summary>t126: barra de una hoja MIX: mueve las dos decks a la vez. Índice = FxIndex (0–29).</summary>
    Duo
}

/// <summary>Definición de uno de los 8 slots de una página de Touch Strip.</summary>
public sealed record StripSlotDef(int Page, int Strip, string Label, StripSlotKind Kind, string? RateTargetId = null, int FxIndex = -1, int FxNeutralCc = 0)
{
    /// <summary>CC del strip en el mando: el banco 2 usa los mismos CC que el banco 1 (misma página del mando).</summary>
    /// t126: las hojas MIX usan los CC de la página en la que esté el mando.
    public int Cc => StripModesService.StripCcBase + (Page >= StripModesService.DuoPageFirst ? StripModesService.MandoPage : Page % 8) * 8 + Strip;
    public string StripLetter => StripModesService.StripLetters[Strip];
}

public sealed class StripModesFile
{
    /// <summary>2 = t91 (páginas Color/Geometría/FX con efectos reales). Al leer una versión 1 se ponen los FX en neutro.
    /// 3 = banco 2 (páginas A2–H2).</summary>
    public int Version { get; set; } = 3;
    public string? Updated { get; set; }
    /// <summary>Última página mostrada (A–H banco 1, A2–H2 banco 2).</summary>
    public string? ActivePage { get; set; }
    /// <summary>Página → 8 valores 0–127 (strips A–H). Rates = null. A=Crossfade y H=TransitionTime compartidos.</summary>
    public Dictionary<string, int?[]> Pages { get; set; } = new();
}

/// <summary>Resultado de mirar un CC entrante con la lógica de modos de strips.</summary>
public sealed class StripModesResult
{
    public bool Recognized { get; init; }
    public bool IsGroupButton { get; init; }
    /// <summary>Banco 2: flecha de página ‹ o › del mando.</summary>
    public bool IsBankButton { get; init; }
    /// <summary>t113: el botón de grupo / flecha se acaba de pulsar (aunque la página ya fuera esa).</summary>
    public bool Pressed { get; init; }
    public bool IsStrip { get; init; }
    public bool ModeChanged { get; init; }
    public int PreviousPage { get; init; }
    public int Page { get; init; }
    public int Strip { get; init; }
    public bool Applied { get; init; }
    public bool WaitingPickup { get; init; }
    public int IncomingCc { get; init; }
    public int StoredCc { get; init; }
    public StripSlotDef? Slot { get; init; }
}

/// <summary>
/// Modos de los 8 Smart Strips del mando según las 8 páginas Touch Strip.
/// Strip A de TODAS las páginas = Crossfade (compartido).
/// Strip H de TODAS las páginas = Tiempo de transición (compartido, 1–60 s).
/// t88: sin soft takeover. Cada página guarda el valor de sus 8 strips; al cambiar de página el panel
/// manda esos valores a los LEDs del mando y tocar un strip aplica su posición al momento.
/// Persistencia: %APPDATA%\MilkillaDropVJ\strip-modes.json (no toca midi-map.json).
/// </summary>
public sealed class StripModesService
{
    public const int StripCcBase = 48;
    public const int StripCcLast = 111;
    public const int GroupCcBase = 8;
    public const int GroupCcLast = 15;
    /// <summary>Banco 2: flechas de página del mando (plantilla «Milkilla VJ» t105). ‹ = banco 1, › = banco 2.</summary>
    public const int BankLeftCc = 112;
    public const int BankRightCc = 113;
    public const int Banks = 2;
    public const int PageCount = 8 * Banks;
    /// <summary>t126: hojas MIX (M1–M5), detrás de las de los dos bancos.</summary>
    public const int DuoPageFirst = PageCount;
    public const int DuoPages = 5;
    public const int TotalPages = PageCount + DuoPages;
    /// <summary>Página de Touch Strip (0–7) en la que está el mando.</summary>
    public static int MandoPage { get; private set; } = 1;
    public const int MandoChannel = 1;
    public const int PickupTolerance = 3;
    public const int RatesPage = 1; // página B
    public const int CrossfadeStrip = 0; // strip A
    public const int TransitionStrip = 7; // strip H

    public static readonly string[] PageLetters = { "A", "B", "C", "D", "E", "F", "G", "H" };
    public static readonly string[] StripLetters = { "A", "B", "C", "D", "E", "F", "G", "H" };

    public static readonly string[] ModeNames =
    {
        "Color",     // A
        "Directo",   // B (t125; antes Rates)
        "Geometría", // C
        "FX",        // D
        "Color",     // E → deck 2 (como A)
        "Directo",   // F → deck 2 (como B)
        "Geometría", // G → deck 2 (como C)
        "FX",        // H → deck 2 (como D)
        // banco 2 (flecha ›)
        "Sensibilidad", // A2
        "Textura",      // B2
        "Movimiento",   // C2
        "Ambiente",     // D2
        "Sensibilidad", // E2 → deck 2
        "Textura",      // F2
        "Movimiento",   // G2
        "Ambiente",     // H2
        // t126: hojas MIX (las dos decks a la vez)
        "Luces", "Color", "Forma", "Sonido", "Auto"
    };

    // t126: (etiqueta, neutro, explicación). Neutro 64 = cruzado: un deck va para un lado y el otro para el contrario.
    private static readonly (string Label, int Neutral, string Tip)[] DuoDefs =
    {
        ("SENS", 0, "Los dos decks reaccionan más a la música."),
        ("Hi-hat", 0, "Cada hi-hat separa un poco los colores."),
        ("Caja", 0, "Cada caja cambia el color y da un empujón de zoom."),
        ("Strobe", 0, "Strobe a tempo en los dos. Se apaga solo a los 4 compases."),
        ("Claros/Oscuros", 0, "Oscurece lo oscuro y abrillanta lo claro."),
        ("Luz cruzada", 64, "Sube la luz de un deck y baja la del otro."),

        ("Tonos opuestos", 0, "Gira el color de cada deck hacia un lado: arriba del todo son colores contrarios."),
        ("Saturación ×", 64, "Un deck gana color y el otro se queda en blanco y negro."),
        ("Negativo ×", 64, "Invierte los colores de un deck o del otro."),
        ("Frío/Cálido", 64, "Un deck se enfría y el otro se calienta."),
        ("Contraste", 64, "Contraste de los dos."),
        ("Solarizar", 0, "Solariza los dos."),

        ("Ondas", 0, "Ondas en los dos."),
        ("Caleido", 0, "Caleidoscopio con los mismos lados en los dos."),
        ("Giro ×", 64, "Cada deck gira hacia un lado."),
        ("Zoom ×", 64, "Uno se acerca y el otro se aleja."),
        ("Túnel ×", 64, "Uno entra en el túnel y el otro sale, con estela."),
        ("Espejo", 0, "Espejo en los dos."),

        ("Bajo distorsiona", 0, "El bajo deforma la imagen como si fuera líquida."),
        ("Bajo mueve", 0, "Con el bajo, un deck se acerca y el otro se aleja."),
        ("Agudos brillan", 0, "Los agudos encienden las zonas claras."),
        ("Graves/Agudos ×", 64, "Un deck escucha los graves y el otro los agudos."),
        ("Velocidad ×", 64, "Uno corre y el otro frena."),
        ("Suavizar", 0, "Reacción más lenta y redonda en los dos."),

        ("Cada", 0, "Cada cuántos compases cambia solo: no, 1, 2, 4, 8, 16 o 32."),
        ("Suavidad", 0, "Abajo = cambio en el golpe. Arriba = se mueve durante todo el tramo."),
        ("Luces", 0, "Cuánto toca el automático las barras de Luces (nunca el strobe)."),
        ("Color", 0, "Cuánto toca las de Color."),
        ("Forma", 0, "Cuánto toca las de Forma."),
        ("Sonido", 0, "Cuánto toca las de Sonido.")
    };
    public static int DuoNeutral(int id) => DuoDefs[id].Neutral;
    public static string DuoLabel(int id) => DuoDefs[id].Label;
    public static string DuoTip(int id) => DuoDefs[id].Tip;

    // t91: strips B–G de las páginas de efectos. (etiqueta, índice en el canal FX, CC neutro)
    private static readonly (string Label, int Fx, int Neutral)[] FxColor =
        { ("Brillo", 0, 64), ("Contraste", 1, 64), ("Saturación", 2, 64), ("Tono", 3, 0), ("Invertir", 4, 0), ("Master", 5, 127) };
    private static readonly (string Label, int Fx, int Neutral)[] FxGeom =
        { ("Zoom", 6, 64), ("Rotar", 7, 64), ("Giro", 8, 64), ("Caleido", 9, 0), ("Espejo", 10, 0), ("Pixelar", 11, 0) };
    private static readonly (string Label, int Fx, int Neutral)[] FxFx =
        { ("Strobe", 12, 0), ("Temblor", 13, 0), ("Pos X", 14, 64), ("Pos Y", 15, 64), ("Ondas", 16, 0), ("Ojo de pez", 17, 64) };

    // Banco 2: índices 22–45 del canal FX (el 18–21 es el reloj). Ver vis_milk2\milkilla_fx.h del fork.
    private static readonly (string Label, int Fx, int Neutral)[] FxSens =
        { ("Graves", 22, 64), ("Medios", 23, 64), ("Agudos", 24, 64), ("Ganancia", 25, 64), ("Suavizado", 26, 0), ("Pegada", 27, 64) };
    private static readonly (string Label, int Fx, int Neutral)[] FxTex =
        { ("Glow", 28, 0), ("RGB", 29, 0), ("Grano", 30, 0), ("Viñeta", 31, 0), ("Líneas TV", 32, 0), ("Posterizar", 33, 0) };
    private static readonly (string Label, int Fx, int Neutral)[] FxMov =
        { ("Estela", 34, 0), ("Túnel", 35, 64), ("Remolino", 36, 64), ("Deriva X", 37, 64), ("Deriva Y", 38, 64), ("Deformar", 39, 0) };
    private static readonly (string Label, int Fx, int Neutral)[] FxAmb =
        { ("Tinte", 40, 0), ("Cant. tinte", 41, 0), ("Gamma", 42, 64), ("Temperatura", 43, 64), ("Solarizar", 44, 0), ("Negros", 45, 0) };

    // t125: ajustes de la mezcla en las hojas B y F (strips C–G). Un solo valor para las dos hojas.
    public const int MixCalm = 0, MixKey = 1, MixEdge = 2, MixStrength = 3, MixTime = 4, MixCount = 5;
    private static readonly (string Label, int Default)[] MixDefs =
        { ("Calma", 0), ("Recorte", 14), ("Borde", 56), ("Fuerza", 127), ("Tiempo FX", 64) };

    private static readonly StripSlotDef[] Slots = BuildSlots();

    private static StripSlotDef[] BuildSlots()
    {
        var s = new StripSlotDef[TotalPages * 8];
        void Put(int page, int strip, string label, StripSlotKind kind, string? rate = null) =>
            s[page * 8 + strip] = new StripSlotDef(page, strip, label, kind, rate);

        // Strip A = Crossfade y strip H = Tiempo de transición en las 16 páginas (valores compartidos).
        for (var p = 0; p < TotalPages; p++)
        {
            Put(p, 0, "Crossfade", StripSlotKind.Crossfade);
            Put(p, 7, "Tiempo transición", StripSlotKind.TransitionTime);
        }

        void PutFx(int page, (string Label, int Fx, int Neutral)[] defs)
        {
            for (var i = 0; i < 6; i++)
                s[page * 8 + i + 1] = new StripSlotDef(page, i + 1, defs[i].Label, StripSlotKind.Fx, null, defs[i].Fx, defs[i].Neutral);
        }

        // t91: A/E Color, C/G Geometría, D/H FX → efectos reales en el visualizador (deck 1 / deck 2).
        PutFx(0, FxColor);
        PutFx(2, FxGeom);
        PutFx(3, FxFx);
        PutFx(4, FxColor);
        PutFx(6, FxGeom);
        PutFx(7, FxFx);

        // Banco 2: A2/E2 Sensibilidad, B2/F2 Textura, C2/G2 Movimiento, D2/H2 Ambiente.
        PutFx(8, FxSens);
        PutFx(9, FxTex);
        PutFx(10, FxMov);
        PutFx(11, FxAmb);
        PutFx(12, FxSens);
        PutFx(13, FxTex);
        PutFx(14, FxMov);
        PutFx(15, FxAmb);

        // t126: hojas MIX
        for (var i = 0; i < DuoDefs.Length; i++)
        {
            var page = DuoPageFirst + i / 6;
            s[page * 8 + i % 6 + 1] = new StripSlotDef(page, i % 6 + 1, DuoDefs[i].Label, StripSlotKind.Duo, null, i, DuoDefs[i].Neutral);
        }

        // t125: hojas B / F «Directo». Las rates Zoom, Rotación, Wrap, Stretch y Zoom Exp multiplican el movimiento
        // propio del preset, y casi todos los Guerrilla lo tienen a cero: no se notaban. Se queda Anim (velocidad),
        // y el resto pasan a ser ajustes que se notan siempre. Las otras rates siguen en el panel.
        foreach (var pg in new[] { 1, 5 })
        {
            Put(pg, 1, "Velocidad", StripSlotKind.Rate, "RateAnim");
            for (var i = 0; i < MixCount; i++)
                s[pg * 8 + 2 + i] = new StripSlotDef(pg, 2 + i, MixDefs[i].Label, StripSlotKind.Mix, null, i, MixDefs[i].Default);
        }

        return s;
    }

    public static StripSlotDef Slot(int page, int strip) => Slots[page * 8 + strip];

    /// <summary>t113: todos los slots de efectos (Fx) de un deck, en las 8 hojas de ese deck (2 bancos).</summary>
    public static IEnumerable<StripSlotDef> FxSlotsOfDeck(int deck)
    {
        foreach (var slot in Slots)
            if (slot is not null && slot.Kind == StripSlotKind.Fx && DeckOfPage(slot.Page) == deck)
                yield return slot;
    }

    /// <summary>t113: la misma hoja (mismo modo y banco) en el deck pedido. C → C (deck 1) / G (deck 2).</summary>
    public static int TwinPageOnDeck(int page, int deck)
    {
        page = Math.Clamp(page, 0, PageCount - 1);
        return BankOfPage(page) * 8 + (deck == 2 ? 4 : 0) + page % 4;
    }

    public static IEnumerable<StripSlotDef> SlotsOfPage(int page)
    {
        for (var i = 0; i < 8; i++) yield return Slot(page, i);
    }

    public static (int Page, int Strip)? DecodeStripCc(int cc)
    {
        if (cc < StripCcBase || cc > StripCcLast) return null;
        var off = cc - StripCcBase;
        return (off / 8, off % 8);
    }

    public static int? DecodeGroupCc(int cc) =>
        cc >= GroupCcBase && cc <= GroupCcLast ? cc - GroupCcBase : null;

    /// <summary>A–H en el banco 1; A2–H2 en el banco 2.</summary>
    public static string PageLetter(int page)
    {
        if (page >= DuoPageFirst) return "M" + (Math.Min(page, TotalPages - 1) - DuoPageFirst + 1);
        page = Math.Clamp(page, 0, PageCount - 1);
        return PageLetters[page % 8] + (page >= 8 ? "2" : "");
    }

    public static string ModeName(int page) => ModeNames[Math.Clamp(page, 0, TotalPages - 1)];

    /// <summary>«A» → 0, «A2» → 8 … -1 si no es una página.</summary>
    public static int ParsePage(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return -1;
        key = key.Trim();
        for (var p = 0; p < PageCount; p++)
            if (PageLetter(p).Equals(key, StringComparison.OrdinalIgnoreCase)) return p;
        return -1;
    }

    /// <summary>t73: páginas A–D = deck 1, E–H = deck 2 (igual en los dos bancos).</summary>
    public static int DeckOfPage(int page) => page < DuoPageFirst && page % 8 >= 4 ? 2 : 1;

    /// <summary>t126: hoja MIX (mueve las dos decks).</summary>
    public static bool IsDuoPage(int page) => page >= DuoPageFirst;

    /// <summary>Banco de una página: 0 = banco 1 (A–H), 1 = banco 2 (A2–H2).</summary>
    public static int BankOfPage(int page) => page >= 8 ? 1 : 0;

    /// <summary>CC 0–127 → segundos 1–60 (escala logarítmica para aprovechar el fader).</summary>
    public static double CcToTransitionSeconds(int cc)
    {
        cc = Math.Clamp(cc, 0, 127);
        // 1 * 60^(cc/127)
        var t = Math.Pow(60.0, cc / 127.0);
        return Math.Clamp(t, 1.0, 60.0);
    }

    /// <summary>Segundos 1–60 → CC 0–127 (inversa log).</summary>
    public static int TransitionSecondsToCc(double seconds)
    {
        seconds = Math.Clamp(seconds, 1.0, 60.0);
        var cc = (int)Math.Round(127.0 * Math.Log(seconds) / Math.Log(60.0));
        return Math.Clamp(cc, 0, 127);
    }

    public static string? FolderOverride { get; set; }

    public static string Folder => FolderOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MilkillaDropVJ");

    public static string FilePath => Path.Combine(Folder, "strip-modes.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly int[] _values = new int[TotalPages * 8];
    /// <summary>t125: valor con decimales de un fundido en curso (los fundidos largos iban a saltos con 0–127 enteros).</summary>
    private readonly double[] _fine = Enumerable.Repeat(double.NaN, TotalPages * 8).ToArray();
    private readonly int[] _mix = MixDefs.Select(d => d.Default).ToArray();

    /// <summary>t125: valor 0–127 de un ajuste de mezcla (MixCalm…MixTime).</summary>
    public int MixValue(int index) => _mix[Math.Clamp(index, 0, MixCount - 1)];
    public void SetMixValue(int index, int cc) => _mix[Math.Clamp(index, 0, MixCount - 1)] = Math.Clamp(cc, 0, 127);

    /// <summary>t125: como SetPanelValue, pero guarda los decimales para que el efecto se mueva sin saltos.</summary>
    public void SetPanelValueFine(int page, int strip, double v)
    {
        v = Math.Clamp(v, 0, 127);
        SetPanelValue(page, strip, (int)Math.Round(v));
        if (strip != CrossfadeStrip && strip != TransitionStrip) _fine[page * 8 + strip] = v;
    }
    private int _crossfade;
    private int _transitionCc = TransitionSecondsToCc(2.5);
    private readonly bool[] _hooked = new bool[8];
    private readonly int?[] _lastPhysical = new int?[8];
    private readonly bool[] _groupPressed = new bool[8];
    private readonly bool[] _bankPressed = new bool[Banks];

    /// <summary>
    /// t113: flanco de pulsación tolerante. En «gate» llega 127 al pulsar y 0 al soltar; si el botón estuviera
    /// en modo «toggle» llega 127 en una pulsación y 0 en la siguiente: esa segunda pulsación también cuenta.
    /// Así la hoja cambia SIEMPRE al pulsar el botón, sin esperar a tocar un strip.
    /// </summary>
    private static bool PressEdge(ref bool pressed, int value)
    {
        if (value >= 64)
        {
            var edge = !pressed;
            pressed = true;
            return edge;
        }
        if (pressed)
        {
            pressed = false; // soltar un botón gate
            return false;
        }
        return true; // 0 sin pulsación previa = segunda pulsación de un toggle
    }

    public int ActivePage { get; private set; } = RatesPage;

    /// <summary>Banco activo: 0 = banco 1, 1 = banco 2.</summary>
    public int Bank => BankOfPage(LastDeckPage);

    /// <summary>t126: la última hoja de deck (la de antes de abrir una MIX).</summary>
    public int LastDeckPage { get; private set; } = RatesPage;

    /// <summary>Cambia de banco manteniendo la letra de la página (B → B2).</summary>
    public bool SetBank(int bank) => SetActivePage(Math.Clamp(bank, 0, Banks - 1) * 8 + LastDeckPage % 8);
    public string? LoadWarning { get; private set; }

    public StripModesService()
    {
        for (var i = 0; i < 8; i++) _hooked[i] = true;
        ResetFx(1);
        ResetFx(2);
        for (var i = 0; i < DuoDefs.Length; i++) _values[(DuoPageFirst + i / 6) * 8 + i % 6 + 1] = DuoDefs[i].Neutral; // t126
    }

    /// <summary>t91: pone en neutro (sin efecto) las páginas Color, Geometría y FX de un deck.</summary>
    public void ResetFx(int deck)
    {
        foreach (var slot in Slots)
        {
            if (slot is null || slot.Kind != StripSlotKind.Fx) continue;
            if (DeckOfPage(slot.Page) != deck) continue;
            _values[slot.Page * 8 + slot.Strip] = slot.FxNeutralCc;
        }
    }

    /// <summary>t93: solo página Color (A/E): Brillo, Contraste, Saturación, Tono, Invertir, Master → neutro.</summary>
    public void ResetColor(int deck)
    {
        foreach (var slot in Slots)
        {
            if (slot is null || slot.Kind != StripSlotKind.Fx) continue;
            if (DeckOfPage(slot.Page) != deck) continue;
            if (!string.Equals(ModeName(slot.Page), "Color", StringComparison.Ordinal)) continue;
            _values[slot.Page * 8 + slot.Strip] = slot.FxNeutralCc;
        }
    }

    /// <summary>t99: índices FX que no deben persistir (Strobe 12, Temblor 13).</summary>
    private static bool IsVolatileFx(int fxIndex) => fxIndex == 12 || fxIndex == 13;

    /// <summary>t99: pone Strobe y Temblor de los dos decks en neutro.</summary>
    public void ResetVolatileFx()
    {
        foreach (var slot in Slots)
        {
            if (slot is null || slot.Kind != StripSlotKind.Fx || !IsVolatileFx(slot.FxIndex)) continue;
            _values[slot.Page * 8 + slot.Strip] = slot.FxNeutralCc;
        }
    }

    /// <summary>t132: imán en el centro de la barra (±4 de 127): ahí, centrado exacto. Fuera, sin saltos y con el recorrido entero.</summary>
    public static float Iman(float x)
    {
        const float z = 0.032f;
        var c = x - 0.5f;
        var a = Math.Abs(c);
        return a <= z ? 0.5f : 0.5f + Math.Sign(c) * (a - z) / (0.5f - z) * 0.5f;
    }

    /// <summary>
    /// t131: «Invertir» a medias es gris plano (la imagen y su negativo se anulan): con Ben Böhmer, 40 % de noes así y 12 % sin eso.
    /// Ahora la barra se queda cerca de la imagen o cerca del negativo y cruza la mitad de golpe.
    /// </summary>
    public static float SinGris(float x) =>
        x <= 0.48f ? x / 0.48f * 0.18f : x >= 0.52f ? 0.82f + (x - 0.52f) / 0.48f * 0.18f : 0.18f + (x - 0.48f) / 0.04f * 0.64f;

    /// <summary>t91: los 18 valores 0..1 del canal FX de un deck (orden de BeatDropFxChannel).</summary>
    public float[] FxValues(int deck)
    {
        var outv = new float[BeatDropFxChannel.Count];
        foreach (var slot in Slots)
        {
            if (slot is null || slot.Kind != StripSlotKind.Fx || DeckOfPage(slot.Page) != deck) continue;
            if (slot.FxIndex < 0 || slot.FxIndex >= outv.Length) continue;
            var cc = _values[slot.Page * 8 + slot.Strip];
            // t99: zona muerta del strobe: hasta CC 12 no destellea (un roce de la barra no lo enciende).
            if (slot.FxIndex == 12 && cc <= 12) cc = 0;
            var fine = _fine[slot.Page * 8 + slot.Strip]; // t125
            outv[slot.FxIndex] = !double.IsNaN(fine) && Math.Abs(fine - cc) <= 0.51
                ? BeatDropFxChannel.CcToNorm(fine)
                : BeatDropFxChannel.CcToNorm(cc);
            if (slot.FxIndex == 4) outv[4] = SinGris(outv[4]); // t131
            if (slot.FxIndex is 6 or 7 or 14 or 15) outv[slot.FxIndex] = Iman(outv[slot.FxIndex]); // t132: Zoom, Rotar, Pos X, Pos Y
        }
        return outv;
    }

    public bool IsHooked(int strip) => _hooked[Math.Clamp(strip, 0, 7)];

    public int CrossfadeCc
    {
        get => _crossfade;
        set => _crossfade = Math.Clamp(value, 0, 127);
    }

    public int TransitionCc
    {
        get => _transitionCc;
        set => _transitionCc = Math.Clamp(value, 0, 127);
    }

    public double TransitionSeconds
    {
        get => CcToTransitionSeconds(_transitionCc);
        set => _transitionCc = TransitionSecondsToCc(value);
    }

    public int GetPanelValue(int page, int strip)
    {
        if (strip == CrossfadeStrip) return _crossfade;
        if (strip == TransitionStrip) return _transitionCc;
        if (Slot(page, strip).Kind == StripSlotKind.Mix) return _mix[Slot(page, strip).FxIndex]; // t125
        return _values[page * 8 + strip];
    }

    public void SetPanelValue(int page, int strip, int cc)
    {
        cc = Math.Clamp(cc, 0, 127);
        if (strip == CrossfadeStrip)
        {
            _crossfade = cc;
            return;
        }
        if (strip == TransitionStrip)
        {
            _transitionCc = cc;
            return;
        }
        if (Slot(page, strip).Kind == StripSlotKind.Mix) // t125
        {
            _mix[Slot(page, strip).FxIndex] = cc;
            return;
        }
        _fine[page * 8 + strip] = double.NaN;
        _values[page * 8 + strip] = cc;
    }

    public bool SetActivePage(int page)
    {
        page = Math.Clamp(page, 0, TotalPages - 1);
        if (page < DuoPageFirst) { LastDeckPage = page; MandoPage = page % 8; }
        if (page == ActivePage) return false;
        ActivePage = page;
        // t88: ya no se desenganchan los strips al cambiar de página (antes: soft takeover).
        for (var i = 0; i < 8; i++) _lastPhysical[i] = null;
        return true;
    }

    public StripModesResult Handle(MidiMessage m, Func<StripSlotDef, int> storedCcOf)
    {
        if (m.Kind != MidiMessageKind.ControlChange || m.Channel != MandoChannel)
            return new StripModesResult();

        if (m.Number is BankLeftCc or BankRightCc)
        {
            var bi = m.Number == BankRightCc ? 1 : 0;
            var prevPage = ActivePage;
            var press = PressEdge(ref _bankPressed[bi], m.Value);
            var changed = press && SetBank(bi);
            return new StripModesResult
            {
                Recognized = true,
                IsBankButton = true,
                Pressed = press,
                ModeChanged = changed,
                PreviousPage = prevPage,
                Page = ActivePage
            };
        }

        if (DecodeGroupCc(m.Number) is int gp)
        {
            var prevPage = ActivePage;
            var press = PressEdge(ref _groupPressed[gp], m.Value);
            var changed = press && SetActivePage(Bank * 8 + gp);
            return new StripModesResult
            {
                Recognized = true,
                IsGroupButton = true,
                Pressed = press,
                ModeChanged = changed,
                PreviousPage = prevPage,
                Page = ActivePage
            };
        }

        if (DecodeStripCc(m.Number) is { } ps)
        {
            var (mandoPage, strip) = ps;
            // t126: con una hoja MIX abierta, los strips son suyos (salvo que el mando haya cambiado de página sin avisar).
            var page = IsDuoPage(ActivePage) && mandoPage == MandoPage ? ActivePage : Bank * 8 + mandoPage; // banco 2: el mismo strip del mando va a la página A2–H2
            var prevPage = ActivePage;
            var modeChanged = SetActivePage(page);
            var slot = Slot(page, strip);
            var incoming = Math.Clamp(m.Value, 0, 127);
            var stored = Math.Clamp(storedCcOf(slot), 0, 127);

            // t88: sin soft takeover. Tocar el strip aplica su posición al momento, sin pasar por el valor guardado.
            var applied = true;
            _hooked[strip] = true;
            _lastPhysical[strip] = incoming;

            if (applied && slot.Kind != StripSlotKind.Rate)
                SetPanelValue(page, strip, incoming);

            return new StripModesResult
            {
                Recognized = true,
                IsStrip = true,
                ModeChanged = modeChanged,
                PreviousPage = prevPage,
                Page = page,
                Strip = strip,
                Applied = applied,
                WaitingPickup = !applied,
                IncomingCc = incoming,
                StoredCc = stored,
                Slot = slot
            };
        }

        return new StripModesResult();
    }

    public static bool CrossesOrReaches(int? previousPhysical, int incoming, int stored, int tolerance)
    {
        if (Math.Abs(incoming - stored) <= tolerance) return true;
        if (previousPhysical is int prev)
        {
            var lo = Math.Min(prev, incoming) - tolerance;
            var hi = Math.Max(prev, incoming) + tolerance;
            if (stored >= lo && stored <= hi) return true;
        }
        return false;
    }

    public void Load()
    {
        LoadWarning = null;
        try
        {
            if (!File.Exists(FilePath)) return;
            var parsed = JsonSerializer.Deserialize<StripModesFile>(File.ReadAllText(FilePath), JsonOpts);
            if (parsed is null) return;
            if (!string.IsNullOrWhiteSpace(parsed.ActivePage))
            {
                var idx = ParsePage(parsed.ActivePage);
                if (idx >= 0) { ActivePage = idx; LastDeckPage = idx; MandoPage = idx % 8; }
            }
            if (parsed.Pages is not null)
            {
                int? xf = null;
                int? tr = null;
                foreach (var (key, vals) in parsed.Pages)
                {
                    var p = ParsePage(key);
                    if (p < 0 || vals is null) continue;
                    if (vals.Length > 0 && vals[0].HasValue)
                    {
                        var v0 = vals[0]!.Value;
                        if (p == ActivePage) xf = v0;
                        else xf ??= v0;
                    }
                    if (vals.Length > 7 && vals[7].HasValue)
                    {
                        var v7 = vals[7]!.Value;
                        if (p == ActivePage) tr = v7;
                        else tr ??= v7;
                    }
                    for (var s = 1; s < Math.Min(7, vals.Length); s++)
                        if (vals[s].HasValue) SetPanelValue(p, s, vals[s]!.Value);
                }
                if (xf.HasValue) _crossfade = Math.Clamp(xf.Value, 0, 127);
                if (tr.HasValue) _transitionCc = Math.Clamp(tr.Value, 0, 127);
            }
            // t91: en la versión 1 esas páginas eran solo de panel (gamma, LFO, sprites…): empezar los FX en neutro.
            if (parsed.Version < 2)
            {
                ResetFx(1);
                ResetFx(2);
            }
            // t99: Strobe y Temblor no se recuerdan entre sesiones: al abrir el panel empiezan en 0
            // (se quedaban guardados y el visualizador arrancaba destelleando en blanco).
            ResetVolatileFx();
        }
        catch (Exception ex)
        {
            LoadWarning = "strip-modes.json no se pudo leer (" + ex.Message + "); valores de modos a 0.";
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var payload = new StripModesFile
        {
            Version = 3,
            Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ActivePage = PageLetter(LastDeckPage)
        };
        for (var p = 0; p < PageCount; p++)
        {
            var arr = new int?[8];
            for (var s = 0; s < 8; s++)
            {
                var slot = Slot(p, s);
                if (slot.Kind == StripSlotKind.Rate) arr[s] = null;
                else if (slot.Kind == StripSlotKind.Crossfade) arr[s] = _crossfade;
                else if (slot.Kind == StripSlotKind.TransitionTime) arr[s] = _transitionCc;
                else if (slot.Kind == StripSlotKind.Mix) arr[s] = _mix[slot.FxIndex];
                else arr[s] = _values[p * 8 + s];
            }
            payload.Pages[PageLetter(p)] = arr;
        }
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
