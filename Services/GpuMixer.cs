using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t107: mezcla de los dos decks en la GPU (Direct3D 11), a la velocidad de refresco del monitor y a resolución completa.
/// Cada deck (fork de BeatDrop) manda su imagen por Spout como «MilkillaDeck1» / «MilkillaDeck2» (textura compartida DX9Ex).
/// Aquí se abren esas texturas directamente en la GPU (sin copiar a la CPU) y un pixel shader hace el crossfade
/// y los modos de fusión. El resultado se presenta en una ventana hija (MixHost) dentro de la salida.
/// </summary>
public sealed class GpuMixer : IDisposable
{
    public const string Sender1 = "MilkillaDeck1";
    public const string Sender2 = "MilkillaDeck2";

    private readonly IntPtr _hwnd;
    private Thread? _thread;
    private volatile bool _stop;
    private volatile int _mode;
    private volatile int _xfCc;
    private volatile bool _active;

    /// <summary>true mientras llega imagen de al menos un deck por Spout.</summary>
    public bool Active => _active;
    /// <summary>Cambia Active (se lanza en el hilo de render).</summary>
    public event Action<bool>? ActiveChanged;
    public string Status { get; private set; } = "GPU: arrancando";
    /// <summary>t120: tarjeta gráfica en la que mezcla (para ver si va en la dedicada).</summary>
    public string AdapterName { get; private set; } = "";
    public double Fps { get; private set; }

    public GpuMixer(IntPtr hwnd) => _hwnd = hwnd;

    /// <summary>
    /// t112: altura fija de la mezcla (1080 por defecto), sea cual sea el tamaño de la ventana de salida.
    /// El ancho sigue la proporción de la pantalla (16:9 → 1920×1080, 4:3 → 1440×1080) y Windows lo escala a la ventana.
    /// 0 = usar el tamaño de la ventana.
    /// </summary>
    public static volatile int TargetHeight = 1080;

    /// <summary>
    /// t120b: la mezcla sale por Spout con este nombre directamente desde la GPU (casilla «Spout panel»).
    /// Sustituye a la captura del panel (PrintWindow), que queda en pausa mientras la mezcla GPU está activa.
    /// </summary>
    public static volatile bool SpoutOut = true;

    // t125: ajustes de las hojas B y F «Directo» (0–127)
    /// <summary>Calma: frena los cambios bruscos de brillo por zonas (parpadeo). 0 = apagada.</summary>
    public static volatile int CalmCc;
    /// <summary>Recorte: brillo a partir del cual una deck tapa a la otra. 14 ≈ 0,09 (el valor fijo de antes).</summary>
    public static volatile int KeyCc = 14;
    /// <summary>Borde: suavidad del recorte. 56 ≈ la de antes.</summary>
    public static volatile int EdgeCc = 56;
    /// <summary>Fuerza del modo de fusión.</summary>
    public static volatile int StrengthCc = 127;

    // ---------- t126: luces (hi-hat, caja, apagón) ----------
    private static float _hatAmt, _snareAmt, _bassWarp, _bassMove, _trebGlow, _depth;
    private static float _bassIn, _trebIn; // 0..1, hilo de audio
    private static long _hatAt, _snareAt; // Stopwatch
    private static long _blackUntil;
    /// <summary>Intensidad 0..1 del hi-hat y de la caja.</summary>
    public static void SetHitLevels(float hat, float snare)
    {
        Volatile.Write(ref _hatAmt, hat); Volatile.Write(ref _snareAmt, snare);
    }
    /// <summary>Hoja MIX Sonido: el bajo deforma, el bajo mueve, los agudos encienden lo claro; y claros/oscuros (0..1+).</summary>
    public static void SetSoundFx(float bassWarp, float bassMove, float trebGlow, float depth)
    {
        Volatile.Write(ref _bassWarp, bassWarp); Volatile.Write(ref _bassMove, bassMove);
        Volatile.Write(ref _trebGlow, trebGlow); Volatile.Write(ref _depth, depth);
    }
    /// <summary>Hilo de audio: nivel de graves y agudos (0..1) respecto a su pico reciente.</summary>
    public static void NoteLevels(float bass, float treb)
    {
        Volatile.Write(ref _bassIn, bass); Volatile.Write(ref _trebIn, treb);
    }
    /// <summary>Hilo de audio: acaba de sonar un hi-hat (false) o una caja (true).</summary>
    public static void NoteHit(bool snare)
    {
        var t = System.Diagnostics.Stopwatch.GetTimestamp();
        if (snare) Interlocked.Exchange(ref _snareAt, t);
        else Interlocked.Exchange(ref _hatAt, t);
    }
    private static long _tapUpAt, _tapDownAt;
    /// <summary>t127: REC mantenido = derrota: la salida se va apagando mientras dure.</summary>
    public static volatile bool HoldDark;
    /// <summary>t127: ritmo marcado a mano. dark = oscurece un instante (REC); si no, empujón de zoom y color (PLAY).</summary>
    public static void NoteTap(bool dark) => NoteTap(dark, 0.9f, 0f);
    /// <summary>t128: fuerza del golpe (0..1) y cuánto sube el brillo (0..1) un instante.</summary>
    public static void NoteTap(bool dark, float strength, float light, double lengthMs = 260)
    {
        if (!dark) { Volatile.Write(ref _tapLen, lengthMs); Volatile.Write(ref _tapAmt, strength); Volatile.Write(ref _tapLight, light); }
        var t = System.Diagnostics.Stopwatch.GetTimestamp();
        if (dark) Interlocked.Exchange(ref _tapDownAt, t);
        else Interlocked.Exchange(ref _tapUpAt, t);
    }
    private static float _tapAmt = 0.9f, _tapLight;
    private static double _tapLen = 260; // t129
    // t128: distorsión. La de PLAY se mantiene y se suelta en un instante dado; la del drop se va apagando sola.
    private static float _distPlay, _distDrop;
    private static long _distPlayUntil, _distDropAt, _distDropMs = 1;
    /// <summary>Distorsión a mano (0..1) hasta dentro de ms.</summary>
    public static void Distort(float amount, double ms)
    {
        Volatile.Write(ref _distPlay, Math.Clamp(amount, 0f, 1f));
        Interlocked.Exchange(ref _distPlayUntil, Environment.TickCount64 + (long)Math.Clamp(ms, 50, 20000));
    }
    /// <summary>Distorsión del drop: entra de golpe y baja hasta cero en ms.</summary>
    public static void DistortDrop(float amount, double ms)
    {
        Volatile.Write(ref _distDrop, Math.Clamp(amount, 0f, 1f));
        Interlocked.Exchange(ref _distDropMs, (long)Math.Clamp(ms, 500, 60000));
        Interlocked.Exchange(ref _distDropAt, Environment.TickCount64);
    }
    // t132: efectos de PLAY según la música: 1 onda, 2 caleido, 3 infinito, 4 mosaico, 5 rebanadas
    private static int _playFxKind = 1;
    private static float _playFxAmt, _playFxN = 6;
    private static double _playFxBeat = 480;
    private static long _playFxUntil;
    public static void PlayFx(int kind, float amount, float n, double beatMs, double holdMs)
    {
        Volatile.Write(ref _playFxKind, Math.Clamp(kind, 1, 5));
        Volatile.Write(ref _playFxN, n);
        Volatile.Write(ref _playFxBeat, Math.Clamp(beatMs, 250, 900));
        Volatile.Write(ref _playFxAmt, Math.Clamp(amount, 0f, 1f));
        Interlocked.Exchange(ref _playFxUntil, Environment.TickCount64 + (long)Math.Clamp(holdMs, 100, 10000));
    }
    public static void PlayFxOff() => Interlocked.Exchange(ref _playFxUntil, 0);
    private static float DistortTarget(long now)
    {
        var play = now < Interlocked.Read(ref _distPlayUntil) ? Volatile.Read(ref _distPlay) : 0f;
        var at = Interlocked.Read(ref _distDropAt);
        var left = at == 0 ? 0f : Math.Clamp(1f - (now - at) / (float)Interlocked.Read(ref _distDropMs), 0f, 1f);
        return Math.Max(play, Volatile.Read(ref _distDrop) * left);
    }
    /// <summary>Salida en negro hasta este instante (Environment.TickCount64). 0 = no.</summary>
    public static long BlackUntil { get => Interlocked.Read(ref _blackUntil); set => Interlocked.Exchange(ref _blackUntil, value); }
    private static float Envelope(long at, double lengthMs)
    {
        if (at == 0) return 0;
        var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - at) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var v = 1 - ms / lengthMs;
        return v <= 0 ? 0 : (float)(v * v);
    }

    /// <summary>t122: nitidez (0–100) al subir una deck renderizada por debajo de la salida.</summary>
    public static volatile int SharpenPercent = 50;
    /// <summary>t122: memoria de vídeo dedicada de la tarjeta (bytes), para la zona Rendimiento.</summary>
    public static long AdapterVramBytes;
    /// <summary>t122: nombre de la tarjeta de la última mezcla (para la pestaña Rendimiento).</summary>
    public static volatile string LastAdapterName = "";
    public const string SpoutOutName = MilkillaSpoutService.SenderMix;
    public bool SpoutSending { get; private set; }

    public void SetMode(int mode) => _mode = Math.Clamp(mode, 0, 5);
    public void SetCrossfadeCc(int cc) => _xfCc = Math.Clamp(cc, 0, 127);

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "Milkilla GPU mix", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        try { _thread?.Join(1500); } catch { }
        _thread = null;
    }

    // ---------- Spout: información de la textura compartida de un sender ----------
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SharedTextureInfo
    {
        public uint ShareHandle;
        public uint Width;
        public uint Height;
        public uint Format;
        public uint Usage;
        // + wchar description[128] + uint partnerId (no se usan)
    }

    private static bool ReadSender(string name, out SharedTextureInfo info)
    {
        // t109: el deck 1 arrancado sin MILKILLA_DECK manda «BeatDrop» (nombre por defecto del motor)
        if (name == Sender1 && !ReadSenderExact(Sender1, out info))
            return ReadSenderExact("BeatDrop", out info);
        return ReadSenderExact(name, out info);
    }

    private static bool ReadSenderExact(string name, out SharedTextureInfo info)
    {
        info = default;
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            using var view = mmf.CreateViewAccessor(0, 20, MemoryMappedFileAccess.Read);
            view.Read(0, out info);
            return info.ShareHandle != 0 && info.Width > 0 && info.Height > 0;
        }
        catch { return false; }
    }

    private sealed class Source
    {
        public string Name = "";
        public uint Handle;
        public ID3D11Texture2D? Tex;
        public ID3D11ShaderResourceView? Srv;
        public long LastOkTicks;
        public void Release()
        {
            Srv?.Dispose(); Srv = null;
            Tex?.Dispose(); Tex = null;
            Handle = 0;
        }
    }

    private const string Hlsl = @"
Texture2D t1 : register(t0);
Texture2D t2 : register(t1);
SamplerState s0 : register(s0);
cbuffer C : register(b0) { float mode; float xf; float has1; float has2; float4 sc; float4 tx; float4 sh; float4 k; float4 h; float4 m; float4 g; };
// t112: cada deck se encaja sin deformar (rellena recortando) aunque su resolución no sea la de la mezcla
float2 Cover(float2 uv, float2 k) { return (uv - 0.5) * k + 0.5; }
struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
// t122: reescalado con nitidez adaptativa (como NIS/RCAS): realza el detalle sin pasarse del rango de los vecinos
float3 Sharp(Texture2D t, float2 uv, float2 px, float amt)
{
    float3 c = t.Sample(s0, uv).rgb;
    float3 n = t.Sample(s0, uv + float2(0, -px.y)).rgb;
    float3 s = t.Sample(s0, uv + float2(0, px.y)).rgb;
    float3 e = t.Sample(s0, uv + float2(px.x, 0)).rgb;
    float3 w = t.Sample(s0, uv + float2(-px.x, 0)).rgb;
    float3 mn = min(c, min(min(n, s), min(e, w)));
    float3 mx = max(c, max(max(n, s), max(e, w)));
    float3 r = c + (c - (n + s + e + w) * 0.25) * amt * 2.0;
    return lerp(c, clamp(r, mn, mx), step(0.001, amt));
}
V VS(uint id : SV_VertexID)
{
    V o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.p = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
// t125: k = (umbral del recorte, anchura del borde, fuerza, 0)
float Key(float3 c) { return saturate((max(c.r, max(c.g, c.b)) - k.x) / max(k.y, 0.01)); }
float Lum(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }
float3 Op(float3 a, float3 b, float2 uv)
{
    if (mode < 1.5) return lerp(b, a, Key(a) * k.z);              // 1 recorte al reves: D1 encima de D2
    if (mode < 2.5)                                               // 2 desplazar: los colores de D1 doblan la imagen de D2
    {
        float2 d = (a.rg - a.gb) * k.z * 0.22;
        float3 c = t2.SampleLevel(s0, Cover(uv + d, sc.zw), 0).rgb;
        return lerp(a, c, max(Key(c), 0.35));
    }
    if (mode < 3.5)                                               // 3 contornos: las siluetas de D2 en neon sobre D1
    {
        float2 q = Cover(uv, sc.zw); float2 px = tx.zw * 1.5;
        float gx = Lum(t2.SampleLevel(s0, q + float2(px.x, 0), 0).rgb) - Lum(t2.SampleLevel(s0, q - float2(px.x, 0), 0).rgb);
        float gy = Lum(t2.SampleLevel(s0, q + float2(0, px.y), 0).rgb) - Lum(t2.SampleLevel(s0, q - float2(0, px.y), 0).rgb);
        float e = saturate(sqrt(gx * gx + gy * gy) * (2.0 + 8.0 * k.z) - k.x * 0.5);
        float3 neon = (b + 0.12) / (max(b.r, max(b.g, b.b)) + 0.12);
        return saturate(a * (1 - e * 0.7) + neon * e);
    }
    if (mode < 4.5)                                               // 4 diferencia con mas luz y color
    {
        float3 d = abs(a - b); float l = Lum(d);
        return saturate((l + (d - l) * (1 + 0.6 * k.z)) * (1 + 1.2 * k.z));
    }
    return lerp(a, b, Key(b) * k.z);                              // 5 recorte por luminancia: D2 encima de D1
}
// t126: hi-hat = los colores se separan un instante; caja = giro de color y un empujon de zoom. Casi sin cambiar el brillo.
// m = (bajo deforma, bajo mueve, agudos brillan, claros/oscuros); h = (hi-hat, caja, tiempo, 0). dir = +1 deck 1, -1 deck 2
// t128: sh.z = distorsion (0..1): remolino por anillos y ondas que se mueven. sh.w = empujon de brillo de PLAY
float2 Acid(float2 uv, float a)
{
    float2 p = uv - 0.5; float r = length(p);
    float g = a * (0.34 * sin(r * 14.0 - h.z * 5.0) + 0.18 * sin(r * 31.0 + h.z * 3.1));
    float s = sin(g); float c = cos(g);
    p = float2(p.x * c - p.y * s, p.x * s + p.y * c) * (1 - 0.10 * a * sin(h.z * 6.3 + r * 9.0));
    p = p + 0.5 + float2(sin(uv.y * 17.0 + h.z * 4.3), cos(uv.x * 15.0 - h.z * 3.7)) * 0.022 * a * saturate(r * 4.0); // t132: el centro no se mueve
    return 1 - abs(1 - abs(p));                                   // en los bordes, espejo
}
// t132: los otros efectos de PLAY, segun la musica. g = (tipo, cantidad 0..1, golpe 0..1, lados / trozos / aros).
// Todos cambian la forma y no el brillo, y todos son simetricos respecto al centro.
float2 Tri(float2 u) { return 1 - abs(frac(u * 0.5) * 2 - 1); }
float2 Play(float2 uv)
{
    float2 asp = float2(tx.y / max(tx.x, 0.000001), 1);           // ancho / alto
    float2 p = (uv - 0.5) * asp; float r = length(p) + 0.0001;
    float a = g.y; float2 q = p;
    if (g.x < 1.5)                                                // 1 onda: aros que salen del centro con cada golpe
    {
        float f = (1 - g.z) * 1.15;                               // por donde va el aro
        float w = exp(-(r - f) * (r - f) * 60.0) * step(0.001, g.z) + 0.25;
        q = p * (1 - a * 0.30 * w * sin((r - f) * 34.0) * saturate(r * 5.0));
    }
    else if (g.x < 2.5)                                           // 2 caleido que gira despacio y respira con el golpe
    {
        float s = 6.2831853 / max(g.w, 2.0);
        float an = abs(fmod(atan2(p.y, p.x) + 62.831853 + h.z * 0.25, s) - 0.5 * s);
        float2 z = float2(cos(an), sin(an)) * r * (1 - 0.18 * g.z);
        q = lerp(p, z, smoothstep(0.0, 0.3, a));
    }
    else if (g.x < 3.5)                                           // 3 infinito: la imagen dentro de la imagen, sin fin
    {
        float l = log2(r * 2.4);
        float z = frac(l - h.z * 0.22 - 0.15 * g.z) - 1.0;        // -1..0
        float tr = abs(z * 2 + 1);                                // ida y vuelta: sin costuras
        q = lerp(p, p / r * exp2(tr * 1.2 - 1.9), smoothstep(0.0, 0.85, a) * smoothstep(0.02, 0.12, r));
    }
    else if (g.x < 4.5)                                           // 4 mosaico de espejos
    {
        float n = 1 + (g.w - 1) * smoothstep(0.0, 0.8, a) * (1 + 0.10 * g.z);
        return Tri((uv - 0.5) * n + 0.5);
    }
    else                                                          // 5 rebanadas: franjas que se separan con el golpe, iguales arriba y abajo
    {
        float b = floor(abs(uv.y - 0.5) * 2 * g.w);
        float d = (frac(sin(b * 12.9898 + 4.1) * 43758.5453) - 0.5) * 2 * step(0.5, b);
        return Tri(uv + float2(d * a * (0.05 + 0.22 * g.z), 0));
    }
    return Tri(q / asp + 0.5);
}
float3 Deck(Texture2D t, float2 uv0, float2 kk, float2 px, float amt, float dir)
{
    float hat = h.x + sh.z * 0.8; float caja = h.y;
    float2 uv = uv0;
    if (sh.z > 0.001) uv = Acid(uv0, sh.z);
    float2 w = float2(sin(uv.y * 11.0 + h.z * 2.1) + 0.5 * sin(uv.y * 23.0 - h.z * 3.3), cos(uv.x * 9.0 - h.z * 1.7) + 0.5 * cos(uv.x * 19.0 + h.z * 2.9));
    float2 u = uv + w * m.x * 0.030 * dir * saturate(length(uv - 0.5) * 4.0);
    float2 q = Cover((u - 0.5) * (1 - 0.04 * caja - 0.10 * m.y * dir) + 0.5, kk);
    float3 c = Sharp(t, q, px, amt);
    float2 d = (uv - 0.5) * 0.020 * hat + float2(0.002 * hat, 0);
    float3 e = float3(t.SampleLevel(s0, q + d, 0).r, c.g, t.SampleLevel(s0, q - d, 0).b);
    c = lerp(c, e, step(0.003, hat));
    c = lerp(c, c.brg, caja * 0.45);
    c += max(c - 0.45, 0) * m.z * 1.4;
    return c * (1 + 0.06 * hat);
}
float4 PS(V i) : SV_Target
{
    float2 v = i.uv;
    if (g.y > 0.002) v = Play(v);
    float3 a = Deck(t1, v, sc.xy, tx.xy, sh.x, 1);
    float3 b = Deck(t2, v, sc.zw, tx.zw, sh.y, -1);
    if (has1 < 0.5 && has2 < 0.5) return float4(0, 0, 0, 1);
    if (has1 < 0.5) return float4(b, 1);
    if (has2 < 0.5) return float4(a, 1);
    float3 r;
    if (mode < 0.5) r = lerp(a, b, xf);
    else
    {
        float3 f = Op(a, b, v);
        r = xf <= 0.5 ? lerp(a, f, xf * 2) : lerp(f, b, xf * 2 - 1);
    }
    r = saturate(r);
    float3 s1 = r * r * (3 - 2 * r); float3 s2 = s1 * s1 * (3 - 2 * s1);
    r = lerp(r, s2, m.w);                                         // oscuros mas oscuros, claros mas claros
    r = saturate(r * (1 + 0.45 * sh.w));                          // t128: brillo de PLAY, sin tocar el negro
    return float4(r * (1 - k.w), 1);
}";

    // t125: «Calma». La mezcla se guarda en una textura con mips; un mapa pequeño (32×18) recuerda el brillo de cada zona
    // y solo lo deja cambiar poco a poco. Si una zona da un destello, se baja su brillo; no mezcla fotogramas, así que no emborrona.
    private const string HlslCalm = @"
Texture2D tm : register(t0);
Texture2D th : register(t1);
SamplerState s0 : register(s0);
cbuffer K : register(b0) { float4 cm; };   // subida max, bajada max, nivel de mip, 0
struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
float Lum(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }
float4 PSHist(V i) : SV_Target
{
    float cur = Lum(tm.SampleLevel(s0, i.uv, cm.z).rgb);
    float prev = th.SampleLevel(s0, i.uv, 0).r;
    return float4(prev + clamp(cur - prev, -cm.y, cm.x), 0, 0, 1);
}
float4 PSFinal(V i) : SV_Target
{
    float3 c = tm.SampleLevel(s0, i.uv, 0).rgb;
    float cur = Lum(tm.SampleLevel(s0, i.uv, cm.z).rgb);
    float want = th.SampleLevel(s0, i.uv, 0).r;
    float g = clamp((want + 0.03) / (cur + 0.03), 0.10, 1.8);
    return float4(saturate(c * g), 1);
}";

    /// <summary>t125: texturas y shaders de «Calma». Si algo falla, se apaga y la mezcla sigue como siempre.</summary>
    private sealed class CalmPass : IDisposable
    {
        private const int HistW = 32, HistH = 18;
        private readonly ID3D11PixelShader _psHist, _psFinal;
        private readonly ID3D11Buffer _cb;
        private ID3D11Texture2D? _mix;
        private ID3D11ShaderResourceView? _mixSrv;
        private ID3D11RenderTargetView? _mixRtv;
        private readonly ID3D11Texture2D?[] _hist = new ID3D11Texture2D?[2];
        private readonly ID3D11ShaderResourceView?[] _histSrv = new ID3D11ShaderResourceView?[2];
        private readonly ID3D11RenderTargetView?[] _histRtv = new ID3D11RenderTargetView?[2];
        private int _w, _h, _cur;
        private bool _fresh = true;
        private long _lastTicks;

        public CalmPass(ID3D11Device dev)
        {
            var h = Compiler.Compile(HlslCalm, "PSHist", "milkilla_calm.hlsl", "ps_4_0");
            var f = Compiler.Compile(HlslCalm, "PSFinal", "milkilla_calm.hlsl", "ps_4_0");
            _psHist = dev.CreatePixelShader(h.Span);
            _psFinal = dev.CreatePixelShader(f.Span);
            _cb = dev.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        }

        /// <summary>Al volver a encenderla: empezar desde el brillo actual, no desde el de hace un rato.</summary>
        public void Restart() => _fresh = true;

        /// <summary>Destino donde dibujar la mezcla (en lugar de la pantalla).</summary>
        public ID3D11RenderTargetView Target(ID3D11Device dev, IDXGISwapChain1 sc, int w, int h)
        {
            if (_mixRtv is not null && _w == w && _h == h) return _mixRtv;
            ReleaseTargets();
            using var bb = sc.GetBuffer<ID3D11Texture2D>(0);
            var d = bb.Description;
            d.MipLevels = 0; // toda la cadena
            d.Usage = ResourceUsage.Default;
            d.BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
            d.CPUAccessFlags = CpuAccessFlags.None;
            d.MiscFlags = ResourceOptionFlags.GenerateMips;
            _mix = dev.CreateTexture2D(d);
            _mixSrv = dev.CreateShaderResourceView(_mix);
            _mixRtv = dev.CreateRenderTargetView(_mix);
            d.Width = HistW;
            d.Height = HistH;
            d.MipLevels = 1;
            d.Format = Format.R16G16B16A16_Float;
            d.MiscFlags = ResourceOptionFlags.None;
            for (var i = 0; i < 2; i++)
            {
                _hist[i] = dev.CreateTexture2D(d);
                _histSrv[i] = dev.CreateShaderResourceView(_hist[i]!);
                _histRtv[i] = dev.CreateRenderTargetView(_hist[i]!);
            }
            _w = w; _h = h; _fresh = true;
            return _mixRtv;
        }

        /// <summary>Mezcla ya dibujada en Target → pantalla, con los destellos frenados.</summary>
        public void Apply(ID3D11DeviceContext ctx, ID3D11RenderTargetView screen, ID3D11SamplerState smp, int calmCc)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var dt = Math.Clamp((now - _lastTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.001, 0.1);
            _lastTicks = now;
            var c = Math.Clamp(calmCc, 0, 127) / 127.0;
            var up = _fresh ? 10.0 : 8.0 * Math.Pow(0.05, c) * dt; // brillo por segundo: 8 (suave) … 0,4 (máxima)
            var down = _fresh ? 10.0 : up * 1.5;
            _fresh = false;

            var map = ctx.Map(_cb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            unsafe
            {
                var p = (float*)map.DataPointer;
                p[0] = (float)up;
                p[1] = (float)down;
                p[2] = (float)Math.Max(0, Math.Log2(Math.Max(1.0, _w / (double)HistW)));
                p[3] = 0;
            }
            ctx.Unmap(_cb, 0);

            ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null); // soltar la mezcla antes de leerla
            ctx.GenerateMips(_mixSrv!);
            ctx.PSSetConstantBuffer(0, _cb);
            ctx.PSSetSampler(0, smp);

            var next = 1 - _cur;
            ctx.OMSetRenderTargets(_histRtv[next]!);
            ctx.RSSetViewport(0, 0, HistW, HistH);
            ctx.PSSetShader(_psHist);
            ctx.PSSetShaderResources(0, new[] { _mixSrv!, _histSrv[_cur]! });
            ctx.Draw(3, 0);
            ctx.PSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null! });
            _cur = next;

            ctx.OMSetRenderTargets(screen);
            ctx.RSSetViewport(0, 0, _w, _h);
            ctx.PSSetShader(_psFinal);
            ctx.PSSetShaderResources(0, new[] { _mixSrv!, _histSrv[_cur]! });
            ctx.Draw(3, 0);
            ctx.PSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null! });
        }

        private void ReleaseTargets()
        {
            _mixRtv?.Dispose(); _mixRtv = null;
            _mixSrv?.Dispose(); _mixSrv = null;
            _mix?.Dispose(); _mix = null;
            for (var i = 0; i < 2; i++)
            {
                _histRtv[i]?.Dispose(); _histRtv[i] = null;
                _histSrv[i]?.Dispose(); _histSrv[i] = null;
                _hist[i]?.Dispose(); _hist[i] = null;
            }
        }

        public void Dispose()
        {
            ReleaseTargets();
            _psHist.Dispose(); _psFinal.Dispose(); _cb.Dispose();
        }
    }

    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

    private void Run()
    {
        ID3D11Device? dev = null;
        ID3D11DeviceContext? ctx = null;
        IDXGIFactory2? factory = null;
        IDXGISwapChain1? sc = null;
        ID3D11RenderTargetView? rtv = null;
        ID3D11VertexShader? vs = null;
        ID3D11PixelShader? ps = null;
        ID3D11SamplerState? smp = null;
        ID3D11Buffer? cb = null;
        var src1 = new Source { Name = Sender1 };
        var src2 = new Source { Name = Sender2 };
        int curW = 0, curH = 0;
        ID3D11Texture2D? bbTex = null;          // t120b: back buffer, origen de la copia para Spout
        SpoutDx11Sender? spout = null;
        float bassNow = 0, trebNow = 0;         // t126
        float darkNow = 0; // t127
        float distNow = 0, playNow = 0; var kindNow = 1; // t128, t132
        long activeSince = 0, spoutRetryAt = 0;
        CalmPass? calm = null;                  // t125
        var calmFailed = false;
        try
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 }, out dev, out ctx).CheckError();
            factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            AdapterName = DescribeAdapter(dev!);
            LastAdapterName = AdapterName;
            try { MilkillaLog.Write("GpuMixer: mezcla en " + (AdapterName.Length > 0 ? AdapterName : "adaptador desconocido")); } catch { }

            var vsCode = Compiler.Compile(Hlsl, "VS", "milkilla_mix.hlsl", "vs_4_0");
            var psCode = Compiler.Compile(Hlsl, "PS", "milkilla_mix.hlsl", "ps_4_0");
            vs = dev!.CreateVertexShader(vsCode.Span);
            ps = dev.CreatePixelShader(psCode.Span);
            smp = dev.CreateSamplerState(SamplerDescription.LinearClamp);
            cb = dev.CreateBuffer(new BufferDescription(128, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));

            long lastPoll = 0, fpsT0 = Environment.TickCount64;
            int frames = 0;
            var wasActive = false;
            while (!_stop)
            {
                // tamaño de la ventana hija
                if (!GetClientRect(_hwnd, out var rc)) { Thread.Sleep(50); continue; }
                int cw = Math.Max(1, rc.R - rc.L), ch = Math.Max(1, rc.B - rc.T);
                int w = cw, h = ch;
                var th = TargetHeight;
                if (th >= 240 && cw >= 16 && ch >= 16) // t112: mezcla a altura fija (1080)
                {
                    h = Math.Min(th, 4320);
                    w = Math.Clamp((int)Math.Round(h * (double)cw / ch), 16, 8192);
                }
                if (sc is null)
                {
                    sc = CreateSwapChain(factory, dev, w, h);
                    curW = w; curH = h;
                    using var bb = sc.GetBuffer<ID3D11Texture2D>(0);
                    rtv = dev.CreateRenderTargetView(bb);
                }
                else if (w != curW || h != curH)
                {
                    ctx!.OMSetRenderTargets((ID3D11RenderTargetView?)null);
                    rtv?.Dispose(); rtv = null;
                    bbTex?.Dispose(); bbTex = null; // t120b: sin referencias al back buffer antes de ResizeBuffers
                    sc.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                    curW = w; curH = h;
                    using var bb = sc.GetBuffer<ID3D11Texture2D>(0);
                    rtv = dev.CreateRenderTargetView(bb);
                }

                // Senders Spout de los decks (cada 250 ms: si cambian de tamaño, cambia el handle)
                var now = Environment.TickCount64;
                if (now - lastPoll > 250)
                {
                    lastPoll = now;
                    Poll(dev, src1);
                    Poll(dev, src2);
                }
                bool has1 = src1.Srv is not null, has2 = src2.Srv is not null;
                // t109: solo con los dos decks: si falta uno, la salida vuelve a DWM (que sí hace el fundido con uno solo)
                var active = has1 && has2;
                if (active != wasActive)
                {
                    wasActive = active;
                    activeSince = active ? now : 0;
                    // t120b: soltar el nombre «Milkilla» antes de avisar, para que el panel pueda volver a usarlo
                    if (!active && spout is not null) { try { spout.Dispose(); } catch { } spout = null; SpoutSending = false; }
                    _active = active;
                    try { ActiveChanged?.Invoke(active); } catch { }
                }

                // constantes
                var map = ctx!.Map(cb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                unsafe
                {
                    var p = (float*)map.DataPointer;
                    p[0] = _mode; p[1] = _xfCc / 127f; p[2] = has1 ? 1 : 0; p[3] = has2 ? 1 : 0;
                    var k1 = CoverK(src1.Tex, curW, curH);
                    var k2 = CoverK(src2.Tex, curW, curH);
                    p[4] = k1.X; p[5] = k1.Y; p[6] = k2.X; p[7] = k2.Y;
                    // t122: tamaño de texel de cada deck y nitidez si la deck va por debajo de la salida
                    var s1 = TexSize(src1.Tex); var s2 = TexSize(src2.Tex);
                    p[8] = 1f / s1.W; p[9] = 1f / s1.H; p[10] = 1f / s2.W; p[11] = 1f / s2.H;
                    var sharp = Math.Clamp(SharpenPercent, 0, 100) / 100f;
                    p[12] = s1.H < curH * 0.97f ? sharp : 0f;
                    p[13] = s2.H < curH * 0.97f ? sharp : 0f;
                    var distWant = DistortTarget(now); // t128: entra rápido y sale suave
                    distNow += (distWant - distNow) * (distWant > distNow ? 0.35f : 0.10f);
                    if (distNow < 0.002f) distNow = 0;
                    var tapNow = Envelope(Interlocked.Read(ref _tapUpAt), Volatile.Read(ref _tapLen));
                    p[14] = distNow; p[15] = tapNow * Volatile.Read(ref _tapLight);
                    // t125: recorte, borde y fuerza (hojas B / F)
                    var edge = EdgeCc / 127f;
                    p[16] = KeyCc / 127f * 0.8f;
                    p[17] = 0.01f + edge * edge * 0.8f;
                    p[18] = StrengthCc / 127f;
                    darkNow += ((HoldDark ? 0.85f : 0f) - darkNow) * (HoldDark ? 0.05f : 0.25f);
                    p[19] = now < BlackUntil ? 1 : Math.Max(darkNow, 0.55f * Envelope(Interlocked.Read(ref _tapDownAt), 260)); // t126: apagón
                    var hat = Envelope(Interlocked.Read(ref _hatAt), 110);
                    var snare = Envelope(Interlocked.Read(ref _snareAt), 230);
                    p[20] = hat * Volatile.Read(ref _hatAmt); p[21] = Math.Max(snare * Volatile.Read(ref _snareAmt), Volatile.Read(ref _tapAmt) * tapNow);
                    p[22] = (float)(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency % 6283.0); p[23] = 0;
                    // el audio llega a paquetes: se suaviza aquí, en cada fotograma
                    bassNow += (Volatile.Read(ref _bassIn) - bassNow) * 0.35f;
                    trebNow += (Volatile.Read(ref _trebIn) - trebNow) * 0.35f;
                    p[24] = bassNow * Volatile.Read(ref _bassWarp); p[25] = bassNow * Volatile.Read(ref _bassMove);
                    p[26] = trebNow * Volatile.Read(ref _trebGlow); p[27] = Math.Clamp(Volatile.Read(ref _depth), 0f, 1f);
                    // t132: efecto de PLAY. Cambia de tipo solo cuando el anterior ya se ha ido
                    var fxWant = now < Interlocked.Read(ref _playFxUntil) ? Volatile.Read(ref _playFxAmt) : 0f;
                    var fxKind = Volatile.Read(ref _playFxKind);
                    if (fxKind != kindNow) { if (playNow < 0.02f) kindNow = fxKind; else fxWant = 0f; }
                    playNow += (fxWant - playNow) * (fxWant > playNow ? 0.14f : kindNow != fxKind ? 0.22f : 0.06f);
                    if (playNow < 0.002f) playNow = 0;
                    p[28] = kindNow; p[29] = playNow; p[30] = Envelope(Interlocked.Read(ref _tapUpAt), Volatile.Read(ref _playFxBeat)); p[31] = Volatile.Read(ref _playFxN);
                }
                ctx.Unmap(cb, 0);

                // t125: con «Calma», la mezcla va primero a una textura y de ahí a la pantalla con los destellos frenados
                // t128: mientras tocas PLAY la Calma afloja un poco, para que el golpe se vea
                var calmCc = (int)(CalmCc * (1 - 0.5f * Envelope(Interlocked.Read(ref _tapUpAt), Volatile.Read(ref _tapLen))));
                ID3D11RenderTargetView? calmTarget = null;
                if (calmCc > 3 && !calmFailed)
                {
                    try
                    {
                        calm ??= new CalmPass(dev);
                        calmTarget = calm.Target(dev, sc, curW, curH);
                    }
                    catch (Exception ex)
                    {
                        calmFailed = true;
                        calmTarget = null;
                        try { MilkillaLog.Write("GpuMixer: «Calma» no disponible: " + ex.Message); } catch { }
                        try { calm?.Dispose(); } catch { }
                        calm = null;
                    }
                }
                else calm?.Restart();
                ctx.OMSetRenderTargets(calmTarget ?? rtv!);
                ctx.RSSetViewport(0, 0, curW, curH);
                // t120: sin Clear: el triángulo cubre toda la salida y el shader escribe cada píxel
                ctx.IASetInputLayout(null);
                ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                ctx.VSSetShader(vs);
                ctx.PSSetShader(ps);
                ctx.PSSetSampler(0, smp);
                ctx.PSSetConstantBuffer(0, cb);
                ctx.PSSetShaderResources(0, new[] { src1.Srv!, src2.Srv! });
                ctx.Draw(3, 0);
                ctx.PSSetShaderResources(0, new ID3D11ShaderResourceView[] { null!, null! });

                if (calmTarget is not null) calm!.Apply(ctx, rtv!, smp!, calmCc); // t125

                // t120b: la mezcla por Spout («Milkilla») sin salir de la GPU
                if (active && SpoutOut && now >= spoutRetryAt)
                {
                    if (spout is null && now - activeSince > 400
                        && (now - activeSince > 3000 || !SpoutDx11Sender.NameListed(SpoutOutName)))
                    {
                        spout = new SpoutDx11Sender(SpoutOutName);
                        try { MilkillaLog.Write($"GpuMixer: mezcla por Spout «{SpoutOutName}» desde la GPU"); } catch { }
                    }
                    if (spout is not null)
                    {
                        try
                        {
                            bbTex ??= sc.GetBuffer<ID3D11Texture2D>(0);
                            spout.Send(dev, ctx, bbTex);
                            SpoutSending = true;
                        }
                        catch (Exception ex)
                        {
                            try { MilkillaLog.Write("GpuMixer: Spout falló, reintento en 5 s: " + ex.Message); } catch { }
                            try { spout.Dispose(); } catch { }
                            spout = null; SpoutSending = false;
                            spoutRetryAt = now + 5000;
                        }
                    }
                }
                else if (spout is not null && (!active || !SpoutOut))
                {
                    try { spout.Dispose(); } catch { }
                    spout = null; SpoutSending = false;
                }
                var hr = sc.Present(1, PresentFlags.None);
                if (hr.Failure) { Thread.Sleep(5); }
                else if (hr.Code == 0x087A0001) { Thread.Sleep(16); } // t120: DXGI_STATUS_OCCLUDED (salida tapada o minimizada)

                frames++;
                if (now - fpsT0 >= 1000)
                {
                    Fps = frames * 1000.0 / (now - fpsT0);
                    frames = 0; fpsT0 = now;
                    Status = $"GPU {curW}×{curH} · {Fps:0} fps · {AdapterName}{(SpoutSending ? " · Spout " + SpoutOutName : "")} · D1 {(has1 ? $"{src1.Tex!.Description.Width}×{src1.Tex.Description.Height}" : "sin Spout")} · D2 {(has2 ? $"{src2.Tex!.Description.Width}×{src2.Tex.Description.Height}" : "sin Spout")}";
                }
                if (!active) Thread.Sleep(15); // sin decks: no quemar GPU
            }
        }
        catch (Exception ex)
        {
            Status = "GPU: error " + ex.Message;
            try { MilkillaLog.Write("GpuMixer: " + ex); } catch { }
            _active = false;
            try { ActiveChanged?.Invoke(false); } catch { }
        }
        finally
        {
            try { spout?.Dispose(); } catch { }
            SpoutSending = false;
            bbTex?.Dispose();
            try { calm?.Dispose(); } catch { }
            src1.Release(); src2.Release();
            rtv?.Dispose(); cb?.Dispose(); smp?.Dispose(); ps?.Dispose(); vs?.Dispose();
            sc?.Dispose(); factory?.Dispose(); ctx?.Dispose(); dev?.Dispose();
        }
    }

    /// <summary>
    /// t120: nombre y memoria de la tarjeta donde está el device. Por reflexión para no depender de la firma
    /// exacta de GetAdapter en esta versión de Vortice.
    /// </summary>
    private static string DescribeAdapter(ID3D11Device dev)
    {
        try
        {
            using var dx = dev.QueryInterface<IDXGIDevice>();
            object? adapter = null;
            foreach (var m in typeof(IDXGIDevice).GetMethods())
            {
                if (m.Name != "GetAdapter") continue;
                var ps = m.GetParameters();
                if (ps.Length == 0) { adapter = m.Invoke(dx, null); break; }
                if (ps.Length == 1 && ps[0].IsOut) { var args = new object?[1]; m.Invoke(dx, args); adapter = args[0]; break; }
            }
            if (adapter is null) return "";
            try
            {
                var desc = adapter.GetType().GetProperty("Description")?.GetValue(adapter);
                if (desc is null) return "";
                var dt = desc.GetType();
                var name = (dt.GetField("Description")?.GetValue(desc) ?? dt.GetProperty("Description")?.GetValue(desc))?.ToString()?.Trim() ?? "";
                var memObj = dt.GetField("DedicatedVideoMemory")?.GetValue(desc) ?? dt.GetProperty("DedicatedVideoMemory")?.GetValue(desc);
                long mem = memObj switch { nuint u => (long)(ulong)u, ulong ul => (long)ul, long l => l, uint ui => ui, int i => i, _ => 0 };
                if (mem > 0) AdapterVramBytes = mem;
                return mem > 0 ? $"{name} ({mem / (1024 * 1024)} MB)" : name;
            }
            finally { (adapter as IDisposable)?.Dispose(); }
        }
        catch { return ""; }
    }

    private static (float W, float H) TexSize(ID3D11Texture2D? tex)
    {
        try
        {
            if (tex is null) return (1920f, 1080f);
            var d = tex.Description;
            float w = d.Width, h = d.Height;
            return (Math.Max(1f, w), Math.Max(1f, h));
        }
        catch { return (1920f, 1080f); }
    }

    /// <summary>t112: escala de UV para rellenar la salida sin deformar (recorta lo que sobre por los lados o arriba/abajo).</summary>
    private static (float X, float Y) CoverK(ID3D11Texture2D? tex, int ow, int oh)
    {
        if (tex is null || ow <= 0 || oh <= 0) return (1f, 1f);
        try
        {
            var d = tex.Description;
            if (d.Width == 0 || d.Height == 0) return (1f, 1f);
            var sa = (double)d.Width / d.Height;
            var oa = (double)ow / oh;
            return sa > oa ? ((float)(oa / sa), 1f) : (1f, (float)(sa / oa));
        }
        catch { return (1f, 1f); }
    }

    private IDXGISwapChain1 CreateSwapChain(IDXGIFactory2 factory, ID3D11Device dev, int w, int h)
    {
        var desc = new SwapChainDescription1
        {
            Width = (uint)w,
            Height = (uint)h,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore
        };
        try { return factory.CreateSwapChainForHwnd(dev, _hwnd, desc); }
        catch
        {
            desc.SwapEffect = SwapEffect.Discard;
            desc.BufferCount = 1;
            return factory.CreateSwapChainForHwnd(dev, _hwnd, desc);
        }
    }

    private void Poll(ID3D11Device dev, Source s)
    {
        if (!ReadSender(s.Name, out var info))
        {
            if (s.Srv is not null && Environment.TickCount64 - s.LastOkTicks > 1500) s.Release();
            return;
        }
        s.LastOkTicks = Environment.TickCount64;
        if (s.Srv is not null && s.Handle == info.ShareHandle) return;
        s.Release();
        try
        {
            s.Tex = dev.OpenSharedResource<ID3D11Texture2D>(new IntPtr((long)info.ShareHandle));
            s.Srv = dev.CreateShaderResourceView(s.Tex);
            s.Handle = info.ShareHandle;
        }
        catch (Exception ex)
        {
            s.Release();
            Status = "GPU: no se pudo abrir " + s.Name + ": " + ex.Message;
        }
    }
}

/// <summary>t107: ventana hija Win32 donde el GpuMixer presenta la mezcla (WPF no muestra D3D11 directamente).</summary>
public sealed class MixHost : HwndHost
{
    public IntPtr ChildHwnd { get; private set; }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000;
        ChildHwnd = CreateWindowEx(0, "static", "", WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS, 0, 0, 16, 16,
            hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return new HandleRef(this, ChildHwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        ChildHwnd = IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
}
