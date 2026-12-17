namespace MilkillaDropVJ.Services;

public enum CambioEstado { Nada, Sospecha, Sigue, Confirmado, Descartado }

/// <summary>
/// t132: ¿ha cambiado la música de verdad? Va en dos pasos, como pidió el dueño: con un compás distinto empieza a sospechar
/// (y la imagen empieza a moverse flojito) y solo si a los 4 compases sigue siendo distinto lo da por bueno.
/// Compara graves, medios, agudos y bombo con los 16 compases de antes. Probado con 6 sesiones: lo confirmado sigue siendo
/// distinto 4-12 compases después el 84 % de las veces; lo descartado, el 36 % (al azar, 40 %). Salen unos 40 por hora.
/// </summary>
public sealed class CambioMusica
{
    public const double Sospechar = 2.2, Confirmar = 1.7;
    private const int Corto = 4, Prueba = 16, Antes = 64, Hueco = 64;
    private readonly List<double[]> _f = new();
    private int _sus = -1, _last = -999, _base;
    private bool _titulo;

    /// <summary>0..1: cuánto llevamos de la prueba. Para subir la fuerza poco a poco.</summary>
    public double Nivel => _sus < 0 ? 0 : Math.Min(1, (Total - _sus) / (double)Prueba);
    /// <summary>Cuánto ha cambiado (1 = algo, 2 = claro, 4 = es otra cosa).</summary>
    public double Distancia { get; private set; }
    private int Total => _base + _f.Count;

    /// <summary>Ha cambiado el título de la canción: se sospecha sin esperar y cuesta menos confirmarlo.</summary>
    public void Titulo() => _titulo = true;

    /// <summary>Ya se ha cambiado por otro motivo (un drop, tú): la cuenta vuelve a empezar.</summary>
    public void YaCambiado() { _sus = -1; _last = Total; _titulo = false; }

    public CambioEstado Beat(bool kick, double lo, double mi, double hi)
    {
        lo = Math.Max(-40, lo); mi = Math.Max(-40, mi); hi = Math.Max(-45, hi);
        _f.Add(new[] { (lo - mi) / 7, (hi - mi) / 6, mi / 6, (kick ? 1 : 0) / 0.6, lo / 9 });
        if (_f.Count > 400) { _f.RemoveRange(0, 200); _base += 200; }
        var n = Total;
        if (_sus < 0)
        {
            if (_titulo && n >= 16) { _sus = n - 1; return CambioEstado.Sospecha; }
            if (n < Antes + Prueba + 1 || n - _last < Hueco) return CambioEstado.Nada;
            Distancia = Dist(n - Corto, n, n - Corto - Antes, n - Corto);
            if (Distancia <= Sospechar) return CambioEstado.Nada;
            _sus = n - Corto;
            return CambioEstado.Sospecha;
        }
        var k = n - _sus;
        Distancia = Dist(_sus, n, _sus - Antes, _sus);
        var want = _titulo ? Confirmar * 0.4 : Confirmar;
        if (k >= Prueba || _titulo && k >= 8 && Distancia > want)
        {
            var ok = Distancia > want;
            _last = ok ? n : n - Hueco + Prueba;
            _sus = -1;
            _titulo = false;
            return ok ? CambioEstado.Confirmado : CambioEstado.Descartado;
        }
        if (!_titulo && k >= 8 && Distancia < Confirmar * 0.6)
        {
            _last = n - Hueco + 8;
            _sus = -1;
            return CambioEstado.Descartado;
        }
        return CambioEstado.Sigue;
    }

    private double Dist(int a0, int a1, int b0, int b1)
    {
        a0 -= _base; a1 -= _base; b0 = Math.Max(0, b0 - _base); b1 -= _base;
        if (a1 <= a0 || b1 <= b0 || a0 < 0) return 0;
        double s = 0;
        for (var i = 0; i < 5; i++)
        {
            double a = 0, b = 0;
            for (var j = a0; j < a1; j++) a += _f[j][i];
            for (var j = b0; j < b1; j++) b += _f[j][i];
            var d = a / (a1 - a0) - b / (b1 - b0);
            s += d * d;
        }
        return Math.Sqrt(s);
    }
}
