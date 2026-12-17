using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using MilkillaDropVJ.Services;

namespace MilkillaDropVJ;

/// <summary>
/// t126: hojas MIX. Los cinco botones de la izquierda del mando (SONG, STEP, PAD MODE, AUX, CONTROL) abren una hoja de
/// barras que mueve las dos decks a la vez: juntas («los dos») o en sentido contrario («cruzado»: centro = nada).
///   M1 Luces · M2 Color · M3 Forma · M4 Sonido · M5 Auto
/// Se suman a lo que ya tengas en las barras de cada deck; al volver a cero, cada barra queda donde la tenías.
/// Otra vez el mismo botón = vuelve a la hoja de antes. Mantenido = solo mientras aprietas. SHIFT + botón = esa hoja a cero.
/// </summary>
public partial class MainWindow
{
    private const int DuoLuces = 0, DuoColor = 6, DuoForma = 12, DuoSonido = 18, DuoAuto = 24, DuoCount = 30;
    private const int DuoStrobe = DuoLuces + 3;

    private readonly double[] _duo = InitDuo();
    private static double[] InitDuo()
    {
        var v = new double[DuoCount];
        for (var i = 0; i < DuoCount; i++) v[i] = StripModesService.DuoNeutral(i);
        return v;
    }

    // Por deck y efecto: lo que pone la hoja MIX, lo que había debajo y lo último escrito.
    private readonly double[,] _duoAdd = new double[3, BeatDropFxChannel.Count];
    private readonly double[,] _duoBase = new double[3, BeatDropFxChannel.Count];
    private readonly double[,] _duoSet = new double[3, BeatDropFxChannel.Count];
    private bool _duoRateOn;
    private bool _duoBoost;

    private sealed class DuoGlide { public int Id; public double From, To, StartMs, DurMs; }
    private readonly List<DuoGlide> _duoGlides = new();
    private long _duoUiAt;

    private double DuoU(int id) => _duo[id] <= 3 ? 0 : _duo[id] / 127.0;                 // 0 … 1
    private double DuoC(int id) => Math.Abs(_duo[id] - 64) <= 2 ? 0 : Math.Clamp((_duo[id] - 64) / 63.0, -1, 1); // -1 … 1
    private static int DuoPageOf(int id) => StripModesService.DuoPageFirst + id / 6;

    /// <summary>Strip de una hoja MIX movido (Mando o ratón).</summary>
    private void OnDuoStrip(StripSlotDef slot, int cc)
    {
        var id = slot.FxIndex;
        if (id is < 0 or >= DuoCount) return;
        _duoGlides.RemoveAll(g => g.Id == id);
        _duo[id] = cc;
        if (id >= DuoAuto)
        {
            if (id == DuoAuto) _duoBars = 0;
            StatusText.Text = $"MIX Auto · {slot.Label}: {FormatDuo(id, cc)}";
            return;
        }
        if (id == DuoStrobe && cc > 12 && !_settings.ClockStrobeSync)
        {
            _settings.ClockStrobeSync = true; // a tempo, nunca libre
            AppSettingsStore.Save(_settings);
            SyncClockUi();
        }
        ApplyDuo();
        PushFxAll();
    }

    /// <summary>Reparte las barras MIX entre los efectos de los dos decks.</summary>
    private void ApplyDuo()
    {
        var add = new double[3, BeatDropFxChannel.Count];
        var k = _duoBoost ? 1.6 : 1.0;
        void Add(int fx, double d1, double d2) { add[1, fx] += d1 * k; add[2, fx] += d2 * k; }

        // M1 Luces
        var u = DuoU(DuoLuces); Add(27, 50 * u, 50 * u);                       // SENS: más pegada
        u = DuoU(DuoStrobe); Add(12, 100 * u, 100 * u);                        // strobe
        var c = DuoC(DuoLuces + 5); Add(0, 38 * c, -38 * c);                   // luz cruzada
        // M2 Color
        u = DuoU(DuoColor); Add(3, 32 * u, -32 * u);                           // tonos opuestos: hasta 180° entre los dos
        c = DuoC(DuoColor + 1); Add(2, 63 * c, -63 * c);                       // saturación cruzada (uno se queda sin color)
        c = DuoC(DuoColor + 2); Add(4, 127 * Math.Max(0, -c), 127 * Math.Max(0, c)); // negativo en uno u otro
        c = DuoC(DuoColor + 3); Add(43, 60 * c, -60 * c);                      // frío contra cálido
        c = DuoC(DuoColor + 4); Add(1, 50 * c, 50 * c);                        // contraste
        u = DuoU(DuoColor + 5); Add(44, 90 * u, 90 * u);                       // solarizar
        // M3 Forma
        u = DuoU(DuoForma); Add(16, 110 * u, 110 * u);                         // ondas
        u = DuoU(DuoForma + 1); Add(9, 127 * u, 127 * u);                      // caleido
        c = DuoC(DuoForma + 2); Add(8, 50 * c, -50 * c);                       // giro contrario
        c = DuoC(DuoForma + 3); Add(6, 45 * c, -45 * c);                       // zoom contrario
        c = DuoC(DuoForma + 4); Add(35, 50 * c, -50 * c); Add(34, 60 * Math.Abs(c), 60 * Math.Abs(c)); // túnel contrario
        u = DuoU(DuoForma + 5); Add(10, 127 * u, 127 * u);                     // espejo
        // M4 Sonido
        c = DuoC(DuoSonido + 3); Add(22, 60 * c, -60 * c); Add(24, -60 * c, 60 * c); // uno oye graves y el otro agudos
        u = DuoU(DuoSonido + 5); Add(26, 100 * u, 100 * u);                    // suavizar

        for (var deck = 1; deck <= 2; deck++)
        for (var fx = 0; fx < BeatDropFxChannel.Count; fx++)
        {
            var now = add[deck, fx];
            var old = _duoAdd[deck, fx];
            if (now == 0 && old == 0) continue;
            if (FxSlot(deck, fx) is not { } slot) continue;
            var cur = (double)_stripModes.GetPanelValue(slot.Page, slot.Strip);
            if (old == 0) _duoBase[deck, fx] = cur;
            else if (Math.Abs(cur - _duoSet[deck, fx]) > 1) _duoBase[deck, fx] = cur - old; // moviste esa barra a mano: manda
            var v = _duoBase[deck, fx] + now;
            v = fx == 3 ? (v % 127 + 127) % 127 : Math.Clamp(v, 0, 127); // el tono da la vuelta
            _stripModes.SetPanelValueFine(slot.Page, slot.Strip, v);
            _duoSet[deck, fx] = v;
            _duoAdd[deck, fx] = now;
        }

        // velocidad cruzada: uno corre y el otro frena
        c = DuoC(DuoSonido + 4);
        if ((c != 0 || _duoRateOn) && _bars.FirstOrDefault(b => b.Key == "AnimSpeed") is { } bar)
        {
            _duoRateOn = c != 0;
            bar.Slider.Value = Math.Round(Math.Clamp(Math.Pow(2, 1.6 * c), bar.Min, bar.Max), 4);
            SetDeck2Rate(bar, Math.Pow(2, -1.6 * c));
        }

        // lo que hace la mezcla (GPU)
        GpuMixer.SetHitLevels((float)DuoU(DuoLuces + 1), (float)DuoU(DuoLuces + 2));
        GpuMixer.SetSoundFx((float)(DuoU(DuoSonido) * k), (float)(DuoU(DuoSonido + 1) * k), (float)(DuoU(DuoSonido + 2) * k), (float)DuoU(DuoLuces + 4));
        SendLeftLeds(force: false);
    }

    /// <summary>Un reset, un momento o unas barras guardadas ponen los efectos en su sitio: las hojas MIX pasan a cero sin tocar nada más.</summary>
    private void ForgetDuo()
    {
        var any = false;
        _duoGlides.Clear();
        for (var id = 0; id < DuoAuto; id++)
        {
            if (Math.Abs(_duo[id] - StripModesService.DuoNeutral(id)) > 0.5) any = true;
            _duo[id] = StripModesService.DuoNeutral(id);
            _stripModes.SetPanelValue(DuoPageOf(id), id % 6 + 1, StripModesService.DuoNeutral(id));
        }
        Array.Clear(_duoAdd);
        _duoRateOn = false;
        if (any) ApplyDuo();
    }

    /// <summary>Al cargar un preset, Color vuelve a neutro: las barras MIX de color se vuelven a aplicar encima.</summary>
    private void DuoAfterLoad(int deck)
    {
        for (var fx = 0; fx <= 5; fx++) _duoAdd[deck, fx] = 0;
        ApplyDuo();
    }

    private void GlideDuo(int id, double to, double ms)
    {
        _duoGlides.RemoveAll(g => g.Id == id);
        _duoGlides.Add(new DuoGlide { Id = id, From = _duo[id], To = Math.Clamp(to, 0, 127), StartMs = Environment.TickCount64, DurMs = Math.Max(1, ms) });
    }

    /// <summary>Cada 33 ms.</summary>
    private void DuoTick(long now)
    {
        if (_duoGlides.Count == 0) return;
        for (var i = _duoGlides.Count - 1; i >= 0; i--)
        {
            var g = _duoGlides[i];
            var t = Math.Clamp((now - g.StartMs) / g.DurMs, 0, 1);
            _duo[g.Id] = g.From + (g.To - g.From) * Ease(t);
            _stripModes.SetPanelValue(DuoPageOf(g.Id), g.Id % 6 + 1, (int)Math.Round(_duo[g.Id]));
            if (t >= 1) _duoGlides.RemoveAt(i);
        }
        ApplyDuo();
        if (_duoGlides.Count == 0 || now - _duoUiAt >= 100)
        {
            _duoUiAt = now;
            RefreshStripModeUi();
        }
        else PushFxAll();
    }

    private void DuoPageZero(int page, double ms, string src)
    {
        var first = (page - StripModesService.DuoPageFirst) * 6;
        for (var id = first; id < first + 6; id++) GlideDuo(id, StripModesService.DuoNeutral(id), ms);
        StatusText.Text = $"{src} → MIX {StripModesService.ModeName(page)} a cero.";
        _rec?.Write("pagereset", new() { ["deck"] = 0, ["page"] = StripModesService.PageLetter(page), ["src"] = src });
    }

    /// <summary>Todo lo cruzado cambia de lado: lo que hacía el deck 1 lo hace el 2.</summary>
    private void InvertDuo(string src)
    {
        var ms = BarsToMs(1);
        var n = 0;
        for (var id = 0; id < DuoAuto; id++)
        {
            if (StripModesService.DuoNeutral(id) != 64 || Math.Abs(_duo[id] - 64) < 2) continue;
            GlideDuo(id, 128 - _duo[id], ms);
            n++;
        }
        StatusText.Text = n == 0 ? $"{src} → invertir mix: no hay ninguna barra cruzada puesta." : $"{src} → mix invertido ({n} barras cambian de lado).";
        _rec?.Write("duoinvert", new() { ["n"] = n, ["src"] = src });
    }

    private void ToggleBoost(string src)
    {
        _duoBoost = !_duoBoost;
        ApplyDuo();
        RefreshStripModeUi();
        StatusText.Text = $"{src} → {(_duoBoost ? "POTENCIAR: todas las barras MIX empujan un 60 % más." : "potenciar fuera.")}";
        _rec?.Write("duoboost", new() { ["on"] = _duoBoost, ["src"] = src });
        RefreshLightPadsSoon();
    }

    // ------------------------------------------------------------------ M5 Auto: cambios cada X compases

    private int _duoBars;
    private const int DuoAutoMax = 4;
    private static readonly int[] DuoEvery = { 0, 1, 2, 4, 8, 16, 32 };
    private static int DuoEveryBars(double cc) => DuoEvery[Math.Clamp((int)Math.Round(cc / 127.0 * 6), 0, 6)];

    /// <summary>En cada «1» (hilo de la UI).</summary>
    private void DuoOnBar()
    {
        var every = DuoEveryBars(_duo[DuoAuto]);
        if (every == 0) return;
        if (++_duoBars < every) return;
        _duoBars = 0;
        var ms = Math.Max(80, BarMs(out _) * every * DuoU(DuoAuto + 1));
        var did = new List<string>();
        // t127: con todo encendido a la vez (unas 10 barras de media en el set del 16-12) ya no se distingue nada.
        // Como mucho DuoAutoMax: si sobran, en este cambio se van las que sobran antes de que entre otra.
        bool IsOn(int x) => Math.Abs(_duo[x] - StripModesService.DuoNeutral(x)) > 12 && !_duoGlides.Any(g => g.Id == x && g.To == StripModesService.DuoNeutral(x));
        var on = Enumerable.Range(0, DuoAuto).Where(x => x != DuoStrobe && IsOn(x)).OrderBy(_ => Random.Shared.Next()).ToList();
        while (on.Count > DuoAutoMax)
        {
            GlideDuo(on[0], StripModesService.DuoNeutral(on[0]), ms);
            did.Add("fuera " + StripModesService.DuoLabel(on[0]));
            on.RemoveAt(0);
        }
        for (var fam = 0; fam < 4; fam++)
        {
            var level = DuoU(DuoAuto + 2 + fam);
            if (level < 0.08) continue;
            int id;
            // más probable lo que más usas tú; el strobe nunca entra solo
            var weights = Enumerable.Range(fam * 6, 6).Select(x => x == DuoStrobe ? 0 : 1 + Math.Log(1 + (_autoLearn?.DuoUse(x) ?? 0))).ToList();
            var r = Random.Shared.NextDouble() * weights.Sum();
            var pick = 0;
            while (pick < 5 && (r -= weights[pick]) > 0) pick++;
            id = fam * 6 + pick;
            if (id == DuoStrobe) id++;
            if (!on.Contains(id) && on.Count >= DuoAutoMax) continue; // lleno: solo se mueve lo que ya está
            if (!on.Contains(id)) on.Add(id);
            var amount = level * (0.5 + 0.5 * Random.Shared.NextDouble());
            double to;
            if (StripModesService.DuoNeutral(id) == 64) to = 64 + (_duo[id] > 64 ? -63 : 63) * amount; // cambia de lado
            else to = _duo[id] > 12 ? 0 : 127 * amount;                                             // entra o se va
            GlideDuo(id, to, ms);
            did.Add(StripModesService.DuoLabel(id));
        }
        if (did.Count == 0) return;
        StatusText.Text = "MIX Auto → " + string.Join(", ", did) + ".";
        _rec?.Write("duoauto", new() { ["what"] = string.Join(", ", did), ["fadeMs"] = Math.Round(ms) });
    }

    // ------------------------------------------------------------------ textos

    private static string FormatDuo(int id, int cc)
    {
        if (id == DuoAuto) { var n = DuoEveryBars(cc); return n == 0 ? "no" : n + " comp."; }
        if (StripModesService.DuoNeutral(id) == 64)
        {
            var p = (int)Math.Round((cc - 64) / 63.0 * 100);
            return Math.Abs(p) <= 3 ? "0" : p > 0 ? "+" + p : p.ToString(CultureInfo.InvariantCulture);
        }
        return cc <= 3 ? "no" : (cc * 100 / 127) + " %";
    }

    private static string DuoTooltip(int id) => StripModesService.DuoTip(id) +
        (StripModesService.DuoNeutral(id) == 64 ? "\nCentro = nada." : "\nAbajo = nada.");

    // ------------------------------------------------------------------ botones de la izquierda

    private int _leftHeld = -1;
    private long _leftHeldTick;

    private void PressDuoPage(int i, bool down, bool shift)
    {
        var page = StripModesService.DuoPageFirst + i;
        if (!down)
        {
            if (_leftHeld == i && Environment.TickCount64 - _leftHeldTick > 600 && _stripModes.ActivePage == page) LeaveDuoPage();
            _leftHeld = -1;
            return;
        }
        if (shift) { DuoPageZero(page, 400, "Mando SHIFT+" + LeftNames[i]); return; }
        if (_stripModes.ActivePage == page) { LeaveDuoPage(); return; }
        _leftHeld = i;
        _leftHeldTick = Environment.TickCount64;
        _stripModes.SetActivePage(page);
        StatusText.Text = $"MIX {StripModesService.ModeName(page)}: las barras mueven las dos decks. Otra vez = volver.";
        AfterDuoPageChange();
    }

    private void LeaveDuoPage()
    {
        _stripModes.SetActivePage(_stripModes.LastDeckPage);
        StatusText.Text = $"Hoja {StripModesService.PageLetter(_stripModes.ActivePage)} · {StripModesService.ModeName(_stripModes.ActivePage)}.";
        AfterDuoPageChange();
    }

    private void AfterDuoPageChange()
    {
        _stripLedPage = -1;
        RefreshStripModeUi();
        SendStripLeds(force: true);
        ResendStripLedsSoon();
        SendLeftLeds(force: true);
    }
}
