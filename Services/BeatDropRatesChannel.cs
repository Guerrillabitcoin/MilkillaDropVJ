using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using MilkillaDropVJ.Models;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Camino OSS de live rates paral visualizador.
///
/// Publica las 6 barras en una memoria compartida con nombre
///   Local\MilkillaBeatDropRates   (64 bytes, layout MilkillaRatesV1)
/// que el fork de rates del visualizador (base BeatDrop, BSD-3) leera una vez por frame.
/// Copia de depuracion en JSON: %APPDATA%\MilkillaDropVJ\beatdrop-rates.json
///
/// El visualizador v1.5 portable actual NO lee este canal: hace falta el patch
/// descrito en docs\RATES-BEATDROP.md. Este escritor ya deja el contrato listo.
/// </summary>
public static class BeatDropRatesChannel
{
    public const string MappingName = @"Local\MilkillaBeatDropRates";
    public const int BlockSize = 64;
    public const uint Magic = 0x4D4B5254; // 'MKRT' little-endian
    public const uint Version = 1;
    public const uint FlagEnabled = 1;

    // Offsets (bytes) — deben coincidir con milkilla_rates.h del fork
    private const int OffMagic = 0;
    private const int OffVersion = 4;
    private const int OffSeq = 8;
    private const int OffFlags = 12;
    private const int OffAnim = 16;
    private const int OffZoom = 20;
    private const int OffZoomExp = 24;
    private const int OffRot = 28;
    private const int OffWrap = 32;
    private const int OffStretch = 36;
    private const int OffWriterPid = 40;
    private const int OffReaderPid = 44;
    private const int OffWriterTick = 48;
    private const int OffReaderTick = 56;

    private static readonly object Gate = new();
    public const string MappingNameDeck2 = @"Local\MilkillaBeatDropRates2";

    private static MemoryMappedFile? _mmf;
    private static MemoryMappedViewAccessor? _view;
    private static MemoryMappedFile? _mmf2;
    private static MemoryMappedViewAccessor? _view2;

    public sealed record PublishResult(
        bool Ok,
        bool ReaderAlive,
        string Status,
        string Detail);

    public static string JsonPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MilkillaDropVJ", "beatdrop-rates.json");

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct MilkillaRatesV1
    {
        public uint Magic;
        public uint Version;
        public uint Seq;
        public uint Flags;
        public float Anim;
        public float Zoom;
        public float ZoomExp;
        public float Rot;
        public float Wrap;
        public float Stretch;
        public uint WriterPid;
        public uint ReaderPid;
        public ulong WriterTickMs;
        public ulong ReaderTickMs;
    }

    public static float ClampRate(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return 1f;
        return (float)Math.Clamp(v, 0.0, 10.0);
    }

    private static bool EnsureMapped() => EnsureMapped(1);

    /// <summary>t73: canal por deck. Deck 1 = Local\MilkillaBeatDropRates, deck 2 = Local\MilkillaBeatDropRates2.</summary>
    public static string MappingNameFor(int deck) => deck == 2 ? MappingNameDeck2 : MappingName;

    private static bool EnsureMapped(int deck)
    {
        if (deck == 2 ? _view2 is not null : _view is not null) return true;
        try
        {
            var mmf = MemoryMappedFile.CreateOrOpen(MappingNameFor(deck), BlockSize, MemoryMappedFileAccess.ReadWrite);
            var view = mmf.CreateViewAccessor(0, BlockSize, MemoryMappedFileAccess.ReadWrite);
            if (deck == 2) { _mmf2 = mmf; _view2 = view; } else { _mmf = mmf; _view = view; }
            return true;
        }
        catch
        {
            if (deck == 2) { _view2 = null; _mmf2 = null; } else { _view = null; _mmf = null; }
            return false;
        }
    }

    private static MemoryMappedViewAccessor? ViewFor(int deck) => deck == 2 ? _view2 : _view;

    /// <summary>Escribe las 6 barras (seqlock). Llamar en cada cambio de barra, sin debounce.</summary>
    public static PublishResult Publish(DeckBarsState s) => Publish(1, s);

    /// <summary>t73: publica las rates del deck 1 (canal 1) o del deck 2 (canal 2).</summary>
    public static PublishResult Publish(int deck, DeckBarsState s)
    {
        lock (Gate)
        {
            if (!EnsureMapped(deck) || ViewFor(deck) is null)
                return new PublishResult(false, false, "No se pudo crear la memoria compartida " + MappingNameFor(deck), "");

            try
            {
                var v = ViewFor(deck)!;
                var magic = v.ReadUInt32(OffMagic);
                if (magic != Magic)
                {
                    v.Write(OffMagic, Magic);
                    v.Write(OffVersion, Version);
                    v.Write(OffSeq, 0u);
                    v.Write(OffReaderPid, 0u);
                    v.Write(OffReaderTick, 0ul);
                }

                var seq = v.ReadUInt32(OffSeq);
                if ((seq & 1) != 0) seq++;          // impar = escritura a medias; normalizar
                v.Write(OffSeq, seq + 1);           // impar: escribiendo
                Thread.MemoryBarrier();

                v.Write(OffFlags, FlagEnabled);
                v.Write(OffAnim, ClampRate(s.AnimSpeed));
                v.Write(OffZoom, ClampRate(s.ZoomSpeed));
                v.Write(OffZoomExp, ClampRate(s.ZoomExp));
                v.Write(OffRot, ClampRate(s.RotationSpeed));
                v.Write(OffWrap, ClampRate(s.WrapSpeed));
                v.Write(OffStretch, ClampRate(s.StretchSpeed));
                v.Write(OffWriterPid, (uint)Environment.ProcessId);
                v.Write(OffWriterTick, (ulong)Environment.TickCount64);

                Thread.MemoryBarrier();
                v.Write(OffSeq, seq + 2);           // par: estable

                if (deck != 2) TryWriteJson(s);

                var reader = IsReaderAlive(deck, out var readerPid);
                var detail = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"Anim={ClampRate(s.AnimSpeed):0.###} Zoom={ClampRate(s.ZoomSpeed):0.###} ZoomExp={ClampRate(s.ZoomExp):0.###} " +
                    $"Rot={ClampRate(s.RotationSpeed):0.###} Wrap={ClampRate(s.WrapSpeed):0.###} Stretch={ClampRate(s.StretchSpeed):0.###}");

                var status = reader
                    ? $"Live rates: visualizador leyendo {MappingNameFor(deck)} (pid {readerPid})."
                    : $"Rates publicados en {MappingNameFor(deck)}.  El visualizador aún no los lee: falta su fork de rates (docs\\RATES-BEATDROP.md).";
                return new PublishResult(true, reader, status, detail);
            }
            catch (Exception ex)
            {
                return new PublishResult(false, false, "Error escribiendo rates OSS: " + ex.Message, ex.GetType().Name);
            }
        }
    }

    /// <summary>Lee el bloque con seqlock (para smoke / verificacion).</summary>
    public static bool TryRead(out MilkillaRatesV1 block)
    {
        block = default;
        lock (Gate)
        {
            if (!EnsureMapped() || _view is null) return false;
            for (var i = 0; i < 16; i++)
            {
                var s1 = _view.ReadUInt32(OffSeq);
                if ((s1 & 1) != 0) continue;
                _view.Read(0, out block);
                Thread.MemoryBarrier();
                var s2 = _view.ReadUInt32(OffSeq);
                if (s1 == s2) return block.Magic == Magic;
            }
            return false;
        }
    }

    /// <summary>El fork escribe su pid y un tick cada frame; vivo si el tick tiene menos de 2 s.</summary>
    public static bool IsReaderAlive(out uint readerPid) => IsReaderAlive(1, out readerPid);

    public static bool IsReaderAlive(int deck, out uint readerPid)
    {
        readerPid = 0;
        var view = ViewFor(deck);
        if (view is null) return false;
        try
        {
            readerPid = view.ReadUInt32(OffReaderPid);
            var tick = view.ReadUInt64(OffReaderTick);
            if (readerPid == 0 || tick == 0) return false;
            var age = (ulong)Environment.TickCount64 - tick;
            if (age > 2000) return false;
            try
            {
                using var p = Process.GetProcessById((int)readerPid);
                return !p.HasExited;
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void TryWriteJson(DeckBarsState s)
    {
        try
        {
            var path = JsonPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"version\": 1,\n");
            sb.Append("  \"animSpeed\": ").Append(ClampRate(s.AnimSpeed).ToString("0.######", ci)).Append(",\n");
            sb.Append("  \"zoomSpeed\": ").Append(ClampRate(s.ZoomSpeed).ToString("0.######", ci)).Append(",\n");
            sb.Append("  \"zoomExp\": ").Append(ClampRate(s.ZoomExp).ToString("0.######", ci)).Append(",\n");
            sb.Append("  \"rotationSpeed\": ").Append(ClampRate(s.RotationSpeed).ToString("0.######", ci)).Append(",\n");
            sb.Append("  \"wrapSpeed\": ").Append(ClampRate(s.WrapSpeed).ToString("0.######", ci)).Append(",\n");
            sb.Append("  \"stretchSpeed\": ").Append(ClampRate(s.StretchSpeed).ToString("0.######", ci)).Append("\n");
            sb.Append("}\n");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // depuracion solamente
        }
    }
}
