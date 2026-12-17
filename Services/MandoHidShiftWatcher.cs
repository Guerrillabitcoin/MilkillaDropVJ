using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Lee el botón SHIFT físico del mando directamente por USB HID.
/// El SHIFT del mando no manda MIDI con la plantilla de el programa del mando, pero sí aparece
/// en el informe de entrada HID 0x01 (bit 105). Se abre en modo compartido, así que
/// el programa del mando sigue funcionando igual. Solo lectura: no escribe LEDs.
/// </summary>
public sealed class MandoHidShiftWatcher : IDisposable
{
    private const int ShiftBit = 105;

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, uint f);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, uint i, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, out uint req, IntPtr dev);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string n, uint acc, uint share, IntPtr sec, uint disp, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle h, byte[] buf, int len, out int read, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);
    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int flags; public IntPtr reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES { public int Size; public ushort Vid; public ushort Pid; public ushort Ver; }

    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _shiftDown;
    private volatile bool _connected;
    private byte _sceneDown; // bit 0 = Scene 1 … bit 7 = Scene 8
    /// <summary>Scene 1–8 del mando pulsado (1–8). Llega aunque las Matrix Pages estén activadas y el botón no mande MIDI.</summary>
    public event Action<int>? ScenePressed;

    /// <summary>
    /// t116: cualquier otro botón recién pulsado (número de bit del informe HID 0x01). Sirve para los botones de
    /// grupo A–H, que con las Touch Strip Pages del mando cambian la página de strips pero no mandan MIDI.
    /// Llega en el hilo HID.
    /// </summary>
    public event Action<int>? ButtonPressed;
    /// <summary>t129: botón soltado (mismo número de bit).</summary>
    public event Action<int>? ButtonReleased;
    /// <summary>t129: el mando aparece o desaparece del USB.</summary>
    public event Action<bool>? ConnectionChanged;
    private readonly byte[] _prevButtons = new byte[16];
    private SafeFileHandle? _handle;
    private long _shiftReleasedTicks;

    /// <summary>true mientras el SHIFT del mando está pulsado.</summary>
    public bool ShiftDown => _shiftDown;

    /// <summary>true si se pudo abrir el HID del mando.</summary>
    public bool Connected => _connected;

    /// <summary>
    /// SHIFT pulsado ahora, o soltado hace menos de <paramref name="graceMs"/> ms.
    /// Margen por si se suelta el SHIFT una fracción antes que la ruleta.
    /// </summary>
    public bool ShiftDownOrRecent(int graceMs)
    {
        if (_shiftDown) return true;
        var t = Interlocked.Read(ref _shiftReleasedTicks);
        return t != 0 && Environment.TickCount64 - t <= graceMs;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null) return;
            _stop = false;
            _thread = new Thread(Loop) { IsBackground = true, Name = "MandoHidShift" };
            _thread.Start();
        }
    }

    private void Loop()
    {
        while (!_stop)
        {
            SafeFileHandle? h = null;
            try
            {
                h = OpenMandoHid();
                if (h is null)
                {
                    SleepStep(2000);
                    continue;
                }
                lock (_gate) _handle = h;
                _connected = true;
                Array.Clear(_prevButtons);
                try { ConnectionChanged?.Invoke(true); } catch { }

                var buf = new byte[64];
                while (!_stop)
                {
                    if (!ReadFile(h, buf, buf.Length, out var read, IntPtr.Zero)) break;
                    if (read < 17 || buf[0] != 0x01) continue;
                    var down = (buf[2 + ShiftBit / 8] & (1 << (ShiftBit % 8))) != 0;
                    if (_shiftDown && !down) Interlocked.Exchange(ref _shiftReleasedTicks, Environment.TickCount64);
                    _shiftDown = down;

                    // Scene 1–8 = bits 1–8 del informe 0x01 (byte 2, bits 1–7, y byte 3, bit 0).
                    byte scenes = 0;
                    for (var scene = 1; scene <= 8; scene++)
                    {
                        var bit = scene; // bit 1 = Scene 1
                        var on = (buf[2 + bit / 8] & (1 << (bit % 8))) != 0;
                        if (on) scenes |= (byte)(1 << (scene - 1));
                    }
                    var pressed = (byte)(scenes & ~_sceneDown);
                    _sceneDown = scenes;

                    // t116: resto de botones (bytes 1–16 del informe). Bits nuevos = botón recién pulsado.
                    if (ButtonPressed is not null)
                    {
                        var n = Math.Min(16, read - 1);
                        for (var by = 0; by < n; by++)
                        {
                            var now = buf[1 + by];
                            var fresh = (byte)(now & ~_prevButtons[by]);
                            var gone = (byte)(_prevButtons[by] & ~now);
                            _prevButtons[by] = now;
                            for (var bi = 0; gone != 0 && bi < 8; bi++)
                                if ((gone & (1 << bi)) != 0 && (by - 1) * 8 + bi is >= 0 and var off) { try { ButtonReleased?.Invoke(off); } catch { } }
                            if (fresh == 0) continue;
                            for (var bi = 0; bi < 8; bi++)
                            {
                                if ((fresh & (1 << bi)) == 0) continue;
                                var bit = (by - 1) * 8 + bi; // mismo número que ShiftBit / escenas (buf[2 + bit/8])
                                if (bit < 0 || bit == ShiftBit || (bit >= 1 && bit <= 8)) continue;
                                try { ButtonPressed?.Invoke(bit); } catch { }
                            }
                        }
                    }
                    if (pressed != 0)
                    {
                        for (var scene = 1; scene <= 8; scene++)
                        {
                            if ((pressed & (1 << (scene - 1))) == 0) continue;
                            try { ScenePressed?.Invoke(scene); } catch { }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                var was = _connected;
                _connected = false;
                _shiftDown = false;
                if (was) { try { ConnectionChanged?.Invoke(false); } catch { } }
                lock (_gate) _handle = null;
                try { h?.Dispose(); } catch { }
            }
            if (!_stop) SleepStep(1500);
        }
    }

    private void SleepStep(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (!_stop && Environment.TickCount64 < end) Thread.Sleep(100);
    }

    private static SafeFileHandle? OpenMandoHid()
    {
        Guid g;
        HidD_GetHidGuid(out g);
        var set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        try
        {
            for (uint i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA();
                d.cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>();
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out var req, IntPtr.Zero);
                if (req == 0) continue;
                var det = Marshal.AllocHGlobal((int)req);
                string? path = null;
                try
                {
                    Marshal.WriteInt32(det, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, det, req, out req, IntPtr.Zero))
                        path = Marshal.PtrToStringUni(det + 4);
                }
                finally { Marshal.FreeHGlobal(det); }
                if (path is null || path.IndexOf("vid_17cc&pid_1500", StringComparison.OrdinalIgnoreCase) < 0) continue;

                // Solo lectura, compartido con el programa del mando.
                var h = CreateFile(path, 0x80000000, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                var a = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (HidD_GetAttributes(h, ref a) && a.Vid == 0x17CC && a.Pid == 0x1500) return h;
                h.Dispose();
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return null;
    }

    /// <summary>t129: suelta el mando y lo vuelve a abrir.</summary>
    public void Reopen()
    {
        lock (_gate)
        {
            try { if (_handle is not null) CancelIoEx(_handle, IntPtr.Zero); } catch { }
        }
    }

    public void Dispose()
    {
        _stop = true;
        lock (_gate)
        {
            try { if (_handle is not null) CancelIoEx(_handle, IntPtr.Zero); } catch { }
        }
    }
}
