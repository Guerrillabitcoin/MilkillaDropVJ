namespace MilkillaDropVJ.Models;

/// <summary>t112: estado de una zona del panel que se puede sacar a su propia ventana (se guarda en settings.json).</summary>
public sealed class ZoneWindowState
{
    /// <summary>true = la zona está fuera del panel, en su propia ventana.</summary>
    public bool Detached { get; set; }
    public bool HasBounds { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    /// <summary>Zoom manual (1 = 100 %).</summary>
    public double Zoom { get; set; } = 1.0;
    /// <summary>true = escalar solo para llenar la ventana.</summary>
    public bool AutoZoom { get; set; } = true;
    /// <summary>Tamaño que tenía la zona dentro del panel (DIP): base del ajuste automático.</summary>
    public double BaseWidth { get; set; }
    public double BaseHeight { get; set; }
}
