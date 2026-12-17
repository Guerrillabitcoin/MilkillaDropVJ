namespace MilkillaDropVJ.Models;

/// <summary>settings.json en %APPDATA%\MilkillaDropVJ (no borrar claves existentes).</summary>
public sealed class AppSettingsState
{
    public string BeatDropPath { get; set; } = "";
    public string SpoutSender { get; set; } = "Milkilla";
    public bool CloseBeatDropOnExit { get; set; } = true;

    public string? LastLoadedPreset { get; set; }
    public string? LastLoadedPresetName { get; set; }
    public string? LastLoadedPreset2 { get; set; }
    public string? LastLoadedPresetName2 { get; set; }

    /// <summary>true (por defecto) = ocultar los textos de BeatDrop.</summary>
    public bool HideBeatDropTexts { get; set; } = true;

    /// <summary>Resolución fija de la salida Spout «Milkilla» (y tamaño forzado de los decks).</summary>
    public int MixOutputWidth { get; set; } = 1920;
    public int MixOutputHeight { get; set; } = 1080;

    /// <summary>Publicar Spout Milkilla / Milkilla1 Deck / Milkilla2 Deck desde el panel.</summary>
    public bool MilkillaSpoutEnabled { get; set; } = true;

    // ---------- t122: rendimiento ----------
    /// <summary>Escala de render de las decks en % (100 = a la resolución de salida).</summary>
    public int DeckRenderScale { get; set; } = 100;
    /// <summary>Nitidez del reescalado en la mezcla GPU (0–100), solo cuando las decks van por debajo de la salida.</summary>
    public int SharpenPercent { get; set; } = 50;

    /// <summary>true = la ventana de salida «Milkilla» no muestra la barra con los nombres D1/D2.</summary>
    public bool OutputHideLabels { get; set; }

    /// <summary>true = abrir la salida «Milkilla» a pantalla completa, sin bordes y sin letras.</summary>
    public bool OutputFullscreen { get; set; }

    // ---------- t100: reloj musical ----------
    /// <summary>Escuchar el audio del PC y calcular BPM / compases / frases.</summary>
    public bool ClockEnabled { get; set; } = true;
    /// <summary>Cuantizar las cargas: off, beat, bar, phrase.</summary>
    public string ClockQuantize { get; set; } = "off";
    /// <summary>Strobe a tempo (el strip Strobe pasa a ser la intensidad del destello sincronizado).</summary>
    public bool ClockStrobeSync { get; set; }
    /// <summary>0 negra, 1 corchea, 2 semicorchea, 3 blanca, 4 solo el 1 del compás.</summary>
    public int ClockStrobeDiv { get; set; }
    /// <summary>Compases por frase (8, 16 o 32).</summary>
    public int ClockPhraseBars { get; set; } = 16;
    /// <summary>Adelanto del destello respecto a lo que se oye (ms, puede ser negativo).</summary>
    public int ClockOffsetMs { get; set; }
    /// <summary>Cuánto antes del compás se manda la carga (lo que tarda el deck en cambiar).</summary>
    public int ClockAnticipateMs { get; set; } = 100;
    /// <summary>Grabar la sesión (números, sin audio) en milkilla\sesiones para aprender de cómo tocas.</summary>
    public bool RecordSessions { get; set; } = true;

    // ---------- t90: vistas embebidas en el panel ----------
    /// <summary>true = Milkilla1 Deck se muestra embebido (miniatura DWM); false = ventana suelta.</summary>
    public bool EmbedDeck1 { get; set; } = true;
    /// <summary>true = Milkilla2 Deck embebido; false = ventana suelta.</summary>
    public bool EmbedDeck2 { get; set; } = true;
    /// <summary>true = mostrar la mezcla embebida (D1+D2 con fundido) en el strip del panel.</summary>
    public bool EmbedMixInPanel { get; set; } = true;

    // ---------- t112: zonas sueltas y vista 4:3 ----------
    /// <summary>Alto (DIP) de la franja de pantallas D1 · Mezcla · D2 en el panel.</summary>
    public double EmbedStripHeight { get; set; } = 240;
    /// <summary>Cómo se ven las decks en el panel: 0 = 4:3, 1 = completa, 2 = estirar.</summary>
    public int EmbedViewMode { get; set; }
    /// <summary>Zonas del panel sacadas a su propia ventana (pantallas, navegacion, hoja, barras).</summary>
    public Dictionary<string, ZoneWindowState>? Zones { get; set; } = new();

    // ---------- t116 ----------
    /// <summary>Botones de grupo A–H del mando aprendidos por HID: bit del informe → grupo (0 = A … 7 = H).</summary>
    public Dictionary<int, int>? MandoGroupHidBits { get; set; } = new();
}
