namespace MilkillaDropVJ.Services;

/// <summary>
/// t128: ¿suena ácido? Un 303 es un pico estrecho en los medios que se desliza sin parar. Aquí se mira dónde está ese pico
/// con 8 filtros (250 Hz – 2,8 kHz) y cuánto se mueve.
/// OJO: en las pruebas con sonidos sintéticos NO separa bien un 303 con bombo de un bajo normal. No decide nada: solo queda
/// en la sesión («ac») para calibrarlo con temas de verdad que el dueño marque como ácidos.
/// </summary>
public sealed class AcidMeter
{
    private const int Bands = 8;
    private readonly double[] _b0 = new double[Bands], _a1 = new double[Bands], _a2 = new double[Bands];
    private readonly double[] _z1 = new double[Bands], _z2 = new double[Bands], _e = new double[Bands], _s = new double[Bands];
    private readonly int _block;
    private readonly double _blockSec;
    private int _n;
    private double _prev = double.NaN, _rate, _peak = 1e-9;

    /// <summary>Octavas por segundo que se mueve el pico de los medios. Dato en bruto, sin calibrar.</summary>
    public float Value => (float)_rate;

    public AcidMeter(int sr, int hop)
    {
        _block = hop * 4; // ≈ 21 ms
        _blockSec = _block / (double)sr;
        for (var i = 0; i < Bands; i++)
        {
            var f = 250 * Math.Pow(2, i * 0.5);
            var w = 2 * Math.PI * f / sr;
            var a = Math.Sin(w) / (2 * 3.0);
            var a0 = 1 + a;
            _b0[i] = a / a0; _a1[i] = -2 * Math.Cos(w) / a0; _a2[i] = (1 - a) / a0;
        }
    }

    public void Sample(float x)
    {
        for (var i = 0; i < Bands; i++)
        {
            // paso banda: b1 = 0, b2 = -b0
            var y = _b0[i] * x + _z1[i];
            _z1[i] = _z2[i] - _a1[i] * y;
            _z2[i] = -_b0[i] * x - _a2[i] * y;
            _e[i] += y * y;
        }
        if (++_n >= _block) Block();
    }

    private void Block()
    {
        _n = 0;
        double sum = 0, max = 0, w = 0, c = 0;
        for (var i = 0; i < Bands; i++)
        {
            _s[i] += (_e[i] / _block - _s[i]) * 0.6;
            _e[i] = 0;
            if (!(_s[i] < 1e6)) { _s[i] = 0; _z1[i] = _z2[i] = 0; } // por si entra algo raro
            sum += _s[i];
            max = Math.Max(max, _s[i]);
            var p = _s[i] * _s[i];
            w += p; c += p * i * 0.5;
        }
        _peak = Math.Max(sum, _peak * 0.997);
        var move = 0.0;
        if (sum > 1e-7 && sum > _peak * 0.04 && w > 0)
        {
            c /= w; // octavas
            if (!double.IsNaN(_prev))
            {
                var d = c - _prev;
                var narrow = Math.Clamp((max / (sum / Bands) - 2.2) / 2.5, 0, 1);
                if (Math.Abs(d) > 0.015) move = Math.Min(Math.Abs(d), 0.6) * narrow;
            }
            _prev = c;
        }
        else _prev = double.NaN;
        _rate += (move / _blockSec - _rate) * Math.Min(1, _blockSec / 2.5);
    }

    public double Rate => _rate;
}
