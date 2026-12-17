using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Win32;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t120b: emisor Spout hecho a mano sobre Direct3D 11, para mandar la mezcla de la GPU sin pasar por la CPU.
/// Sigue el protocolo de Spout 2: textura compartida (handle DXGI), un mapa de memoria con el nombre del emisor
/// (SharedTextureInfo de 280 bytes: handle, ancho, alto, formato, uso, descripción, partner) y el nombre
/// apuntado en la lista «SpoutSenderNames». Con el mutex «_SpoutAccessMutex» los receptores no leen a medias.
/// Se usa desde el hilo de render del GpuMixer.
/// </summary>
internal sealed class SpoutDx11Sender : IDisposable
{
    private const int NameLen = 256;
    private const int InfoSize = 280;
    private const uint DxgiFormatB8G8R8A8 = 87;
    private const string NamesMap = "SpoutSenderNames";

    private readonly string _name;
    private ID3D11Texture2D? _tex;
    private long _w, _h;
    private uint _handle;
    private MemoryMappedFile? _infoMap;
    private MemoryMappedViewAccessor? _infoView;
    private Mutex? _infoMutex;
    private Mutex? _access;
    private MemoryMappedFile? _namesMap;
    private bool _registered;

    public SpoutDx11Sender(string name) => _name = name;
    public string Name => _name;

    /// <summary>Copia <paramref name="src"/> (el back buffer de la mezcla) a la textura compartida.</summary>
    public void Send(ID3D11Device dev, ID3D11DeviceContext ctx, ID3D11Texture2D src)
    {
        var sd = src.Description;
        if (_tex is null || _w != (long)sd.Width || _h != (long)sd.Height)
        {
            _tex?.Dispose(); _tex = null;
            var d = sd;
            d.Usage = ResourceUsage.Default;
            d.BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
            d.CPUAccessFlags = CpuAccessFlags.None;
            d.MiscFlags = ResourceOptionFlags.Shared;
            _tex = dev.CreateTexture2D(d);
            using (var res = _tex.QueryInterface<IDXGIResource>())
                _handle = (uint)(long)res.SharedHandle;
            _w = (long)sd.Width; _h = (long)sd.Height;
            WriteInfo();
            if (!_registered) Register();
        }

        var locked = false;
        try { locked = _access!.WaitOne(4); } catch (AbandonedMutexException) { locked = true; }
        if (!locked) return; // un receptor está copiando: este fotograma se lo salta
        try
        {
            ctx.CopyResource(_tex!, src);
            ctx.Flush();
        }
        finally { try { _access!.ReleaseMutex(); } catch { } }
    }

    private void WriteInfo()
    {
        if (_infoMap is null)
        {
            _infoMap = MemoryMappedFile.CreateOrOpen(_name, InfoSize);
            _infoView = _infoMap.CreateViewAccessor(0, InfoSize);
            _infoMutex = new Mutex(false, _name + "_mutex");
            _access ??= new Mutex(false, _name + "_SpoutAccessMutex");
        }
        Locked(_infoMutex!, () =>
        {
            var v = _infoView!;
            v.WriteArray(0, new byte[InfoSize], 0, InfoSize);
            v.Write(0, _handle);
            v.Write(4, (uint)_w);
            v.Write(8, (uint)_h);
            v.Write(12, DxgiFormatB8G8R8A8);
            v.Write(16, 0u);
        });
    }

    // ---------------- lista de emisores «SpoutSenderNames» ----------------
    private static int MaxSenders()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Leading Edge\Spout");
            if (k?.GetValue("MaxSenders") is int n && n > 0) return Math.Clamp(n, 1, 1024);
        }
        catch { }
        return 64;
    }

    private static MemoryMappedFile OpenOrCreateNames()
    {
        try { return MemoryMappedFile.OpenExisting(NamesMap, MemoryMappedFileRights.ReadWrite); }
        catch (FileNotFoundException) { return MemoryMappedFile.CreateOrOpen(NamesMap, (long)MaxSenders() * NameLen); }
    }

    private static void Locked(Mutex m, Action a)
    {
        var got = false;
        try { try { got = m.WaitOne(200); } catch (AbandonedMutexException) { got = true; } a(); }
        finally { if (got) try { m.ReleaseMutex(); } catch { } }
    }

    private static void WithNames(MemoryMappedFile map, Action<MemoryMappedViewAccessor> a)
    {
        using var mtx = new Mutex(false, NamesMap + "_mutex");
        using var v = map.CreateViewAccessor(0, 0);
        Locked(mtx, () => a(v));
    }

    private static List<string> ReadNames(MemoryMappedViewAccessor v)
    {
        var list = new List<string>();
        var buf = new byte[NameLen];
        var n = Math.Min(v.Capacity / NameLen, 1024);
        for (long i = 0; i < n; i++)
        {
            v.ReadArray(i * NameLen, buf, 0, NameLen);
            var z = Array.IndexOf(buf, (byte)0);
            if (z < 0) z = NameLen;
            if (z == 0) break;
            list.Add(Encoding.Latin1.GetString(buf, 0, z));
        }
        return list;
    }

    private static void WriteNames(MemoryMappedViewAccessor v, List<string> names)
    {
        names = names.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList(); // como std::set de Spout
        var n = Math.Min(v.Capacity / NameLen, 1024);
        var buf = new byte[NameLen];
        for (long i = 0; i < n; i++)
        {
            Array.Clear(buf);
            if (i < names.Count)
            {
                var b = Encoding.Latin1.GetBytes(names[(int)i]);
                Array.Copy(b, buf, Math.Min(b.Length, NameLen - 1));
            }
            v.WriteArray(i * NameLen, buf, 0, NameLen);
            if (i >= names.Count) break; // un nombre vacío cierra la lista
        }
    }

    /// <summary>true si el nombre ya está en la lista de Spout (por ejemplo, el emisor antiguo del panel aún no se ha ido).</summary>
    public static bool NameListed(string name)
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(NamesMap, MemoryMappedFileRights.ReadWrite);
            var found = false;
            WithNames(map, v => found = ReadNames(v).Contains(name));
            return found;
        }
        catch { return false; }
    }

    private void Register()
    {
        _namesMap ??= OpenOrCreateNames();
        WithNames(_namesMap, v =>
        {
            var l = ReadNames(v);
            if (!l.Contains(_name)) { l.Add(_name); WriteNames(v, l); }
        });
        _registered = true;
    }

    public void Dispose()
    {
        if (_registered && _namesMap is not null)
        {
            try
            {
                WithNames(_namesMap, v =>
                {
                    var l = ReadNames(v);
                    if (l.Remove(_name)) WriteNames(v, l);
                });
            }
            catch { }
        }
        _registered = false;
        try { _tex?.Dispose(); } catch { }
        _tex = null;
        try { _infoView?.Dispose(); } catch { }
        try { _infoMap?.Dispose(); } catch { }
        try { _infoMutex?.Dispose(); } catch { }
        try { _access?.Dispose(); } catch { }
        try { _namesMap?.Dispose(); } catch { }
        _infoView = null; _infoMap = null; _infoMutex = null; _access = null; _namesMap = null;
    }
}
