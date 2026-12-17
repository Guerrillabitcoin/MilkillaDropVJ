using System.Runtime.InteropServices;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Salida MIDI de Windows vía winmm (midiOut*), sin dependencias NuGet. Paralelo a <see cref="MidiInputService"/>.
/// Se usa para mandar feedback de LEDs al mando (Note On / CC con el índice de color en la velocity/valor).
/// </summary>
public sealed class MidiOutputService : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MIDIOUTCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public ushort wTechnology;
        public ushort wVoices;
        public ushort wNotes;
        public ushort wChannelMask;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")]
    private static extern uint midiOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int midiOutGetDevCaps(IntPtr uDeviceID, ref MIDIOUTCAPS lpMidiOutCaps, uint cbMidiOutCaps);

    [DllImport("winmm.dll")]
    private static extern int midiOutOpen(out IntPtr lphMidiOut, uint uDeviceID, IntPtr dwCallback, IntPtr dwInstance, uint dwFlags);

    [DllImport("winmm.dll")]
    private static extern int midiOutShortMsg(IntPtr hMidiOut, uint dwMsg);

    [DllImport("winmm.dll")]
    private static extern int midiOutReset(IntPtr hMidiOut);

    [DllImport("winmm.dll")]
    private static extern int midiOutClose(IntPtr hMidiOut);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int midiOutGetErrorText(int mmrError, System.Text.StringBuilder lpText, uint cchText);

    private IntPtr _handle = IntPtr.Zero;
    private readonly object _gate = new();

    public string? OpenDeviceName { get; private set; }
    public int OpenDeviceIndex { get; private set; } = -1;
    public bool IsOpen => _handle != IntPtr.Zero;

    /// <summary>Mensajes cortos enviados correctamente desde que se abrió (diagnóstico).</summary>
    public int SentCount { get; private set; }
    public string? LastSent { get; private set; }

    public static List<MidiDeviceInfo> ListDevices()
    {
        var list = new List<MidiDeviceInfo>();
        uint n;
        try { n = midiOutGetNumDevs(); }
        catch { return list; }

        for (uint i = 0; i < n; i++)
        {
            var caps = new MIDIOUTCAPS();
            var rc = midiOutGetDevCaps((IntPtr)i, ref caps, (uint)Marshal.SizeOf<MIDIOUTCAPS>());
            var name = rc == 0 && !string.IsNullOrWhiteSpace(caps.szPname) ? caps.szPname.Trim() : $"MIDI Out {i}";
            list.Add(new MidiDeviceInfo((int)i, name));
        }
        return list;
    }

    /// <summary>
    /// Salida que corresponde a una entrada: mismo nombre exacto (p. ej. "Mando - 1"),
    /// si no, la que se llame igual sin contar el número que añade Windows.
    /// </summary>
    public static MidiDeviceInfo? FindMatching(IEnumerable<MidiDeviceInfo> outputs, string? inputName)
    {
        var list = outputs.ToList();
        if (!string.IsNullOrWhiteSpace(inputName))
        {
            var exact = list.FirstOrDefault(d => d.Name.Equals(inputName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }
        return MidiInputService.FindMando(list, inputName);
    }

    public bool Open(MidiDeviceInfo device, out string error)
    {
        lock (_gate)
        {
            CloseCore();
            error = "";
            try
            {
                var rc = midiOutOpen(out var h, (uint)device.Index, IntPtr.Zero, IntPtr.Zero, 0);
                if (rc != 0)
                {
                    error = $"No se pudo abrir la salida '{device.Name}': {ErrorText(rc)}";
                    return false;
                }
                _handle = h;
                OpenDeviceName = device.Name;
                OpenDeviceIndex = device.Index;
                SentCount = 0;
                return true;
            }
            catch (Exception ex)
            {
                error = "Error abriendo salida MIDI: " + ex.Message;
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
        try { midiOutReset(h); } catch { }
        try { midiOutClose(h); } catch { }
    }

    /// <summary>Note On (velocity 0 = apagado en el mando).</summary>
    public bool SendNoteOn(int channel, int note, int velocity) =>
        SendShort(0x90, channel, note, velocity, $"NoteOn ch{channel} #{note} vel {velocity}");

    public bool SendNoteOff(int channel, int note) =>
        SendShort(0x80, channel, note, 0, $"NoteOff ch{channel} #{note}");

    public bool SendControlChange(int channel, int cc, int value) =>
        SendShort(0xB0, channel, cc, value, $"CC ch{channel} #{cc} = {value}");

    /// <summary>Envía feedback del mismo tipo que el binding (nota → Note On con velocity; CC → CC con valor).</summary>
    public bool SendFeedback(bool isNote, int channel, int number, int value) =>
        isNote ? SendNoteOn(channel, number, value) : SendControlChange(channel, number, value);

    private bool SendShort(int statusBase, int channel, int data1, int data2, string desc)
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) return false;
            channel = Math.Clamp(channel, 1, 16);
            data1 = Math.Clamp(data1, 0, 127);
            data2 = Math.Clamp(data2, 0, 127);
            var msg = (uint)(statusBase | (channel - 1)) | ((uint)data1 << 8) | ((uint)data2 << 16);
            try
            {
                var rc = midiOutShortMsg(_handle, msg);
                if (rc != 0) return false;
                SentCount++;
                LastSent = desc;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static string ErrorText(int rc)
    {
        try
        {
            var sb = new System.Text.StringBuilder(256);
            if (midiOutGetErrorText(rc, sb, (uint)sb.Capacity) == 0 && sb.Length > 0)
                return $"{sb} (código {rc})";
        }
        catch { }
        return "código " + rc;
    }

    public void Dispose() => Close();
}
