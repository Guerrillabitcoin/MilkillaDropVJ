using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t129: salud del mando. Hasta ahora el MIDI se abría una vez al arrancar: si Windows o el programa del mando reiniciaban el
/// puerto, el mando seguía encendido pero el panel no lo oía y no se podían cambiar presets (17-12, desde 03:07:01).
///  · Si cambia la lista de dispositivos MIDI, se reconecta solo.
///  · Si llegan pulsaciones de pads por USB pero no por MIDI, se reconecta y, mientras, esos pads cargan igual.
///  · Si pasan 2 minutos sin oír nada del mando (ni USB ni MIDI, como el 17-12), se reabren los dos una vez por si acaso.
///  · Botón «Mando» en la cabecera: verde = conectado; pulsarlo reconecta sin cerrar el panel.
/// Todo queda en panel.log con «Mando:».
/// </summary>
public partial class MainWindow
{
    private const int PadHidFirst = 18, PadHidLast = 81, PlayHid = 106;
    private const int WmDeviceChange = 0x0219;
    private const int MandoSilenceMs = 120000;
    private long _midiTick, _mandoReconnectTick, _hidTick;
    private bool _silenceTried;
    private int _padsMudos;
    private string _midiList = "";
    private bool _midiHeard, _hidWas, _reconnecting;
    private DispatcherTimer? _deviceTimer;
    private Button? _mandoBtn;

    private void InitMando()
    {
        _midiList = MidiList();
        _mandoHidShift.ConnectionChanged += on => { try { Dispatcher.BeginInvoke(new Action(() => MandoHidChanged(on))); } catch { } };
        _mandoHidShift.ButtonReleased += bit =>
        {
            if (bit == PlayHid) { try { Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(PlayUp)); } catch { } }
        };
        _hidWas = _mandoHidShift.Connected;
        MilkillaLog.Write($"Mando: USB {(_hidWas ? "conectado" : "no encontrado")} · MIDI {(_midi.IsOpen ? "abierto «" + _midi.OpenDeviceName + "»" : "cerrado")} · entradas: {_midiList}");
        UpdateMandoButton();
    }

    private static string MidiList() => string.Join(" | ", MidiInputService.ListDevices().Select(d => d.Name));

    private void UpdateMandoButton()
    {
        if (_mandoBtn is null) return;
        var ok = _midi.IsOpen && _mandoHidShift.Connected;
        _mandoBtn.Content = ok ? "Mando ●" : "Mando ✖";
        _mandoBtn.Foreground = ok ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.OrangeRed;
    }

    private void MandoHidChanged(bool on)
    {
        if (on != _hidWas) MilkillaLog.Write("Mando: USB " + (on ? "conectado" : "desconectado"));
        _hidWas = on;
        UpdateMandoButton();
    }

    /// <summary>Windows avisa de que se ha enchufado o quitado algo: se mira un poco después, cuando se calma.</summary>
    private void OnDeviceChange()
    {
        if (_deviceTimer is null)
        {
            _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _deviceTimer.Tick += (_, _) =>
            {
                _deviceTimer!.Stop();
                var l = MidiList();
                if (l == _midiList) return;
                MilkillaLog.Write($"Mando: cambian las entradas MIDI: {_midiList} → {l}");
                _ = ReconnectMando("cambió la lista de dispositivos");
            };
        }
        _deviceTimer.Stop();
        _deviceTimer.Start();
    }

    /// <summary>Cada pocos segundos: el silencio total puede ser que no toques o que se haya colgado. Reabrir no molesta a nadie.</summary>
    private void CheckMandoSilence()
    {
        var last = Math.Max(Interlocked.Read(ref _midiTick), _hidTick);
        if (last == 0) return;
        if (Environment.TickCount64 - last < MandoSilenceMs) { _silenceTried = false; return; }
        if (_silenceTried) return;
        _silenceTried = true;
        _ = ReconnectMando("2 minutos sin oírlo", quiet: true);
    }

    private async Task ReconnectMando(string why, bool quiet = false)
    {
        if (_reconnecting) return;
        _reconnecting = true;
        try
        {
            _mandoReconnectTick = Environment.TickCount64;
            MilkillaLog.Write("Mando: reconecto (" + why + ")");
            if (!quiet) StatusText.Text = "Mando: reconectando…";
            // cerrar en otro hilo: con el driver colgado, midiInClose puede no volver
            var close = Task.Run(() => { _midi.Close(); _midiOut.Close(); });
            if (await Task.WhenAny(close, Task.Delay(2500)) != close)
            {
                MilkillaLog.Write("Mando: el puerto MIDI no se deja cerrar");
                StatusText.Text = "Mando: el puerto MIDI está colgado. Cierra Milkilla, desenchufa el mando 10 segundos y vuelve a abrir.";
                return;
            }
            _mandoHidShift.Reopen();
            await Task.Delay(400);
            _midiList = MidiList();
            RefreshMidiDevices();
            _stripLedPage = -1;
            try { RefreshStripModeUi(); ResendStripLedsSoon(); ResendBlendLedsSoon(); } catch { }
            _padsMudos = 0;
            _playDown = false;
            MilkillaLog.Write("Mando: MIDI " + (_midi.IsOpen ? "abierto «" + _midi.OpenDeviceName + "»" : "cerrado"));
            if (!quiet) StatusText.Text = _midi.IsOpen ? "Mando: reconectado." : "Mando: no aparece. Mira que esté enchufado y el programa del mando abierto.";
        }
        catch (Exception ex) { MilkillaLog.Write("Mando: reconectar: " + ex.Message); }
        finally { _reconnecting = false; UpdateMandoButton(); }
    }

    /// <summary>
    /// ¿Está abierto otro programa que usa el mando para sí? Entonces sus pads no son para Milkilla. Los nombres de proceso
    /// (sin .exe, uno por línea) van en %APPDATA%\MilkillaDropVJ\programas-del-mando.txt; sin ese archivo, ninguno.
    /// </summary>
    private static bool OtroProgramaLlevaElMando()
    {
        try
        {
            var f = System.IO.Path.Combine(MidiLearnService.Folder, "programas-del-mando.txt");
            if (!System.IO.File.Exists(f)) return false;
            foreach (var n in System.IO.File.ReadAllLines(f))
                if (n.Trim().Length > 0 && Process.GetProcessesByName(n.Trim()).Length > 0) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Un pad pulsado, visto por USB. Si en 200 ms no llega su MIDI, el puerto está mudo.</summary>
    private async void OnPadHid(int bit, long tick)
    {
        await Task.Delay(200);
        if (Interlocked.Read(ref _midiTick) >= tick - 80) { _padsMudos = 0; return; }
        if (!_midiHeard || _reconnecting || _midiLearn.IsLearning || _mandoHidShift.ShiftDownOrRecent(600)) return; // con SHIFT el pad no manda MIDI
        if (++_padsMudos < 3) return; // uno suelto puede ser casualidad
        if (OtroProgramaLlevaElMando()) return;
        var i = bit - PadHidFirst;
        var note = (7 - i / 8) * 8 + i % 8;
        if (_padsMudos == 3) MilkillaLog.Write("Mando: llegan pads por USB pero no por MIDI; los atiendo por USB");
        try { TryLoadSheetPad(note); } catch (Exception ex) { MilkillaLog.Write("Mando: pad por USB: " + ex.Message); }
        if (Environment.TickCount64 - _mandoReconnectTick > 15000) await ReconnectMando("el MIDI está mudo");
    }

    // ------------------------------------------------------------------ mantener = mientras dure (pads de efectos y fusión)

    private const int HoldMs = 400;
    private int _padNote = -1;
    private (int Idx, int[] Decks, long Tick, int Note)? _padHold;
    private (int Before, long Tick)? _blendHold;

    private async void PadHeld(int idx, int[] decks)
    {
        var tick = Environment.TickCount64;
        _padHold = (idx, decks, tick, _padNote);
        await Task.Delay(HoldMs);
        if (_padHold is not { } h || h.Tick != tick) return;
        // sigue apretado: lo quieres ya, no en 8 compases
        foreach (var d in decks)
        {
            if (!IsMacroOn(idx, d)) continue;
            var ms = Math.Clamp(BarMs(out _) / 4, 150, 600);
            foreach (var (fx, cc) in Macros[idx].Fx)
                if (FxSlot(d, fx) is { } slot) GlideFx(slot.Page, slot.Strip, cc, ms);
        }
        StartGlides();
    }

    private void PadUp(int note)
    {
        if (_padHold is not { } h || h.Note != note) return; // con dos pads a la vez, solo cuenta el suyo
        _padHold = null;
        if (Environment.TickCount64 - h.Tick < HoldMs) return; // toque corto: se queda puesto, como siempre
        foreach (var d in h.Decks)
            if (IsMacroOn(h.Idx, d)) ToggleMacro(h.Idx, d, "Pad mantenido", 0.5);
    }

    private void BlendUp()
    {
        if (_blendHold is not { } h) return;
        _blendHold = null;
        if (Environment.TickCount64 - h.Tick >= HoldMs && h.Before != _blendMode) SetBlendMode(h.Before, "Mando (mantenido) → ");
    }
}
