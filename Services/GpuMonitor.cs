using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t122: uso de la GPU por proceso y memoria de vídeo, con los mismos contadores que el Administrador de tareas
/// (PDH «GPU Engine» y «GPU Process Memory»). Mide en un hilo aparte cada segundo; la UI solo lee los últimos valores.
/// Uso de un proceso = su motor más ocupado (como la columna GPU del Administrador de tareas).
/// </summary>
public sealed class GpuMonitor : IDisposable
{
    private Thread? _thread;
    private volatile bool _stop;
    private readonly object _lock = new();
    private Dictionary<int, double> _pidPct = new();
    private Dictionary<int, long> _pidVram = new();

    /// <summary>Uso total de la GPU más ocupada (motor más ocupado), en %. -1 = sin datos.</summary>
    public double TotalPct { get; private set; } = -1;
    /// <summary>Memoria de vídeo dedicada en uso en la tarjeta más cargada (bytes). -1 = sin datos.</summary>
    public long VramUsedBytes { get; private set; } = -1;
    public string Error { get; private set; } = "";

    public double PidPct(int pid) { lock (_lock) return pid > 0 && _pidPct.TryGetValue(pid, out var v) ? v : -1; }
    public long PidVram(int pid) { lock (_lock) return pid > 0 && _pidVram.TryGetValue(pid, out var v) ? v : -1; }

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "Milkilla GPU monitor", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void Dispose() { _stop = true; }

    // ---------------- PDH ----------------
    private const uint PDH_FMT_DOUBLE = 0x00000200, PDH_FMT_LARGE = 0x00000400, PDH_FMT_NOCAP100 = 0x00008000;
    private const uint PDH_MORE_DATA = 0x800007D2;
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string? src, IntPtr user, out IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr buf);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr q);

    private static readonly Regex Inst = new(@"pid_(\d+)_luid_(0x[0-9A-Fa-f]+_0x[0-9A-Fa-f]+)(?:_phys_\d+)?(?:_eng_\d+_engtype_(\w+))?", RegexOptions.Compiled);

    /// <summary>(nombre de instancia, valor) de un contador con comodín.</summary>
    private static List<(string Name, double D, long L)> Read(IntPtr counter, bool large)
    {
        var res = new List<(string, double, long)>();
        uint size = 0;
        var fmt = large ? PDH_FMT_LARGE : (PDH_FMT_DOUBLE | PDH_FMT_NOCAP100);
        var st = PdhGetFormattedCounterArray(counter, fmt, ref size, out _, IntPtr.Zero);
        if (st != PDH_MORE_DATA || size == 0) return res;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            st = PdhGetFormattedCounterArray(counter, fmt, ref size, out var count, buf);
            if (st != 0) return res;
            // PDH_FMT_COUNTERVALUE_ITEM_W en x64: puntero al nombre (8) + CStatus (4) + relleno (4) + valor (8)
            var item = IntPtr.Size == 8 ? 24 : 16;
            var valOff = IntPtr.Size == 8 ? 16 : 8;
            for (var i = 0; i < count; i++)
            {
                var b = buf + i * item;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(b)) ?? "";
                var cs = Marshal.ReadInt32(b, IntPtr.Size);
                if (cs != 0 && cs != 1) continue; // PDH_CSTATUS_VALID_DATA / NEW_DATA
                var raw = Marshal.ReadInt64(b, valOff);
                res.Add((name, BitConverter.Int64BitsToDouble(raw), raw));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }

    private void Run()
    {
        IntPtr q = IntPtr.Zero;
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out q) != 0) { Error = "sin contadores de GPU"; return; }
            if (PdhAddEnglishCounter(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out var cEng) != 0)
            { Error = "Windows sin contadores de GPU"; return; }
            PdhAddEnglishCounter(q, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out var cMem);
            PdhAddEnglishCounter(q, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out var cAd);
            PdhCollectQueryData(q);
            while (!_stop)
            {
                Thread.Sleep(1000);
                if (PdhCollectQueryData(q) != 0) continue;

                // uso: por proceso = máximo por tipo de motor de la suma de sus motores; total = igual pero de todos los procesos
                var perPidEng = new Dictionary<(int, string), double>();
                var perAdEng = new Dictionary<(string, string), double>();
                foreach (var (name, v, _) in Read(cEng, false))
                {
                    var m = Inst.Match(name);
                    if (!m.Success) continue;
                    var pid = int.Parse(m.Groups[1].Value);
                    var luid = m.Groups[2].Value;
                    var eng = m.Groups[3].Success ? m.Groups[3].Value : "?";
                    perPidEng[(pid, eng)] = perPidEng.GetValueOrDefault((pid, eng)) + v;
                    perAdEng[(luid, eng)] = perAdEng.GetValueOrDefault((luid, eng)) + v;
                }
                var pidPct = new Dictionary<int, double>();
                foreach (var kv in perPidEng)
                    pidPct[kv.Key.Item1] = Math.Max(pidPct.GetValueOrDefault(kv.Key.Item1), Math.Min(100, kv.Value));
                var total = perAdEng.Count > 0 ? Math.Min(100, perAdEng.Values.Max()) : -1;

                var pidVram = new Dictionary<int, long>();
                if (cMem != IntPtr.Zero)
                    foreach (var (name, _, l) in Read(cMem, true))
                    {
                        var m = Inst.Match(name);
                        if (m.Success) { var pid = int.Parse(m.Groups[1].Value); pidVram[pid] = pidVram.GetValueOrDefault(pid) + l; }
                    }
                long vram = -1;
                if (cAd != IntPtr.Zero)
                    foreach (var (_, _, l) in Read(cAd, true)) vram = Math.Max(vram, l);

                lock (_lock) { _pidPct = pidPct; _pidVram = pidVram; }
                TotalPct = total;
                VramUsedBytes = vram;
            }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally { if (q != IntPtr.Zero) PdhCloseQuery(q); }
    }
}
