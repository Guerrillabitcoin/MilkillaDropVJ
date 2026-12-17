namespace MilkillaDropVJ.Models;

/// <summary>
/// Valores de las barras de un deck (multiplicadores del motor MilkDrop, estilo MilkDrop).
/// Se guardan en %APPDATA%\MilkillaDropVJ\deck-bars.json
/// </summary>
public sealed class DeckBarsState
{
    public string? Updated { get; set; }
    public int Deck { get; set; } = 1;

    public double AnimSpeed { get; set; } = 1.0;
    public double ZoomSpeed { get; set; } = 1.0;
    public double ZoomExp { get; set; } = 1.0;
    public double RotationSpeed { get; set; } = 1.0;
    public double WrapSpeed { get; set; } = 1.0;
    public double StretchSpeed { get; set; } = 1.0;

    public DeckBarsState Clone() => new()
    {
        Updated = Updated,
        Deck = Deck,
        AnimSpeed = AnimSpeed,
        ZoomSpeed = ZoomSpeed,
        ZoomExp = ZoomExp,
        RotationSpeed = RotationSpeed,
        WrapSpeed = WrapSpeed,
        StretchSpeed = StretchSpeed
    };
}
