using System.IO.MemoryMappedFiles;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t91: efectos VJ en directo paral visualizador (fork milkilla, ver README).
/// Publica 18 valores 0..1 por deck (strips B–G de las páginas Color, Geometría y FX) en
///   Local\MilkillaBeatDropFx  (deck 1)  /  Local\MilkillaBeatDropFx2 (deck 2)
/// Layout MilkillaFxV1 (256 bytes) = vis_milk2\milkilla_fx.h del fork.
/// Orden: 0 Brillo, 1 Contraste, 2 Saturación, 3 Tono, 4 Invertir, 5 Master,
///        6 Zoom, 7 Rotar, 8 Giro, 9 Caleido, 10 Espejo, 11 Pixelar,
///        12 Strobe, 13 Temblor, 14 Pos X, 15 Pos Y, 16 Ondas, 17 Ojo de pez.
/// </summary>
public static class BeatDropFxChannel
{
    public const string MappingName1 = @"Local\MilkillaBeatDropFx";
    public const string MappingName2 = @"Local\MilkillaBeatDropFx2";
    public const int BlockSize = 256;
    public const uint Magic = 0x4D4B4658; // 'MKFX'
    public const uint Version = 1;
    public const int Count = 46; // t100: 18 efectos + 4 del reloj (sync, fase del compás, BPM/300, división/8) + 24 del banco 2
    public const int Bank2First = 22;

    private const int OffMagic = 0;
    private const int OffVersion = 4;
    private const int OffSeq = 8;
    private const int OffFlags = 12;
    private const int OffWriterPid = 16;
    private const int OffReaderPid = 20;
    private const int OffWriterTick = 24;
    private const int OffReaderTick = 32;
    private const int OffValues = 40;
    private const int OffClockQpc = 136; // t100: instante (QueryPerformanceCounter) de la fase
    private const int OffValues2 = 144;  // banco 2: índices 24–45 (el 22–23 va en el bloque principal). Flags bit1 = presentes.
    private const int MainSlots = 24;

    private static readonly object Gate = new();

    /// <summary>
    /// t116: hasta cuándo (Environment.TickCount64) se pide al visualizador que «enderece» el giro acumulado
    /// (flags bit2). Con el Giro parado, la imagen vuelve suave a 0°. Índice = deck (1 o 2).
    /// Visualizadores sin t116 ignoran el bit.
    /// </summary>
    public static readonly long[] StraightenUntil = new long[3];
    private static MemoryMappedFile? _mmf1, _mmf2;
    private static MemoryMappedViewAccessor? _view1, _view2;

    /// <summary>CC 0–127 → 0..1 con el centro exacto: 64 = 0.5 (para que zoom/rotar/posición queden neutros).</summary>
    public static float CcToNorm(int cc)
    {
        cc = Math.Clamp(cc, 0, 127);
        return cc <= 64 ? cc / 128f : 0.5f + (cc - 64) / 126f;
    }

    /// <summary>t125: igual con decimales (fundidos largos sin saltos).</summary>
    public static float CcToNorm(double cc)
    {
        cc = Math.Clamp(cc, 0.0, 127.0);
        return (float)(cc <= 64 ? cc / 128.0 : 0.5 + (cc - 64) / 126.0);
    }

    private static MemoryMappedViewAccessor? View(int deck)
    {
        if (deck == 2)
        {
            if (_view2 is not null) return _view2;
            _mmf2 = MemoryMappedFile.CreateOrOpen(MappingName2, BlockSize, MemoryMappedFileAccess.ReadWrite);
            _view2 = _mmf2.CreateViewAccessor(0, BlockSize, MemoryMappedFileAccess.ReadWrite);
            return _view2;
        }
        if (_view1 is not null) return _view1;
        _mmf1 = MemoryMappedFile.CreateOrOpen(MappingName1, BlockSize, MemoryMappedFileAccess.ReadWrite);
        _view1 = _mmf1.CreateViewAccessor(0, BlockSize, MemoryMappedFileAccess.ReadWrite);
        return _view1;
    }

    /// <summary>Escribe los 18 valores (seqlock). Barato: se puede llamar en cada cambio.</summary>
    public static bool Publish(int deck, IReadOnlyList<float> values, long clockQpc = 0)
    {
        lock (Gate)
        {
            try
            {
                var v = View(deck);
                if (v is null) return false;
                if (v.ReadUInt32(OffMagic) != Magic)
                {
                    v.Write(OffMagic, Magic);
                    v.Write(OffVersion, Version);
                    v.Write(OffSeq, 0u);
                    v.Write(OffReaderPid, 0u);
                    v.Write(OffReaderTick, 0ul);
                }
                var seq = v.ReadUInt32(OffSeq);
                if ((seq & 1) != 0) seq++;
                v.Write(OffSeq, seq + 1);
                Thread.MemoryBarrier();
                var straighten = deck is 1 or 2 && Environment.TickCount64 < StraightenUntil[deck];
                v.Write(OffFlags, straighten ? 7u : 3u); // bit0 = activo, bit1 = banco 2 presente, bit2 = enderezar giro (t116)
                v.Write(OffWriterPid, (uint)Environment.ProcessId);
                v.Write(OffWriterTick, (ulong)Environment.TickCount64);
                for (var i = 0; i < Count; i++)
                {
                    var x = i < values.Count ? values[i] : 0f;
                    if (float.IsNaN(x)) x = 0f;
                    var off = i < MainSlots ? OffValues + i * 4 : OffValues2 + (i - MainSlots) * 4;
                    v.Write(off, Math.Clamp(x, 0f, 1f));
                }
                v.Write(OffClockQpc, (ulong)Math.Max(0, clockQpc));
                Thread.MemoryBarrier();
                v.Write(OffSeq, seq + 2);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>true si el visualizador de ese deck lee el canal (latido &lt; 2 s).</summary>
    public static bool IsReaderAlive(int deck)
    {
        lock (Gate)
        {
            try
            {
                var v = View(deck);
                if (v is null) return false;
                var pid = v.ReadUInt32(OffReaderPid);
                var tick = v.ReadUInt64(OffReaderTick);
                if (pid == 0 || tick == 0) return false;
                return (ulong)Environment.TickCount64 - tick < 2000;
            }
            catch { return false; }
        }
    }
}
