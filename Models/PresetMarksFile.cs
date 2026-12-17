using System.Text.Json;
using System.Text.Json.Serialization;

namespace MilkillaDropVJ.Models;

public sealed class PresetMarksFile
{
    [JsonPropertyName("root")]
    public string Root { get; set; } = "";

    [JsonPropertyName("updated")]
    public string? Updated { get; set; }

    /// <summary>Último preset cargado en BeatDrop desde Milkilla (clave relativa).</summary>
    [JsonPropertyName("lastLoaded")]
    public string? LastLoaded { get; set; }

    [JsonPropertyName("marks")]
    public Dictionary<string, string> Marks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Notas libres por preset (misma clave relativa que marks).</summary>
    [JsonPropertyName("notes")]
    public Dictionary<string, string> Notes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cualquier otra clave del JSON se conserva al reescribir el archivo.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
