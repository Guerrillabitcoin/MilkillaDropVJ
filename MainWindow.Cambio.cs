using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t132: el automático sigue los cambios de la música y no solo los compases.
///  · sospecha   → empieza a «tocar» él: golpecitos en el beat, casi sin notarse, que crecen compás a compás
///  · confirmado → cambia un deck en el siguiente «1» (el que más lleva puesto) y, si el cambio es grande, el otro 4 compases después
///  · descartado → se apaga solo y no cambia nada
/// En los tramos sin bombo no cambia el visual: de eso ya se encarga la espera al drop. Si estás tocando tú, no da golpecitos.
/// </summary>
public partial class MainWindow
{
    private const double CambioMinProgress = 0.3;  // un visual recién puesto no se quita
    private const double CambioGrande = 3.0;
    private const int CambioHandsMs = 6000;
    private readonly CambioMusica _cambio = new();
    private int _cambioPend;         // deck que cambia en el próximo «1»
    private bool _cambioLos2;

    private void CambioOnBeat(BeatInfo b)
    {
        if (b.Confidence < 0.3) return;
        var e = _cambio.Beat(b.Kick, b.LowDb, b.MidDb, b.HighDb);
        if (e is CambioEstado.Sospecha or CambioEstado.Confirmado or CambioEstado.Descartado)
            _rec?.Write("cambio", new() { ["what"] = e.ToString().ToLowerInvariant(), ["d"] = Math.Round(_cambio.Distancia, 2), ["quiet"] = _autoQuietBars });
        if (!AutoSmart || !(AutoOn(1) || AutoOn(2)) || _emDeck != 0 || _parRun is not null || _momentoLoading is not null) { _cambioPend = 0; return; }

        var mine = Environment.TickCount64 - _handsTick > CambioHandsMs && !_playDown && _run is null;
        if (mine && (e is CambioEstado.Sospecha or CambioEstado.Sigue))
        {
            var n = _cambio.Nivel;
            var calm = _autoQuietBars >= AutoHoldQuietBars;
            GpuMixer.NoteTap(false, (float)(0.06 + 0.34 * n), 0f, calm ? 700 : 260);
            GpuMixer.PlayFx(calm ? 3 : 1, (float)((calm ? 0.10 : 0.12) + (calm ? 0.15 : 0.45) * n), 6, BarMs(out _) / 4, BarMs(out _) * 0.5);
        }
        if (e == CambioEstado.Confirmado && _autoQuietBars < AutoHoldQuietBars)
        {
            var best = 0;
            for (var d = 1; d <= 2; d++)
                if (AutoOn(d) && !_autoHeld[d] && _autoAfterDrop[d] < 0 && AutoProgress(d) >= CambioMinProgress && (best == 0 || AutoProgress(d) > AutoProgress(best))) best = d;
            _cambioPend = best;
            _cambioLos2 = _cambio.Distancia >= CambioGrande;
            if (best != 0) StatusText.Text = $"Auto: la música ha cambiado; en el próximo «1» cambia el deck {best}.";
        }
        if (_cambioPend == 0 || b.BeatInBar != 3) return;
        var p = _cambioPend;
        _cambioPend = 0;
        if (!AutoOn(p) || _autoHeld[p] || AutoProgress(p) < CambioMinProgress) return; // te has adelantado tú, o ya ha entrado otro
        var o = 3 - p;
        AutoFire(p, $"Cambio D{p} (cambio de música)");
        if (_cambioLos2 && AutoOn(o) && !_autoHeld[o] && AutoProgress(o) >= CambioMinProgress) _autoAfterDrop[o] = AutoSecondDeckBars - 1;
        MilkillaLog.Write($"auto: la música ha cambiado (×{_cambio.Distancia:0.0}) → D{p}" + (_cambioLos2 ? $" y D{o} en {AutoSecondDeckBars} compases" : ""));
    }
}
