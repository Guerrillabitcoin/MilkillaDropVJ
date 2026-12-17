using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t128: atención y reportes.
///  · Atención: si hace rato que no tocas nada, lo que pone el automático no cuenta como que te gusta.
///  · Reportes: «me gusta», «eso no», «más movimiento»… desde el panel, con un atajo de teclado o desde otro programa.
///    Cada uno cambia algo al momento y queda en la sesión con la canción, el segundo, los visuales y las barras.
/// </summary>
public partial class MainWindow
{
    private readonly MusicTracker _musicNow = new();
    private readonly NowPlaying _now = new();
    private PuertaLocal? _puerta;
    private HwndSource? _hotSource;
    private long _handsTick = Environment.TickCount64;
    private string _attState = "";
    private string _songSeen = "", _songLast = "";
    private System.Windows.Threading.DispatcherTimer? _attTimer;

    private void NoteHands() => _handsTick = Environment.TickCount64;
    private double AttentionNow() => Attention.Of((Environment.TickCount64 - _handsTick) / 1000.0);

    private void InitAtencion()
    {
        PreviewMouseDown += (_, _) => NoteHands();
        PreviewMouseWheel += (_, _) => NoteHands();
        PreviewKeyDown += (_, _) => NoteHands();
        _now.Start();
        InitMando(); // t129
        _attTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _attTimer.Tick += (_, _) => { try { AtencionTick(); } catch { } };
        _attTimer.Start();
        try
        {
            _puerta = new PuertaLocal(PuertaPide);
            _puerta.Start();
            MilkillaLog.Write($"puerta local: escuchando en 127.0.0.1:{PuertaLocal.Port} (solo este PC)");
        }
        catch (Exception ex) { _puerta = null; MilkillaLog.Write("puerta local: no se abre: " + ex.Message); }
        try
        {
            _hotSource = HwndSource.FromHwnd(new WindowInteropHelper(this).EnsureHandle());
            _hotSource?.AddHook(HotHook);
            var h = _hotSource?.Handle ?? IntPtr.Zero;
            var ok = RegisterHotKey(h, HotNo, 0x0003 | 0x4000, 0x4E) & RegisterHotKey(h, HotYes, 0x0003 | 0x4000, 0x4D); // Ctrl+Alt, sin repetir: N y M
            if (!ok) MilkillaLog.Write("atajos Ctrl+Alt+N / Ctrl+Alt+M: alguno lo usa ya otro programa");
        }
        catch (Exception ex) { MilkillaLog.Write("atajos: " + ex.Message); }
    }

    private void ShutdownAtencion()
    {
        try { _attTimer?.Stop(); } catch { }
        try { _puerta?.Dispose(); } catch { }
        try { _now.Dispose(); } catch { }
        try
        {
            if (_hotSource is { } s) { UnregisterHotKey(s.Handle, HotNo); UnregisterHotKey(s.Handle, HotYes); s.RemoveHook(HotHook); }
        }
        catch { }
        _puerta = null;
        _hotSource = null;
    }

    private const int HotNo = 0x4D01, HotYes = 0x4D02, WmHotkey = 0x0312;
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);

    private IntPtr HotHook(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == WmDeviceChange) OnDeviceChange(); // t129
        if (msg != WmHotkey) return IntPtr.Zero;
        var id = w.ToInt32();
        if (id is not (HotNo or HotYes)) return IntPtr.Zero;
        handled = true;
        Reporte(id == HotNo ? "no" : "gusta", "Teclado");
        return IntPtr.Zero;
    }

    // ------------------------------------------------------------------ qué se veía hace un momento

    private readonly List<(long Tick, string A, string B)> _shown = new();

    private (string A, string B) ShownNow()
    {
        var xf = _stripModes.CrossfadeCc;
        return (xf < 107 ? _decks.PresetName1 ?? "" : "", xf > 20 ? _decks.PresetName2 ?? "" : "");
    }

    /// <summary>Lo que se veía en ese instante (Environment.TickCount64).</summary>
    private (string A, string B) ShownAt(long tick)
    {
        for (var i = _shown.Count - 1; i >= 0; i--) if (_shown[i].Tick <= tick) return (_shown[i].A, _shown[i].B);
        return _shown.Count > 0 ? (_shown[0].A, _shown[0].B) : ShownNow();
    }

    private void AtencionTick()
    {
        var (a, b) = ShownNow();
        if (_shown.Count == 0 || _shown[^1].A != a || _shown[^1].B != b)
        {
            _shown.Add((Environment.TickCount64, a, b));
            if (_shown.Count > 40) _shown.RemoveAt(0);
        }
        if (_songNow != _songSeen) {
            // t132: otro título = otra canción. Parar y seguir con la misma no cuenta.
            if (_songNow.Length > 0) { if (_songLast.Length > 0 && _songNow != _songLast) _cambio.Titulo(); _songLast = _songNow; }
            _songSeen = _songNow;
            _musicNow.NewSong();
        }
        var att = AttentionNow();
        var state = att >= 1 ? "mirando" : att > 0 ? "quizá" : "sin nadie";
        UpdateMandoButton(); // t129
        CheckMandoSilence();
        if (state == _attState) return;
        _attState = state;
        _rec?.Write("atencion", new() { ["what"] = state, ["quiet"] = Math.Round((Environment.TickCount64 - _handsTick) / 1000.0) });
    }

    // ------------------------------------------------------------------ rescates que quitas enseguida

    private const int RescueJudgeMs = 5000;

    /// <summary>Has cargado otra cosa (o pedido otra emergencia) antes de 5 s: ese rescate no ha funcionado.</summary>
    private void JudgeRescue()
    {
        if (_emLast is not { Id: > 0 } e || Environment.TickCount64 - e.Tick > RescueJudgeMs) return;
        _emLast = null;
        _autoLearn?.AddEmergency(e.Id, fail: true);
        _rec?.Write("derrota", new() { ["id"] = e.Id, ["did"] = e.What, ["why"] = "quitado enseguida", ["afterMs"] = Environment.TickCount64 - e.Tick });
    }

    // ------------------------------------------------------------------ reportes

    /// <param name="agoMs">cuánto hace que pulsaste (lo que ha tardado en llegar desde el móvil)</param>
    private string Reporte(string what, string src, double agoMs = 0, string note = "")
    {
        NoteHands();
        var now = Environment.TickCount64;
        // Se juzga lo que se veía 0,9 s antes de pulsar: si acababa de cambiar, la queja es de lo anterior.
        var (a, b) = ShownAt(now - (long)Math.Clamp(agoMs, 0, 10000) - 900);
        var fresh = ShownNow() is var cur && (cur.A != a || cur.B != b);
        var music = _musicNow.Print;
        Dictionary<string, object?> Photo(string kind)
        {
            var d = SnapOf(kind);
            d["a"] = a; d["b"] = b; d["src"] = src; d["music"] = music.ToDict(); d["agoMs"] = Math.Round(agoMs); d["fresh"] = fresh;
            return d;
        }
        var names = string.Join(" + ", new[] { a, b }.Where(x => x.Length > 0).Select(BareName));
        string said;
        var visible = new List<int>();
        var xf = _stripModes.CrossfadeCc;
        if (xf < 107) visible.Add(1);
        if (xf > 20) visible.Add(2);

        switch (what)
        {
            case "gusta":
            case "no":
            {
                var v = what == "gusta" ? 1 : -1;
                _autoLearn?.AddVote(a, b, v, music);
                var d = Photo("like");
                d["v"] = v; d["n"] = 1;
                _rec?.Write("like", d);
                FraseVoto(v); // t129
                if (v < 0 && !fresh) ReportChange(visible); // si ya había cambiado solo, no hace falta quitar lo nuevo
                said = v > 0 ? $"me gusta: {names}" : fresh ? $"eso no, apuntado (ya había cambiado): {names}" : $"eso no, fuera: {names}";
                break;
            }
            case "no_pega":
                _autoLearn?.AddMusicVote(a, b, -1.5, music);
                _rec?.Write("reporte", With(Photo("reporte"), what, note));
                if (!fresh) ReportChange(visible);
                said = $"no pega con esta música: {names}";
                break;
            case "otro":
                _rec?.Write("reporte", With(Photo("reporte"), what, note));
                ReportChange(visible);
                said = "otro visual, sin voto";
                break;
            case "mas_mov":
            case "menos_mov":
            {
                _rec?.Write("reporte", With(Photo("reporte"), what, note)); // la foto, antes de cambiar nada
                EnsureDeck2RatesLoaded();
                if (_bars.FirstOrDefault(x => x.Key == "AnimSpeed") is { } bar)
                {
                    foreach (var deck in visible)
                    {
                        var from = deck == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value;
                        GlideRate(deck, bar, what == "mas_mov" ? Math.Max(0.5, from * 1.35) : from / 1.35, 900);
                    }
                    StartGlides();
                }
                said = what == "mas_mov" ? "más movimiento" : "menos movimiento";
                break;
            }
            case "menos_parpadeo":
            {
                _rec?.Write("reporte", With(Photo("reporte"), what, note));
                var calm = Math.Min(127, Math.Max(40, _stripModes.MixValue(StripModesService.MixCalm) + 25));
                _stripModes.SetMixValue(StripModesService.MixCalm, calm);
                PushMixParams();
                ScheduleStripModesSave();
                try { RefreshStripModeUi(); } catch { }
                said = $"menos parpadeo: Calma al {calm * 100 / 127} %";
                break;
            }
            case "mas_distorsion":
                _rec?.Write("reporte", With(Photo("reporte"), what, note));
                GpuMixer.Distort(0.8f, 4 * BarMs(out _));
                said = "más distorsión, 4 compases";
                break;
            case "nota":
                if (note.Length == 0) return "la nota está vacía";
                _rec?.Write("reporte", With(Photo("reporte"), what, note));
                said = "nota guardada";
                break;
            default:
                return "no conozco ese reporte";
        }
        if (_rec is null) said += " (la sesión no se está grabando)";
        StatusText.Text = $"{src} → {said}.";
        return said;

        static Dictionary<string, object?> With(Dictionary<string, object?> d, string w, string t)
        {
            d["what"] = w;
            if (t.Length > 0) d["note"] = t;
            return d;
        }
    }

    /// <summary>Cambia lo que se ve por otra cosa de la misma hoja, ya.</summary>
    private void ReportChange(List<int> decks)
    {
        foreach (var d in decks) AutoFire(d, $"Cambio D{d} (eso no)");
    }

    // ------------------------------------------------------------------ puerta local

    private static readonly JsonSerializerOptions PuertaJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Hilo de red. Lo que toca el panel pasa por la interfaz.</summary>
    private (int, string) PuertaPide(string method, string path, string body)
    {
        try
        {
            if (method == "GET" && path == "/estado")
                return (200, Dispatcher.Invoke(() => JsonSerializer.Serialize(PuertaEstado(), PuertaJson), System.Windows.Threading.DispatcherPriority.Input, CancellationToken.None, TimeSpan.FromSeconds(2)) ?? "{}");
            if (method == "POST" && path == "/reporte")
            {
                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                var what = r.TryGetProperty("que", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? "" : "";
                var ago = r.TryGetProperty("hace", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0;
                var note = r.TryGetProperty("nota", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "").Trim() : "";
                if (note.Length > 500) note = note[..500];
                var said = Dispatcher.Invoke(() => Reporte(what, "Móvil", ago, note), System.Windows.Threading.DispatcherPriority.Input, CancellationToken.None, TimeSpan.FromSeconds(2));
                return (200, JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["dicho"] = said }, PuertaJson));
            }
            return (404, "{\"error\":\"no está\"}");
        }
        catch (JsonException) { return (400, "{\"error\":\"no entiendo el mensaje\"}"); }
        catch (Exception ex)
        {
            MilkillaLog.Write("puerta local: " + ex.Message);
            return (500, "{\"error\":\"Milkilla está ocupado\"}");
        }
    }

    private Dictionary<string, object?> PuertaEstado() => new()
    {
        ["version"] = "t132", ["grabando"] = _rec is not null,
        ["cancion"] = _songNow, ["segundo"] = Math.Round(_now.Position, 1),
        ["deck1"] = BareName(_decks.PresetName1), ["deck2"] = BareName(_decks.PresetName2),
        ["crossfade"] = _stripModes.CrossfadeCc, ["fusion"] = MilkillaSpoutService.BlendNames[_blendMode],
        ["bpm"] = Math.Round(_clock?.State.Bpm ?? 0, 1), ["mirando"] = Math.Round(AttentionNow(), 2)
    };
}
