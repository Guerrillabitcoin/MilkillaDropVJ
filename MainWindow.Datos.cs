using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t126: toma de datos para aprender de ti.
///  · snap  → foto completa cada 30 s (y al empezar, al votar y al cerrar): presets, barras que no están a cero, fusión,
///            crossfade y hojas MIX. Así se reconstruye cualquier momento sin adivinar.
///  · like  → PLAY o MACRO = me gusta, REC o LEVEL = no me gusta: la señal más clara que se le puede dar al automático.
///  · song  → «Artista - Tema» que da Windows, para saber qué sonaba y cuándo cambia.
///  · video → vídeos grabados durante la sesión (nombre con fecha y hora, como los de los programas de grabación) y su desfase exacto.
/// Todo se queda en milkilla\sesiones, en este PC.
/// </summary>
public partial class MainWindow
{
    private long _snapTick, _pairTick, _songTick;
    private bool _snapStarted;
    private volatile bool _songBusy;
    private string _songNow = "";

    /// <summary>Cada 33 ms (reloj de la UI): casi siempre no hace nada.</summary>
    private void DatosTick()
    {
        var now = Environment.TickCount64;
        if (_rec is not null && (!_snapStarted || now - _snapTick >= 30000))
        {
            WriteSnap(_snapStarted ? "30s" : "start");
            _snapStarted = true;
        }
        if (_rec is null) _snapStarted = false;
        if (now - _pairTick >= 5000)
        {
            var first = _pairTick == 0;
            _pairTick = now;
            var xf = _stripModes.CrossfadeCc;
            var att = AttentionNow(); // t128: lo que suena solo, sin nadie mirando, no cuenta como gusto
            if (!first && att > 0 && xf is > 20 and < 107 && _clock?.State.Signal == true)
                _autoLearn?.AddPair(_decks.PresetName1 ?? "", _decks.PresetName2 ?? "", 5 * att);
        }
        if (now - _songTick >= 3000 && !_songBusy)
        {
            _songTick = now;
            _songBusy = true;
            Task.Run(ReadSong);
        }
    }

    private Dictionary<string, object?> SnapOf(string why)
    {
        Dictionary<string, object?> Deck(int d)
        {
            var fx = new Dictionary<string, int>();
            foreach (var s in StripModesService.FxSlotsOfDeck(d))
            {
                var v = _stripModes.GetPanelValue(s.Page, s.Strip);
                if (v != s.FxNeutralCc) fx[s.FxIndex.ToString(CultureInfo.InvariantCulture)] = v;
            }
            var rates = new Dictionary<string, double>();
            EnsureDeck2RatesLoaded();
            foreach (var bar in _bars)
            {
                var v = d == 2 ? bar.Get(_deck2Rates) : bar.Slider.Value;
                if (Math.Abs(v - 1) > 0.02) rates[bar.Key] = Math.Round(v, 3);
            }
            var macros = new List<int>();
            for (var i = 0; i < MacroCount; i++) if (IsMacroOn(i, d)) macros.Add(i + 1);
            return new()
            {
                ["preset"] = d == 1 ? _decks.PresetName1 : _decks.PresetName2,
                ["fx"] = fx, ["rates"] = rates, ["macros"] = macros
            };
        }
        var duo = new Dictionary<string, double>();
        for (var id = 0; id < DuoCount; id++)
            if (Math.Abs(_duo[id] - StripModesService.DuoNeutral(id)) > 1)
                duo[StripModesService.PageLetter(DuoPageOf(id)) + ":" + StripModesService.DuoLabel(id)] = Math.Round(_duo[id], 1);
        return new()
        {
            ["why"] = why, ["xf"] = _stripModes.CrossfadeCc, ["blend"] = MilkillaSpoutService.BlendNames[_blendMode],
            ["d1"] = Deck(1), ["d2"] = Deck(2), ["mix"] = duo, ["boost"] = _duoBoost, ["both"] = _bothDecks,
            ["calm"] = _stripModes.MixValue(StripModesService.MixCalm), ["key"] = _stripModes.MixValue(StripModesService.MixKey),
            ["edge"] = _stripModes.MixValue(StripModesService.MixEdge), ["strength"] = _stripModes.MixValue(StripModesService.MixStrength),
            ["momento"] = _momentoActive, ["auto1"] = AutoTagOf(1), ["auto2"] = AutoTagOf(2), ["song"] = _songNow,
            ["pos"] = Math.Round(_now.Position, 1), ["att"] = Math.Round(AttentionNow(), 2),
            ["bpm"] = Math.Round(_clock?.State.Bpm ?? 0, 1)
        };
    }

    private void WriteSnap(string why)
    {
        _snapTick = Environment.TickCount64;
        if (_rec is null) return;
        try { _rec.Write("snap", SnapOf(why)); }
        catch (Exception ex) { MilkillaLog.Write("sesión, foto: " + ex.Message); }
    }

    /// <summary>PLAY o MACRO = me gusta (+1), REC o LEVEL = no me gusta (-1). Vale para lo que se ve: las dos decks, o solo la que está puesta.</summary>
    // t127: una pulsación = voto. Varias seguidas = estás marcando el ritmo: cada una da un golpe de imagen
    // (PLAY / MACRO empujan zoom y color) y REC / LEVEL a ritmo es la emergencia (MainWindow.Emergencia.cs).
    private const int VoteGapMs = 1300;
    private int _voteSign, _voteCount;
    private long _voteAt;
    private string _voteA = "", _voteB = "", _voteSrc = "";
    private Dictionary<string, object?>? _voteSnap;
    private DispatcherTimer? _voteTimer;

    private void Vote(int v, string src)
    {
        var now = Environment.TickCount64;
        if (_voteSnap is not null && v == _voteSign && src != _voteSrc) return; // PLAY y luego MACRO = el mismo voto, no ritmo
        if (_voteSnap is not null && v != _voteSign) CommitVote();
        if (v < 0 && _emDeck == 0 && _voteSnap is null && _emLandTick != 0 && now - Math.Max(_emLandTick, _emLateTick) < EmBeat() * 2 && now - _emLandTick < 4000) { EmergencyTap(src); return; } // t131
        if (v < 0 && _emDeck != 0 && _voteSnap is null) { EmergencyTap(src); return; } // sigue la emergencia que ya está en marcha
        if (v > 0) PlayHit(); // t128: PLAY y MACRO como instrumento, desde el primer toque
        if (v < 0 && src != "Mouse") BeginDefeatHold(); // antes de cambiar nada: se juzga la emergencia anterior
        _voteTimer?.Stop();
        if (_voteSnap is null)
        {
            var xf = _stripModes.CrossfadeCc;
            _voteSign = v;
            _voteCount = 1;
            _voteAt = now;
            _voteSrc = src;
            _voteA = xf < 107 ? _decks.PresetName1 ?? "" : "";
            _voteB = xf > 20 ? _decks.PresetName2 ?? "" : "";
            _voteSnap = SnapOf("like");
            if (v < 0) EmergencyStep(1, src); // la foto del voto ya está hecha: se vota lo de antes del cambio
            else StatusText.Text = $"{src} → ME GUSTA. Si sigues pulsando, marcas el ritmo.";
        }
        else
        {
            _voteCount++;
            if (v < 0)
            {
                if (_emDeck != 0 || _voteCount >= EmergencyHits) EmergencyTap(src);
                else EmergencyStep(_voteCount, src);
            }
            else
            {
                StatusText.Text = $"{src} → {_playWhat} ({_voteCount})." + GpuNote();
            }
        }
        _rec?.Write("ritmo", new() { ["v"] = v, ["n"] = _voteCount, ["src"] = src });
        if (_voteTimer is null)
        {
            _voteTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(VoteGapMs) };
            _voteTimer.Tick += (_, _) => CommitVote();
        }
        _voteTimer.Start();
    }

    /// <summary>Al parar de pulsar: cada tanda cuenta como un solo voto, a lo que se veía en la primera pulsación.</summary>
    private void CommitVote()
    {
        _voteTimer?.Stop();
        if (_playDown && _clock is not null && _voteSnap is not null && _voteSign > 0 && _voteCount == 1) { _voteTimer?.Start(); return; } // t129: aún no se sabe si es voto o piano
        var snap = _voteSnap;
        _voteSnap = null;
        if (snap is null) return;
        _autoLearn?.AddVote(_voteA, _voteB, _voteSign * AutoLearnService.VoteWeight(_voteSign, _voteSrc, _voteCount), _musicNow.Print);
        try { FraseVoto(_voteSign); } catch (Exception ex) { MilkillaLog.Write("frase, voto: " + ex.Message); } // t129
        snap["v"] = _voteSign;
        snap["a"] = _voteA;
        snap["b"] = _voteB;
        snap["src"] = _voteSrc;
        snap["n"] = _voteCount;
        snap["music"] = _musicNow.Print.ToDict();
        snap["lagMs"] = Environment.TickCount64 - _voteAt;
        _rec?.Write("like", snap);
        var what = string.Join(" + ", new[] { _voteA, _voteB }.Where(x => x.Length > 0).Select(BareName));
        StatusText.Text = $"{_voteSrc} → {(_voteSign > 0 ? "ME GUSTA" : "no me gusta")}: {what}." +
                          (_rec is null ? " (Activa «Grabar sesión» para que se recuerde.)" : "");
    }

    /// <summary>Hilo aparte. t128: lo que suena según Windows (navegador, reproductores…).</summary>
    private void ReadSong()
    {
        try
        {
            var song = _now.Current;
            var title = song?.Full ?? "";
            if (title == _songNow) return;
            _songNow = title;
            _rec?.Write("song", new()
            {
                ["title"] = title, ["app"] = song?.App ?? "", ["pos"] = Math.Round(_now.Position, 1), ["len"] = Math.Round(song?.Length ?? 0, 1)
            });
        }
        catch { }
        finally { _songBusy = false; }
    }

    /// <summary>Al cerrar: apunta los vídeos grabados durante la sesión y cuántos segundos después empezaron.</summary>
    private void NoteVideos()
    {
        if (_rec is null) return;
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "20??-??-?? ??-??-??.*"))
            {
                var name = Path.GetFileName(f);
                if (!Regex.IsMatch(name, @"^\d{4}-\d\d-\d\d \d\d-\d\d-\d\d\.(mp4|mkv|mov|flv)$", RegexOptions.IgnoreCase)) continue;
                if (!DateTime.TryParseExact(name[..19], "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
                if (at < _rec.StartedAt || at > DateTime.Now) continue;
                _rec.Write("video", new() { ["file"] = name, ["offset"] = Math.Round((at - _rec.StartedAt).TotalSeconds, 1) });
            }
        }
        catch (Exception ex) { MilkillaLog.Write("sesión, vídeos: " + ex.Message); }
    }
}
