using System.Windows;
using System.Windows.Controls;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>t108: chuleta del mando con lo que hace cada botón ahora mismo.</summary>
public partial class MainWindow : Window
{
    private MandoMapWindow? _mandoMap;

    private void OpenMandoMap()
    {
        if (_mandoMap is not null && _mandoMap.IsLoaded) { _mandoMap.Activate(); return; }
        _mandoMap = new MandoMapWindow(BuildMandoMap) { Owner = this };
        _mandoMap.Closed += (_, _) => _mandoMap = null;
        _mandoMap.Show();
    }

    /// <summary>Lo que el mapa MIDI asigna a ese CC del mando (canal 1), o el texto por defecto.</summary>
    private string MandoBound(int cc, string fallback)
    {
        try
        {
            var b = _midiLearn.BindingForPhysical(isNote: false, StripModesService.MandoChannel, cc);
            var t = b is null ? null : MidiLearnService.FindTarget(b.Target);
            return t?.Label ?? fallback;
        }
        catch { return fallback; }
    }

    private IReadOnlyList<MandoMapItem> BuildMandoMap()
    {
        var list = new List<MandoMapItem>();
        var page = _stripModes.ActivePage;
        var bank = _stripModes.Bank;

        // Columna derecha, de arriba abajo
        const string blendSec = "Columna derecha · fusión de decks (con el crossfade)";
        list.Add(new(blendSec, "PERFORM", 32, "Recorte luma: D2 encima de D1", _blendMode == 5));
        list.Add(new(blendSec, "NOTES", 33, "Diferencia+ (más luz y color)", _blendMode == 4));
        list.Add(new(blendSec, "LOCK", 34, "Contornos de D2 en neón sobre D1 · SHIFT: bloquear BPM", _blendMode == 3));
        list.Add(new(blendSec, "TUNE", 35, "Desplazar: D1 dobla la imagen de D2 · SHIFT: división del strobe", _blendMode == 2));
        list.Add(new(blendSec, "SWING", 36, "Recorte D1: D1 encima de D2 · SHIFT: strobe a tempo", _blendMode == 1));
        list.Add(new(blendSec, "SELECT", 37, "Normal", _blendMode == 0));

        const string bankSec = "Flechas de página · bancos";
        list.Add(new(bankSec, "‹", StripModesService.BankLeftCc, "Banco 1: Color, Directo, Geometría, FX", bank == 0));
        list.Add(new(bankSec, "›", StripModesService.BankRightCc, "Banco 2: Sensibilidad, Textura, Movimiento, Ambiente", bank == 1));

        const string groupSec = "Botones de grupo · hoja de barras";
        for (var g = 0; g < 8; g++)
        {
            var p = bank * 8 + g;
            list.Add(new(groupSec, StripModesService.PageLetters[g], StripModesService.GroupCcBase + g,
                $"{StripModesService.PageLetter(p)} · {StripModesService.ModeName(p)} · deck {StripModesService.DeckOfPage(p)}", p == page));
        }

        var stripSec = $"Strips · hoja {StripModesService.PageLetter(page)} ({StripModesService.ModeName(page)}, deck {StripModesService.DeckOfPage(page)})";
        for (var s = 0; s < 8; s++)
        {
            var slot = StripModesService.Slot(page, s);
            list.Add(new(stripSec, "Strip " + slot.StripLetter, slot.Cc, slot.Label));
        }

        const string clockSec = "Reloj y marcas";
        list.Add(new(clockSec, "TEMPO", 42, MandoBound(42, "Tap tempo")));
        list.Add(new(clockSec, "PLAY", 43, "ME GUSTA · varias seguidas: ritmo · SHIFT: «este es el 1»"));
        list.Add(new(clockSec, "REC", 46, "NO me gusta y cambia la fusión · 2: limpia · 3 o más: al parar cae otro visual · mantener: esa emergencia no ha funcionado · SHIFT: marcar un drop"));
        list.Add(new(clockSec, "MACRO", 26, MandoBound(26, "Me gusta lo que se ve")));
        list.Add(new(clockSec, "LEVEL", 27, MandoBound(27, "No me gusta lo que se ve")));
        list.Add(new(clockSec, "AUTO", 30, MandoBound(30, "Cuantizar cargas")));

        const string navSec = "Navegación y carga";
        list.Add(new(navSec, "D-pad 1", 21, MandoBound(21, "Cursor por la hoja")));
        list.Add(new(navSec, "D-pad 2", 23, MandoBound(23, "Cursor por la hoja")));
        list.Add(new(navSec, "D-pad 3", 24, MandoBound(24, "Cursor por la hoja")));
        list.Add(new(navSec, "D-pad 4", 22, MandoBound(22, "Cursor por la hoja")));
        list.Add(new(navSec, "NOTE REPEAT", 25, MandoBound(25, "Carga la casilla del cursor (SHIFT: deck 2)")));
        list.Add(new(navSec, "IN 1", 40, MandoBound(40, "Ruleta → deck 1")));
        list.Add(new(navSec, "Auriculares", 41, MandoBound(41, "Ruleta → deck 2")));
        list.Add(new(navSec, "BROWSE", 31, MandoBound(31, "libre")));
        list.Add(new(navSec, "CLEAR", 19, "Calma: frena el parpadeo (no → media → fuerte) · SHIFT: efectos a neutro"));
        list.Add(new(navSec, "DUPLICATE", 20, MandoBound(20, "Mantener + pad de barras = guardar barras (SHIFT: deck 2)")));
        list.Add(new(navSec, "MST", 38, MandoBound(38, "libre")));
        list.Add(new(navSec, "GRP", 39, MandoBound(39, "libre")));

        const string leftSec = "Columna izquierda · hojas MIX (las dos decks a la vez)";
        for (var i = 0; i < LeftCcs.Length; i++)
        {
            var mp = StripModesService.DuoPageFirst + i;
            list.Add(new(leftSec, LeftNames[i], LeftCcs[i], MandoBound(LeftCcs[i], $"Hoja MIX {StripModesService.ModeName(mp)}: las dos decks (otra vez = volver · SHIFT = a cero)"), page == mp));
        }
        list.Add(new(leftSec, "SHIFT", -1, "Cargar en deck 2 · con LOCK/TUNE/SWING: reloj · con GRID: solo deck 2 · con MUTE: transición corta"));

        const string resetSec = "Transiciones y reset (t125)";
        list.Add(new(resetSec, "MUTE", CcMute, $"Preparar transición: crossfade al otro deck en {TransitionBars:0} compases (SHIFT: 2); el que se apaga queda limpio"));
        list.Add(new(resetSec, "SOLO", CcSolo, $"Apaga despacio la hoja de barras activa ({PageOffBars:0} compases) · SHIFT: la del otro deck"));
        list.Add(new(resetSec, "GRID", CcGrid, "Todas las hojas de los 2 decks a neutro (lento) · SHIFT: solo deck 2"));

        const string padSec = "Matriz y escenas";
        list.Add(new(padSec, "Pads columnas A–D", -1, "Cargan la .milk de la hoja activa (SHIFT: deck 2)"));
        list.Add(new(padSec, "Pads columnas E–H", -1, "Transiciones 1–16 en el 4×4 de abajo: pad = entra despacio en el deck 1 (SHIFT: deck 2), otra vez = vuelve · DUPLICATE + pad = guardar ahí tus barras"));
        for (var i = 0; i < MacroCount; i++)
            list.Add(new("Transiciones (pads 1–16)", $"Pad {i + 1}", -1, $"{MacroName(i)} · {MacroBarsText(i)}", IsMacroOn(i, 1) || IsMacroOn(i, 2)));
        const string upSec = "Luces y parejas de la hoja (4×4 de arriba a la derecha)";
        foreach (var i in new[] { 16, 17, 18, 19, 22, 23 }) list.Add(new(upSec, $"Pad {i + 1}", -1, LightName(i), LightOn(i)));
        for (var n = 1; n <= MomentoPads; n++)
        {
            var mo = PadMomento(PlaylistSheetsStore.ActiveSheet(_playlists), n);
            list.Add(new(upSec, $"Pad {MomentoFirstPad + n}", -1, mo is null ? "Pareja vacía (DUPLICATE + pad = guardar)" : "Pareja: " + mo.Name + " · más pulsaciones = otros efectos", IsPairOn(PlaylistSheetsStore.ActiveSheet(_playlists), n)));
        }
        list.Add(new(padSec, "Escenas 1–8", -1, "Hojas 1–8 (encendida = activa)"));
        return list;
    }
}
