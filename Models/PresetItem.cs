using System.ComponentModel;

namespace MilkillaDropVJ.Models;

/// <summary>Un preset .milk de la biblioteca.</summary>
public sealed class PresetItem : INotifyPropertyChanged
{
    /// <summary>Ruta absoluta al .milk.</summary>
    public string FullPath { get; init; } = "";

    /// <summary>Clave relativa al root de MilkDrop 3.31 (como en preset-marks.json).</summary>
    public string RelativeKey { get; init; } = "";

    /// <summary>Nombre del archivo sin ruta.</summary>
    public string Name { get; init; } = "";

    /// <summary>Carpeta relativa bajo Presets\ (categoría).</summary>
    public string Category { get; init; } = "";

    /// <summary>favorite | discard | null si sin marca.</summary>
    public string? Mark { get; set; }

    /// <summary>Posición 1-based en la cola de rotación; null si no está.</summary>
    public int? QueueOrdinal { get; set; }

    private bool _isActive;
    private bool _isActiveDeck2;

    /// <summary>true = cargado en VisualizadorDrop 1 (deck 1).</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActiveAny)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveBadge)));
        }
    }

    /// <summary>true = cargado en VisualizadorDrop 2 (deck 2).</summary>
    public bool IsActiveDeck2
    {
        get => _isActiveDeck2;
        set
        {
            if (_isActiveDeck2 == value) return;
            _isActiveDeck2 = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActiveDeck2)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActiveAny)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveBadge)));
        }
    }

    public bool IsActiveAny => _isActive || _isActiveDeck2;

    public string ActiveBadge =>
        _isActive && _isActiveDeck2 ? "▶12" :
        _isActive ? "▶1" :
        _isActiveDeck2 ? "▶2" : "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsFavorite => Mark == "favorite";
    public bool IsDiscard => Mark == "discard";

    public string MarkLabel => Mark switch
    {
        "favorite" => "★",
        "discard" => "✕",
        _ => ""
    };

    /// <summary>Texto del botón ordinal a la izquierda: número o "+".</summary>
    public string QueueLabel => QueueOrdinal is int n ? n.ToString() : "+";

    public string DisplayName => string.IsNullOrEmpty(MarkLabel) ? Name : MarkLabel + "  " + Name;
}
