using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t100: escucha lo que suena en el PC (loopback WASAPI de la salida por defecto, lo mismo que oye el visualizador)
/// y alimenta el <see cref="BeatClockAnalyzer"/>. Nunca lanza: si no hay audio, el reloj queda «sin señal».
///  · Si Windows deja de mandar paquetes (silencio total), rellena con ceros para que el reloj siga contando.
///  · Si cambia el dispositivo de salida por defecto, se reengancha solo.
/// </summary>
public sealed class BeatClockService : IDisposable
{
    private readonly object _gate = new();      // procesado de audio
    private readonly object _lifeGate = new();  // abrir / cerrar la captura (nunca dentro de _gate)
    private WasapiLoopbackCapture? _cap;
    private BeatClockAnalyzer? _an;
    private Timer? _watch;
    private string? _deviceId;
    private float[] _mono = Array.Empty<float>();
    private double _lastEndMs;
    private int _channels = 2;
    private bool _isFloat = true;
    private int _bits = 32;
    private int _sampleRate = 48000;
    private bool _disposed;
    private long _restartAfterTick;

    public string Status { get; private set; } = "parado";
    public int PhraseBars { get; private set; } = 16;
    public bool TempoLocked { get; private set; }

    /// <summary>Beat evaluado (hilo de audio). Los consumidores deben ser rápidos y no tocar WPF.</summary>
    public event Action<BeatInfo>? Beat;

    public ClockState State
    {
        get
        {
            var a = _an;
            return a is null ? default : a.GetState();
        }
    }

    public void Start(int phraseBars)
    {
        PhraseBars = Math.Clamp(phraseBars, 1, 64);
        StartCapture();
        _watch ??= new Timer(_ => Watch(), null, 100, 100);
    }

    private void StartCapture()
    {
        lock (_lifeGate)
        {
            if (_disposed) return;
            StopCaptureLocked();
            try
            {
                using var en = new MMDeviceEnumerator();
                var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _deviceId = dev.ID;
                var cap = new WasapiLoopbackCapture(dev);
                var wf = cap.WaveFormat;
                _channels = Math.Max(1, wf.Channels);
                _bits = wf.BitsPerSample;
                _isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (wf.Encoding == WaveFormatEncoding.Extensible && wf.BitsPerSample == 32);
                if (_an is null || _sampleRate != wf.SampleRate)
                {
                    _sampleRate = wf.SampleRate;
                    var an = new BeatClockAnalyzer(_sampleRate) { PhraseBars = PhraseBars, TempoLocked = TempoLocked };
                    an.BeatDetected += b => { try { Beat?.Invoke(b); } catch { } };
                    an.Levels += GpuMixer.NoteLevels;
                    an.Hit += GpuMixer.NoteHit; // t126: hi-hat y caja → luces de la mezcla
                    _an = an;
                }
                cap.DataAvailable += OnData;
                cap.RecordingStopped += OnStopped;
                _cap = cap;
                _lastEndMs = BeatClockAnalyzer.NowMs();
                cap.StartRecording();
                Status = $"escuchando «{dev.FriendlyName}» ({wf.SampleRate} Hz)";
                MilkillaLog.Write("reloj: " + Status);
            }
            catch (Exception ex)
            {
                Status = "sin audio: " + ex.Message;
                MilkillaLog.Write("reloj: no pude abrir el audio: " + ex.Message);
                _restartAfterTick = Environment.TickCount64 + 5000;
            }
        }
    }

    private void StopCaptureLocked()
    {
        var cap = _cap;
        _cap = null;
        if (cap is null) return;
        try { cap.DataAvailable -= OnData; cap.RecordingStopped -= OnStopped; } catch { }
        try { cap.StopRecording(); } catch { }
        try { cap.Dispose(); } catch { }
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed) return;
        if (e.Exception is not null) MilkillaLog.Write("reloj: el audio se detuvo: " + e.Exception.Message);
        Status = "reconectando audio…";
        _restartAfterTick = Environment.TickCount64 + 2000;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        try
        {
            var an = _an;
            if (an is null || e.BytesRecorded <= 0) return;
            var now = BeatClockAnalyzer.NowMs();
            var bytesPerSample = Math.Max(1, _bits / 8);
            var frames = e.BytesRecorded / (bytesPerSample * _channels);
            if (frames <= 0) return;
            if (_mono.Length < frames) _mono = new float[frames];
            var span = new ReadOnlySpan<byte>(e.Buffer, 0, frames * bytesPerSample * _channels);
            if (_isFloat && _bits == 32)
            {
                var f = MemoryMarshal.Cast<byte, float>(span);
                for (var i = 0; i < frames; i++)
                {
                    float acc = 0;
                    for (var c = 0; c < _channels; c++) acc += f[i * _channels + c];
                    _mono[i] = acc / _channels;
                }
            }
            else if (_bits == 16)
            {
                var sh = MemoryMarshal.Cast<byte, short>(span);
                for (var i = 0; i < frames; i++)
                {
                    float acc = 0;
                    for (var c = 0; c < _channels; c++) acc += sh[i * _channels + c] / 32768f;
                    _mono[i] = acc / _channels;
                }
            }
            else if (_bits == 32)
            {
                var it = MemoryMarshal.Cast<byte, int>(span);
                for (var i = 0; i < frames; i++)
                {
                    float acc = 0;
                    for (var c = 0; c < _channels; c++) acc += it[i * _channels + c] / 2147483648f;
                    _mono[i] = acc / _channels;
                }
            }
            else return;
            lock (_gate)
            {
                an.Process(new ReadOnlySpan<float>(_mono, 0, frames), now);
                _lastEndMs = now;
            }
        }
        catch (Exception ex)
        {
            MilkillaLog.Write("reloj: error procesando audio: " + ex.Message);
        }
    }

    private int _watchTicks;

    private void Watch()
    {
        try
        {
            if (_disposed) return;
            if (_restartAfterTick > 0 && Environment.TickCount64 >= _restartAfterTick)
            {
                _restartAfterTick = 0;
                StartCapture();
                return;
            }
            // Silencio total: Windows no manda paquetes; rellenar con ceros para que el reloj sepa que no hay señal.
            var an = _an;
            if (an is not null && _cap is not null)
            {
                var now = BeatClockAnalyzer.NowMs();
                lock (_gate)
                {
                    var gap = now - _lastEndMs;
                    if (gap > 300)
                    {
                        var n = (int)Math.Min(_sampleRate, (gap - 50) * _sampleRate / 1000.0);
                        if (n > 0)
                        {
                            var z = new float[n];
                            an.Process(z, now - 50);
                            _lastEndMs = now - 50;
                        }
                    }
                }
            }
            // ¿cambió la salida por defecto? (cada 5 s)
            if (++_watchTicks % 50 == 0)
            {
                using var en = new MMDeviceEnumerator();
                var id = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
                if (id != _deviceId)
                {
                    MilkillaLog.Write("reloj: cambió la salida de audio por defecto; me reengancho");
                    StartCapture();
                }
            }
        }
        catch { }
    }

    public void Tap() => _an?.Tap(BeatClockAnalyzer.NowMs());
    public void SetDownbeat() => _an?.SetDownbeat(BeatClockAnalyzer.NowMs());

    public void SetPhraseBars(int bars)
    {
        PhraseBars = Math.Clamp(bars, 1, 64);
        if (_an is not null) _an.PhraseBars = PhraseBars;
    }

    public void SetLocked(bool locked)
    {
        TempoLocked = locked;
        if (_an is not null) _an.TempoLocked = locked;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _watch?.Dispose(); } catch { }
        lock (_lifeGate) StopCaptureLocked();
    }
}
