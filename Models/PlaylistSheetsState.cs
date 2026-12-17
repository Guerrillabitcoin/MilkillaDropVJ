namespace MilkillaDropVJ.Models;

/// <summary>Estado de hojas (matriz 8×8), cola de rotación y tiempos. Archivo: playlist-sheets.json.</summary>
public sealed class PlaylistSheetsState
{
    /// <summary>2 = t113 (presets de barras abajo). 3 = t114: .milk en las 4 columnas de la izquierda (8 filas × 4),
    /// presets de barras en las 4 de la derecha (dos bloques 4×4 numerados desde abajo, como los pads de un mando de 4×4),
    /// siempre 8 hojas (Scene 1–8) y el resto en el archivo.</summary>
    public int Version { get; set; } = 3;
    public string? Updated { get; set; }

    /// <summary>Id de la hoja activa (pads / editor).</summary>
    public string? ActiveSheetId { get; set; }

    /// <summary>
    /// Segundos entre cambios de la cola de rotación del panel.
    /// 0 = no cambia (por defecto, para poder probar sin saltos).
    /// Máximo recomendado: 300 (5 minutos).
    /// </summary>
    public double ChangeIntervalSeconds { get; set; }

    /// <summary>Tiempo de transición Blend (segundos, 1–60). Refleja el fader H compartido.</summary>
    public double TransitionSeconds { get; set; } = 2.5;

    /// <summary>Si true, los pads nota 0–63 cargan la casilla de la hoja activa (sin tocar midi-map.json).</summary>
    public bool PadsUseActiveSheet { get; set; } = true;

    /// <summary>Cola ordinal de rotación: RelativeKey en orden 1, 2, 3…</summary>
    public List<string> RotationQueue { get; set; } = new();

    /// <summary>Índice actual dentro de RotationQueue (0-based). -1 = ninguno.</summary>
    public int RotationIndex { get; set; } = -1;

    public List<PlaylistSheet> Sheets { get; set; } = new();

    /// <summary>t114: hojas guardadas fuera de las 8 (se cargan en una hoja con clic derecho en su pestaña).</summary>
    public List<PlaylistSheet> ArchivedSheets { get; set; } = new();

    /// <summary>t113: modo auto por deck. Compases entre cambios automáticos (0 = apagado).</summary>
    public int AutoBars1 { get; set; }
    public int AutoBars2 { get; set; }
    /// <summary>t114: modo auto por deck por tiempo (segundos; 0 = no). Si hay compases, mandan los compases.</summary>
    public double AutoSeconds1 { get; set; }
    public double AutoSeconds2 { get; set; }
    /// <summary>t121: el cambio automático sigue la música (espera en los breakdowns, entra en el drop) y aprende de tus sesiones.</summary>
    public bool AutoSmart { get; set; } = true;

    /// <summary>t127: packs que ya han tenido su hoja (no se vuelven a crear solas si las borras).</summary>
    public List<string> PacksMade { get; set; } = new();

    /// <summary>t114: siempre 8 hojas, una por Scene del mando.</summary>
    public const int SheetSlots = 8;
}

/// <summary>
/// t113: preset de barras. Foto de todas las hojas de faders de un deck (Color, Rates, Geometría, FX,
/// Sensibilidad, Textura, Movimiento, Ambiente). No incluye crossfade ni tiempo de transición.
/// </summary>
public sealed class BarPreset
{
    public string Name { get; set; } = "";
    public string? Saved { get; set; }
    /// <summary>Deck del que se guardó (solo informativo; se puede cargar en cualquiera).</summary>
    public int FromDeck { get; set; } = 1;
    /// <summary>Índice del canal FX (0–45) → valor CC 0–127.</summary>
    public Dictionary<int, int> Fx { get; set; } = new();
    /// <summary>Clave de la barra de rate (AnimSpeed, ZoomSpeed…) → valor.</summary>
    public Dictionary<string, double> Rates { get; set; } = new();
}

/// <summary>t127: pareja de una hoja. Auto = la eligió Milkilla (se puede volver a elegir); si no, la guardaste tú.</summary>
public sealed class SheetPair
{
    public string Name { get; set; } = "";
    public bool Auto { get; set; } = true;
    public string Key1 { get; set; } = "";
    public string Key2 { get; set; } = "";
    public string Blend { get; set; } = "Recorte luma";
    public int Crossfade { get; set; } = 64;
    /// <summary>t130: elegida entre toda la base Guerrilla, no solo entre los presets de la hoja.</summary>
    public bool FromDb { get; set; }
    public Dictionary<int, int> Fx1 { get; set; } = new();
    public Dictionary<int, int> Fx2 { get; set; } = new();
    public Dictionary<string, double> Rates1 { get; set; } = new();
    public Dictionary<string, double> Rates2 { get; set; } = new();
}

/// <summary>Una hoja tipo lista de reproducción: nombre + 64 casillas (8 columnas × 8 filas, column-major).</summary>
public sealed class PlaylistSheet
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Hoja 1";

    /// <summary>
    /// 64 entradas. Índice = col*8 + row (columna 0 de arriba abajo, luego col 1…).
    /// Null o vacío = casilla libre. Valor = RelativeKey del .milk.
    /// </summary>
    public List<string?> Slots { get; set; } = Enumerable.Repeat<string?>(null, 64).ToList();

    /// <summary>Color de grupo de cada casilla (mismo índice que Slots). Id de paleta ("rojo"…) o null = sin color.</summary>
    public List<string?> Colors { get; set; } = Enumerable.Repeat<string?>(null, 64).ToList();

    /// <summary>
    /// t114: presets de barras de esta hoja. 32 casillas en las 4 columnas de la derecha del mando (E–H),
    /// numeradas desde abajo como los pads de un mando de 4×4: 1–4 la fila de abajo, 5–8 la de encima… 13–16 cierran
    /// el primer bloque 4×4 y 17–32 el bloque de arriba. Índice = número − 1.
    /// </summary>
    public List<BarPreset?> BarPresets { get; set; } = Enumerable.Repeat<BarPreset?>(null, BarPresetCount).ToList();

    /// <summary>t127: pack del que sale esta hoja (null = hecha a mano; «*momentos» = sus parejas son los momentos 1–8).</summary>
    public string? Pack { get; set; }

    /// <summary>t127: parejas de la hoja (pads 25–32): dos presets suyos, uno por deck, con sus barras.</summary>
    public List<SheetPair?> Pairs { get; set; } = new();
    public const int PairCount = 8;

    /// <summary>t114: las .milk ocupan las 4 columnas de la izquierda (A–D, 8 filas). Las 4 de la derecha son presets de barras.</summary>
    public const int MilkCols = 4;
    public const int MilkSlots = 8 * MilkCols;
    public const int BarPresetCount = 32;

    /// <summary>true si la casilla (índice column-major) es de .milk (columnas A–D).</summary>
    public static bool IsMilkIndex(int index) => index >= 0 && index < MilkSlots;

    /// <summary>t115: solo se usan 16 presets de barras (bloque 4×4 de abajo a la derecha, como los pads 1–16 de un mando de 4×4).
    /// El 4×4 de arriba a la derecha queda sin asignar.</summary>
    public const int BarPresetUsed = 16;

    /// <summary>true si la columna (0–7) es de presets de barras.</summary>
    public static bool IsBarCol(int col) => col >= MilkCols;

    /// <summary>Columna 4–7 y fila visual (0 = arriba) → índice 0–31 del preset de barras (número − 1, desde abajo).</summary>
    public static int BarIndexOf(int col, int row) => (7 - row) * 4 + (col - MilkCols);

    /// <summary>true si la hoja no tiene ni .milk ni presets de barras.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Slots.All(string.IsNullOrWhiteSpace) && (BarPresets is null || BarPresets.All(b => b is null));

    public static int IndexOf(int col, int row) => col * 8 + row;
    public static (int Col, int Row) FromIndex(int index) => (index / 8, index % 8);
}
