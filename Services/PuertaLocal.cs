using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t128: puerta para otros programas DE ESTE PC (por ejemplo, un control remoto propio). Escucha solo en 127.0.0.1: desde la Wi-Fi no se llega.
///   GET  /estado   → qué suena, qué visuales hay y si estás mirando
///   POST /reporte  → {"que":"no","hace":120,"nota":""}
/// Pide la cabecera «X-Milkilla: 1», que una página web cualquiera no puede mandar sin permiso, y que Host sea este PC.
/// </summary>
public sealed class PuertaLocal : IDisposable
{
    public const int Port = 8791;
    private const int MaxHead = 8192, MaxBody = 4096;
    private readonly TcpListener _tcp;
    private readonly Func<string, string, string, (int Code, string Json)> _handle;
    private readonly SemaphoreSlim _slots = new(8);
    private volatile bool _stop;

    /// <param name="handle">(método, ruta, cuerpo) → (código, JSON)</param>
    public PuertaLocal(Func<string, string, string, (int, string)> handle, int port = Port)
    {
        _handle = handle;
        _tcp = new TcpListener(IPAddress.Loopback, port);
    }

    public void Start()
    {
        _tcp.Start(8);
        Task.Run(Loop);
    }

    private async Task Loop()
    {
        while (!_stop)
        {
            TcpClient c;
            try { c = await _tcp.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch { if (_stop) return; await Task.Delay(200).ConfigureAwait(false); continue; }
            if (!_slots.Wait(0)) { c.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { using (c) await Serve(c).ConfigureAwait(false); }
                catch { }
                finally { _slots.Release(); }
            });
        }
    }

    private async Task Serve(TcpClient c)
    {
        using var cts = new CancellationTokenSource(3000);
        var ns = c.GetStream();
        var buf = new byte[MaxHead + MaxBody];
        int n = 0, head = -1;
        while (head < 0)
        {
            if (n >= MaxHead) { await Reply(ns, 431, "{\"error\":\"demasiado largo\"}", cts.Token); return; }
            var r = await ns.ReadAsync(buf.AsMemory(n, MaxHead - n), cts.Token).ConfigureAwait(false);
            if (r <= 0) return;
            n += r;
            head = buf.AsSpan(0, n).IndexOf("\r\n\r\n"u8);
        }
        var lines = Encoding.ASCII.GetString(buf, 0, head).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) { await Reply(ns, 400, "{\"error\":\"no entiendo\"}", cts.Token); return; }
        string host = "", mark = "";
        var len = 0;
        foreach (var l in lines.Skip(1))
        {
            var i = l.IndexOf(':');
            if (i <= 0) continue;
            var k = l[..i].Trim().ToLowerInvariant();
            var v = l[(i + 1)..].Trim();
            if (k == "host") host = v.Split(':')[0].ToLowerInvariant();
            else if (k == "x-milkilla") mark = v;
            else if (k == "content-length") _ = int.TryParse(v, out len);
        }
        if (host is not ("127.0.0.1" or "localhost") || mark != "1") { await Reply(ns, 403, "{\"error\":\"no permitido\"}", cts.Token); return; }
        if (len is < 0 or > MaxBody) { await Reply(ns, 413, "{\"error\":\"demasiado largo\"}", cts.Token); return; }
        var at = head + 4;
        while (n - at < len)
        {
            var r = await ns.ReadAsync(buf.AsMemory(n, Math.Min(buf.Length - n, len - (n - at))), cts.Token).ConfigureAwait(false);
            if (r <= 0) return;
            n += r;
        }
        var (code, json) = _handle(first[0].ToUpperInvariant(), first[1].Split('?')[0], Encoding.UTF8.GetString(buf, at, len));
        await Reply(ns, code, json, cts.Token).ConfigureAwait(false);
    }

    private static async Task Reply(NetworkStream ns, int code, string json, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(code == 200 ? "OK" : "Error")}\r\nContent-Type: application/json; charset=utf-8\r\n" +
                                           $"Content-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await ns.WriteAsync(head, ct).ConfigureAwait(false);
        await ns.WriteAsync(body, ct).ConfigureAwait(false);
        await ns.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop = true;
        try { _tcp.Stop(); } catch { }
    }
}
