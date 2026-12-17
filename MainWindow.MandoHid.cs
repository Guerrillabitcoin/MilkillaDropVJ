using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t116: botones de grupo A–H del mando por HID. Con las Touch Strip Pages del mando, pulsar un Group cambia la página
/// de strips del mando pero no manda MIDI, así que el panel no se enteraba hasta tocar un strip.
/// El panel aprende solo qué bit HID es cada Group: pulsas un Group (no llega MIDI) y al tocar después un strip
/// de esa página, ese bit queda asociado a esa letra. Desde entonces, pulsar el Group cambia la hoja en el PC al momento.
/// </summary>
public partial class MainWindow
{
    private volatile int _hidCandidateBit = -1;
    private long _hidCandidateTick;
    private volatile bool _hidCandidateInvalid;
    private int _hidLogCount;
    private const int MandoGroupHidFirstBit = 82;

    private void HidLog(string text)
    {
        if (_hidLogCount++ > 6000) return;
        try { MilkillaLog.Write(text); } catch { }
    }

    /// <summary>Hilo HID.</summary>
    private void OnMandoHidButton(int bit)
    {
        var t = Environment.TickCount64;
        try { Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => HandleMandoHidButton(bit, t))); } catch { }
    }

    /// <summary>
    /// t119: la ruleta del mando va de 0 a 127 (modo absoluto de la plantilla) y se paraba en el tope, así que la lista
    /// de la Biblioteca no llegaba más allá. Al acercarse a un tope, el panel le devuelve el valor 64 al mando:
    /// la ruleta vuelve al centro y se puede seguir girando sin fin.
    /// </summary>
    private void RecenterMandoEncoder(MidiMessage m)
    {
        if (m.Kind != MidiMessageKind.ControlChange || m.Value is > 24 and < 104) return;
        try
        {
            if (_midiOut.IsOpen && _midiOut.SendControlChange(m.Channel, m.Number, 64))
                _midiLearn.SetEncoderLast(m.Channel, m.Number, 64);
        }
        catch { }
    }

    /// <summary>Hilo MIDI: si llega MIDI justo después de un botón HID, ese botón no es un Group.</summary>
    private void NoteMidiForHidLearn()
    {
        if (_hidCandidateBit < 0) return;
        if (Environment.TickCount64 - Interlocked.Read(ref _hidCandidateTick) < 250) _hidCandidateInvalid = true;
    }

    private void HandleMandoHidButton(int bit, long tick)
    {
        NoteHands(); // t128
        _hidTick = tick;
        if (bit is >= PadHidFirst and <= PadHidLast) OnPadHid(bit, tick); // t129
        var map = _settings.MandoGroupHidBits ??= new Dictionary<int, int>();
        // t118: en tu Mando los Group A–H llegan como bits 82–89 (medido el 14-12: A=82 … G=88; H=89 seguido).
        if (!map.TryGetValue(bit, out var gp) && bit is >= MandoGroupHidFirstBit and < MandoGroupHidFirstBit + 8)
            gp = bit - MandoGroupHidFirstBit;
        else if (!map.ContainsKey(bit))
            gp = -1;
        if (gp is >= 0 and < 8)
        {
            var page = _stripModes.Bank * 8 + gp;
            if (_stripModes.SetActivePage(page)) ScheduleStripModesSave();
            _stripLedPage = -1;
            RefreshStripModeUi();
            ResendStripLedsSoon();
            StatusText.Text = $"Group {StripModesService.PageLetter(page)} → hoja {StripModesService.PageLetter(page)} · {StripModesService.ModeName(page)} (deck {StripModesService.DeckOfPage(page)})";
            try { MilkillaLog.Write($"hoja de barras {StripModesService.PageLetter(page)} · {StripModesService.ModeName(page)} ← Group (HID bit {bit})"); } catch { }
            return;
        }
        Interlocked.Exchange(ref _hidCandidateTick, tick);
        _hidCandidateInvalid = false;
        _hidCandidateBit = bit;
        HidLog($"HID mando: botón bit {bit} (sin asignar; si es un Group, toca un strip para que lo aprenda)");
    }

    /// <summary>Llamado cuando un strip cambia la página (el mando ya estaba en otra página de strips).</summary>
    private void LearnGroupFromStrip(int page)
    {
        var bit = _hidCandidateBit;
        HidLog($"hoja de barras {StripModesService.PageLetter(page)} · {StripModesService.ModeName(page)} ← strip" + (bit < 0 ? " (sin botón HID antes)" : $" (botón HID {bit} antes)"));
        if (bit < 0) return;
        _hidCandidateBit = -1;
        var age = Environment.TickCount64 - Interlocked.Read(ref _hidCandidateTick);
        if (_hidCandidateInvalid || age > 10000)
        {
            HidLog($"HID mando: no aprendo bit {bit} ({(_hidCandidateInvalid ? "llegó MIDI justo después" : $"pasaron {age} ms")})");
            return;
        }
        var gp = page % 8;
        var map = _settings.MandoGroupHidBits ??= new Dictionary<int, int>();
        if (map.ContainsKey(bit) || map.ContainsValue(gp))
        {
            HidLog($"HID mando: no aprendo bit {bit} → {StripModesService.PageLetters[gp]} (ya hay uno de los dos asignado)");
            return;
        }
        map[bit] = gp;
        try { AppSettingsStore.Save(_settings); } catch { }
        StatusText.Text = $"Aprendido: botón Group {StripModesService.PageLetters[gp]} del mando. A partir de ahora cambia la hoja en el PC al pulsarlo ({map.Count}/8 aprendidos).";
        try { MilkillaLog.Write($"HID mando: bit {bit} = Group {StripModesService.PageLetters[gp]} (aprendidos {map.Count}/8)"); } catch { }
    }
}
