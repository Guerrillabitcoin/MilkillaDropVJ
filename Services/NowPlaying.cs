using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t128: qué suena en el PC (navegador, reproductores…), leído de las sesiones multimedia
/// de Windows. Usa un PowerShell oculto que escribe una línea cada 2 s.
/// Solo lectura y sin internet. Si no se puede, el panel sigue igual.
/// </summary>
public sealed class NowPlaying : IDisposable
{
    public sealed record Song(string Title, string Artist, string App, double Pos, double Length, bool Playing, long Tick)
    {
        public string Full => Artist.Length > 0 && !Title.StartsWith(Artist, StringComparison.OrdinalIgnoreCase) ? Artist + " - " + Title : Title;
    }

    private Process? _proc;
    private volatile bool _stop;
    private volatile Song? _song;
    private int _restarts;

    /// <summary>Lo que suena ahora, o null si no hay nada sonando (o hace más de 10 s que no llega nada).</summary>
    public Song? Current => _song is { Playing: true } s && Environment.TickCount64 - s.Tick < 10000 ? s : null;
    /// <summary>Segundo de la canción, contando lo que ha pasado desde la última lectura.</summary>
    public double Position => Current is { } s ? s.Pos + (Environment.TickCount64 - s.Tick) / 1000.0 : 0;

    private const string Script = @"
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
try {
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $asTask=([System.WindowsRuntimeSystemExtensions].GetMethods()|Where-Object{$_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'})[0]
  function Wait-Op($op,$type){$t=$asTask.MakeGenericMethod($type).Invoke($null,@($op));[void]$t.Wait(3000);$t.Result}
  $mgrType=[Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager,Windows.Media.Control,ContentType=WindowsRuntime]
  $propType=[Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties,Windows.Media.Control,ContentType=WindowsRuntime]
  $mgr=Wait-Op ($mgrType::RequestAsync()) $mgrType
} catch { exit 1 }
while($true){
  if(-not (Get-Process -Id PARENTPID -ErrorAction SilentlyContinue)){exit 0}
  $rows=@()
  try{foreach($s in $mgr.GetSessions()){try{
    $p=Wait-Op ($s.TryGetMediaPropertiesAsync()) $propType
    $tl=$s.GetTimelineProperties();$pos=$tl.Position.TotalSeconds
    $st=[string]$s.GetPlaybackInfo().PlaybackStatus
    if($st -eq 'Playing'){$pos+=((Get-Date).ToUniversalTime()-$tl.LastUpdatedTime.UtcDateTime).TotalSeconds}
    $rows+=[pscustomobject]@{app=[string]$s.SourceAppUserModelId;status=$st;title=[string]$p.Title;artist=[string]$p.Artist;pos=[math]::Round($pos,1);len=[math]::Round($tl.EndTime.TotalSeconds,1)}
  }catch{}}}catch{}
  [Console]::Out.WriteLine('{""sessions"":'+(ConvertTo-Json -Compress -InputObject @($rows))+'}')
  [Console]::Out.Flush()
  Start-Sleep -Milliseconds 2000
}";

    public void Start()
    {
        try
        {
            var code = Script.Replace("PARENTPID", Environment.ProcessId.ToString());
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(code)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) Parse(d); };
            p.Exited += (_, _) =>
            {
                if (_stop || ++_restarts > 3) { if (!_stop) MilkillaLog.Write("canción: Windows no deja leer lo que suena"); return; }
                Thread.Sleep(3000);
                if (!_stop) Start();
            };
            p.Start();
            p.BeginOutputReadLine();
            _proc = p;
        }
        catch (Exception ex) { MilkillaLog.Write("canción: " + ex.Message); }
    }

    internal void Parse(string line)
    {
        try
        {
            if (Read(line, Environment.TickCount64) is { } best) _song = best;
            else if (_song is { } old) _song = old with { Playing = false };
        }
        catch { }
    }

    /// <summary>De todas las sesiones, la que suena. Si suenan varias, la que ya venía sonando la decide el orden de Windows.</summary>
    public static Song? Read(string line, long tick)
    {
        using var doc = JsonDocument.Parse(line);
        if (!doc.RootElement.TryGetProperty("sessions", out var arr)) return null;
        if (arr.ValueKind == JsonValueKind.Object) return One(arr, tick); // ConvertTo-Json con un solo elemento
        if (arr.ValueKind != JsonValueKind.Array) return null;
        foreach (var e in arr.EnumerateArray())
            if (One(e, tick) is { } s) return s;
        return null;
    }

    private static Song? One(JsonElement e, long tick)
    {
        string S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        double D(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        if (!S("status").Equals("Playing", StringComparison.OrdinalIgnoreCase)) return null;
        var title = S("title");
        if (title.Length == 0) return null;
        if (title.Length > 200) title = title[..200];
        return new Song(title, S("artist"), S("app"), Math.Max(0, D("pos")), D("len"), true, tick);
    }

    public void Dispose()
    {
        _stop = true;
        try { if (_proc is { HasExited: false } p) p.Kill(); } catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
    }
}
