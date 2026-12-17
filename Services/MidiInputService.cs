using System.Runtime.InteropServices;

namespace MilkillaDropVJ.Services;

public enum MidiMessageKind
{
    NoteOn,
    NoteOff,
    ControlChange
}

/// <summary>Mensaje MIDI corto (Note On/Off o Control Change) ya decodificado.</summary>
public sealed record MidiMessage(MidiMessageKind Kind, int Channel, int Number, int Value, string DeviceName)
{
    /// <summary>"CC ch1 #20 = 64" / "NoteOn ch1 #36 vel 100".</summary>
    public string Describe()
    {
        var k = Kind switch
        {
            MidiMessageKind.ControlChange => "CC",
            MidiMessageKind.NoteOn => "NoteOn",
            _ => "NoteOff"
        };
        return Kind == MidiMessageKind.ControlChange
            ? $"{k} ch{Channel} #{Number} = {Value}"
            : $"{k} ch{Channel} #{Number} vel {Value}";
    }
}

public sealed record MidiDeviceInfo(int Index, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Entrada MIDI de Windows vía winmm (midiIn*), sin dependencias NuGet.
/// Recibe Note On/Off y Control Change. El callback de winmm llega en un hilo multimedia:
/// MessageReceived se dispara en ese hilo; la UI debe hacer Dispatcher.BeginInvoke.
/// </summary>
public sealed class MidiInputService : IDisposable
{
    private const uint CALLBACK_FUNCTION = 0x00030000;
    private const uint MIM_DATA = 0x3C3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MIDIINCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwSupport;
    }

    private delegate void MidiInProc(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [DllImport("winmm.dll")]
    private static extern uint midiInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int midiInGetDevCaps(IntPtr uDeviceID, ref MIDIINCAPS lpMidiInCaps, uint cbMidiInCaps);

    [DllImport("winmm.dll")]
    private static extern int midiInOpen(out IntPtr lphMidiIn, uint uDeviceID, MidiInProc dwCallback, IntPtr dwInstance, uint dwFlags);

    [DllImport("winmm.dll")]
    private static extern int midiInStart(IntPtr hMidiIn);

    [DllImport("winmm.dll")]
    private static extern int midiInStop(IntPtr hMidiIn);

    [DllImport("winmm.dll")]
    private static extern int midiInReset(IntPtr hMidiIn);

    [DllImport("winmm.dll")]
    private static extern int midiInClose(IntPtr hMidiIn);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int midiInGetErrorText(int mmrError, System.Text.StringBuilder lpText, uint cchText);

    // Mantener viva la referencia al delegado mientras el driver lo usa (si no, el GC lo recoge y crashea).
    private readonly MidiInProc _proc;
    private IntPtr _handle = IntPtr.Zero;
    private readonly object _gate = new();

    public string? OpenDeviceName { get; private set; }
    public int OpenDeviceIndex { get; private set; } = -1;
    public bool IsOpen => _handle != IntPtr.Zero;

    /// <summary>Se dispara en el hilo multimedia de winmm.</summary>
    public event Action<MidiMessage>? MessageReceived;

    public MidiInputService()
    {
        _proc = MidiProc;
    }

    public static List<MidiDeviceInfo> ListDevices()
    {
        var list = new List<MidiDeviceInfo>();
        uint n;
        try { n = midiInGetNumDevs(); }
        catch { return list; }

        for (uint i = 0; i < n; i++)
        {
            var caps = new MIDIINCAPS();
            var rc = midiInGetDevCaps((IntPtr)i, ref caps, (uint)Marshal.SizeOf<MIDIINCAPS>());
            var name = rc == 0 && !string.IsNullOrWhiteSpace(caps.szPname) ? caps.szPname.Trim() : $"MIDI In {i}";
            list.Add(new MidiDeviceInfo((int)i, name));
        }
        return list;
    }

    /// <summary>
    /// El dispositivo que elegiste la última vez. Windows puede cambiarle el número («Mando - 1» → «Mando - 2»),
    /// así que si no está el nombre exacto se busca sin él. Sin elección previa no se abre ninguno: se elige en la lista.
    /// </summary>
    public static MidiDeviceInfo? FindMando(IEnumerable<MidiDeviceInfo> devices, string? savedName)
    {
        var name = BaseName(savedName);
        return name.Length == 0 ? null : devices.FirstOrDefault(d => BaseName(d.Name).Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Nombre sin el número que añade Windows: «2- Mando - 1» → «Mando».</summary>
    public static string BaseName(string? name) =>
        System.Text.RegularExpressions.Regex.Replace(name ?? "", @"^\s*\d+\s*-\s+|\s+-?\s*\d+\s*$", "").Trim();

    public bool Open(MidiDeviceInfo device, out string error)
    {
        lock (_gate)
        {
            CloseCore();
            error = "";
            try
            {
                var rc = midiInOpen(out var h, (uint)device.Index, _proc, IntPtr.Zero, CALLBACK_FUNCTION);
                if (rc != 0)
                {
                    error = $"No se pudo abrir '{device.Name}': {ErrorText(rc)}";
                    return false;
                }
                rc = midiInStart(h);
                if (rc != 0)
                {
                    midiInClose(h);
                    error = $"No se pudo iniciar '{device.Name}': {ErrorText(rc)}";
                    return false;
                }
                _handle = h;
                OpenDeviceName = device.Name;
                OpenDeviceIndex = device.Index;
                return true;
            }
            catch (Exception ex)
            {
                error = "Error abriendo MIDI: " + ex.Message;
                return false;
            }
        }
    }

    public void Close()
    {
        lock (_gate) CloseCore();
    }

    private void CloseCore()
    {
        if (_handle == IntPtr.Zero) return;
        var h = _handle;
        _handle = IntPtr.Zero;
        OpenDeviceName = null;
        OpenDeviceIndex = -1;
        try { midiInStop(h); } catch { }
        try { midiInReset(h); } catch { }
        try { midiInClose(h); } catch { }
    }

    private void MidiProc(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (wMsg != MIM_DATA) return;
        try
        {
            var packed = unchecked((int)(dwParam1.ToInt64() & 0xFFFFFFFF));
            var status = packed & 0xFF;
            var data1 = (packed >> 8) & 0x7F;
            var data2 = (packed >> 16) & 0x7F;
            var type = status & 0xF0;
            var channel = (status & 0x0F) + 1;

            MidiMessageKind kind;
            switch (type)
            {
                case 0x90:
                    kind = data2 == 0 ? MidiMessageKind.NoteOff : MidiMessageKind.NoteOn; // NoteOn vel 0 = NoteOff
                    break;
                case 0x80:
                    kind = MidiMessageKind.NoteOff;
                    break;
                case 0xB0:
                    kind = MidiMessageKind.ControlChange;
                    break;
                default:
                    return; // pitch bend, aftertouch, reloj, sysex… ignorados en fase 1
            }

            MessageReceived?.Invoke(new MidiMessage(kind, channel, data1, data2, OpenDeviceName ?? ""));
        }
        catch
        {
            // nunca dejar escapar excepciones al driver
        }
    }

    private static string ErrorText(int rc)
    {
        try
        {
            var sb = new System.Text.StringBuilder(256);
            if (midiInGetErrorText(rc, sb, (uint)sb.Capacity) == 0 && sb.Length > 0)
                return $"{sb} (código {rc})";
        }
        catch { }
        return "código " + rc;
    }

    public void Dispose() => Close();
}
